using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.LiveChannels.Models;
using Jellyfin.Plugin.LiveChannels.Utilities;
using Siphonophore.Stolon;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.LiveTv;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.LiveTv;
using MediaBrowser.Model.MediaInfo;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.LiveChannels.Services;

/// <summary>
/// Exposes the configured virtual channels to Jellyfin's Live TV entirely in-process, with no HTTP endpoints of
/// its own: channels and their precomputed schedule come straight from the plugin, and each live stream is an
/// ffmpeg feed segmented to disk and served back through Jellyfin's own internal live stream endpoint (see
/// <see cref="DirectLiveStream"/>), the same delivery route native tuner streams use.
/// </summary>
public sealed class LiveChannelsTvService : ILiveTvService, ISupportsNewTimerIds, ISupportsDirectStreamProvider, IDisposable
{
    // How long a session with no remaining viewers keeps encoding so a viewer surfing back gets an instant
    // re-tune (the warm session is adopted by the next open instead of a fresh encoder cold-starting). The trade
    // is at most this much tail encoding per channel a viewer leaves; the session cap and timeout still bound the total.
    private static readonly TimeSpan LingerGrace = TimeSpan.FromSeconds(30);

    // How long a viewer may go entirely unreported by Jellyfin's session manager before the watchdog treats it as
    // vanished and releases it. A viewer that opened a stream but cancelled before playback ever started never
    // sends a close, so its consumer would pin the session forever; a real viewer's client reports the live
    // stream id in its play state well within this window, so an id absent this long has no one behind it. Long
    // enough to ride out tune-in buffering and slow first progress reports.
    private static readonly TimeSpan ViewerAbsenceGrace = TimeSpan.FromMinutes(5);

    // A session is "watched" when Jellyfin's session manager reports one of its viewers as playing. That is the
    // authoritative answer -- it is a real playback session belonging to a real user, and it keeps reporting while
    // the player is paused, which is when a viewer is most likely to be sitting in front of a stream that is
    // sending nothing. A watched session is never shut down by the cap, the time limit, or the viewerless linger,
    // so only an explicit administrator kill (or server shutdown) can take a stream away from someone.
    //
    // Recent delivery is the second opinion, for the gap the first one has: some clients never report a live
    // stream id at all (the watchdog's grace below exists for exactly that), and a stream that is still pushing
    // bytes to a reader has someone on the other end whatever the session list says. A client that force-quit,
    // crashed, or dropped off the network cannot keep pulling, so this cannot be faked -- it can only go quiet,
    // which is why it corroborates rather than decides.
    //
    // That second opinion applies to a session with a viewer attached. Once the LAST viewer has closed (the session
    // is lingering), the bytes served up to that close are what the departed viewer watched, not evidence of
    // anyone still there: Jellyfin's reader is fed right up to the moment it disconnects, so judging a lingering
    // session by the same two-minute window vetoed every countdown and left each viewerless encoder running until
    // the reaper's backstop caught it minutes later. A lingering session therefore only counts delivery that
    // happened after the close (past a short drain, for a reader still emptying its socket) and within the grace.
    private static readonly TimeSpan RecentDeliveryWindow = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan LingerDrainSlack = TimeSpan.FromSeconds(3);

    // A refused linger teardown (the session was still delivering to someone after its viewer closed) is retried
    // this often until the reaper's over-linger sweep takes over, so a stream that goes quiet is collected within
    // seconds of doing so rather than on the next minute boundary.
    private static readonly TimeSpan LingerRetryInterval = TimeSpan.FromSeconds(5);

    // How long after a producer dies unexpectedly before the session may start a replacement, and how many
    // replacements one session may run. A producer that keeps dying is a broken pipeline, not a hiccup: the
    // interval keeps a restart loop from spinning, and the cap eventually lets the session be collected instead
    // of restarting forever. The cap counts a run of failures, not a lifetime: a replacement that then runs
    // healthily for HealthyRunReset clears the count, so a channel left on for days keeps healing the occasional
    // encoder crash instead of losing that ability after its tenth.
    private static readonly TimeSpan RestartInterval = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan HealthyRunReset = TimeSpan.FromMinutes(10);
    private const int MaxProducerRestarts = 10;

    // How long shutdown waits, in total, for every session's producer to stop before deleting its directory.
    private static readonly TimeSpan ShutdownGrace = TimeSpan.FromSeconds(10);

    private readonly ChannelService _channels;
    private readonly StreamSessionService _streams;
    private readonly DefaultLogoService _defaultLogo;
    private readonly IntroService _intros;
    private readonly LiveChannelsActivity _activity;
    private readonly TimerService _timers;
    private readonly RecordingService _recordings;
    private readonly StressTestService _stress;
    private readonly ISessionManager _sessionManager;
    private readonly IMediaSourceManager _mediaSources;
    private readonly ILogger<LiveChannelsTvService> _logger;

    private readonly IServerApplicationHost _appHost;
    private readonly string _streamRoot;
    private readonly string _logoRoot;
    private readonly IApplicationPaths _appPaths;

    // One encoder per channel. A channel currently being encoded has exactly one session, tracked here by channel
    // id; every viewer of that channel is a CONSUMER of that single session (see LiveSession). Jellyfin opens a
    // separate live stream per viewer, so a popular channel produces several opens/closes against one session, and
    // the session must outlive every one of its viewers -- only when the LAST viewer leaves does it linger and then
    // tear down. Serialised by _openGate so two concurrent tune-ins of one channel share a session instead of
    // racing two encoders (and possibly evicting each other).
    private readonly ConcurrentDictionary<string, LiveSession> _byChannel = new(StringComparer.Ordinal);

    // Maps each live-stream id Jellyfin holds (one per viewer) to its session, so CloseLiveStream routes a viewer's
    // close to the right session. Several ids can map to one session (one per consumer). The id the session was
    // created under is its stable display id (LiveSession.Id); adopted viewers get fresh ids that also land here.
    private readonly ConcurrentDictionary<string, LiveSession> _live = new(StringComparer.Ordinal);

    // When each currently-live consumer id was first seen with no Jellyfin playback session reporting it. An id
    // stays here only while it remains unreported; once it has been continuously absent for the grace, the
    // watchdog releases it. Reported or departed ids are pruned every sweep.
    private readonly ConcurrentDictionary<string, DateTime> _unreportedSince = new(StringComparer.Ordinal);

    // The live stream handed to Jellyfin for each consumer id. Jellyfin keeps every stream it opens until it is
    // told to close it, so a viewer the plugin releases itself is closed there through this.
    private readonly ConcurrentDictionary<string, DirectLiveStream> _handed = new(StringComparer.Ordinal);

    private readonly object _openGate = new();
    private readonly Timer _reaper;

    /// <summary>
    /// Initializes a new instance of the <see cref="LiveChannelsTvService"/> class.
    /// </summary>
    /// <param name="channels">The channel service, used to resolve channels and their schedule.</param>
    /// <param name="streams">The stream session service, used to produce each channel's ffmpeg feed.</param>
    /// <param name="defaultLogo">The generated fallback-logo service.</param>
    /// <param name="intros">The warm up card cache, kept current at guide refresh and tune-in.</param>
    /// <param name="activity">The activity logger, used to record channel start/stop in Jellyfin's activity log.</param>
    /// <param name="timers">The timer store, backing the DVR timer surface.</param>
    /// <param name="recordings">The recording service, which fulfils timers by materializing their recordings.</param>
    /// <param name="stress">The stress test, cancelled when a real viewer tunes in.</param>
    /// <param name="sessionManager">The session manager, used by the watchdog to see which live streams clients are actually playing.</param>
    /// <param name="mediaSources">The media source manager, told to close each live stream the plugin releases without a client close.</param>
    /// <param name="appHost">The application host, used to build the internal live stream endpoint URL each opened source points at.</param>
    /// <param name="appPaths">The application paths, used to default the stream directory under Jellyfin's cache.</param>
    /// <param name="logger">The logger.</param>
    public LiveChannelsTvService(ChannelService channels, StreamSessionService streams, DefaultLogoService defaultLogo, IntroService intros, LiveChannelsActivity activity, TimerService timers, RecordingService recordings, StressTestService stress, ISessionManager sessionManager, IMediaSourceManager mediaSources, IServerApplicationHost appHost, IApplicationPaths appPaths, ILogger<LiveChannelsTvService> logger)
    {
        _channels = channels;
        _streams = streams;
        _defaultLogo = defaultLogo;
        _intros = intros;
        _activity = activity;
        _timers = timers;
        _recordings = recordings;
        _stress = stress;
        _sessionManager = sessionManager;
        _mediaSources = mediaSources;
        _logger = logger;

        // Logos live in the assets folder of the plugin's stream root, not the shared system temp: a fixed path in
        // a world-writable temp dir can be pre-created or swapped by another local user, and temp cleaners
        // delete it out from under the guide.
        _logoRoot = Path.Combine(PluginPaths.AssetsDir(appPaths), "logos");
        _appPaths = appPaths;

        // Opened streams are served as a direct stream provider: each one points at Jellyfin's own
        // /LiveTv/LiveStreamFiles endpoint (a continuous MPEG-TS backed by DirectLiveStream.GetStream), which
        // Jellyfin probes like any native tuner stream. The probe result replaces the interlace flag Jellyfin
        // force-sets on plugin streams (so playback direct-streams instead of re-encoding), and with no HLS
        // playlist in the path, the 10.11.10+ probe container normalisation has nothing to break.
        _appHost = appHost;

        // Where each channel's growing stream file is written. Configurable, since the file lives for the whole
        // watch and the system temp is often small or RAM-backed; defaults to a livechannels folder in Jellyfin's
        // cache. Resolved by ChannelService so both agree on the same root. A change takes effect on the next
        // restart (active streams keep using the directory they started in).
        _streamRoot = ChannelService.ResolveStreamRoot(appPaths);

        // A fresh process owns no live streams, so anything left in the stream root is an orphan from a previous
        // run that ended without CloseLiveStream (a crash). Sweep it now, then periodically reap sessions whose
        // producer has stopped, or that have run past the configured time limit, but that Jellyfin never closed,
        // so neither files nor encoders pile up. The same heartbeat drives the DVR: expiring timers get their
        // recordings materialized and series rules expand into upcoming child timers.
        EnsureStreamRootMarker();
        ReapOrphanFiles();
        _reaper = new Timer(
            _ =>
            {
                // A timer callback runs on the thread pool, where an unhandled exception terminates the whole
                // server process; one bad sweep is only logged (the next tick tries again), and a failed session
                // sweep still lets the DVR heartbeat run.
                RunGuarded(ReapSessions, _logger, "the session reaper sweep");
                RunGuarded(_recordings.Kick, _logger, "the recording heartbeat");
            },
            state: null,
            TimeSpan.FromMinutes(1),
            TimeSpan.FromMinutes(1));
    }

    /// <inheritdoc />
    public string Name => "Live Channels";

    /// <inheritdoc />
    public string HomePageUrl => string.Empty;

    /// <summary>
    /// Generates the buffer cards of every enabled channel in the configuration (the Popular channel included) that
    /// has no current one in the cache (missing, or made stale by a new logo or changed output settings): the tune-in
    /// card in full, and for a channel with Next up cards on, the layer those cards share, so a bumper render at an
    /// item boundary only adds the item's text, artwork and ratings. Driven by the "Generate Buffer Cards" scheduled
    /// task, from the configuration rather than the guide, so cards and guide are built independently of each
    /// other. Renders run one at a time, at idle priority.
    /// </summary>
    public async Task GenerateBufferCardsAsync(IProgress<double> progress, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(progress);
        var channels = _channels.GetEnabledChannels();

        // Old Next up cards are cleared here too, so a server nobody is watching does not keep them.
        _streams.PruneBumpers();
        _logger.LogInformation("Live Channels: generating buffer cards for {Count} channel(s)", channels.Count);
        for (var i = 0; i < channels.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var channel = channels[i];
            try
            {
                var logo = await EnsureLogoAsync(channel, cancellationToken).ConfigureAwait(false);
                await _intros.EnsureAsync(channel, logo, cancellationToken).ConfigureAwait(false);
                await _streams.PrepareBumperLayerAsync(channel, logo, cancellationToken).ConfigureAwait(false);
                await _streams.PreparePlaceholdersAsync(channel, logo, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "Live Channels: could not generate the buffer cards for {Name}", channel.Name);
            }

            progress.Report(100.0 * (i + 1) / channels.Count);
        }
    }

    /// <summary>Deletes every cached warm up card, Next up layer and placeholder card, so the next "Generate Buffer Cards" run renders them all afresh.</summary>
    public void ClearBufferCards()
    {
        _intros.ClearCache();
        _streams.ClearBumperLayers();
        _streams.ClearPlaceholders();
    }

    // A placeholder window's guide entry: only the block's name and the window. No year, episode, rating, genres or
    // artwork, and never new. Its show id is fixed per channel and name, so Jellyfin groups its airings together.
    internal static ProgramInfo PlaceholderProgram(Channel channel, string channelId, ScheduledProgram slot)
        => new()
        {
            Id = channelId + "_" + slot.Start.Ticks.ToString(CultureInfo.InvariantCulture),
            ChannelId = channelId,
            Name = slot.Program.Title,
            StartDate = slot.Start,
            EndDate = slot.Stop,
            ShowId = PlaceholderShowId(channelId, slot.Program.Title),
            IsSports = channel.Category == ChannelCategory.Sports,
            IsNews = channel.Category == ChannelCategory.News,
            IsRepeat = true,
            HasImage = false,
        };

    // A stable id for a channel's placeholder by name, shaped like the item ids the other entries use.
    private static string PlaceholderShowId(string channelId, string name)
        => new Guid(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes("placeholder|" + channelId + "|" + name)).AsSpan(0, 16)).ToString("N", CultureInfo.InvariantCulture);

    /// <inheritdoc />
    public async Task<IEnumerable<ChannelInfo>> GetChannelsAsync(CancellationToken cancellationToken)
    {
        var result = new List<ChannelInfo>();
        foreach (var channel in _channels.GetEnabledChannels())
        {
            var info = new ChannelInfo
            {
                Id = channel.Id,
                Name = channel.Name,
                Number = channel.Number.ToString(CultureInfo.InvariantCulture),
                ChannelType = ChannelType.TV
            };

            var logo = await EnsureLogoAsync(channel, cancellationToken).ConfigureAwait(false);
            if (logo is not null)
            {
                info.ImagePath = logo;
                info.HasImage = true;
            }

            result.Add(info);
        }

        _logger.LogDebug("Live Channels: provided {Count} channel(s) to Live TV", result.Count);
        return result;
    }

    /// <summary>
    /// The slots the guide lists. With bumpers hidden from the guide, each bumper's time is folded into the end of
    /// the slot before it (or the start of the one after, when it opens the window), so the guide still covers every
    /// minute without listing the bumper.
    /// </summary>
    /// <param name="schedule">The timeline.</param>
    /// <param name="showBumpers">Whether bumpers are listed.</param>
    /// <returns>The slots to publish.</returns>
    internal static IReadOnlyList<ScheduledProgram> GuideSlots(IReadOnlyList<ScheduledProgram> schedule, bool showBumpers)
    {
        if (showBumpers || !schedule.Any(s => s.Program.IsBumper))
        {
            return schedule;
        }

        var slots = new List<ScheduledProgram>(schedule.Count);
        DateTime? pending = null;
        foreach (var slot in schedule)
        {
            if (slot.Program.IsBumper)
            {
                if (slots.Count > 0)
                {
                    var last = slots[^1];
                    slots[^1] = new ScheduledProgram(last.Program, last.Start, slot.Stop) { Lead = last.Lead };
                }
                else
                {
                    pending ??= slot.Start;
                }

                continue;
            }

            // A slot that takes in a bumper before it starts earlier, its own entry later by the same amount.
            slots.Add(pending is { } start
                ? new ScheduledProgram(slot.Program, start, slot.Stop) { Lead = slot.Lead + (slot.Start - start) }
                : slot);
            pending = null;
        }

        return slots;
    }

    /// <inheritdoc />
    public Task<IEnumerable<ProgramInfo>> GetProgramsAsync(string channelId, DateTime startDateUtc, DateTime endDateUtc, CancellationToken cancellationToken)
    {
        // A refresh cancelled (server shutting down, the task stopped) before this channel's turn skips its
        // rebuild instead of resolving the whole library for a result nobody will store.
        cancellationToken.ThrowIfCancellationRequested();
        var channel = _channels.FindChannel(channelId);
        if (channel is null)
        {
            return Task.FromResult(Enumerable.Empty<ProgramInfo>());
        }

        // The guide refresh is the single build: resolve the loop and overwrite the on-disk cache so every tune-in
        // until the next refresh reads it instead of re-resolving the library on the stream's start-up path.
        var programs = _channels.RefreshPrograms(channel);
        if (programs.Count == 0)
        {
            return Task.FromResult(Enumerable.Empty<ProgramInfo>());
        }

        var schedule = GuideSlots(_channels.BuildTimeline(channel, programs, startDateUtc, endDateUtc), channel.BumpersInGuide);
        var now = DateTime.UtcNow;

        var list = new List<ProgramInfo>(schedule.Count);
        foreach (var slot in schedule)
        {
            var p = slot.Program;
            if (p.IsPlaceholder)
            {
                list.Add(PlaceholderProgram(channel, channelId, slot));
                continue;
            }

            // For episodes, hand Jellyfin the series as the program name and the episode's own name as the
            // episode title, so the guide renders "Andor — Reckoning · S1E3" instead of a single blurred string.
            var isEpisode = p.SeriesId.HasValue && !string.IsNullOrWhiteSpace(p.SeriesName);
            var isNew = p.IsNewAt(now);
            list.Add(new ProgramInfo
            {
                Id = channelId + "_" + slot.Start.Ticks.ToString(CultureInfo.InvariantCulture),
                ChannelId = channelId,
                Name = isEpisode ? p.SeriesName! : p.Title,
                EpisodeTitle = isEpisode ? p.RawName : null,
                Overview = p.Overview,
                StartDate = slot.Start,
                EndDate = slot.Stop,
                Genres = p.Genres.ToList(),
                OfficialRating = p.OfficialRating,
                CommunityRating = p.CommunityRating,
                ProductionYear = p.Year,
                OriginalAirDate = p.PremiereDate,
                SeasonNumber = p.SeasonNumber,
                EpisodeNumber = p.EpisodeNumber,
                // SeriesId links episodes to their series; ShowId groups the repeated airings of one item in the
                // guide (the series for episodes, the item itself for movies).
                SeriesId = p.SeriesId?.ToString("N", CultureInfo.InvariantCulture),
                ShowId = (p.SeriesId ?? p.ItemId).ToString("N", CultureInfo.InvariantCulture),
                IsSeries = p.SeriesId.HasValue,
                IsMovie = p.IsMovie,
                IsKids = _channels.KidsActiveAt(channel, slot.Start),
                IsSports = channel.Category == ChannelCategory.Sports,
                IsNews = channel.Category == ChannelCategory.News,
                IsHD = p.SourceHeight >= 720,
                IsRepeat = !isNew,
                IsPremiere = isNew,
                // Every artwork shape the item has, each in its own slot: Jellyfin's guide builder maps ImagePath
                // to Primary and the three *ImageUrl fields to Thumb, Backdrop, and Logo (they are stored as
                // ItemImageInfo paths, and a path that does not start with "http" is treated as a local file, so
                // these never hit the network). Clients that lay out posters and clients that lay out landscape
                // cards then both render the right shape instead of one image stretched into the other.
                ImagePath = p.PrimaryImagePath,
                ThumbImageUrl = p.ThumbImagePath,
                BackdropImageUrl = p.BackdropImagePath,
                LogoImageUrl = p.LogoImagePath,
                HasImage = !string.IsNullOrEmpty(p.PrimaryImagePath) || !string.IsNullOrEmpty(p.ThumbImagePath)
            });
        }

        // Drop whatever Jellyfin still stores for this channel that this refresh no longer publishes, so the guide
        // never shows the previous schedule beside this one (Jellyfin's own prune is skipped whenever anything
        // else in the refresh failed).
        _channels.PurgeStaleGuidePrograms(Name, channelId, list.Select(p => p.Id!).ToHashSet(StringComparer.Ordinal));

        return Task.FromResult<IEnumerable<ProgramInfo>>(list);
    }

    /// <inheritdoc />
    public Task<List<MediaSourceInfo>> GetChannelStreamMediaSources(string channelId, CancellationToken cancellationToken)
    {
        var channel = _channels.FindChannel(channelId);
        var sources = channel is null
            ? new List<MediaSourceInfo>()
            : new List<MediaSourceInfo> { BuildMenuSource(channelId) };

        return Task.FromResult(sources);
    }

    /// <inheritdoc />
    public async Task<MediaSourceInfo> GetChannelStream(string channelId, string streamId, CancellationToken cancellationToken)
    {
        // Jellyfin's live-TV provider always prefers GetChannelStreamWithDirectStreamProvider when the service
        // implements it, so this is only a safety net for any caller still on the plain interface.
        var live = await GetChannelStreamWithDirectStreamProvider(channelId, streamId, new List<ILiveStream>(), cancellationToken).ConfigureAwait(false);
        return live.MediaSource;
    }

    /// <inheritdoc />
    public async Task<ILiveStream> GetChannelStreamWithDirectStreamProvider(string channelId, string streamId, List<ILiveStream> currentLiveStreams, CancellationToken cancellationToken)
    {
        var (session, liveStreamId, joined) = await OpenConsumerAsync(channelId, cancellationToken).ConfigureAwait(false);

        // A viewer joining a channel that is already playing opens on the warm up card too when the channel shows
        // it on every connection. A viewer who started the channel already has it at the head of the session.
        // The card must be in the session's own output format: one rendered after the output settings changed would
        // not play in front of it.
        var joinCard = joined && _channels.FindChannel(channelId) is { WarmUpPlacement: WarmUpPlacement.OnConnection } channel
            && _intros.TryGetCached(channel) is { } cached && string.Equals(cached.Profile, session.OutputProfile, StringComparison.Ordinal)
            ? cached
            : null;

        // Handing Jellyfin our own ILiveStream (instead of a MediaSourceInfo it wraps itself) keeps the plugin in
        // control of delivery: the opened source's path is Jellyfin's internal live stream endpoint, which serves
        // DirectLiveStream.GetStream — the session's segments as one continuous, probe-able MPEG-TS. Jellyfin
        // closes each viewer through DirectLiveStream.Close, which releases that viewer's consumer exactly like
        // the plain CloseLiveStream path.
        var live = new DirectLiveStream(
            session.ChannelName,
            session.Path,
            session.StartedUtc,
            uniqueId => BuildOpenedSource(liveStreamId, uniqueId),
            () => CloseLiveStream(liveStreamId, CancellationToken.None),
            _logger,
            session.MarkData,
            joinCard);
        Hand(liveStreamId, live);

        _logger.LogDebug(
            "Live Channels: {Name}: handed to Jellyfin as {Path} (session {Session}, live id {Id})",
            session.ChannelName,
            live.MediaSource.Path,
            session.Id,
            liveStreamId);

        return live;
    }

    // Opens a viewer on the channel (adopting the warm session when one exists, else starting a fresh producer)
    // and returns the session with the new viewer's live stream id already attached as a consumer, and whether the
    // viewer joined a session that was already running.
    private async Task<(LiveSession Session, string LiveStreamId, bool Joined)> OpenConsumerAsync(string channelId, CancellationToken cancellationToken)
    {
        var channel = _channels.FindChannel(channelId)
            ?? throw new InvalidOperationException("No enabled channel matches id " + channelId);

        _logger.LogDebug("Live Channels: opening live stream for {Name}", channel.Name);

        // A real viewer beats a synthetic benchmark: the stress test deliberately saturates the encoder, which
        // would both stutter this stream and skew the test's own measurement, so tuning in cancels it.
        if (_stress.CancelForViewer())
        {
            _logger.LogInformation("Live Channels: cancelled the running stress test; a viewer tuned in to {Name}", channel.Name);
        }

        // A channel already being encoded is ADOPTED: this open joins the existing session as another consumer
        // instead of starting a second encoder. Its segments and live edge already exist on disk, so the new open
        // is served in milliseconds, one channel never runs two encoders side by side, and -- crucially -- the
        // session now outlives every viewer, not just the most recent one. Jellyfin opens a separate live stream
        // per viewer, so two people watching one channel are two consumers of one session; it is torn down only
        // when the LAST of them closes (see CloseLiveStream). The lookup and registration are serialised so two
        // simultaneous cold tune-ins of the same channel share one session rather than racing two encoders.
        LiveSession? adopted;
        string liveStreamId;
        lock (_openGate)
        {
            liveStreamId = NewLiveId();
            if (_byChannel.TryGetValue(channelId, out var existing) && TryJoin(existing, liveStreamId))
            {
                adopted = existing;
            }
            else
            {
                adopted = null;
                liveStreamId = string.Empty;
            }
        }

        if (adopted is not null)
        {
            var warmPlaylist = Path.Combine(adopted.Path, "stream.m3u8");
            try
            {
                await WaitForPlaylistAsync(warmPlaylist, adopted.Worker, cancellationToken).ConfigureAwait(false);
                _logger.LogDebug("Live Channels: adopted the warm session for {Name}", channel.Name);
                return (adopted, liveStreamId, true);
            }
            catch (OperationCanceledException)
            {
                // The tune was abandoned mid-adoption; drop just this consumer. The session stays live for its
                // other viewers (or lingers, then reaps, if this was the last).
                ReleaseConsumer(liveStreamId);
                throw;
            }
            catch (Exception ex)
            {
                // The warm session turned out to be broken; its producer is dead, so every consumer is stuck.
                // Tear the whole session down and fall through to a fresh start.
                _logger.LogWarning(ex, "Live Channels: the warm session for {Name} was not playable; starting fresh", channel.Name);
                LogFfmpegTail(adopted);
                ReleaseConsumer(liveStreamId);
                TeardownSession(adopted);
            }
        }

        // Fresh start: a new session with its own directory, producer, and this open as its first consumer.
        LiveSession session;
        string playlist;
        bool started;
        lock (_openGate)
        {
            // Between releasing the lock above and re-acquiring it, another open for this channel may have won the
            // race and created the session; join it rather than starting a second encoder. A session whose producer
            // has just died while its viewers are still attached is revived and joined the same way.
            liveStreamId = NewLiveId();
            if (_byChannel.TryGetValue(channelId, out var raced)
                && (TryJoin(raced, liveStreamId) || (TryRestartProducer(raced) && TryJoin(raced, liveStreamId))))
            {
                session = raced;
                playlist = Path.Combine(raced.Path, "stream.m3u8");
                started = false;
            }
            else
            {
                // A session still in the channel slot here has a dead producer that could not be revived. Retire it
                // before taking the slot: left alone, its viewers would let it restart later, putting a second
                // encoder on this channel beside the new one.
                if (raced is not null && TeardownSession(raced, force: true))
                {
                    _logger.LogWarning("Live Channels: retired the stalled session {Id} for {Name} before starting a fresh one", raced.Id, channel.Name);
                }

                started = true;

                // Each session gets its own directory holding the live playlist and its rolling segments; the whole
                // directory is removed on teardown.
                var dir = Path.Combine(_streamRoot, liveStreamId);
                Directory.CreateDirectory(dir);
                playlist = Path.Combine(dir, "stream.m3u8");

                var cts = new CancellationTokenSource();
                var stats = new SessionStats
                {
                    // Every ffmpeg the session spawns appends its command and exit summary here for the Sessions
                    // tab's log viewer; living inside the session directory, it is deleted with the session.
                    LogPath = Path.Combine(dir, "ffmpeg.log")
                };

                // Start the producer FIRST so the segmenter is already filling segments while the logo resolves
                // below; the logo is usually cached, but its first-ever generation must not sit on the tune-in
                // critical path.
                var worker = StartProducer(channel, dir, cts, stats);
                session = new LiveSession(liveStreamId, cts, worker, dir, channel.Name, channelId, channel.Number, DateTime.UtcNow, stats) { OutputProfile = _intros.CurrentProfileKey };
                session.AddConsumer(liveStreamId);
                _live[liveStreamId] = session;
                _byChannel[channelId] = session;

                // Notice a producer that dies the moment it happens: while a viewer is still being served, the
                // session starts a replacement encoder rather than going dark until the next reaper sweep.
                WatchProducer(session);

                // Bound the total number of concurrent encoders. A client that never sends the close (Swiftfin on
                // a force-quit, crash, or network drop) leaks a producer Jellyfin keeps reading, which is
                // indistinguishable from a live one until the viewer watchdog notices no client is reporting it;
                // the hard cap bounds how many such leaks can pile up in the meantime: over it, the oldest
                // sessions are closed.
                EnforceSessionCap(keep: session);
            }
        }

        // Resolve the channel logo (uploaded or generated, cached on disk, usually already written at guide time)
        // so the Sessions tool and the session's Next up cards can use it without re-resolving. In the background:
        // the logo's first-ever generation is an ffmpeg run, and the viewer must not wait on it (nor on a hung one)
        // before the playlist is handed over. Not tied to the request token: a client cancelling the tune must not
        // leave the session with no logo for its whole life. A warm up card missing for the channel's current look
        // is queued to render in the background here too, for the next tune-in, never for this one.
        _ = AttachLogoAsync(session, channel);

        // Jellyfin probes the opened stream immediately, so wait until the segmenter has written the playlist and
        // its first segment, and if the producer dies with nothing, drop this consumer (tearing the session
        // down if it was the only one) and surface a clear failure rather than handing over an empty session.
        try
        {
            await WaitForPlaylistAsync(playlist, session.Worker, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Live Channels: {Name} produced no playable output", channel.Name);
            if (ex is not OperationCanceledException)
            {
                LogFfmpegTail(session);
            }

            if (ReleaseConsumer(liveStreamId))
            {
                TeardownSession(session, onlyIfIdle: true);
            }

            throw;
        }

        // Only the open that started the encoder logs it; one that joined a session raced in by another open did not.
        if (started)
        {
            _activity.ChannelStart(channel.Name);
        }

        return (session, liveStreamId, !started);
    }

    // Resolves a session's logo (a no-op when it was joined and already has one), and renders the warm up card in
    // the background when it is missing or out of date, so the next tune-in has it. Never throws: both are niceties.
    private async Task AttachLogoAsync(LiveSession session, Channel channel)
    {
        try
        {
            session.LogoPath ??= await EnsureLogoAsync(channel, CancellationToken.None).ConfigureAwait(false);
            session.Stats.LogoPath = session.LogoPath;
            _ = _intros.EnsureAsync(channel, session.LogoPath);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Live Channels: could not prepare the logo for {Name}", channel.Name);
        }
    }

    // Starts the producer for a session: the stream session runs the HLS segmenter and feeds it, writing the live
    // playlist and its rolling segments into the session directory. The directory is removed when the session ends.
    private Task StartProducer(Channel channel, string dir, CancellationTokenSource cts, SessionStats stats)
    {
        return Task.Run(() => RunProducerAsync(() => _streams.StreamToHlsAsync(channel, dir, cts.Token, stats), channel.Name), CancellationToken.None);
    }

    // Runs a producer delegate with the standard lifecycle: swallow cancellation and log any real failure. The
    // segmenter owns its own output files, so there is nothing to dispose here.
    private async Task RunProducerAsync(Func<Task> produce, string channelName)
    {
        try
        {
            await produce().ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Closed by the player or by CloseLiveStream; expected.
        }
        catch (OutputClosedException ex)
        {
            // The segmenter went away under the producer; the session's recovery restarts both if anyone watches.
            _logger.LogWarning(ex, "Live channel {Name}: the stream output closed; the producer stopped", channelName);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Live channel {Name}: stream producer failed", channelName);
        }
    }

    /// <inheritdoc />
    public Task CloseLiveStream(string id, CancellationToken cancellationToken)
    {
        // One viewer closed. Drop it from its session; while any other viewer is still watching, the session (and
        // its single encoder) keeps running for them. Only when the LAST viewer leaves does the session linger --
        // kept warm briefly so a viewer surfing straight back adopts it (an essentially instant re-tune) -- and
        // then tear down if nobody returned. Jellyfin has already let go of the stream, so nothing is closed there.
        _handed.TryRemove(id, out _);
        if (ReleaseConsumer(id, out var session) && session is not null)
        {
            _ = LingerTeardownAsync(session, session.LingeringSinceUtc);
        }

        return Task.CompletedTask;
    }

    /// <summary>
    /// Stops a session immediately, bypassing the linger grace. The Sessions tool's kill button is an explicit
    /// administrator action ("free this encoder NOW"), so unlike a client close it tears the session down even if
    /// viewers are still attached.
    /// </summary>
    /// <param name="id">The session id (or any of its live stream ids) to kill.</param>
    /// <param name="userName">The name of the administrator who stopped it, or <c>null</c> when the request named no user.</param>
    /// <param name="userId">The administrator's id, or empty when the request named no user.</param>
    public void KillSession(string id, string? userName = null, Guid userId = default)
    {
        var session = Lookup(id);
        if (session is null || !TeardownSession(session, force: true))
        {
            return;
        }

        _activity.StreamKilled(session.ChannelName, userName, userId);

        _logger.LogInformation("Live Channels: session {Id} ({Name}) killed from the dashboard", session.Id, session.ChannelName);
    }

    // Tears a session down after the grace period, unless a viewer re-attached (adopted it) in the meantime.
    // TeardownSession refuses while the session is still delivering bytes to someone after the close (a viewer
    // whose consumer bookkeeping went wrong is still a viewer), so the attempt is repeated every few seconds until
    // it succeeds, a viewer adopts the session, or the reaper's over-linger threshold arrives and its sweep takes
    // over as the backstop. One refused attempt must never be the end of it: that left viewerless encoders
    // running for minutes past their countdown.
    // Each linger belongs to one "last viewer left" moment: a viewer who came back and left again started a newer
    // linger with its own full grace, so this older one stands down instead of cutting that grace short.
    private async Task LingerTeardownAsync(LiveSession session, DateTime? lingeringSince)
    {
        await Task.Delay(LingerGrace).ConfigureAwait(false);
        var handOff = DateTime.UtcNow + (LingerGrace * 2);

        while (true)
        {
            // A re-tune within the grace re-attached a consumer: leave the session running for them.
            if (session.HasConsumers || session.IsTornDown || !LingerIsCurrent(session.LingeringSinceUtc, lingeringSince))
            {
                return;
            }

            if (TeardownSession(session, onlyIfIdle: true))
            {
                _activity.ChannelIdleStop(session.ChannelName);

                _logger.LogDebug("Live Channels: closing session {Id} ({Name}) after the linger grace", session.Id, session.ChannelName);
                return;
            }

            if (DateTime.UtcNow >= handOff)
            {
                _logger.LogDebug("Live Channels: session {Id} ({Name}) is still delivering after its linger grace; leaving it to the reaper", session.Id, session.ChannelName);
                return;
            }

            await Task.Delay(LingerRetryInterval).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Whether a linger started at <paramref name="startedAt"/> is still the session's current one, so it may tear
    /// the session down. A linger with no recorded start (none was in progress when it began) defers to nothing.
    /// </summary>
    /// <param name="current">When the session's current linger began, or <c>null</c> while someone watches.</param>
    /// <param name="startedAt">When this linger began.</param>
    /// <returns>Whether this linger is the current one.</returns>
    internal static bool LingerIsCurrent(DateTime? current, DateTime? startedAt)
        => startedAt is null || current == startedAt;

    /// <summary>
    /// Snapshots every active channel stream for the configuration page's Sessions tool: its id, channel number
    /// and name, when it started (the page derives run time from this), and the latest encode speed. One row per
    /// session (encoder), not per viewer.
    /// </summary>
    /// <returns>The active sessions, ordered by channel number.</returns>
    public IReadOnlyList<ActiveSession> GetActiveSessions()
    {
        return DistinctSessions()
            .Select(s => new ActiveSession(
                s.Id,
                s.Number,
                s.ChannelName,
                s.StartedUtc,
                Math.Round(s.Stats.Speed, 2),
                StopsIn(s)))
            .OrderBy(s => s.Number)
            .ThenBy(s => s.StartedUtc)
            .ToList();
    }

    // Seconds until a viewerless session is torn down, or null while it still has a viewer. Clamped at zero: the
    // delayed teardown can run a beat behind the clock.
    private static int? StopsIn(LiveSession session)
        => session.LingeringSinceUtc is { } since
            ? (int)Math.Max(0, (LingerGrace - (DateTime.UtcNow - since)).TotalSeconds)
            : null;

    /// <summary>Returns the on-disk logo path for an active session, or <c>null</c> if the session is gone.</summary>
    /// <param name="id">The session id (or any of its live stream ids).</param>
    /// <returns>The logo file path, or <c>null</c>.</returns>
    public string? GetSessionLogoPath(string id) => Lookup(id)?.LogoPath;

    /// <summary>Returns the ffmpeg diagnostic log path for an active session, or <c>null</c> if the session is gone.</summary>
    /// <param name="id">The session id (or any of its live stream ids).</param>
    /// <returns>The log file path, or <c>null</c>.</returns>
    public string? GetSessionLogPath(string id) => Lookup(id) is { } session ? Path.Combine(session.Path, "ffmpeg.log") : null;

    /// <inheritdoc />
    public void Dispose()
    {
        _reaper.Dispose();

        // Stop and clean up every live session still open at shutdown. Every session is cancelled first, then their
        // producers are given a bounded moment to wind down (each closes its segmenter and kills its ffmpeg in its
        // own cleanup) before their directories go: deleting first left ffmpeg writing into a deleted directory, or
        // orphaned if the host exited before the cleanup ran.
        var stopping = new List<LiveSession>();
        foreach (var session in DistinctSessions())
        {
            if (!session.MarkTornDown())
            {
                continue;
            }

            ForgetSession(session);
            try
            {
                session.Cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // Already finished.
            }

            stopping.Add(session);
        }

        try
        {
            Task.WaitAll(stopping.Select(s => s.Worker).ToArray(), ShutdownGrace);
        }
        catch (AggregateException)
        {
            // A producer that failed has stopped all the same; its failure was already logged.
        }

        foreach (var session in stopping)
        {
            DisposeSession(session);
        }
    }

    // Marks the stream root as plugin-owned. The marker is what lets the sweeps here, and the configuration
    // validator, tell a directory of ours from one that existed before the plugin: without it a stream root
    // pointed at a pre-existing directory would be indistinguishable from our own.
    private void EnsureStreamRootMarker()
    {
        try
        {
            Directory.CreateDirectory(_streamRoot);
            var marker = Path.Combine(_streamRoot, ChannelService.StreamRootMarkerName);
            if (!File.Exists(marker))
            {
                File.WriteAllText(marker, "This directory is managed by the Live Channels plugin. Stream files inside it are deleted automatically.\n");
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Live Channels: could not mark the stream root {Path}", _streamRoot);
        }
    }

    // Deletes stream files and concat lists left behind by a previous process that exited without closing its
    // streams. Only safe to call at construction, before this process has opened any of its own streams.
    // Deletion is pattern-restricted: only the plugin's own session directories (lc_<id>) and its known legacy
    // files are ever removed, so a stream root pointed at a directory holding anything else can never have
    // that content swept.
    private void ReapOrphanFiles()
    {
        try
        {
            if (Directory.Exists(_streamRoot))
            {
                foreach (var sessionDir in Directory.EnumerateDirectories(_streamRoot))
                {
                    if (IsSessionDir(sessionDir))
                    {
                        TryDeleteDirectory(sessionDir);
                    }
                }

                // The only loose file older versions left in the root: the single-file schedule cache the
                // per-channel cache replaced. Anything else in the root is not ours to delete.
                var legacySchedule = Path.Combine(_streamRoot, "schedule.json");
                if (File.Exists(legacySchedule))
                {
                    TryDeleteFile(legacySchedule);
                }
            }

            // Concat playlists of streams that were running when the process ended. Versions before 12.4.1 wrote
            // them to the system temp folder, which is still swept for theirs.
            var work = Path.Combine(_streamRoot, PluginPaths.WorkDirName);
            foreach (var dir in new[] { work, Path.GetTempPath() })
            {
                if (Directory.Exists(dir))
                {
                    foreach (var list in Directory.EnumerateFiles(dir, "livechannels-*.txt"))
                    {
                        TryDeleteFile(list);
                    }
                }
            }

            // Older versions kept the generated logos and the icon font in the shared system temp, and then the
            // cards, logos and font in a folder of Jellyfin's cache; all of it now lives in the stream root's
            // assets folder and is rebuilt on demand, so clear the legacy copies out. The legacy logos stay until
            // they are a month old: Jellyfin keeps pointing its channel images at them until the next guide
            // refresh hands it the new ones.
            TryDeleteDirectory(Path.Combine(Path.GetTempPath(), "livechannels-logos"));
            TryDeleteFile(Path.Combine(Path.GetTempPath(), "livechannels-MaterialSymbolsOutlined.ttf"));
            var legacy = PluginPaths.LegacyAssetsDir(_appPaths);
            TryDeleteDirectory(Path.Combine(legacy, "intros"));
            TryDeleteFile(Path.Combine(legacy, "MaterialSymbolsOutlined.ttf"));
            var legacyLogos = Path.Combine(legacy, "logos");
            if (Directory.Exists(legacyLogos))
            {
                var cutoff = DateTime.UtcNow - TimeSpan.FromDays(30);
                foreach (var logo in Directory.EnumerateFiles(legacyLogos))
                {
                    if (File.GetLastWriteTimeUtc(logo) < cutoff)
                    {
                        TryDeleteFile(logo);
                    }
                }

                if (!Directory.EnumerateFileSystemEntries(legacyLogos).Any())
                {
                    TryDeleteDirectory(legacy);
                }
            }
            else
            {
                TryDeleteDirectory(legacy);
            }

            ReapSubtitleCache();
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Live Channels: could not reap orphaned temp files");
        }
    }

    // Burn-in subtitles now come from Jellyfin's own subtitle cache (which Jellyfin maintains), so nothing writes
    // here any more. The sweep stays to clear out what earlier versions left behind.
    private void ReapSubtitleCache()
    {
        var subtitleRoot = Path.Combine(Path.GetTempPath(), "livechannels-subs");
        if (!Directory.Exists(subtitleRoot))
        {
            return;
        }

        var cutoff = DateTime.UtcNow - TimeSpan.FromDays(7);
        foreach (var file in Directory.EnumerateFiles(subtitleRoot))
        {
            if (file.EndsWith(".tmp", StringComparison.Ordinal) || File.GetLastWriteTimeUtc(file) < cutoff)
            {
                TryDeleteFile(file);
            }
        }
    }

    // The periodic reaper: collects sessions whose producer has finished, releases viewers no client is actually
    // playing, then closes any still-running session that has passed the configured time limit. All are streams
    // Jellyfin never closed, so without this they would hold their encoder and files for the life of the process.
    private void ReapSessions()
    {
        ReapCompletedSessions();
        ReapAbandonedConsumers();

        // One snapshot of who is playing for the whole sweep, so every rule below judges the same moment.
        var reported = ReportedStreamIds();

        // Safety net: a viewerless session's delayed teardown normally collects it, but if that task was ever
        // lost, this sweep makes sure a viewerless encoder cannot run forever.
        foreach (var session in DistinctSessions())
        {
            if (session.LingeringSinceUtc is { } since && DateTime.UtcNow - since > LingerGrace * 3
                && !session.HasConsumers && TeardownSession(session, force: false, reported, onlyIfIdle: true))
            {
                _logger.LogWarning("Live Channels: reaping over-lingered session {Id} ({Name})", session.Id, session.ChannelName);
            }
        }

        var timeoutMinutes = Plugin.Instance?.ReadConfiguration(c => c.SessionTimeoutMinutes) ?? 0;
        if (timeoutMinutes <= 0)
        {
            return;
        }

        // The time limit is a backstop for clients that never send the close, so it only collects streams nobody
        // is watching: TeardownSession refuses while a playback session is playing this stream, and the sweep runs
        // every minute, so a session that reaches the limit mid-watch is collected once its viewer really stops.
        var cutoff = DateTime.UtcNow - TimeSpan.FromMinutes(timeoutMinutes);
        foreach (var session in DistinctSessions())
        {
            if (session.StartedUtc <= cutoff && TeardownSession(session, force: false, reported))
            {
                _logger.LogInformation("Live Channels: closing session {Id} ({Name}) after reaching the {Minutes}-minute time limit", session.Id, session.ChannelName, timeoutMinutes);
            }
        }
    }

    // Reaps sessions whose producer task has already finished (the stream ended or failed) but that Jellyfin
    // never closed, so the CancellationTokenSource and the temp file do not linger for the life of the process.
    // A producer that died while someone was still watching is replaced instead (see TryRestartProducer).
    private void ReapCompletedSessions()
    {
        List<string>? reported = null;
        foreach (var session in DistinctSessions())
        {
            if (!session.Worker.IsCompleted)
            {
                continue;
            }

            if (TryRestartProducer(session))
            {
                continue;
            }

            // Taken lazily: most sweeps find nothing finished and never need to ask who is playing.
            reported ??= ReportedStreamIds();
            if (TeardownSession(session, force: false, reported))
            {
                _logger.LogDebug("Live Channels: reaping finished session {Id} ({Name})", session.Id, session.ChannelName);
            }
        }
    }

    // Watches a session's producer so its death is noticed the moment it happens rather than on the next reaper
    // sweep, which would leave a viewer staring at a stalled picture for up to a minute.
    private void WatchProducer(LiveSession session)
    {
        _ = session.Worker.ContinueWith(_ => TryRestartProducer(session), TaskScheduler.Default);
    }

    // Replaces the producer of a session whose encoder stopped while a viewer is still watching, so an ffmpeg
    // failure costs a few seconds of stall instead of the whole stream. The replacement writes into the SAME
    // session directory: it continues the segment numbering past what is already there (so a reader working
    // through the window is not overwritten) and resumes the channel timeline where the previous output ended (so
    // timestamps move forward, never back). Returns whether a replacement was started.
    private bool TryRestartProducer(LiveSession session)
    {
        // Nothing to rescue when the session is being torn down, when its producer is still running, or when
        // nobody is on the other end: the ordinary reap path collects those. A consumer is enough here (a viewer
        // whose player is mid-buffer is reporting nothing and receiving nothing, and is exactly who this saves).
        if (session.IsTornDown || !session.Worker.IsCompleted || !(session.HasConsumers || IsWatched(session)))
        {
            return false;
        }

        // A session that never produced a single segment did not lose its encoder mid-watch, it failed to start:
        // the tune-in path reports that failure and tears the session down, which is the right answer. Restarting
        // is only for a stream that WAS running.
        var nextSegment = NextSegmentNumber(session.Path);
        if (nextSegment == 0)
        {
            return false;
        }

        var channel = _channels.FindChannel(session.ChannelId);
        if (channel is null)
        {
            return false;
        }

        // The claim, the token read and the worker swap happen under the session lock teardown also takes, so a
        // teardown racing this either sees the replacement (and waits on it before disposing) or wins first and
        // the restart is refused; a replacement can never start on a disposed token or a deleted directory.
        var timeline = TimeSpan.FromSeconds(session.Stats.TimelineSeconds);
        var restarted = session.TryRestart(
            RestartInterval,
            MaxProducerRestarts,
            HealthyRunReset,
            token => Task.Run(
                () => RunProducerAsync(
                    () => _streams.StreamToHlsAsync(channel, session.Path, token, session.Stats, nextSegment, timeline),
                    channel.Name),
                CancellationToken.None),
            out var retryAfter);
        if (!restarted)
        {
            // Refused only for coming too soon after the last attempt: come back then rather than leaving the
            // viewer on a stalled picture until the next reaper sweep a minute away.
            if (retryAfter > TimeSpan.Zero)
            {
                _ = Task.Delay(retryAfter + TimeSpan.FromMilliseconds(100), CancellationToken.None)
                    .ContinueWith(_ => TryRestartProducer(session), TaskScheduler.Default);
            }

            return false;
        }

        _logger.LogWarning(
            "Live Channels: the encoder for {Name} stopped while someone was watching; restarting it (attempt {Attempt}) from seg{Segment} at {Timeline:F0}s",
            session.ChannelName,
            session.Restarts,
            nextSegment,
            timeline.TotalSeconds);
        session.Stats.AppendLog("producer stopped unexpectedly; restarting at seg"
            + nextSegment.ToString(CultureInfo.InvariantCulture));

        WatchProducer(session);
        return true;
    }

    /// <summary>
    /// The segment number a replacement segmenter should start writing at: one past the newest segment already in
    /// the session directory, so it appends to the window instead of overwriting segments a reader is still
    /// working through. Zero for a directory with no segments.
    /// </summary>
    /// <param name="sessionDirectory">The session directory holding the rolling <c>seg&lt;n&gt;.ts</c> files.</param>
    /// <returns>The first segment number to write.</returns>
    public static long NextSegmentNumber(string sessionDirectory)
    {
        var highest = -1L;
        try
        {
            foreach (var file in Directory.EnumerateFiles(sessionDirectory, "seg*.ts"))
            {
                var name = Path.GetFileNameWithoutExtension(file.AsSpan());
                if (name.Length > 3 && long.TryParse(name[3..], NumberStyles.None, CultureInfo.InvariantCulture, out var number) && number > highest)
                {
                    highest = number;
                }
            }
        }
        catch (Exception)
        {
            // The directory is gone or unreadable; start from scratch.
        }

        return highest + 1;
    }

    // The viewer watchdog: releases consumers no client is actually playing. A viewer that opens a stream but
    // cancels before playback starts (or force-quits mid-buffer) never sends a close, so its consumer pins the
    // session forever; the session cap only bounds how MANY such leaks accumulate, not how long one lives. Every
    // playing client reports its live stream id (our consumer id behind Jellyfin's service prefix) in its play
    // state, so a consumer id no session has reported for the whole grace has no viewer behind it. Releasing it
    // routes through the same path as a real close: while other viewers remain the session keeps running, and
    // when the last is released the session lingers and tears down normally.
    private void ReapAbandonedConsumers()
    {
        var reported = ReportedStreamIds();
        if (reported is null)
        {
            // The session manager could not be read, so nothing can be said about who is watching; skip the sweep
            // rather than releasing viewers on no evidence.
            return;
        }

        var live = _live.Keys.ToList();
        var unwatched = SelectUnwatchedConsumers(live, reported);
        var unwatchedSet = new HashSet<string>(unwatched, StringComparer.Ordinal);

        // A consumer that is reported again (or gone) resets: only CONTINUOUS absence for the grace counts, so a
        // slow tune-in that starts reporting late is never reaped.
        foreach (var id in _unreportedSince.Keys)
        {
            if (!unwatchedSet.Contains(id))
            {
                _unreportedSince.TryRemove(id, out _);
            }
        }

        var now = DateTime.UtcNow;
        foreach (var id in unwatched)
        {
            var since = _unreportedSince.GetOrAdd(id, now);
            if (now - since < ViewerAbsenceGrace)
            {
                continue;
            }

            // Being unreported is circumstantial (some clients simply never report a live stream id); bytes going
            // out of the door are not. A session still delivering keeps every one of its viewers, so a client
            // that reports nothing is never mistaken for one that left.
            if (_live.TryGetValue(id, out var watched) && watched.IsDeliveringData(RecentDeliveryWindow))
            {
                continue;
            }

            _unreportedSince.TryRemove(id, out _);
            if (_live.TryGetValue(id, out var orphaned))
            {
                _logger.LogWarning(
                    "Live Channels: no client has reported viewer {Id} of {Name} for {Minutes} minute(s); releasing it",
                    id,
                    orphaned.ChannelName,
                    (int)ViewerAbsenceGrace.TotalMinutes);
            }

            if (ReleaseConsumer(id, out var session) && session is not null)
            {
                _ = LingerTeardownAsync(session, session.LingeringSinceUtc);
            }

            _ = CloseInJellyfinAsync(id);
        }
    }

    /// <summary>Remembers the live stream handed to Jellyfin for a consumer, so it can be closed there later.</summary>
    /// <param name="consumerId">The consumer id the stream was opened under.</param>
    /// <param name="stream">The stream handed to Jellyfin.</param>
    internal void Hand(string consumerId, DirectLiveStream stream) => _handed[consumerId] = stream;

    /// <summary>
    /// Tells Jellyfin to close the live stream it holds for a consumer the plugin released without a client close.
    /// Jellyfin keeps each opened stream in memory until it is closed, so an abandoned tune-in would stay there
    /// for as long as the server runs. The close runs on its own, since Jellyfin closes a stream under its own
    /// lock and calls back into <see cref="CloseLiveStream"/>, which finds the consumer already gone.
    /// </summary>
    /// <param name="consumerId">The consumer id the stream was opened under.</param>
    /// <returns>The close sent to Jellyfin, or a completed task when Jellyfin holds nothing for the consumer.</returns>
    internal Task CloseInJellyfinAsync(string consumerId)
    {
        if (!_handed.TryRemove(consumerId, out var stream) || string.IsNullOrEmpty(stream.MediaSource.LiveStreamId))
        {
            return Task.CompletedTask;
        }

        var jellyfinId = stream.MediaSource.LiveStreamId;
        return Task.Run(async () =>
        {
            try
            {
                await _mediaSources.CloseLiveStream(jellyfinId).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Live Channels: could not close live stream {Id} in Jellyfin", jellyfinId);
            }
        });
    }

    // Every live-stream and media-source id Jellyfin's session manager currently reports as playing, or null when
    // the session manager could not be read. This is the authority on who is watching: each entry belongs to a
    // real playback session, and it keeps being reported while a player is paused, which byte delivery cannot say.
    private List<string>? ReportedStreamIds()
    {
        try
        {
            var reported = new List<string>();
            foreach (var jellyfinSession in _sessionManager.Sessions)
            {
                var state = jellyfinSession.PlayState;
                if (state is null)
                {
                    continue;
                }

                if (!string.IsNullOrEmpty(state.LiveStreamId))
                {
                    reported.Add(state.LiveStreamId);
                }

                if (!string.IsNullOrEmpty(state.MediaSourceId))
                {
                    reported.Add(state.MediaSourceId);
                }
            }

            return reported;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Live Channels: could not snapshot playback sessions");
            return null;
        }
    }

    // Whether anyone is watching a session, against an already-taken snapshot of the reported ids. A playback
    // session reporting one of its viewers is the answer; recent delivery covers the clients that report nothing.
    // When the session manager cannot be read at all, delivery is all there is to go on.
    private static bool IsWatched(LiveSession session, IReadOnlyList<string>? reported)
        => (reported is not null && AnyConsumerReported(session.ConsumerIds, reported))
            || DeliveryCountsAsWatched(session.LastDataUtc, session.LingeringSinceUtc, DateTime.UtcNow);

    /// <summary>
    /// Whether byte delivery says someone is on the other end of a session. With a viewer attached, any delivery
    /// within the last two minutes counts. For a lingering session (its last viewer already closed), only bytes
    /// served after that close, past a short drain, and within the linger grace count: everything served before
    /// the close went to the viewer who left. Pure and deterministic so it can be unit tested without a live host.
    /// </summary>
    /// <param name="lastDataUtc">When the session last served a reader, or <c>null</c> if it never has.</param>
    /// <param name="lingeringSinceUtc">When the last viewer closed, or <c>null</c> while a viewer is attached.</param>
    /// <param name="nowUtc">The current time.</param>
    /// <returns>Whether delivery alone keeps the session alive.</returns>
    public static bool DeliveryCountsAsWatched(DateTime? lastDataUtc, DateTime? lingeringSinceUtc, DateTime nowUtc)
    {
        if (lastDataUtc is not { } last)
        {
            return false;
        }

        if (lingeringSinceUtc is { } since)
        {
            return last > since + LingerDrainSlack && nowUtc - last < LingerGrace;
        }

        return nowUtc - last < RecentDeliveryWindow;
    }

    // Takes its own snapshot, for the callers that check a single session.
    private bool IsWatched(LiveSession session) => IsWatched(session, ReportedStreamIds());

    /// <summary>
    /// Whether any of a session's viewers is reported as playing. The matching rule is the same one the watchdog
    /// uses (see <see cref="SelectUnwatchedConsumers"/>): a client reports a live stream id of the form
    /// <c>{servicePrefix}_{consumerId}</c>, so a consumer is watched when a reported id contains it. Pure and
    /// deterministic so it can be unit tested without a live host.
    /// </summary>
    /// <param name="consumerIds">The session's live consumer ids (one per viewer).</param>
    /// <param name="reportedIds">Every live-stream and media-source id reported by active playback sessions.</param>
    /// <returns>Whether a playback session is playing this stream.</returns>
    public static bool AnyConsumerReported(IEnumerable<string> consumerIds, IEnumerable<string> reportedIds)
    {
        var reported = reportedIds.Where(id => !string.IsNullOrEmpty(id)).ToList();
        return consumerIds.Any(consumer => reported.Any(id => id.Contains(consumer, StringComparison.Ordinal)));
    }

    /// <summary>
    /// Selects the consumer ids no playback session references. A client playing one of our streams reports a
    /// live stream id of the form <c>{servicePrefix}_{consumerId}</c> (and sometimes the bare id as its media
    /// source id), so a consumer is watched when any reported id contains it. Pure and deterministic so it can be
    /// unit tested without a live host.
    /// </summary>
    /// <param name="consumerIds">Every live consumer id (one per viewer).</param>
    /// <param name="reportedIds">Every live-stream and media-source id reported by active playback sessions.</param>
    /// <returns>The consumer ids no reported id references.</returns>
    public static List<string> SelectUnwatchedConsumers(IEnumerable<string> consumerIds, IEnumerable<string> reportedIds)
    {
        var reported = reportedIds.Where(id => !string.IsNullOrEmpty(id)).ToList();
        return consumerIds
            .Where(consumer => !reported.Any(id => id.Contains(consumer, StringComparison.Ordinal)))
            .ToList();
    }

    /// <summary>
    /// Reaps finished sessions, then deletes any stream file in the stream directory that is not tied to a live
    /// session. Safe to run at any time: a file an active session is still writing is skipped, so it can never
    /// interrupt playback. Backs the scheduled cleanup task and the manual "run now" in Scheduled Tasks.
    /// </summary>
    /// <returns>The number of orphaned stream files removed.</returns>
    public int CleanupOrphanStreams()
    {
        ReapCompletedSessions();

        var removed = 0;
        try
        {
            if (Directory.Exists(_streamRoot))
            {
                // Only the plugin's own session directories are candidates; the schedule cache and any foreign
                // directory in a user-configured root are never touched. The directories are listed BEFORE the live
                // sessions are snapshotted, and the snapshot is taken under the open gate: a tune-in creates its
                // directory and registers its session inside that gate, so every directory listed here either
                // belongs to a session in the snapshot or is a genuine orphan, never one still being set up.
                var candidates = Directory.EnumerateDirectories(_streamRoot).Where(IsSessionDir).ToList();
                HashSet<string> active;
                lock (_openGate)
                {
                    active = new HashSet<string>(DistinctSessions().Select(s => s.Path), StringComparer.Ordinal);
                }

                foreach (var sessionDir in candidates)
                {
                    if (active.Contains(sessionDir))
                    {
                        continue;
                    }

                    TryDeleteDirectory(sessionDir);
                    if (!Directory.Exists(sessionDir))
                    {
                        removed++;
                    }
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Live Channels: stream cleanup sweep failed");
        }

        _logger.LogInformation("Live Channels: stream cleanup removed {Count} orphaned stream directory(ies)", removed);
        return removed;
    }

    // Bounds the number of concurrent encoders to the configured cap by closing the oldest sessions. A client that
    // never sends the close leaks a producer Jellyfin keeps reading off disk; the viewer watchdog reaps it after
    // its grace, and this hard count is the immediate bound until it does. The just-opened session is always kept.
    // Zero is unlimited. Called while holding _openGate, so the session set it reads is stable.
    private void EnforceSessionCap(LiveSession keep)
    {
        var cap = Plugin.Instance?.ReadConfiguration(c => c.MaxConcurrentSessions) ?? 0;
        if (cap <= 0)
        {
            return;
        }

        var sessions = DistinctSessions();
        var reported = ReportedStreamIds();
        var victims = SelectCapVictims(
            sessions.Select(s => (s.Id, s.StartedUtc, Watched: IsWatched(s, reported))),
            keep.Id,
            cap);

        foreach (var id in victims)
        {
            var victim = sessions.FirstOrDefault(s => string.Equals(s.Id, id, StringComparison.Ordinal));
            if (victim is not null && TeardownSession(victim, force: false, reported))
            {
                _logger.LogInformation("Live Channels: closing session {Id} ({Name}) to stay within the {Cap}-session cap", victim.Id, victim.ChannelName, cap);
            }
        }

        // Every other session is being watched, so there is nothing the cap may reclaim: run over it rather than
        // cutting someone off. The extra encoder goes away on its own when one of them stops being watched.
        if (sessions.Count > cap && victims.Count < sessions.Count - cap)
        {
            _logger.LogWarning(
                "Live Channels: {Count} sessions are running with a cap of {Cap}, but the rest are being watched; leaving them alone",
                sessions.Count,
                cap);
        }
    }

    /// <summary>
    /// Chooses which sessions to close so the live count fits the cap. Only sessions nobody is watching are
    /// eligible: the cap exists to reclaim streams that leaked, not to cut off a viewer, so when every other
    /// session is being watched it returns fewer victims than the overflow (or none) and the count runs over.
    /// Returns the oldest eligible sessions first and never the one just opened (<paramref name="keep"/>). A cap
    /// of zero or less is unlimited and selects nothing. Pure and deterministic so it can be unit tested without a
    /// live host.
    /// </summary>
    /// <param name="sessions">Every live session as an id, its start time, and whether it is currently delivering to a viewer.</param>
    /// <param name="keep">The just-opened session that must never be evicted.</param>
    /// <param name="cap">The maximum number of concurrent sessions; zero or less means unlimited.</param>
    /// <returns>The ids to close, oldest first.</returns>
    public static List<string> SelectCapVictims(IEnumerable<(string Id, DateTime StartedUtc, bool Watched)> sessions, string keep, int cap)
    {
        var all = sessions.ToList();
        var overflow = all.Count - cap;
        if (cap <= 0 || overflow <= 0)
        {
            return new List<string>();
        }

        return all
            .Where(s => !s.Watched && !string.Equals(s.Id, keep, StringComparison.Ordinal))
            .OrderBy(s => s.StartedUtc)
            .Take(overflow)
            .Select(s => s.Id)
            .ToList();
    }

    // The distinct sessions currently tracked (one per active channel), plus any transiently still routed in
    // _live. Reference-distinct, so a session reachable by several consumer ids appears once.
    private List<LiveSession> DistinctSessions()
        => _byChannel.Values.Concat(_live.Values).Distinct().ToList();

    // Finds a session by its stable session id or by any of its live stream (consumer) ids.
    private LiveSession? Lookup(string id)
    {
        if (_live.TryGetValue(id, out var byConsumer))
        {
            return byConsumer;
        }

        return _byChannel.Values.FirstOrDefault(s => string.Equals(s.Id, id, StringComparison.Ordinal));
    }

    // Drops one viewer from its session. Returns whether the session now has no viewers left (so the caller can
    // linger or tear it down). The out overload also returns the session the id belonged to.
    private bool ReleaseConsumer(string id) => ReleaseConsumer(id, out _);

    private bool ReleaseConsumer(string id, out LiveSession? session)
    {
        if (_live.TryRemove(id, out var found))
        {
            session = found;
            return found.RemoveConsumer(id);
        }

        session = null;
        return false;
    }

    // Removes a session from every tracking map so no new open can adopt it and no close can route to it. Idempotent
    // via the session's torn-down flag; returns whether THIS call performed the teardown (so the caller logs once).
    //
    // A session someone is watching is never collected by a background rule (the linger, the reaper, the
    // concurrency cap, or the time limit): those rules exist to reclaim streams nobody is watching, and each one
    // has at some point been able to cut off a viewer who was. Only an explicit administrator kill and server
    // shutdown pass force, because those are deliberate.
    //
    // onlyIfIdle is for the rules that collect a session BECAUSE its last viewer left (the linger, the over-linger
    // sweep, a failed first tune-in): their "no viewers" check is repeated atomically with the teardown claim, so
    // a re-tune adopting the session in between wins and the session stays up.
    private bool TeardownSession(LiveSession session, bool force = false, bool onlyIfIdle = false)
        => TeardownSession(session, force, force ? null : ReportedStreamIds(), onlyIfIdle);

    // The overload the sweeps use, so one pass over every session shares a single snapshot of who is playing.
    private bool TeardownSession(LiveSession session, bool force, IReadOnlyList<string>? reported, bool onlyIfIdle = false)
    {
        if (!force && IsWatched(session, reported))
        {
            _logger.LogDebug(
                "Live Channels: keeping session {Id} ({Name}) alive; someone is watching it",
                session.Id,
                session.ChannelName);
            return false;
        }

        if (!session.MarkTornDown(onlyIfIdle))
        {
            return false;
        }

        ForgetSession(session);
        CancelAndDispose(session);
        return true;
    }

    // Removes every map entry pointing at a session (its channel slot and any consumer ids), without disposing it.
    private void ForgetSession(LiveSession session)
    {
        _byChannel.TryRemove(new KeyValuePair<string, LiveSession>(session.ChannelId, session));
        foreach (var kv in _live)
        {
            if (ReferenceEquals(kv.Value, session))
            {
                _live.TryRemove(new KeyValuePair<string, LiveSession>(kv.Key, session));
                _ = CloseInJellyfinAsync(kv.Key);
            }
        }
    }

    // Cancels a session's producer and removes its directory once the producer has fully stopped (its segmenter is
    // killed in StreamToHlsAsync's finally), so the recursive delete cannot race the segmenter still writing
    // segments into it. Fire-and-forget so the caller (a tune-in or the reaper) is never blocked draining the old one.
    private void CancelAndDispose(LiveSession session)
    {
        try
        {
            session.Cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Already finished.
        }

        _ = session.Worker.ContinueWith(_ => DisposeSession(session), TaskScheduler.Default);
    }

    private void DisposeSession(LiveSession session)
    {
        try
        {
            session.Cts.Dispose();
        }
        catch (ObjectDisposedException)
        {
            // Already disposed.
        }

        TryDeleteDirectory(session.Path);

        // This session has been forgotten by the caller, so if no other session is watching this channel, drop its
        // decoded schedule from memory. The on-disk cache remains for the next tune-in.
        ReleaseScheduleIfIdle(session.Number);
    }

    // Releases a channel's in-memory schedule when it has no remaining live sessions, so an unwatched channel holds
    // nothing. Called after a session has already been forgotten.
    private void ReleaseScheduleIfIdle(int channelNumber)
    {
        if (!_byChannel.Values.Any(s => s.Number == channelNumber))
        {
            _channels.ReleaseFromMemory(channelNumber);
        }
    }

    /// <summary>
    /// Whether a directory under the stream root is one of the plugin's own session directories: the
    /// <c>lc_</c>-prefixed 32-hex-digit shape <see cref="NewLiveId"/> produces. The orphan and cleanup sweeps
    /// delete ONLY these, so the schedule cache and anything foreign in a user-configured stream root can
    /// never be swept.
    /// </summary>
    /// <param name="path">The directory path to judge.</param>
    /// <returns>Whether the directory name is a plugin session id.</returns>
    internal static bool IsSessionDir(string path)
    {
        var name = Path.GetFileName(Path.TrimEndingDirectorySeparator(path));
        if (name.Length != 35 || !name.StartsWith("lc_", StringComparison.Ordinal))
        {
            return false;
        }

        for (var i = 3; i < name.Length; i++)
        {
            if (!char.IsAsciiHexDigitLower(name[i]))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Runs one step of a background heartbeat, logging instead of propagating any failure: the step runs from a
    /// timer callback, where an escaping exception would take the whole server process down.
    /// </summary>
    /// <param name="step">The step to run.</param>
    /// <param name="logger">Where a failure is logged.</param>
    /// <param name="what">What the step is, for the log line.</param>
    /// <returns>Whether the step completed without throwing.</returns>
    internal static bool RunGuarded(Action step, ILogger logger, string what)
    {
        try
        {
            step();
            return true;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Live Channels: {What} failed; it will run again on the next tick", what);
            return false;
        }
    }

    // Attaches a new viewer to a running session, refusing one whose producer has finished or that a teardown has
    // already claimed (it is still in the channel map until ForgetSession runs). The torn-down check and the attach
    // are atomic inside AddConsumer, so a teardown racing this either sees the viewer or is seen by it.
    private bool TryJoin(LiveSession session, string liveStreamId)
    {
        if (session.Worker.IsCompleted || !session.AddConsumer(liveStreamId))
        {
            return false;
        }

        _live[liveStreamId] = session;
        return true;
    }

    private static string NewLiveId() => "lc_" + Guid.NewGuid().ToString("N", CultureInfo.InvariantCulture);

    private void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Live Channels: could not delete temp file {Path}", path);
        }
    }

    // Removes a session directory and everything in it (the playlist plus its segments).
    private void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Live Channels: could not delete stream directory {Path}", path);
        }
    }

    /// <inheritdoc />
    public Task ResetTuner(string id, CancellationToken cancellationToken) => Task.CompletedTask;

    // DVR timer surface, backed by TimerService and fulfilled by RecordingService: when a timer's window ends,
    // the aired program's library file is materialized into the Live TV recordings folder (see
    // RecordingService for why a recording must be a real file there). Creates route through
    // ISupportsNewTimerIds so Jellyfin learns the id each new timer was stored under.

    /// <inheritdoc />
    public Task<IEnumerable<TimerInfo>> GetTimersAsync(CancellationToken cancellationToken)
        => Task.FromResult<IEnumerable<TimerInfo>>(_timers.GetTimers());

    /// <inheritdoc />
    public Task<IEnumerable<SeriesTimerInfo>> GetSeriesTimersAsync(CancellationToken cancellationToken)
        => Task.FromResult<IEnumerable<SeriesTimerInfo>>(_timers.GetSeriesTimers());

    /// <inheritdoc />
    public Task<SeriesTimerInfo> GetNewTimerDefaultsAsync(CancellationToken cancellationToken, ProgramInfo? program = null)
        => Task.FromResult(TimerService.NewTimerDefaults(program));

    /// <inheritdoc />
    public Task CreateTimerAsync(TimerInfo info, CancellationToken cancellationToken)
    {
        _recordings.StampScheduledItem(info);
        _timers.SaveTimer(info);
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task CreateSeriesTimerAsync(SeriesTimerInfo info, CancellationToken cancellationToken)
    {
        _recordings.StampSeriesKey(info);
        _timers.SaveSeriesTimer(info);

        // Expand the rule into its child timers right away (not just on the next heartbeat), so the client
        // that created it sees the scheduled airings on its very next timers fetch.
        _recordings.Kick();
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    Task<string> ISupportsNewTimerIds.CreateTimer(TimerInfo info, CancellationToken cancellationToken)
    {
        _recordings.StampScheduledItem(info);
        return Task.FromResult(_timers.SaveTimer(info));
    }

    /// <inheritdoc />
    Task<string> ISupportsNewTimerIds.CreateSeriesTimer(SeriesTimerInfo info, CancellationToken cancellationToken)
    {
        _recordings.StampSeriesKey(info);
        var id = _timers.SaveSeriesTimer(info);
        _recordings.Kick();
        return Task.FromResult(id);
    }

    /// <inheritdoc />
    public Task UpdateTimerAsync(TimerInfo updatedTimer, CancellationToken cancellationToken)
    {
        _timers.SaveTimer(updatedTimer);
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task UpdateSeriesTimerAsync(SeriesTimerInfo info, CancellationToken cancellationToken)
    {
        _timers.SaveSeriesTimer(info);
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task CancelTimerAsync(string timerId, CancellationToken cancellationToken)
    {
        _timers.CancelTimer(timerId);
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task CancelSeriesTimerAsync(string timerId, CancellationToken cancellationToken)
    {
        _timers.CancelSeriesTimer(timerId);
        return Task.CompletedTask;
    }

    // Builds the "menu" source descriptor Jellyfin lists before a stream is opened. We produce the stream
    // ourselves at a known resolution/codec, so it advertises concrete video/audio streams: it cannot be probed
    // (nothing is running yet), and without declared streams a client that needs transcoding crashes Jellyfin's
    // scale filter on the null source dimensions.
    private MediaSourceInfo BuildMenuSource(string id)
    {
        var (width, bitrateKbps, videoCodec, audioCodec) = Plugin.Instance?.ReadConfiguration(c =>
            (c.TranscodeWidth, c.TranscodeVideoBitrateKbps, c.VideoCodec, c.AudioCodec))
            ?? (1280, 4000, Models.VideoCodec.H264, Models.AudioCodec.Aac);
        var height = (int)Math.Round(width * 9.0 / 16.0);

        var video = new MediaStream
        {
            Type = MediaStreamType.Video,
            Index = 0,
            Codec = videoCodec == Models.VideoCodec.Hevc ? "hevc" : "h264",
            Width = width,
            Height = height,
            RealFrameRate = 30,
            AverageFrameRate = 30,
            BitRate = bitrateKbps * 1000,
            IsInterlaced = false,
            PixelFormat = "yuv420p"
        };

        var audio = new MediaStream
        {
            Type = MediaStreamType.Audio,
            Index = 1,
            Codec = audioCodec switch
            {
                Models.AudioCodec.Ac3 => "ac3",
                Models.AudioCodec.Eac3 => "eac3",
                _ => "aac"
            },
            Channels = 2,
            SampleRate = 48000
        };

        // The source id feeds Jellyfin's probe cache key (via the open token), so fold the output shape into it:
        // any config change that alters the stream (resolution, bitrate, codecs) mints a new id, forcing a fresh
        // probe instead of serving stale cached metadata. The revision tag also retires every cache entry written
        // by the pre-endpoint architecture; those carry Container "hls", which makes delivery run `-f hls`
        // against the raw TS endpoint and fail on the spot.
        var fingerprint = Hash(string.Create(
            CultureInfo.InvariantCulture,
            $"v2|{width}|{bitrateKbps}|{(int)videoCodec}|{(int)audioCodec}"));

        return new MediaSourceInfo
        {
            Id = id + "_" + fingerprint,
            Protocol = MediaProtocol.File,
            Container = "mpegts",
            IsInfiniteStream = true,
            BufferMs = 0,
            RequiresOpening = true,
            RequiresClosing = true,
            SupportsDirectPlay = false,
            SupportsDirectStream = true,
            SupportsProbing = false,
            MediaStreams = new[] { video, audio }
        };
    }

    // Builds the OPENED source descriptor. Its path is Jellyfin's OWN internal live stream endpoint (the same
    // one every native tuner stream flows through), which serves the session's segments as one continuous
    // MPEG-TS (see DirectLiveStream). It declares no streams and asks to be probed: after the open returns,
    // Jellyfin's live-TV provider force-flags every plugin-provided video stream as interlaced (a legacy "make
    // clients deinterlace" hack that made clients re-encode with "interlaced video is not supported"), and the
    // open-stream probe runs AFTER that hack, replacing the doctored streams with what the output really is
    // (progressive), so playback direct plays. The handover already waited for the first segments, so the
    // probe has real content to read; probing a continuous TS is also immune to the 10.11.10+ probe container
    // normalisation that broke probing the HLS playlist directly (it rewrote the container to "ts" and delivery
    // then ran `-f mpegts` against a .m3u8 -- fatal on every tune-in).
    // SupportsDirectPlay must be true: PlaybackInfo always disables direct stream (MediaInfoHelper), so a source
    // that only allows direct stream can never be picked and every client falls back to a remux or transcode.
    private MediaSourceInfo BuildOpenedSource(string liveStreamId, string uniqueId)
    {
        return new MediaSourceInfo
        {
            Id = liveStreamId,
            Path = _appHost.GetApiUrlForLocalAccess() + "/LiveTv/LiveStreamFiles/" + uniqueId + "/stream.ts",
            Protocol = MediaProtocol.Http,
            IsInfiniteStream = true,
            // Deliberately NOT ReadAtNativeFramerate: the endpoint already paces the reader to segment
            // availability at the live edge. Adding -re on top caps it at 1x realtime even when it is behind, so
            // the client buffer could only ever fill at realtime (slow tune-in) and a reader that hiccuped could
            // never catch back up before falling off the back of the delete window.
            // BufferMs is NOT a client pre-roll hint. The only thing Jellyfin does with it is sleep for exactly that
            // long before it launches the delivery ffmpeg (TranscodeManager.AcquireResources), on every tune-in,
            // adoption included -- and left unset it defaults to 1.5s. Zero it: the cushion the viewer starts on
            // is the backlog already on disk, which the delivery reads at I/O speed the moment it starts.
            BufferMs = 0,
            RequiresOpening = false,
            RequiresClosing = true,
            SupportsDirectPlay = true,
            SupportsDirectStream = true,
            SupportsProbing = true,
            MediaStreams = Array.Empty<MediaStream>()
        };
    }

    private static async Task WaitForPlaylistAsync(string playlist, Task worker, CancellationToken cancellationToken)
    {
        // Hand the session to Jellyfin as soon as the segmenter has written the playlist and ONE finished segment:
        // that is what the open-stream probe needs (a segment is longer than its analyze window), and everything
        // after the handover -- Jellyfin's own wait for enough delivery segments, the player's start-up buffer --
        // overlaps with the producer's burst instead of queueing behind it. Waiting here for a deeper cushion
        // only added the cushion's encode time to every tune-in, while Jellyfin holds its global live-stream lock
        // (so every other tune-in on the server queued behind it too); the reserve that rides over item
        // boundaries is applied by the endpoint reader instead (see DirectLiveStream.HoldBehindFor), which
        // ramps it in while the burst is running ahead rather than before playback can start.
        const int MinSegments = 1;
        var dir = Path.GetDirectoryName(playlist) ?? string.Empty;

        var deadline = DateTime.UtcNow.AddSeconds(20 + StreamArguments.SegmentSeconds);
        while (DateTime.UtcNow < deadline && !worker.IsCompleted)
        {
            if (File.Exists(playlist) && CountSegments(dir) >= MinSegments)
            {
                return;
            }

            // Let cancellation propagate (do not swallow it): a client that drops the tune-in mid-wait must reach
            // the caller's teardown, otherwise the producer keeps encoding into a session nobody will ever close.
            await Task.Delay(200, cancellationToken).ConfigureAwait(false);
        }

        // The loop ended because the deadline passed or the producer finished. A deadline hit with SOME segments
        // means a slow encoder still filling: hand the playlist over, it will keep growing. But with no playlist
        // or no segments at all there is nothing Jellyfin can play — whether the producer finished (it made
        // nothing) or is still "running" (it is stuck, e.g. on an unreachable mount): fail loudly so the caller
        // tears the session down, instead of handing over an empty playlist that dies later with a cryptic
        // probe error.
        if (!File.Exists(playlist) || CountSegments(dir) < 1)
        {
            throw new InvalidOperationException("The channel produced no playable output.");
        }
    }

    // Surfaces the tail of a failed session's ffmpeg diagnostic log in the server log, at warning so it shows at
    // the default level. The log lives in the session directory, which teardown deletes, and per-process stderr
    // is otherwise only logged at debug -- so this moment is the only chance to attach the CAUSE (the spawned
    // commands, exit codes, and stderr) to a "produced no playable output" report instead of just the symptom.
    private void LogFfmpegTail(LiveSession session)
    {
        const int MaxTailChars = 4000;
        try
        {
            var path = session.Stats.LogPath;
            if (string.IsNullOrEmpty(path) || !File.Exists(path))
            {
                return;
            }

            var text = File.ReadAllText(path).Trim();
            if (text.Length == 0)
            {
                return;
            }

            if (text.Length > MaxTailChars)
            {
                text = "[… older log trimmed …]" + text[^MaxTailChars..];
            }

            _logger.LogWarning("Live Channels: ffmpeg log for the failed {Name} session:\n{FfmpegLog}", session.ChannelName, text);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Live Channels: could not read the session ffmpeg log for {Name}", session.ChannelName);
        }
    }

    // Counts the current HLS segments in a session directory (the rolling window the segmenter keeps on disk).
    // Enumerates rather than materialising an array: this runs in the 200ms tune-in poll loop.
    private static int CountSegments(string dir)
    {
        try
        {
            return Directory.Exists(dir) ? Directory.EnumerateFiles(dir, "*.ts").Count() : 0;
        }
        catch (IOException)
        {
            return 0;
        }
    }

    /// <summary>
    /// A channel's Next up card in a look as a looping GIF, for the settings page. It always names a sample movie, so
    /// the preview shows the card the same way whatever the schedule holds. The sample is named in English, as text
    /// drawn into a card always is, since the card's fonts are Latin only. <c>null</c> when it cannot be rendered.
    /// </summary>
    /// <param name="channelId">The channel, or <c>null</c> for a channel not saved yet.</param>
    /// <param name="look">The look to show.</param>
    /// <param name="cancellationToken">Ends the render.</param>
    /// <returns>The GIF, or <c>null</c>.</returns>
    public async Task<byte[]?> RenderNextUpPreviewAsync(string? channelId, BreakLook look, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(look);
        var saved = _channels.FindChannel(channelId);
        var channel = saved ?? new Channel { Id = "preview", Name = "Live Channels", Number = 0 };
        var logo = saved is null ? null : await EnsureLogoAsync(saved, cancellationToken).ConfigureAwait(false);
        var program = new ProgramEntry(Guid.Empty, StolonTranslations.Format(TranslationKeys.PreviewSampleTitle, "en-us"), null, TimeSpan.FromMinutes(30).Ticks, null)
        {
            ItemKind = "Movie",
            IsMovie = true,
            Year = DateTime.UtcNow.Year,
            OfficialRating = "PG",
            CommunityRating = 7.8f,
        };
        return await _streams.RenderNextUpPreviewAsync(channel, program, look, logo, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>A channel's warm up card in a look as a looping GIF, with its logo, or a sample channel's when it is not saved yet.</summary>
    /// <param name="channelId">The channel, or blank.</param>
    /// <param name="look">The look to draw.</param>
    /// <param name="cancellationToken">Stops the render.</param>
    /// <returns>A GIF, or <c>null</c>.</returns>
    public async Task<byte[]?> RenderWarmUpPreviewAsync(string? channelId, BreakLook look, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(look);
        var saved = _channels.FindChannel(channelId);
        var channel = saved ?? new Channel { Id = "preview", Name = "Live Channels", Number = 0 };
        var logo = saved is null ? null : await EnsureLogoAsync(saved, cancellationToken).ConfigureAwait(false);
        return await _intros.RenderPreviewAsync(channel, look, logo, cancellationToken).ConfigureAwait(false);
    }

    // Writes (once) the channel's logo to disk and returns its path, so it can be set as ChannelInfo.ImagePath
    // with no HTTP endpoint: the uploaded image when present, otherwise the generated square.
    private async Task<string?> EnsureLogoAsync(Channel channel, CancellationToken cancellationToken)
    {
        try
        {
            Directory.CreateDirectory(_logoRoot);
            var number = channel.Number.ToString(CultureInfo.InvariantCulture);

            if (!string.IsNullOrEmpty(channel.LogoData))
            {
                var file = Path.Combine(_logoRoot, number + "-" + Hash(channel.LogoData) + "." + ExtensionFor(channel.LogoContentType));
                if (!File.Exists(file))
                {
                    await WriteFileAtomicAsync(file, Convert.FromBase64String(channel.LogoData), cancellationToken).ConfigureAwait(false);
                }

                return file;
            }

            var token = string.Join('|', channel.Name, ((int)channel.LogoStyle).ToString(CultureInfo.InvariantCulture), channel.LogoSymbol, channel.LogoShowName ? "1" : "0");
            var generated = Path.Combine(_logoRoot, number + "-g6-" + Hash(token) + ".png");
            if (!File.Exists(generated))
            {
                var bytes = await _defaultLogo.GetAsync(channel.Number, channel.Name, channel.LogoStyle, channel.LogoSymbol, channel.LogoShowName, cancellationToken).ConfigureAwait(false);
                if (bytes is null)
                {
                    return null;
                }

                await WriteFileAtomicAsync(generated, bytes, cancellationToken).ConfigureAwait(false);
            }

            return generated;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not prepare a logo for channel {Name}", channel.Name);
            return null;
        }
    }

    /// <summary>
    /// Writes a file through Base's <see cref="AtomicFile"/>, so no reader sees it half written, and lets a writer that
    /// loses a race stand down. The guide refresh, the buffer card task, and a tune-in can resolve one channel's logo at
    /// once, and the bytes for one path are the same whoever wins.
    /// </summary>
    /// <param name="path">The target file.</param>
    /// <param name="bytes">The content.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A task that completes when the file is in place.</returns>
    internal static async Task WriteFileAtomicAsync(string path, byte[] bytes, CancellationToken cancellationToken)
    {
        try
        {
            await AtomicFile.WriteAsync(path, (stream, token) => stream.WriteAsync(bytes, token).AsTask(), cancellationToken, flushToDisk: false).ConfigureAwait(false);
        }
        catch (Exception ex) when ((ex is IOException or UnauthorizedAccessException) && File.Exists(path))
        {
            // Another writer's copy is in place or holds the target open, and its bytes are the same.
        }
    }

    private static string ExtensionFor(string contentType)
        => contentType.ToLowerInvariant() switch
        {
            "image/jpeg" => "jpeg",
            "image/jpg" => "jpeg",
            "image/png" => "png",
            "image/webp" => "webp",
            "image/gif" => "gif",
            _ => "png"
        };

    // FNV-1a over the UTF-8 bytes. Hashing each char's low byte alone made names differing only in non-Latin
    // characters collide (so a renamed channel could keep a stale logo); UTF-8 matches the old byte-per-char
    // hash exactly for ASCII, so existing ASCII keys (logo files, source ids) are unchanged.
    internal static string Hash(string value)
    {
        unchecked
        {
            var hash = 2166136261u;
            Span<byte> utf8 = stackalloc byte[4];
            foreach (var rune in value.EnumerateRunes())
            {
                var count = rune.EncodeToUtf8(utf8);
                for (var i = 0; i < count; i++)
                {
                    hash = (hash ^ utf8[i]) * 16777619u;
                }
            }

            return hash.ToString("x8", CultureInfo.InvariantCulture);
        }
    }

    // One channel's live encoder and the viewers attached to it. A session is created on the first tune-in of a
    // channel and shared by every later tune-in of the same channel (each is a consumer); it lives until its last
    // consumer leaves (then a linger grace), so no viewer can tear it down while another is still watching. The
    // consumer set and linger state are guarded by a lock so opens and closes on different threads stay consistent.
    internal sealed class LiveSession
    {
        /// <summary>Gets the output profile the session was started with (see <see cref="IntroService.CurrentProfileKey"/>).</summary>
        public string OutputProfile { get; init; } = string.Empty;

        private readonly object _gate = new();
        private readonly List<string> _consumers = new();
        private int _tornDown;
        private long _lastDataTicks;
        private DateTime _lastRestartUtc = DateTime.MinValue;
        private DateTime? _workerEndedUtc;

        public LiveSession(string id, CancellationTokenSource cts, Task worker, string path, string channelName, string channelId, int number, DateTime startedUtc, SessionStats stats)
        {
            Id = id;
            Cts = cts;
            Worker = worker;
            Path = path;
            ChannelName = channelName;
            ChannelId = channelId;
            Number = number;
            StartedUtc = startedUtc;
            Stats = stats;
        }

        // Stable display id (the live stream id the session was created under), used by the Sessions tool and the
        // kill/log lookups. It never changes for the session's life, even after that first consumer closes.
        public string Id { get; }

        public CancellationTokenSource Cts { get; }

        // The producer task. Replaced (not restarted in place) when a producer dies under a viewer who is still
        // watching, so the session survives an encoder failure instead of taking the viewer down with it.
        public Task Worker { get; private set; }

        // How many replacement producers this session has run since its producer last ran healthily, so a
        // permanently broken pipeline stops being restarted rather than looping forever.
        public int Restarts { get; private set; }

        public string Path { get; }

        public string ChannelName { get; }

        public string ChannelId { get; }

        public int Number { get; }

        public DateTime StartedUtc { get; }

        public SessionStats Stats { get; }

        public string? LogoPath { get; set; }

        // When the last consumer left (the session is warm, awaiting teardown), or null while a viewer is attached.
        public DateTime? LingeringSinceUtc { get; private set; }

        public bool HasConsumers
        {
            get
            {
                lock (_gate)
                {
                    return _consumers.Count > 0;
                }
            }
        }

        // Whether the session has been torn down, so a producer that finishes because of that teardown is not
        // mistaken for one that died on its own.
        public bool IsTornDown => Volatile.Read(ref _tornDown) != 0;

        // The live stream ids of this session's viewers, which is what a playing client reports back to Jellyfin.
        public IReadOnlyList<string> ConsumerIds
        {
            get
            {
                lock (_gate)
                {
                    return _consumers.ToList();
                }
            }
        }

        /// <summary>Gets when a reader was last served bytes, or <c>null</c> if none ever was.</summary>
        public DateTime? LastDataUtc
        {
            get
            {
                var ticks = Interlocked.Read(ref _lastDataTicks);
                return ticks > 0 ? new DateTime(ticks, DateTimeKind.Utc) : null;
            }
        }

        /// <summary>Records that a reader was served bytes: someone is pulling this stream right now.</summary>
        public void MarkData() => Interlocked.Exchange(ref _lastDataTicks, DateTime.UtcNow.Ticks);

        /// <summary>Whether the session delivered data to a reader within the given window.</summary>
        /// <param name="window">How recent the delivery must be.</param>
        /// <returns>Whether bytes went out recently.</returns>
        public bool IsDeliveringData(TimeSpan window)
        {
            var ticks = Interlocked.Read(ref _lastDataTicks);
            return ticks > 0 && DateTime.UtcNow - new DateTime(ticks, DateTimeKind.Utc) < window;
        }

        // Starts a replacement producer and attaches it, refusing when the session is gone, when its current
        // producer is still running, when replacements are coming too fast, or when it has already had too many in
        // a row. A replacement that RAN for at least healthyRun before dying was a success, so the count starts
        // over; time merely passing since the last attempt is not (a broken pipeline whose viewer stays tuned in
        // must not earn a fresh budget every few minutes). Done under the lock MarkTornDown takes: the session's
        // token is read and the new worker attached before any teardown can claim the session, so teardown always
        // waits on (and cancels) the worker that is actually running. The start delegate must only schedule work,
        // not block. retryAfter is set when the only reason for refusing is the minimum interval, so the caller can
        // come back then instead of waiting for the next sweep.
        public bool TryRestart(TimeSpan minimumInterval, int maxRestarts, TimeSpan healthyRun, Func<CancellationToken, Task> start, out TimeSpan retryAfter, DateTime? nowUtc = null)
        {
            lock (_gate)
            {
                var now = nowUtc ?? DateTime.UtcNow;
                retryAfter = TimeSpan.Zero;

                // The worker's end is stamped by its continuation; one that completed but whose continuation has
                // not run yet ended just now.
                if (Restarts > 0 && Worker.IsCompleted && (_workerEndedUtc ?? now) - _lastRestartUtc >= healthyRun)
                {
                    Restarts = 0;
                }

                if (IsTornDown || !Worker.IsCompleted || Restarts >= maxRestarts)
                {
                    return false;
                }

                if (now - _lastRestartUtc < minimumInterval)
                {
                    retryAfter = minimumInterval - (now - _lastRestartUtc);
                    return false;
                }

                _lastRestartUtc = now;
                _workerEndedUtc = null;
                Restarts++;
                var worker = start(Cts.Token);
                Worker = worker;
                var injected = nowUtc.HasValue;
                _ = worker.ContinueWith(_ => MarkWorkerEnded(worker, injected ? now : DateTime.UtcNow), CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                return true;
            }
        }

        // Records when a replacement producer stopped, which TryRestart compares with when it started to tell a
        // healthy run from a quick failure. Ignored for a worker that has since been replaced.
        internal void MarkWorkerEnded(Task worker, DateTime endedUtc)
        {
            lock (_gate)
            {
                if (ReferenceEquals(worker, Worker))
                {
                    _workerEndedUtc = endedUtc;
                }
            }
        }

        // Attaches a viewer and clears any pending linger (a re-tune within the grace keeps the session alive).
        // Refuses once the session has been torn down: the check and the attach share the lock MarkTornDown takes
        // when it insists on an idle session, so an adoption and a linger teardown can never both win.
        public bool AddConsumer(string id)
        {
            lock (_gate)
            {
                if (IsTornDown)
                {
                    return false;
                }

                if (!_consumers.Contains(id))
                {
                    _consumers.Add(id);
                }

                LingeringSinceUtc = null;
                return true;
            }
        }

        // Detaches a viewer; returns whether none remain (so the caller lingers or tears the session down).
        public bool RemoveConsumer(string id)
        {
            lock (_gate)
            {
                _consumers.Remove(id);
                if (_consumers.Count == 0)
                {
                    LingeringSinceUtc = DateTime.UtcNow;
                    return true;
                }

                return false;
            }
        }

        // Claims the teardown exactly once, so several triggers (last-viewer linger, the reaper, the cap, dispose)
        // cannot dispose the same session twice. With onlyIfIdle, the claim is refused while a viewer is attached,
        // judged under the same lock AddConsumer takes: a re-tune that adopted the session a moment after the
        // linger saw it empty keeps it, instead of being handed a session that is then torn down under it.
        public bool MarkTornDown(bool onlyIfIdle = false)
        {
            lock (_gate)
            {
                if (onlyIfIdle && _consumers.Count > 0)
                {
                    return false;
                }

                return Interlocked.Exchange(ref _tornDown, 1) == 0;
            }
        }
    }
}
