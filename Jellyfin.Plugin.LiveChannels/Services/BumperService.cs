using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.LiveChannels.Models;
using Jellyfin.Plugin.LiveChannels.Utilities;
using Siphonophore.Stolon;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.MediaEncoding;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.LiveChannels.Services;

/// <summary>
/// The Next up card: 10 seconds naming the next item, with its artwork, title, episode, details, review score and
/// parental rating over the channel's layer, a countdown, a progress bar and the channel's tone. A card is part of
/// its item's slot on the schedule, so it never pushes the item later. Cards are rendered only while someone
/// watches: while an item plays, the next card renders in the background, and plays when the item ends if it is
/// ready by then (otherwise the slot shows black until the next item starts on time). Everything rendered is cached
/// in the assets folder of the plugin's stream root: a card is deleted once it has played, each channel keeps a few
/// cards and layers, and what has not been used for a few days is pruned.
/// </summary>
/// <remarks>
/// A bumper is rendered to a plain intermediate video, not to the channel's output format: the stream plays it
/// through the channel's own encoder exactly like a library item, so it splices into the stream the way every item
/// does and one render serves every output setting. A channel's costly part (backdrop, lines, header and chord) is
/// rendered once per channel and frame size and shared by all of its bumpers.
/// </remarks>
public sealed class BumperService : IDisposable
{
    /// <summary>The length of a Next up card, and of the lead it adds to each slot.</summary>
    public static readonly TimeSpan BumperLength = TimeSpan.FromSeconds(BumperArguments.Seconds);

    // Bump whenever a bumper's rendering changes, so cached bumpers regenerate.
    // 3: the Then line is drawn on at playback; cards keep its room and record their artwork shape beside them.
    // 4: ten seconds long, with images read once per render.
    // 5: the artwork holds still.
    // 6: a thin border around the artwork, and more room around the logo.
    // 7: the card's tone, and a custom file with no details drawn over it.
    private const int Revision = 7;

    // The caption beside the logo in the Next up card's header.
    private const string NextUpCaption = "Up Next";

    // The black filler runs a little past a bumper's length, so it can always cover a whole slot lead.
    private const double BlackSeconds = BumperArguments.Seconds + 1;

    // A pass renders 10 seconds of video, at idle priority behind every live encode (see IntroService.RunProcessAsync), so a busy server
    // can stretch it to minutes; only past this is it hung rather than starved.
    private static readonly TimeSpan RenderPassTimeout = TimeSpan.FromMinutes(10);

    // How long into an item the next bumper starts rendering, at most: the item's start is when its own encoder is
    // busiest catching up, and nothing needs the bumper until the item ends.
    private static readonly TimeSpan PrepareDelay = TimeSpan.FromSeconds(60);

    // The most Next up cards a channel keeps: the one playing, the next one, and one spare. A card is deleted once it
    // has played, so this only bounds cards rendered for slots that were never reached.
    internal const int CardsKept = 3;

    // The most layers a channel keeps: the one its cards use now, and the one before it, so switching a look back
    // does not render it again. Older ones belong to looks, logos or sizes no longer in use.
    internal const int LayersKept = 2;

    // The most preview GIFs a folder keeps: enough for every style and tone an admin tries in one sitting.
    internal const int PreviewsKept = 24;

    // Anything else unused for this long is deleted; the sweep runs at most this often.
    private static readonly TimeSpan KeepUnused = TimeSpan.FromDays(3);
    private static readonly TimeSpan PruneInterval = TimeSpan.FromHours(1);

    private readonly IMediaEncoder _encoder;
    private readonly string _root;
    private readonly string _fontsDir;
    private readonly ILogger<BumperService> _logger;

    // One render at a time, so a burst of channels starting together cannot starve the live encodes; the black
    // filler has its own gate, since a stream may be waiting on it.
    private readonly SemaphoreSlim _renderGate = new(1, 1);
    private readonly SemaphoreSlim _blackGate = new(1, 1);
    private readonly ConcurrentDictionary<string, Task> _inFlight = new(StringComparer.Ordinal);
    private readonly object _fontsLock = new();

    // Cancelled when the plugin stops, so a render still running ends with it.
    private readonly CancellationTokenSource _shutdown = new();
    private BumperFonts? _fonts;
    private long _nextPruneTicks;

    /// <summary>
    /// Initializes a new instance of the <see cref="BumperService"/> class.
    /// </summary>
    /// <param name="encoder">The media encoder, used to locate ffmpeg.</param>
    /// <param name="appPaths">Application paths; bumpers live in the assets folder of the plugin's stream root.</param>
    /// <param name="logger">The logger.</param>
    public BumperService(IMediaEncoder encoder, IApplicationPaths appPaths, ILogger<BumperService> logger)
    {
        ArgumentNullException.ThrowIfNull(appPaths);
        _encoder = encoder;
        _logger = logger;
        var assets = PluginPaths.AssetsDir(appPaths);
        _root = Path.Combine(assets, "bumpers");
        _fontsDir = Path.Combine(assets, "fonts");
    }

    /// <summary>
    /// The item's rendered bumper for this channel and frame width, or <c>null</c> when it is not rendered (yet).
    /// Never renders: the stream must not wait for a render.
    /// </summary>
    /// <param name="channel">The channel.</param>
    /// <param name="program">The item.</param>
    /// <param name="width">The channel's output width.</param>
    /// <param name="logoPath">The channel's logo, or <c>null</c>.</param>
    /// <param name="look">The card's look, or <c>null</c> for the Next up card's own look.</param>
    /// <returns>The bumper's video, or <c>null</c>.</returns>
    public string? TryGetCached(Channel channel, ProgramEntry program, int width, string? logoPath, BreakLook? look = null)
    {
        ArgumentNullException.ThrowIfNull(channel);
        ArgumentNullException.ThrowIfNull(program);
        var path = ItemPath(channel, program, width, logoPath, look);
        if (!File.Exists(path))
        {
            return null;
        }

        Touch(path);
        Touch(ShapePath(path));
        return path;
    }

    /// <summary>
    /// Starts rendering the item's bumper in the background when it is not cached already, after
    /// <paramref name="delay"/>. Renders are single-flight per bumper, run one at a time and at idle priority; this
    /// never blocks and never throws.
    /// </summary>
    /// <param name="channel">The channel.</param>
    /// <param name="program">The item.</param>
    /// <param name="width">The channel's output width.</param>
    /// <param name="logoPath">The channel's logo, or <c>null</c>.</param>
    /// <param name="delay">How long to wait before rendering (see <see cref="PrepareDelayFor"/>).</param>
    /// <param name="look">The card's look, or <c>null</c> for the Next up card's own look.</param>
    /// <param name="cancellationToken">Cancelled when the stream closes; a render still waiting out its delay is dropped.</param>
    public void Prepare(Channel channel, ProgramEntry program, int width, string? logoPath, TimeSpan delay = default, BreakLook? look = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(channel);
        ArgumentNullException.ThrowIfNull(program);
        if (string.IsNullOrEmpty(_encoder.EncoderPath))
        {
            return;
        }

        MaybePrune();
        var path = ItemPath(channel, program, width, logoPath, look);
        if (File.Exists(path))
        {
            return;
        }

        // A render that completes synchronously runs its own cleanup before GetOrAdd stores it; drop it here then,
        // or it would sit in the map and block every later render of this bumper.
        var task = _inFlight.GetOrAdd(path, _ => RenderAndForgetAsync(channel, program, width, logoPath, look, path, delay, cancellationToken));
        if (task.IsCompleted)
        {
            _inFlight.TryRemove(new KeyValuePair<string, Task>(path, task));
        }
    }

    /// <summary>
    /// Renders the channel's Next up layer (the backdrop, animated lines, scrim, "Up Next" header, logo and chord,
    /// everything that is the same on every card of the channel) for a frame width when it is missing, so a bumper
    /// render at an item boundary only has to add the item's text, artwork and ratings. Driven by the "Generate
    /// Buffer Cards" scheduled task; a bumper render still builds the layer itself if the task has not.
    /// </summary>
    /// <param name="channel">The channel.</param>
    /// <param name="width">The channel's output width.</param>
    /// <param name="logoPath">The channel's logo, or <c>null</c>.</param>
    /// <param name="look">The cards' look, or <c>null</c> for the Next up card's own look.</param>
    /// <param name="cancellationToken">Ends the render, such as when its task is cancelled.</param>
    /// <returns>Whether the layer is in the cache.</returns>
    public async Task<bool> PrepareLayerAsync(Channel channel, int width, string? logoPath, BreakLook? look = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(channel);
        var ffmpeg = _encoder.EncoderPath;
        var fonts = Fonts();
        if (string.IsNullOrEmpty(ffmpeg) || fonts is null)
        {
            return false;
        }

        var (w, h) = IntroService.FrameSize(width);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _shutdown.Token);
        return await EnsureLayerAsync(ffmpeg, ChannelDir(channel), channel, w, h, logoPath, fonts, look, NextUpCaption, _logger, stop.Token).ConfigureAwait(false) is not null;
    }

    /// <summary>Deletes every channel's cached Next up layer, so the next "Generate Buffer Cards" run renders them afresh.</summary>
    public void ClearLayers()
    {
        try
        {
            if (!Directory.Exists(_root))
            {
                return;
            }

            foreach (var file in Directory.EnumerateFiles(_root, "layer-*", SearchOption.AllDirectories))
            {
                TryDelete(file);
            }

            _logger.LogInformation("Live Channels: cleared the cached Next up layers");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Live Channels: could not clear the cached Next up layers");
        }
    }

    /// <summary>
    /// The black filler for a frame width, rendering it first when it is missing (a second or so of work, done
    /// once per width).
    /// </summary>
    /// <param name="width">The channel's output width.</param>
    /// <param name="cancellationToken">Cancelled when the stream closes.</param>
    /// <returns>The filler's video, or <c>null</c> when it could not be rendered.</returns>
    public async Task<string?> EnsureBlackAsync(int width, CancellationToken cancellationToken)
    {
        var (w, h) = IntroService.FrameSize(width);
        var path = Path.Combine(_root, "black-" + w.ToString(CultureInfo.InvariantCulture) + "x" + h.ToString(CultureInfo.InvariantCulture) + "-r" + Revision.ToString(CultureInfo.InvariantCulture) + ".mp4");
        if (File.Exists(path))
        {
            Touch(path);
            return path;
        }

        var ffmpeg = _encoder.EncoderPath;
        if (string.IsNullOrEmpty(ffmpeg))
        {
            return null;
        }

        await _blackGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (File.Exists(path))
            {
                return path;
            }

            Directory.CreateDirectory(_root);
            var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp.mp4";
            try
            {
                using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _shutdown.Token);
                var (exit, _, error) = await IntroService.RunProcessAsync(ffmpeg, BumperArguments.BuildBlackArguments(w, h, BlackSeconds, temp), captureOutput: false, RenderPassTimeout, background: false, stop.Token).ConfigureAwait(false);
                if (exit != 0 || !File.Exists(temp))
                {
                    _logger.LogWarning("Live Channels: could not render the black filler (exit {Exit}): {Error}", exit, error.Trim());
                    return null;
                }

                File.Move(temp, path, overwrite: true);
                return path;
            }
            finally
            {
                TryDelete(temp);
            }
        }
        finally
        {
            _blackGate.Release();
        }
    }

    /// <summary>
    /// A stand-in library item for a rendered clip (a bumper or the black filler), so the stream plays it through
    /// the same per-item path as content. It has no library id, so nothing is learned or looked up for it.
    /// </summary>
    /// <param name="path">The clip.</param>
    /// <param name="title">The label it is logged under.</param>
    /// <param name="width">The channel's output width the clip was rendered for.</param>
    /// <param name="seconds">The clip's length.</param>
    /// <returns>The stand-in item.</returns>
    internal static ProgramEntry ClipEntry(string path, string title, int width, double seconds)
        => new(Guid.Empty, title, null, TimeSpan.FromSeconds(seconds).Ticks, path)
        {
            SourceHeight = IntroService.FrameSize(width).Height,
            SourceVideoCodec = "h264",
            SourceColorSpace = "bt709",
            SourceAudioCodec = "aac",
            SourceAudioChannels = 2,
            DefaultAudioOrdinal = 0,
            ItemKind = "Bumper",
        };

    /// <summary>
    /// The artwork a bumper shows, by the first that exists. A movie shows its poster, falling back to its
    /// thumbnail or backdrop. Everything else (an episode, a music video, a home video) shows a landscape image: an
    /// episode's own still or thumbnail, else its series' thumbnail or backdrop, then the item's backdrop, falling
    /// back to the poster (an episode's series poster) when it has no landscape image at all. The frame takes the
    /// chosen image's own shape, so square art gets a square frame. <c>null</c> means a text-only card.
    /// </summary>
    /// <param name="program">The item.</param>
    /// <returns>The artwork's path, or <c>null</c>.</returns>
    internal static string? ChooseArt(ProgramEntry program)
    {
        var movie = program.IsMovie || string.Equals(program.ItemKind, "Movie", StringComparison.Ordinal);
        var order = movie
            ? new[] { program.PrimaryImagePath, program.ThumbImagePath, program.BackdropImagePath }
            : new[] { program.ThumbImagePath, program.BackdropImagePath, program.PrimaryImagePath };
        return order.FirstOrDefault(p => !string.IsNullOrEmpty(p) && File.Exists(p));
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _shutdown.Cancel();
        _shutdown.Dispose();
        _renderGate.Dispose();
        _blackGate.Dispose();
    }

    /// <summary>
    /// Renders an item's bumper to <paramref name="output"/>: the channel layer (from the cache, rendered first when
    /// missing), the item's shapes, then the composite. Exposed for tests; the stream uses <see cref="Prepare"/>.
    /// </summary>
    /// <param name="channel">The channel.</param>
    /// <param name="program">The item.</param>
    /// <param name="width">The channel's output width.</param>
    /// <param name="logoPath">The channel's logo, or <c>null</c>.</param>
    /// <param name="output">Where the bumper is written.</param>
    /// <param name="look">The card's look, or <c>null</c> for the Next up card's own look.</param>
    /// <param name="cancellationToken">Ends the render, such as when the plugin stops.</param>
    /// <returns>Whether the bumper was rendered.</returns>
    internal async Task<bool> RenderAsync(Channel channel, ProgramEntry program, int width, string? logoPath, string output, BreakLook? look = null, CancellationToken cancellationToken = default)
    {
        var ffmpeg = _encoder.EncoderPath;
        var fonts = Fonts();
        if (string.IsNullOrEmpty(ffmpeg) || fonts is null)
        {
            return false;
        }

        var stopwatch = Stopwatch.StartNew();
        var (w, h) = IntroService.FrameSize(width);
        var layer = await EnsureLayerAsync(ffmpeg, ChannelDir(channel), channel, w, h, logoPath, fonts, look, NextUpCaption, _logger, cancellationToken).ConfigureAwait(false);
        if (layer is null)
        {
            return false;
        }

        if (!ShowsDetails(look))
        {
            // A custom file with no details drawn over it: the card is the layer, the file and the tone alone.
            // Copied beside its final name and moved into place whole, so a half-copied card is never played.
            Directory.CreateDirectory(Path.GetDirectoryName(output)!);
            await File.WriteAllTextAsync(ShapePath(output), ArtShape.None.ToString(), cancellationToken).ConfigureAwait(false);
            var copy = output + ".tmp";
            File.Copy(layer, copy, overwrite: true);
            File.Move(copy, output, overwrite: true);
            return true;
        }

        var directory = Path.GetDirectoryName(output)!;
        Directory.CreateDirectory(directory);
        var prefix = Path.Combine(directory, "render-" + Guid.NewGuid().ToString("N"));
        var shapes = BumperShapeFiles.Under(prefix);
        var texts = new List<string>();
        var temp = prefix + ".tmp.mp4";
        try
        {
            var art = ChooseArt(program);
            var artInput = art is null ? null : IntroService.LogoInput(art, BumperArguments.Seconds);
            // The frame takes the image's shape, read from its header (no process, nothing decoded).
            var shape = artInput is null ? ArtShape.None : ImageSize.Read(art!) is { } size ? BumperLayout.ShapeFor(size.Width, size.Height) : ArtShape.None;
            if (shape == ArtShape.None)
            {
                artInput = null;
            }

            // The card keeps room for its Then line, which is drawn on as it plays (see ThenOverlay); the shape it was
            // laid out with is kept beside it, so that line lands where the card left room for it.
            var layout = BumperLayout.Compute(BumperContent.For(program), shape, w, h, fonts, BumperThen.Reserved);
            if (BumperArguments.BuildShapeArguments(layout, shapes) is { } shapeArgs)
            {
                var (exit, _, error) = await IntroService.RunProcessAsync(ffmpeg, shapeArgs, captureOutput: false, RenderPassTimeout, background: true, cancellationToken).ConfigureAwait(false);
                if (exit != 0)
                {
                    _logger.LogWarning("Live Channels: Next up card shapes failed for \"{Title}\" on {Name} (exit {Exit}): {Error}", program.Title, channel.Name, exit, error.Trim());
                    return false;
                }
            }

            string TextFile(string text)
            {
                var file = prefix + ".text" + texts.Count.ToString(CultureInfo.InvariantCulture) + ".txt";
                File.WriteAllText(file, text);
                texts.Add(file);
                return file;
            }

            var args = BumperArguments.BuildItemArguments(layout, layer, artInput, shapes, TextFile, temp);
            var (code, _, stderr) = await IntroService.RunProcessAsync(ffmpeg, args, captureOutput: false, RenderPassTimeout, background: true, cancellationToken).ConfigureAwait(false);
            if (code != 0 || !File.Exists(temp) || new FileInfo(temp).Length == 0)
            {
                _logger.LogWarning("Live Channels: Next up card render failed for \"{Title}\" on {Name} (exit {Exit}): {Error}", program.Title, channel.Name, code, stderr.Trim());
                return false;
            }

            await File.WriteAllTextAsync(ShapePath(output), shape.ToString(), cancellationToken).ConfigureAwait(false);
            File.Move(temp, output, overwrite: true);
            _logger.LogDebug("Live Channels: rendered the Next up card for \"{Title}\" on {Name} in {Seconds:F1}s", program.Title, channel.Name, stopwatch.Elapsed.TotalSeconds);
            return true;
        }
        finally
        {
            TryDelete(temp);
            foreach (var file in new[] { shapes.ArtMask, shapes.ArtRing, shapes.Shadow, shapes.Pill, shapes.BadgeFill, shapes.BadgeRing }.Concat(texts))
            {
                TryDelete(file);
            }
        }
    }

    /// <summary>The frame width a settings preview of the Next up card is rendered at.</summary>
    internal const int PreviewWidth = 640;

    /// <summary>
    /// An animated GIF of the Next up card for an item in a look, for the settings page: rendered small, one at a time with
    /// the other renders, and kept so the same preview is not rendered twice. <c>null</c> when it cannot be rendered.
    /// </summary>
    /// <param name="channel">The channel, for its name and seed.</param>
    /// <param name="program">The item the card names.</param>
    /// <param name="look">The card's look.</param>
    /// <param name="logoPath">The channel's logo, or <c>null</c>.</param>
    /// <param name="cancellationToken">Ends the render, such as when the page is closed.</param>
    /// <returns>The animated GIF, or <c>null</c>.</returns>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Security", "CA3003:Review code for file path injection vulnerabilities", Justification = "The files read and written are named by a hash of the inputs inside the plugin's own folder. The look's media path is an administrator's own setting, read by ffmpeg exactly as the saved card's is.")]
    internal async Task<byte[]?> RenderPreviewAsync(Channel channel, ProgramEntry program, BreakLook look, string? logoPath, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(channel);
        ArgumentNullException.ThrowIfNull(program);
        var ffmpeg = _encoder.EncoderPath;
        if (string.IsNullOrEmpty(ffmpeg))
        {
            return null;
        }

        // Previews share one folder and layer cache of their own, apart from any real channel's cards.
        var preview = new Channel { Id = channel.Id, Name = channel.Name, Number = -1 };
        var directory = ChannelDir(preview);
        var key = Hash(string.Join('|', "preview", Revision.ToString(CultureInfo.InvariantCulture), program.ItemId.ToString("N", CultureInfo.InvariantCulture), program.Title, IntroService.LogoStamp(logoPath)) + LookStamp(look) + "|" + look.Style.ToString());
        var still = Path.Combine(directory, "preview-" + key + ".gif");
        if (File.Exists(still))
        {
            Touch(still);
            return await File.ReadAllBytesAsync(still, cancellationToken).ConfigureAwait(false);
        }

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _shutdown.Token);
        await _renderGate.WaitAsync(linked.Token).ConfigureAwait(false);
        var clip = Path.Combine(directory, "preview-" + Guid.NewGuid().ToString("N") + ".tmp.mp4");
        try
        {
            if (!await RenderAsync(preview, program, PreviewWidth, logoPath, clip, look, linked.Token).ConfigureAwait(false))
            {
                return null;
            }

            // Written beside its final name and moved into place whole, so a cut-off GIF is never served from the cache.
            var partial = still + ".tmp";
            try
            {
                var (exit, _, error) = await IntroService.RunProcessAsync(ffmpeg, BumperArguments.BuildGifArguments(clip, partial), captureOutput: false, RenderPassTimeout, background: true, linked.Token).ConfigureAwait(false);
                if (exit != 0 || !File.Exists(partial) || new FileInfo(partial).Length == 0)
                {
                    _logger.LogWarning("Live Channels: the Next up preview for {Name} failed (exit {Exit}): {Error}", channel.Name, exit, error.Trim());
                    return null;
                }

                File.Move(partial, still, overwrite: true);
            }
            finally
            {
                TryDelete(partial);
            }

            TrimPreviews(directory, _logger);
            return await File.ReadAllBytesAsync(still, linked.Token).ConfigureAwait(false);
        }
        finally
        {
            _renderGate.Release();
            TryDelete(clip);
            TryDelete(ShapePath(clip));
        }
    }

    /// <summary>
    /// How long into an item to wait before rendering the next item's bumper: a minute, or a quarter of what is left
    /// of the item when that is shorter, so even a short item leaves its bumper most of its length to render.
    /// </summary>
    /// <param name="remaining">How much of the item is left to play.</param>
    /// <returns>The delay.</returns>
    internal static TimeSpan PrepareDelayFor(TimeSpan remaining)
        => remaining <= TimeSpan.Zero ? TimeSpan.Zero : TimeSpan.FromTicks(Math.Min(PrepareDelay.Ticks, remaining.Ticks / 4));

    private async Task RenderAndForgetAsync(Channel channel, ProgramEntry program, int width, string? logoPath, BreakLook? look, string path, TimeSpan delay, CancellationToken cancellationToken)
    {
        try
        {
            // A stream that closes before its render gets going drops it: nobody is waiting for that bumper now.
            try
            {
                if (delay > TimeSpan.Zero)
                {
                    await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
                }

                await _renderGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            try
            {
                if (!File.Exists(path))
                {
                    await RenderAsync(channel, program, width, logoPath, path, look, _shutdown.Token).ConfigureAwait(false);
                }
            }
            finally
            {
                _renderGate.Release();
            }

            TrimCards(ChannelDir(channel), path);
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException && _shutdown.IsCancellationRequested)
        {
            // The plugin is stopping. The bumper renders the next time its item comes up.
            _logger.LogDebug("Live Channels: the Next up card render for \"{Title}\" on {Name} was stopped", program.Title, channel.Name);
        }
        catch (Exception ex)
        {
            // A bumper is a nicety: a failed render only means its slot shows black, and must surface nowhere else.
            _logger.LogWarning(ex, "Live Channels: could not render the Next up card for \"{Title}\" on {Name}", program.Title, channel.Name);
        }
        finally
        {
            _inFlight.TryRemove(path, out _);
        }
    }

    /// <summary>
    /// A card's layer, which the warm up and Next up cards share: the backdrop and lines, or a placeholder style's
    /// scene, then the scrim and the header (the logo in its frame with <paramref name="caption"/> beside it) and the
    /// tone, at this frame size, logo and look. A custom file with no details drawn over it is the file and the tone
    /// alone. Kept in <paramref name="directory"/>, named by everything it shows, and rendered when missing.
    /// </summary>
    /// <param name="ffmpeg">The ffmpeg to run.</param>
    /// <param name="directory">Where layers are kept.</param>
    /// <param name="channel">The channel, for log context.</param>
    /// <param name="width">The frame width.</param>
    /// <param name="height">The frame height.</param>
    /// <param name="logoPath">The channel's logo, or <c>null</c>.</param>
    /// <param name="fonts">The card fonts.</param>
    /// <param name="look">The card's look, or <c>null</c> for the card's own.</param>
    /// <param name="caption">The header's caption, such as "Up Next".</param>
    /// <param name="logger">Where failures are reported.</param>
    /// <param name="cancellationToken">Ends the render.</param>
    /// <returns>The layer, or <c>null</c> when it could not be rendered.</returns>
    internal static async Task<string?> EnsureLayerAsync(string ffmpeg, string directory, Channel channel, int width, int height, string? logoPath, BumperFonts fonts, BreakLook? look, string caption, ILogger logger, CancellationToken cancellationToken)
    {
        var key = Hash(string.Join('|', "layer", Revision.ToString(CultureInfo.InvariantCulture), width.ToString(CultureInfo.InvariantCulture), IntroService.LogoStamp(logoPath), caption) + LookStamp(look));
        var path = Path.Combine(directory, "layer-" + key + ".mp4");
        if (File.Exists(path))
        {
            Touch(path, logger);
            return path;
        }

        Directory.CreateDirectory(directory);
        var prefix = Path.Combine(directory, "layer-" + Guid.NewGuid().ToString("N"));
        var styled = HasStyle(look);
        var strips = new LineStrips(prefix, width, height);
        var scene = styled ? PlaceholderArguments.Layers(PlaceholderArguments.EffectiveStyle(look!.Style, look.MediaPath), prefix + ".scene", width, height) : null;
        var sceneClip = prefix + ".scene.mp4";
        var scrim = prefix + ".scrim.png";
        var captionFile = prefix + ".caption.txt";
        var temp = prefix + ".tmp.mp4";
        var details = ShowsDetails(look);
        var tone = look?.Tone ?? CardTone.Chord;
        try
        {
            int exit;
            string error;
            if (scene is null)
            {
                (exit, _, error) = await IntroService.RunProcessAsync(ffmpeg, IntroService.BuildStripArguments(strips), captureOutput: false, RenderPassTimeout, background: true, cancellationToken).ConfigureAwait(false);
                if (exit != 0 || !strips.AllExist())
                {
                    logger.LogWarning("Live Channels: card layer lines failed for {Name} (exit {Exit}): {Error}", channel.Name, exit, error.Trim());
                    return null;
                }
            }
            else if (!await RenderSceneAsync(ffmpeg, channel, scene, look!.MediaPath, sceneClip, logger, cancellationToken).ConfigureAwait(false))
            {
                return null;
            }

            if (details)
            {
                (exit, _, error) = await IntroService.RunProcessAsync(ffmpeg, BumperArguments.BuildScrimArguments(width, height, scrim), captureOutput: false, RenderPassTimeout, background: true, cancellationToken).ConfigureAwait(false);
                if (exit != 0 || !File.Exists(scrim))
                {
                    logger.LogWarning("Live Channels: card layer scrim failed for {Name} (exit {Exit}): {Error}", channel.Name, exit, error.Trim());
                    return null;
                }
            }

            await File.WriteAllTextAsync(captionFile, caption, cancellationToken).ConfigureAwait(false);
            var font = fonts.For(BumperFace.DisplaySemiBold, caption).Path;
            var logoInput = IntroService.LogoInput(logoPath, BumperArguments.Seconds);
            var args = scene is null
                ? BumperArguments.BuildLayerArguments(strips, scrim, logoInput, font, captionFile, height / 720.0, temp, tone)
                : BumperArguments.BuildLayerArguments(sceneClip, details ? BumperArguments.DimFor(scene.Style) : 0, width, scrim, logoInput, font, captionFile, height / 720.0, temp, tone, details);
            (exit, _, error) = await IntroService.RunProcessAsync(ffmpeg, args, captureOutput: false, RenderPassTimeout, background: true, cancellationToken).ConfigureAwait(false);
            if (exit != 0 || !File.Exists(temp) || new FileInfo(temp).Length == 0)
            {
                logger.LogWarning("Live Channels: card layer render failed for {Name} (exit {Exit}): {Error}", channel.Name, exit, error.Trim());
                return null;
            }

            File.Move(temp, path, overwrite: true);
            return path;
        }
        finally
        {
            foreach (var file in new[] { temp, scrim, captionFile, sceneClip }.Concat(strips.Files).Concat(scene?.Files ?? []))
            {
                TryDelete(file, logger);
            }
        }
    }

    // A placeholder style's scene with nothing drawn on it, for a styled layer to sit on.
    internal static async Task<bool> RenderSceneAsync(string ffmpeg, Channel channel, PlaceholderArguments.PlaceholderLayers scene, string mediaPath, string output, ILogger logger, CancellationToken cancellationToken)
    {
        if (PlaceholderArguments.BuildPrepassArguments(scene) is { } prepass)
        {
            var (exit, _, error) = await IntroService.RunProcessAsync(ffmpeg, prepass, captureOutput: false, RenderPassTimeout, background: true, cancellationToken).ConfigureAwait(false);
            if (exit != 0)
            {
                logger.LogWarning("Live Channels: {Style} break layers failed for {Name} (exit {Exit}): {Error}", scene.Style, channel.Name, exit, error.Trim());
                return false;
            }
        }

        List<string> args;
        try
        {
            args = PlaceholderArguments.BuildBackgroundArguments(scene, mediaPath, output);
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException)
        {
            // The custom file went away, or stopped answering, between the check and the render.
            logger.LogWarning(ex, "Live Channels: the break file for {Name} could not be read", channel.Name);
            return false;
        }

        var (code, _, stderr) = await IntroService.RunProcessAsync(ffmpeg, args, captureOutput: false, RenderPassTimeout, background: true, cancellationToken).ConfigureAwait(false);
        if (code != 0 || !File.Exists(output))
        {
            logger.LogWarning("Live Channels: {Style} break scene failed for {Name} (exit {Exit}): {Error}", scene.Style, channel.Name, code, stderr.Trim());
            return false;
        }

        return true;
    }

    // Whether a look draws its cards over a placeholder style rather than the Next up card's own backdrop.
    internal static bool HasStyle(BreakLook? look) => look is not null && look.Style != PlaceholderStyle.Default;

    // What a look adds to a cache key: nothing for the card's own look and tone, so its cards keep their names.
    internal static string LookStamp(BreakLook? look)
    {
        if (look is null)
        {
            return string.Empty;
        }

        // A custom look also names the style actually drawn and the file's own stamp, so a file that was missing (and
        // drawn as Default), comes back, or is replaced in place renders the cards again.
        var style = HasStyle(look)
            ? "|" + look.Style.ToString() + (look.Style == PlaceholderStyle.Custom
                ? "|" + look.MediaPath + "|" + PlaceholderArguments.EffectiveStyle(look.Style, look.MediaPath).ToString() + "|" + IntroService.LogoStamp(look.MediaPath) + (look.ShowDetails ? string.Empty : "|bare")
                : string.Empty)
            : string.Empty;
        return style + (look.Tone == CardTone.Chord ? string.Empty : "|" + look.Tone.ToString());
    }

    /// <summary>Whether a card in a look draws its details: always, except over a custom file set to show it alone.</summary>
    /// <param name="look">The look, or <c>null</c> for the card's own.</param>
    /// <returns><c>true</c> when the card's details are drawn.</returns>
    internal static bool ShowsDetails(BreakLook? look)
        => look is null || look.ShowDetails || PlaceholderArguments.EffectiveStyle(look.Style, look.MediaPath) != PlaceholderStyle.Custom;

    private BumperFonts? Fonts()
    {
        lock (_fontsLock)
        {
            if (_fonts is null)
            {
                try
                {
                    _fonts = BumperFonts.Extract(_fontsDir, FontLocator.Find());
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    _logger.LogWarning(ex, "Live Channels: could not write the Next up card fonts to {Directory}", _fontsDir);
                }
            }

            return _fonts;
        }
    }

    // Where an item's bumper lives: per channel, named by item and by everything the card shows, so a change to
    // the item's metadata or artwork, the channel's logo, or the frame size renders a new one. What airs after it
    // is not part of the card (it is drawn on at playback), so a reshuffled schedule renders nothing new.
    private string ItemPath(Channel channel, ProgramEntry program, int width, string? logoPath, BreakLook? look)
    {
        var content = BumperContent.For(program);
        var art = ChooseArt(program);
        var key = Hash(string.Join(
            '|',
            "item",
            Revision.ToString(CultureInfo.InvariantCulture),
            width.ToString(CultureInfo.InvariantCulture),
            IntroService.LogoStamp(logoPath),
            content.Title,
            content.Tag ?? string.Empty,
            content.Subtitle ?? string.Empty,
            content.Details ?? string.Empty,
            content.Score ?? string.Empty,
            content.Rating ?? string.Empty,
            IntroService.LogoStamp(art)) + LookStamp(look));
        return Path.Combine(ChannelDir(channel), program.ItemId.ToString("N", CultureInfo.InvariantCulture) + "-" + key + ".mp4");
    }

    /// <summary>
    /// The card's Then line, drawn onto a rendered card while it plays: what airs after its item and when, placed
    /// where the card left room for it. Drawn at playback rather than rendered in, so it always matches the
    /// schedule as it stands, even one rebuilt after the card was rendered. <c>null</c> (the line's room stays
    /// empty) when the card's sidecar or the fonts cannot be read.
    /// </summary>
    /// <param name="card">The rendered card.</param>
    /// <param name="program">The card's item.</param>
    /// <param name="width">The channel's output width.</param>
    /// <param name="then">What airs after the item.</param>
    /// <returns>The filters to draw it, or <c>null</c>.</returns>
    internal string? ThenOverlay(string card, ProgramEntry program, int width, BumperThen then)
    {
        ArgumentNullException.ThrowIfNull(program);
        ArgumentNullException.ThrowIfNull(then);
        var fonts = Fonts();
        if (fonts is null)
        {
            return null;
        }

        try
        {
            if (!Enum.TryParse<ArtShape>(File.ReadAllText(ShapePath(card)).Trim(), out var shape))
            {
                return null;
            }

            var (w, h) = IntroService.FrameSize(width);
            var layout = BumperLayout.Compute(BumperContent.For(program), shape, w, h, fonts, then);
            var texts = Path.Combine(_root, "then");
            Directory.CreateDirectory(texts);
            return BumperArguments.ThenOverlay(layout, text =>
            {
                // Named by content, so a line already written is reused, and the prune clears old ones.
                var file = Path.Combine(texts, Hash(text) + ".txt");
                AtomicFile.WriteOnce(file, text);
                Touch(file);
                return file;
            });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogDebug(ex, "Live Channels: could not draw the Then line on {Card}", card);
            return null;
        }
    }

    /// <summary>Deletes a Next up card that has played. Its item renders a new one the next time it comes up.</summary>
    /// <param name="card">The card, as <see cref="TryGetCached"/> returned it.</param>
    public void Release(string card)
    {
        ArgumentException.ThrowIfNullOrEmpty(card);
        if (_inFlight.ContainsKey(card) || !card.StartsWith(_root, StringComparison.Ordinal))
        {
            return;
        }

        TryDelete(card);
        TryDelete(ShapePath(card));
    }

    // Keeps a channel's newest Next up cards, up to CardsKept, and deletes the rest. Layers, previews and renders
    // still running are left alone.
    internal void TrimCards(string directory, string? keep = null)
    {
        try
        {
            if (!Directory.Exists(directory))
            {
                return;
            }

            var cards = Directory.EnumerateFiles(directory, "*.mp4")
                .Where(IsCard)
                .Where(f => !_inFlight.ContainsKey(f) && !string.Equals(f, keep, StringComparison.Ordinal))
                .OrderByDescending(File.GetLastWriteTimeUtc)
                .Skip(keep is null ? CardsKept : CardsKept - 1);
            foreach (var card in cards)
            {
                TryDelete(card);
                TryDelete(ShapePath(card));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogDebug(ex, "Live Channels: could not trim the Next up cards in {Directory}", directory);
        }
    }

    /// <summary>
    /// Keeps a folder's newest preview GIFs, up to <see cref="PreviewsKept"/>, and deletes the rest, with any partial
    /// GIF a cancelled preview left behind an hour ago or more.
    /// </summary>
    /// <param name="directory">The previews' folder.</param>
    /// <param name="logger">Where a failure is logged.</param>
    internal static void TrimPreviews(string directory, ILogger logger)
    {
        try
        {
            if (!Directory.Exists(directory))
            {
                return;
            }

            var stale = Directory.EnumerateFiles(directory, "*.gif")
                .OrderByDescending(File.GetLastWriteTimeUtc)
                .Skip(PreviewsKept)
                .Concat(Directory.EnumerateFiles(directory, "*.tmp").Where(f => File.GetLastWriteTimeUtc(f) < DateTime.UtcNow - TimeSpan.FromHours(1)))
                .ToList();
            foreach (var file in stale)
            {
                TryDelete(file, logger);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogDebug(ex, "Live Channels: could not trim the card previews in {Directory}", directory);
        }
    }

    // Keeps a channel's newest layers, up to LayersKept, and deletes the rest.
    internal void TrimLayers(string directory)
    {
        try
        {
            var stale = Directory.EnumerateFiles(directory, "layer-*.mp4")
                .Where(f => !_inFlight.ContainsKey(f))
                .OrderByDescending(File.GetLastWriteTimeUtc)
                .Skip(LayersKept);
            foreach (var layer in stale)
            {
                TryDelete(layer);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogDebug(ex, "Live Channels: could not trim the Next up layers in {Directory}", directory);
        }
    }

    // Whether a file is an item's Next up card (named "<item id>-<key>.mp4"), not a layer, preview or render in progress.
    internal static bool IsCard(string path)
    {
        var name = Path.GetFileName(path);
        return name.Length == 32 + 1 + 8 + 4 && name[32] == '-' && name.EndsWith(".mp4", StringComparison.Ordinal);
    }

    // The sidecar a card keeps its artwork shape in.
    private static string ShapePath(string card) => card + ".shape";

    private string ChannelDir(Channel channel) => Path.Combine(_root, "ch" + channel.Number.ToString(CultureInfo.InvariantCulture));

    // Runs the prune (see Prune) at most hourly, off the caller's thread, while channels are streaming.
    private void MaybePrune()
    {
        var now = DateTime.UtcNow.Ticks;
        var due = Interlocked.Read(ref _nextPruneTicks);
        if (now < due || Interlocked.CompareExchange(ref _nextPruneTicks, now + PruneInterval.Ticks, due) != due)
        {
            return;
        }

        _ = Task.Run(Prune);
    }

    /// <summary>
    /// Trims each channel to its newest Next up cards and layers, then deletes anything else nobody has used for a while
    /// and leftovers of interrupted renders. Runs at start-up and with every Generate Buffer Cards run, and hourly
    /// while channels are streaming. Never throws.
    /// </summary>
    public void Prune()
    {
        try
        {
            if (!Directory.Exists(_root))
            {
                return;
            }

            foreach (var channel in Directory.EnumerateDirectories(_root, "ch*"))
            {
                TrimCards(channel);
                TrimLayers(channel);
                TrimPreviews(channel, _logger);
            }

            var cutoff = DateTime.UtcNow - KeepUnused;
            foreach (var file in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories))
            {
                var stale = File.GetLastWriteTimeUtc(file) < cutoff;
                var leftover = file.Contains(".tmp", StringComparison.Ordinal) && File.GetLastWriteTimeUtc(file) < DateTime.UtcNow - TimeSpan.FromHours(1);
                if ((stale || leftover) && !_inFlight.ContainsKey(file))
                {
                    TryDelete(file);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogDebug(ex, "Live Channels: could not prune the Next up cards");
        }
    }

    // Marks a cached file as used, so the prune keeps it.
    private void Touch(string path) => Touch(path, _logger);

    private static void Touch(string path, ILogger logger)
    {
        try
        {
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogDebug(ex, "Live Channels: could not touch {Path}", path);
        }
    }

    private void TryDelete(string path) => TryDelete(path, _logger);

    private static void TryDelete(string path, ILogger logger)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogDebug(ex, "Live Channels: could not delete {Path}", path);
        }
    }

    private static string Hash(string value)
    {
        unchecked
        {
            var hash = 2166136261u;
            foreach (var c in value)
            {
                hash = (hash ^ (byte)c) * 16777619u;
                hash = (hash ^ (byte)(c >> 8)) * 16777619u;
            }

            return hash.ToString("x8", CultureInfo.InvariantCulture);
        }
    }
}
