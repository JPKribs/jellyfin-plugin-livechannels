using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using Jellyfin.Plugin.LiveChannels.Models;
using Jellyfin.Plugin.LiveChannels.Utilities;
using Siphonophore.Stolon;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.IO;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Model.Globalization;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.LiveChannels.Services;

/// <summary>
/// Resolves configured channels into the ordered item loops their schedule and live streams are built from.
/// </summary>
/// <remarks>
/// The implementation is split across partial files by concern: <c>ChannelService.Resolution.cs</c> (library
/// sources to a probed program loop), <c>ChannelService.Popular.cs</c> (the built-in Popular channel),
/// <c>ChannelService.Filters.cs</c> (the per-item content filters), <c>ChannelService.Cache.cs</c> (the on-disk
/// schedule and observed-durations persistence), <c>ChannelService.Schedule.cs</c> (projecting a loop onto the
/// wall clock), <c>ChannelService.Guide.cs</c> (pruning stale guide programs), and
/// <c>ChannelService.Subtitles.cs</c> (burn-in subtitle selection and extraction). This file holds the
/// constructor and the public facade.
/// </remarks>
public partial class ChannelService
{
    private readonly ILibraryManager _libraryManager;
    private readonly IMediaSourceManager _mediaSourceManager;
    private readonly ISubtitleEncoder _subtitleEncoder;
    private readonly IPathManager _pathManager;
    private readonly ILocalizationManager _localization;
    private readonly IUserManager _userManager;
    private readonly IUserDataManager _userDataManager;
    private readonly ILogger<ChannelService> _logger;
    private readonly BumperLibrary? _bumperLibrary;

    // Decoded schedules held in memory while a channel is being watched, keyed by channel number. Populated on
    // tune-in (and by a DVR pass resolving a program) so repeat reads skip the disk read and JSON parse, and
    // released when the channel's last session closes. A guide refresh updates a hot copy IN PLACE but never
    // pins a cold one, so a channel nobody tunes holds nothing here. The on-disk per-channel file is the source
    // of truth; this is just a hot copy. The schedule already carries every item's probed media metadata (HDR,
    // interlace, bit depth, audio, subtitles), so a tune-in served from here makes no media-stream queries at
    // all. Static (the service is a singleton) so the static configuration-change handler can flush it alongside
    // the on-disk cache, ensuring a filter or channel edit is never served from a stale hot copy of a channel
    // that happens to be on screen.
    private static readonly ConcurrentDictionary<int, IReadOnlyList<ProgramEntry>> MemorySchedules = new();

    // Hot copies a configuration save took out of service, kept only until each channel's rebuild splices onto it.
    private static readonly ConcurrentDictionary<int, IReadOnlyList<ProgramEntry>> SupersededSchedules = new();

    // Per channel, how many loops a refresh has written, so a disk read that started before a refresh cannot pin
    // the loop it read over the one the refresh just wrote.
    private static readonly ConcurrentDictionary<int, long> ScheduleVersions = new();

    private static long ScheduleVersion(int channelNumber) => ScheduleVersions.TryGetValue(channelNumber, out var v) ? v : 0;

    /// <summary>
    /// Initializes a new instance of the <see cref="ChannelService"/> class.
    /// </summary>
    /// <param name="libraryManager">The library manager used to resolve items.</param>
    /// <param name="mediaSourceManager">The media source manager used to inspect subtitle streams.</param>
    /// <param name="subtitleEncoder">The subtitle encoder used to extract (and cache) embedded subtitles for burn-in.</param>
    /// <param name="pathManager">The path manager, used to locate the fonts Jellyfin extracted from a media file's attachments so burned-in ASS subtitles render in the font they were authored with.</param>
    /// <param name="localization">The localization manager used to rank official ratings.</param>
    /// <param name="userManager">The user manager, used to read server-wide watch data for the Popular channel.</param>
    /// <param name="userDataManager">The user-data manager, used to read per-item play counts for the Popular channel.</param>
    /// <param name="appPaths">The application paths, used to locate the data folder the schedule cache lives in.</param>
    /// <param name="logger">The logger.</param>
    /// <param name="bumperLibrary">Reads the channels' bumper videos, or <c>null</c> for none.</param>
    public ChannelService(ILibraryManager libraryManager, IMediaSourceManager mediaSourceManager, ISubtitleEncoder subtitleEncoder, IPathManager pathManager, ILocalizationManager localization, IUserManager userManager, IUserDataManager userDataManager, IApplicationPaths appPaths, ILogger<ChannelService> logger, BumperLibrary? bumperLibrary = null)
    {
        _bumperLibrary = bumperLibrary;
        _libraryManager = libraryManager;
        _mediaSourceManager = mediaSourceManager;
        _subtitleEncoder = subtitleEncoder;
        _pathManager = pathManager;
        _localization = localization;
        _userManager = userManager;
        _userDataManager = userDataManager;
        MigrateLegacyScheduleDir(appPaths, logger);
        _scheduleDir = ScheduleDir(appPaths);
        Volatile.Write(ref _activeScheduleDir, _scheduleDir);
        _durationsStore = new JsonFileStore<Dictionary<Guid, ObservedDuration>>(Path.Combine(_scheduleDir, DurationsFileName), logger);
        _logger = logger;
    }

    /// <summary>
    /// Returns the enabled channels with a usable id, ordered by channel number.
    /// </summary>
    /// <returns>The enabled channels.</returns>
    public IReadOnlyList<Channel> GetEnabledChannels()
    {
        if (Plugin.Instance is null)
        {
            return Array.Empty<Channel>();
        }

        var channels = Plugin.Instance.ReadConfiguration(config => config.Channels
            .Where(c => c.Enabled && !string.IsNullOrEmpty(c.Id))
            .ToList());

        if (PopularChannelEnabled())
        {
            channels.Add(BuildPopularChannel());
        }

        return channels.OrderBy(c => c.Number).ToList();
    }

    /// <summary>
    /// Finds an enabled channel by id.
    /// </summary>
    /// <param name="id">The channel id.</param>
    /// <returns>The channel, or <c>null</c> when no enabled channel matches.</returns>
    public Channel? FindChannel(string? id)
    {
        if (string.IsNullOrEmpty(id) || Plugin.Instance is null)
        {
            return null;
        }

        if (string.Equals(id, PopularChannelId, StringComparison.Ordinal))
        {
            return PopularChannelEnabled() ? BuildPopularChannel() : null;
        }

        return Plugin.Instance.ReadConfiguration(config => config.Channels
            .FirstOrDefault(c => c.Enabled && string.Equals(c.Id, id, StringComparison.Ordinal)));
    }

    /// <summary>
    /// Returns a channel's ordered program loop, reading the on-disk cache the guide refresh writes so a tune-in
    /// never pays the full library resolve or per-item media probe. Builds (and caches) it only when no cache
    /// exists yet. The decoded loop is held in memory until the channel's last session closes (see
    /// <see cref="ReleaseFromMemory"/>), so repeat tune-ins skip even the disk read and JSON parse.
    /// </summary>
    /// <param name="channel">The channel to resolve.</param>
    /// <param name="keepInMemory">Whether a loop read from disk stays in memory. Background readers (the recording
    /// heartbeat) pass <c>false</c>, so a channel nobody watches holds nothing in memory just because a series rule
    /// looks at it every minute.</param>
    /// <returns>The ordered program loop.</returns>
    public IReadOnlyList<ProgramEntry> ResolvePrograms(Channel channel, bool keepInMemory = true)
    {
        ArgumentNullException.ThrowIfNull(channel);
        if (MemorySchedules.TryGetValue(channel.Number, out var hot))
        {
            return hot;
        }

        // Captured before the read: a guide refresh that writes a newer loop while this read is under way bumps the
        // channel's version, and this (older) loop is then returned but not pinned over the refreshed one.
        var generation = CacheGeneration;
        var version = ScheduleVersion(channel.Number);
        var stopwatch = Stopwatch.StartNew();
        var cached = TryReadScheduleCache(channel);
        if (cached is not null && (cached.LeadTicks != LeadFor(channel) || cached.NextUp != channel.NextUpPlacement))
        {
            // The channel's Next up setting differs from the one the cached loop was built for (a schedule cached
            // before the cards existed, or one the save's rebuild has not reached yet). Re-splicing the same items
            // with the new lead is pure schedule maths, so it is done here rather than paying a full rebuild on
            // the tune-in path; it keeps what is airing in place exactly as a rebuild would.
            var releaded = Splice(channel, cached, cached, DateTime.UtcNow, LeadFor(channel));
            cached = WriteScheduleCache(channel, releaded, generation) ? releaded : cached;
        }

        var programs = (IReadOnlyList<ProgramEntry>?)cached ?? RefreshPrograms(channel);
        stopwatch.Stop();

        // This sits directly on the tune-in critical path (observed: a silent 13-second full rebuild of an
        // 8419-item channel on an N100 made the first tune-in time out), so any non-trivial load is visible at
        // the default log level, with its SOURCE: "rebuilt" means the disk cache was missing or unreadable and
        // this tune-in paid a full library resolve that belongs at guide-refresh time.
        if (stopwatch.ElapsedMilliseconds > 500)
        {
            _logger.LogInformation(
                "Live Channels: schedule for {Name} ({Count} items) {Source} in {Seconds:F1}s on the tune-in path",
                channel.Name,
                programs.Count,
                cached is null ? "REBUILT (disk cache missing or unreadable)" : "loaded from disk",
                stopwatch.Elapsed.TotalSeconds);
        }

        // A configuration save that landed during the load has already cleared the cache; pinning this pre-save
        // schedule would serve it to every later tune-in until the next guide refresh.
        if (keepInMemory && CacheGeneration == generation && (cached is null || ScheduleVersion(channel.Number) == version))
        {
            MemorySchedules[channel.Number] = programs;
        }

        return programs;
    }

    /// <summary>
    /// Builds a channel's program loop and overwrites its on-disk cache. Called on guide refresh so the schedule
    /// is built once (probing each item's media metadata off the tune-in path) and every tune-in until the next
    /// refresh reuses it. Drops any in-memory copy so the next tune-in reloads the freshly written schedule.
    /// The new loop is spliced onto the previous one (see <see cref="Splice"/>), so the rebuild keeps whatever is
    /// airing now instead of rewriting the timeline under it.
    /// </summary>
    /// <param name="channel">The channel to resolve.</param>
    /// <returns>The freshly built, ordered program loop.</returns>
    public IReadOnlyList<ProgramEntry> RefreshPrograms(Channel channel)
    {
        ArgumentNullException.ThrowIfNull(channel);
        var generation = CacheGeneration;

        // Build from the configuration as it stands now, after the generation was captured: a caller's copy of the
        // channel may predate a save, and a loop built from it would otherwise be cached under the new generation.
        // A save landing after this point changes the generation, and the result is then not cached.
        if (Plugin.Instance is not null && FindChannel(channel.Id) is { } current)
        {
            channel = current;
        }

        // The loop to splice onto: the one in service, else the one a configuration save set aside, so a save
        // (a channel edit, a language change) does not move what is airing either.
        IReadOnlyList<ProgramEntry>? previous = MemorySchedules.TryGetValue(channel.Number, out var hotPrevious)
            ? hotPrevious
            : (IReadOnlyList<ProgramEntry>?)TryReadScheduleCache(channel) ?? SupersededLoop(channel);
        var pool = _bumperLibrary?.PoolFor(channel) ?? Array.Empty<ProgramEntry>();
        var built = BuildPrograms(channel, ResumePoint(channel, previous, DateTime.UtcNow));
        if (!IsTimeOfDayChannel(channel))
        {
            // A channel that schedules from its loop carries its bumpers as entries of their own; a daypart chain
            // places them itself, from the pool, where the windows and ratings allow.
            built = BumperPicks.Interleave(built, pool, channel.BumperPlacement, channel.BumperOrder, channel.Id, channel.EpisodesPerBlock);
        }

        var programs = Splice(channel, previous, built, DateTime.UtcNow, LeadFor(channel), pool);

        // A build takes seconds (tens of seconds on a large channel); a configuration save during it means this loop
        // was built from the old channel settings. The caller still gets it, but it is neither cached nor pinned.
        if (!WriteScheduleCache(channel, programs, generation))
        {
            return programs;
        }

        ForgetSuperseded(channel);
        ScheduleVersions.AddOrUpdate(channel.Number, 1, (_, v) => v + 1);

        // Update the hot copy only for a channel that is already hot (someone is watching it, or it was tuned
        // recently), so its live viewers see the fresh schedule without a disk round-trip. A channel that is
        // NOT hot is deliberately left cold: pinning every enabled channel here kept several MB of decoded
        // schedule per large channel in memory forever, refreshed daily, for channels nobody ever tuned. A cold
        // channel's next tune-in reads the just-written disk cache (a fast parse, logged when slow), not a rebuild.
        if (MemorySchedules.TryGetValue(channel.Number, out var hot))
        {
            MemorySchedules.TryUpdate(channel.Number, programs, hot);
        }

        return programs;
    }

    /// <summary>
    /// Splices a rebuilt loop onto the previous one. A build can change the loop (newly
    /// added or removed items, learned durations), and every schedule is measured from a fixed anchor, so an
    /// unspliced rebuild rewrites the whole timeline -- including the program on now -- the moment it lands: the
    /// stream jumps mid-show, and the guide ends up holding the old timeline and the new one side by side
    /// (Jellyfin keeps the previous refresh's programs whenever any channel errors). The splice finds the item the
    /// previous loop has on air at <paramref name="nowUtc"/>, rotates the new loop to begin with it (the loop is a
    /// cycle, so its order is untouched), and anchors it at that item's original start, so the airing program
    /// keeps its slot and the new loop carries on from its end.
    /// When the bumper lead changes (the channel's bumpers were switched on or off), the airing item keeps its own
    /// start rather than its slot's: the slot is stretched or shrunk at its head, so the item on air never moves.
    /// Only a switch-off during the bumper itself starts the item early, at the slot's start, since nothing on air
    /// can move later.
    /// </summary>
    /// <param name="channel">The channel.</param>
    /// <param name="previous">The loop in use before this rebuild, or <c>null</c> when there is none (a first build,
    /// or one after a configuration save cleared the cache).</param>
    /// <param name="built">The freshly built loop.</param>
    /// <param name="nowUtc">The rebuild instant.</param>
    /// <param name="leadTicks">The Next up card's length the new loop carries, in ticks.</param>
    /// <param name="bumpers">The bumper videos the new loop carries, or <c>null</c> to keep the built loop's own.</param>
    /// <returns>The loop to cache and serve.</returns>
    internal ProgramLoop Splice(Channel channel, IReadOnlyList<ProgramEntry>? previous, IReadOnlyList<ProgramEntry> built, DateTime nowUtc, long leadTicks = 0, IReadOnlyList<ProgramEntry>? bumpers = null)
    {
        ArgumentNullException.ThrowIfNull(channel);
        ArgumentNullException.ThrowIfNull(built);
        bumpers ??= ProgramLoop.BumpersOf(built);
        ProgramLoop Loop(IReadOnlyList<ProgramEntry> items, DateTime? anchor) => new(items, anchor, leadTicks, channel.NextUpPlacement, bumpers);
        if (previous is null || previous.Count == 0 || built.Count == 0)
        {
            return Loop(built, FreshAnchor(channel, built, nowUtc));
        }

        if (OnAir(channel, previous, nowUtc) is not var (airing, content))
        {
            return Loop(built, FreshAnchor(channel, built, nowUtc));
        }

        var index = PositionIn(built, previous, content);

        // The new loop's items, without whatever lead the built list carried: the lead is the new loop's own.
        var items = built.ToList();
        var anchor = airing.Start;
        if (airing.Program.IsBumper)
        {
            if (IsTimeOfDayChannel(channel))
            {
                // A daypart chain places its own bumpers: the new chain starts with the coming item where the
                // bumper on air ends, so the bumper still plays out.
                anchor = airing.Stop;
            }
            else
            {
                // The bumper on air stays in the new loop, in the place of the one the build put before the coming
                // item (or just before it, when the build put none there), so it plays out where it is.
                var before = (index - 1 + items.Count) % items.Count;
                if (items[before].IsBumper)
                {
                    items[before] = airing.Program;
                    index = before;
                }
                else
                {
                    items.Insert(index, airing.Program);
                }
            }
        }

        var rotated = index == 0 ? items : items.Skip(index).Concat(items.Take(index)).ToList();
        var loop = Loop(rotated, anchor);
        var newLead = TimeSpan.FromTicks(ProgramLoop.LeadAt(loop, 0));
        if (!airing.Program.IsPlaceholder && anchor == airing.Start && newLead != airing.Lead && nowUtc >= airing.ContentStart)
        {
            loop = Loop(rotated, airing.ContentStart - newLead);
        }

        return loop;
    }

    // Where a loop with nothing to continue is measured from. The fixed epoch would land at any point of a loop of many
    // rounds, whose end could then be days away, so such a loop opens today at its first round. A time-of-day chain
    // starts at its first round by itself.
    private DateTime? FreshAnchor(Channel channel, IReadOnlyList<ProgramEntry> built, DateTime nowUtc)
        => built.Any(p => !p.IsBumper && p.Round != built[0].Round) && !IsTimeOfDayChannel(channel) ? nowUtc.Date : null;

    // The slot a loop has on air, and the item it is on: the slot's own, or the one due next during a placeholder window
    // or a bumper.
    private (ScheduledProgram Airing, ProgramEntry Content)? OnAir(Channel channel, IReadOnlyList<ProgramEntry> programs, DateTime nowUtc)
    {
        var airing = BuildTimeline(channel, programs, nowUtc, nowUtc.AddTicks(1)).FirstOrDefault(s => s.Start <= nowUtc && nowUtc < s.Stop);
        if (airing is null || !(airing.Program.IsPlaceholder || airing.Program.IsBumper))
        {
            return airing is null ? null : (airing, airing.Program);
        }

        var next = BuildTimeline(channel, programs, airing.Stop, airing.Stop.AddDays(2)).FirstOrDefault(s => !s.Program.IsPlaceholder && !s.Program.IsBumper && s.Start >= airing.Stop);
        return next is null ? null : (airing, next.Program);
    }

    /// <summary>Where the previous loop had reached, for the rebuild to carry on from.</summary>
    /// <param name="channel">The channel.</param>
    /// <param name="previous">The previous loop, or <c>null</c>.</param>
    /// <param name="nowUtc">The rebuild instant.</param>
    /// <returns>The position, or <c>null</c> when there is none to carry on from.</returns>
    internal LoopResume? ResumePoint(Channel channel, IReadOnlyList<ProgramEntry>? previous, DateTime nowUtc)
        => previous is { Count: > 0 } && OnAir(channel, previous, nowUtc) is var (_, content)
            ? LoopResume.From(previous, content, channel.EpisodesPerBlock)
            : null;

    // The index in a rebuilt loop of the item on air. An item repeats across the rounds of a shuffled loop, so the airing
    // in the same round is wanted first. When the rebuild dropped the item (deleted, or filtered out) the loop goes on
    // with the first item due after it that is still there.
    private static int PositionIn(IReadOnlyList<ProgramEntry> built, IReadOnlyList<ProgramEntry> previous, ProgramEntry content)
    {
        var anyRound = new Dictionary<Guid, int>();
        var sameRound = new Dictionary<(Guid, int), int>();
        for (var i = 0; i < built.Count; i++)
        {
            if (!built[i].IsBumper)
            {
                anyRound.TryAdd(built[i].ItemId, i);
                sameRound.TryAdd((built[i].ItemId, built[i].Round), i);
            }
        }

        var start = 0;
        while (start < previous.Count && !ReferenceEquals(previous[start], content))
        {
            start++;
        }

        for (var i = 0; i < previous.Count; i++)
        {
            var item = previous[(start + i) % previous.Count];
            if (!item.IsBumper && (sameRound.TryGetValue((item.ItemId, item.Round), out var index) || anyRound.TryGetValue(item.ItemId, out index)))
            {
                return index;
            }
        }

        return 0;
    }

    /// <summary>
    /// The card lead a channel's loop carries: the Next up card's length when the channel shows it, else none.
    /// </summary>
    /// <param name="channel">The channel.</param>
    /// <returns>The lead in ticks.</returns>
    internal static long LeadFor(Channel channel)
        => channel.NextUpPlacement == NextUpPlacement.Disabled ? 0 : BumperService.BumperLength.Ticks;

    /// <summary>
    /// Releases a channel's in-memory schedule once it has no more active sessions, so an unwatched channel holds
    /// nothing in memory. The on-disk cache remains, so the next tune-in reloads it. A no-op when nothing is cached.
    /// </summary>
    /// <param name="channelNumber">The channel number whose hot schedule should be dropped.</param>
    public void ReleaseFromMemory(int channelNumber) => MemorySchedules.TryRemove(channelNumber, out _);
}
