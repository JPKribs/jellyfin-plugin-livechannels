using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.LiveChannels.Models;
using Jellyfin.Plugin.LiveChannels.Utilities;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.MediaEncoding;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.LiveChannels.Services;

/// <summary>
/// The tune-in card: a short pre-rendered clip (the channel's logo over an abstract animated backdrop, silent
/// audio) that every fresh session plays first, so the viewer gets a picture the moment the tune-in completes while the real content
/// is still being seeked into and encoded behind it. It is rendered once per channel in the channel's exact
/// output format and cached; at tune-in its bytes are written straight into the segmenter as if it were the
/// first item, and the first real producer chains its timeline from where the card ended, exactly the way
/// every later item chains from the one before it. Nothing about the card is special to the delivery: it is
/// just ten seconds of ordinary channel output that happen to exist before the encoder has produced any.
/// </summary>
/// <remarks>
/// The card is produced in two passes so its elementary streams come out of the SAME encoder and arguments as
/// every real item: a software pass renders the visual to a plain intermediate video, then that video is run
/// through <see cref="StreamArguments.Build"/> like any library file. An intro encoded any other way would
/// hand the stream its first SPS/PPS from a different encoder, and the seam into real content would be a
/// parameter-set switch instead of a continuation.
/// </remarks>
public sealed class IntroService : IDisposable
{
    /// <summary>
    /// The length of the card in seconds, the same as a Next up card's. Jellyfin's delivery remux refuses to serve
    /// its playlist until it has cut three segments, and it cuts them on the encoder's keyframes: a card that spans
    /// three segments plus one more keyframe lets all three close from the card alone, so the moment playback can
    /// start no longer depends on how quickly the real content is seeked into and encoded behind it. Ten seconds
    /// covers the third segment's nine and that fourth keyframe (one lands exactly at the mark), with the fade-out.
    /// </summary>
    public const double IntroSeconds = BumperArguments.Seconds;

    // Bump whenever the card's rendering or the sidecar's shape changes, so stale caches regenerate. 6: cards are
    // rendered in the channel's tagged bt709 limited-range format, which matters doubly for the card because it is
    // the first thing Jellyfin probes on tune-in and the colour description it reads there is kept for the stream.
    // 7: the card plays the soft chord instead of silence.
    // 8: ten seconds, a "Starting in" countdown, and images read once per render.
    // 9: the progress bar along the bottom, under the countdown.
    // 10: the logo and caption at the Next up card's header size, with more room around the logo.
    private const int Revision = 10;

    // The look: the logo sits top-leading inside a thin bordered frame with an inner gutter, over a slowly
    // drifting dark gradient on which two pairs of coloured lines draw in from the left and keep flowing.
    // Each line is a sine wave travelling at a fixed speed, which is the same thing as a fixed shape scrolling
    // sideways, so it is drawn ONCE as a static strip one period wider than the frame (the per-pixel expression
    // filter that draws it is the only expensive stage, and this way it runs for a single frame) and animated by
    // cropping a moving window out of the strip. That keeps every line pixel-sharp at the channel's native
    // resolution, 4K included, for the cost of a crop per frame.
    private const double LogoFadeInAt = 0.2;
    private const double LogoFadeInSeconds = 0.8;
    private const double FadeOutSeconds = 0.6;
    private const double LineDrawInSeconds = 2.4;
    private const double LayerBDrawInDelay = 0.36;
    private const int DrawInEdgePixels = 60;

    /// <summary>The number of lines the card draws.</summary>
    internal static int LineCount => Lines.Length;

    /// <summary>The soft edge width of the draw-in reveal, in pixels.</summary>
    internal static int DrawInEdge => DrawInEdgePixels;

    private const string CaptionText = "Starting Channel";
    private const string LineColorA = "#4fd8ff";
    private const string LineColorB = "#c66bff";

    // The four lines: vertical baseline and swing as fractions of the frame height, how many wavelengths span
    // the frame, angular speed in radians per second, phase, and travel direction. The first two make layer A,
    // the last two layer B.
    private static readonly LineSpec[] Lines =
    [
        new(0.62, 0.07, 1.1, 0.9, 0.0, 1),
        new(0.70, 0.09, 0.8, 0.7, 1.3, -1),
        new(0.78, 0.06, 1.4, 1.1, 2.1, 1),
        new(0.55, 0.05, 0.6, 0.5, 0.7, -1),
    ];

    // Bounds on each child process of a render. A pass renders a few seconds of video, but at idle priority (see
    // RunProcessAsync) it waits on every live encode, so a busy server can stretch it to minutes; only past this
    // is it hung rather than starved.
    private static readonly TimeSpan RenderPassTimeout = TimeSpan.FromMinutes(10);

    // How long to wait for a killed process to actually exit before giving up on it.
    internal static readonly TimeSpan ReapTimeout = TimeSpan.FromSeconds(5);

    /// <summary>The backdrop's gradient colours and drift, shared with the Next up card.</summary>
    internal const string BackdropColorSpec = "c0=#0b1020:c1=#1a0f33:c2=#0a1c2e:c3=#12082a:nb_colors=4:speed=0.012";

    private readonly IMediaEncoder _encoder;
    private readonly EncoderResolver _encoders;
    private readonly string _root;
    private readonly string _fontsDir;
    private readonly ILogger<IntroService> _logger;

    // One render at a time: a guide refresh asks for every channel's card in one sweep, and thirty concurrent
    // ffmpegs would starve any live session running alongside.
    private readonly SemaphoreSlim _renderGate = new(1, 1);
    private readonly ConcurrentDictionary<int, Task> _inFlight = new();

    // Cancelled when the plugin stops, so a render still running ends with it.
    private readonly CancellationTokenSource _shutdown = new();

    /// <summary>
    /// Initializes a new instance of the <see cref="IntroService"/> class.
    /// </summary>
    /// <param name="encoder">The media encoder, used to locate ffmpeg.</param>
    /// <param name="encoders">The encoder resolver, so the card is encoded with the channel's real encoder.</param>
    /// <param name="appPaths">Application paths; cards live in the assets folder of the plugin's stream root.</param>
    /// <param name="logger">The logger.</param>
    public IntroService(IMediaEncoder encoder, EncoderResolver encoders, IApplicationPaths appPaths, ILogger<IntroService> logger)
    {
        ArgumentNullException.ThrowIfNull(appPaths);
        _encoder = encoder;
        _encoders = encoders;
        _logger = logger;
        _root = Path.Combine(PluginPaths.AssetsDir(appPaths), "intros");
        _fontsDir = Path.Combine(PluginPaths.AssetsDir(appPaths), "fonts");
    }

    /// <summary>
    /// Returns the channel's card if one is cached for the CURRENT output profile, else null. Never renders: a
    /// tune-in must not wait for a render, so a missing or stale card simply means this session plays without
    /// one (and <see cref="EnsureAsync"/> is what makes the next one have it).
    /// </summary>
    /// <param name="channel">The channel.</param>
    /// <returns>The cached card, or null.</returns>
    public CachedIntro? TryGetCached(Channel channel)
    {
        ArgumentNullException.ThrowIfNull(channel);
        if (channel.WarmUpPlacement == WarmUpPlacement.Disabled)
        {
            return null;
        }

        try
        {
            var sidecar = ReadSidecar(channel.Number);
            var ts = TsPath(channel.Number);
            if (sidecar is null || sidecar.Revision != Revision || !string.Equals(sidecar.Profile, CurrentProfile().Key, StringComparison.Ordinal)
                || !string.Equals(sidecar.LookStamp ?? string.Empty, BumperService.LookStamp(channel.WarmUpLook), StringComparison.Ordinal) || !File.Exists(ts))
            {
                return null;
            }

            return new CachedIntro(ts, TimeSpan.FromSeconds(sidecar.DurationSeconds), sidecar.EndSeconds);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            _logger.LogDebug(ex, "Live Channels: could not read the intro cache for channel {Number}", channel.Number);
            return null;
        }
    }

    /// <summary>
    /// Makes sure the channel's card exists for the current output profile and logo, rendering it in the
    /// background when it is missing or stale. Renders are single-flight per channel and serialised across
    /// channels; the returned task completes when this channel's card is up to date, but callers on a hot path
    /// should not await it.
    /// </summary>
    /// <param name="channel">The channel.</param>
    /// <param name="logoPath">The channel's logo file (uploaded or generated), or null for a plain black card.</param>
    /// <param name="cancellationToken">Ends a render this call starts, such as when its task is cancelled.</param>
    /// <returns>A task that completes when the card is current or its render ended. It never faults.</returns>
    public Task EnsureAsync(Channel channel, string? logoPath, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(channel);
        if (string.IsNullOrEmpty(_encoder.EncoderPath) || channel.WarmUpPlacement == WarmUpPlacement.Disabled)
        {
            return Task.CompletedTask;
        }

        var profile = CurrentProfile();
        var logoStamp = LogoStamp(logoPath) + BumperService.LookStamp(channel.WarmUpLook);
        try
        {
            var sidecar = ReadSidecar(channel.Number);
            if (sidecar is not null
                && sidecar.Revision == Revision
                && string.Equals(sidecar.Profile, profile.Key, StringComparison.Ordinal)
                && string.Equals(sidecar.LogoStamp, logoStamp, StringComparison.Ordinal)
                && File.Exists(TsPath(channel.Number)))
            {
                return Task.CompletedTask;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            _logger.LogDebug(ex, "Live Channels: intro cache for channel {Number} is unreadable; re-rendering", channel.Number);
        }

        // A render that fails before its first real await completes synchronously, so its own finally runs before
        // GetOrAdd stores it and the completed task would sit in the map forever, blocking every later re-render
        // of this channel. Drop it here in that case (only if it is still the stored entry).
        var task = _inFlight.GetOrAdd(channel.Number, _ => RenderAndForgetAsync(channel, logoPath, logoStamp, profile, cancellationToken));
        if (task.IsCompleted)
        {
            _inFlight.TryRemove(new KeyValuePair<int, Task>(channel.Number, task));
        }

        return task;
    }

    private async Task RenderAndForgetAsync(Channel channel, string? logoPath, string logoStamp, (string Key, int Width, int Bitrate, VideoEncoderProfile Video, string AudioEncoder, int AudioBitrate) profile, CancellationToken cancellationToken)
    {
        try
        {
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _shutdown.Token);
            await _renderGate.WaitAsync(stop.Token).ConfigureAwait(false);
            try
            {
                await RenderAsync(channel, logoPath, logoStamp, profile, stop.Token).ConfigureAwait(false);
            }
            finally
            {
                _renderGate.Release();
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException && (cancellationToken.IsCancellationRequested || _shutdown.IsCancellationRequested))
        {
            // Stopped on purpose. The next run renders the card.
            _logger.LogDebug("Live Channels: the tune-in card render for {Name} was stopped", channel.Name);
        }
        catch (Exception ex)
        {
            // A card is a nicety: a failed render must never surface anywhere but the log.
            _logger.LogWarning(ex, "Live Channels: could not render the tune-in card for {Name}", channel.Name);
        }
        finally
        {
            _inFlight.TryRemove(channel.Number, out _);
        }
    }

    private async Task RenderAsync(Channel channel, string? logoPath, string logoStamp, (string Key, int Width, int Bitrate, VideoEncoderProfile Video, string AudioEncoder, int AudioBitrate) profile, CancellationToken cancellationToken)
    {
        var ffmpeg = _encoder.EncoderPath;
        Directory.CreateDirectory(_root);
        var stopwatch = Stopwatch.StartNew();
        var token = Guid.NewGuid().ToString("N", CultureInfo.InvariantCulture);
        var prefix = Path.Combine(_root, channel.Number.ToString(CultureInfo.InvariantCulture) + "-" + token);
        var source = prefix + ".src.mp4";
        var rendered = prefix + ".tmp.ts";
        try
        {
            // Passes one and two: the visual, as an ordinary video file at the channel's frame size.
            if (!await RenderSourceAsync(ffmpeg, channel, channel.WarmUpLook, logoPath, profile.Width, prefix, source, cancellationToken).ConfigureAwait(false))
            {
                return;
            }

            // Pass three: that file through the channel's real encoder and arguments, output to a file instead
            // of the segmenter. A burst longer than the card reads it flat out instead of at realtime.
            var args = BuildEncodeArguments(source, profile.Width, profile.Bitrate, profile.Video, profile.AudioEncoder, profile.AudioBitrate, rendered);
            var (exit, error) = await RunAsync(ffmpeg, args, cancellationToken).ConfigureAwait(false);
            if (exit != 0 || !File.Exists(rendered) || new FileInfo(rendered).Length == 0)
            {
                _logger.LogWarning("Live Channels: tune-in card encode failed for {Name} with {Encoder} (exit {Exit}): {Error}", channel.Name, profile.Video.Name, exit, error.Trim());
                return;
            }

            // The true end of the card (latest packet end over both streams) is what the first real producer
            // chains its timeline from; chaining from the nominal length instead overlaps the last audio frame.
            var end = ScanEndSeconds(rendered) ?? (IntroSeconds + 0.1);

            var final = TsPath(channel.Number);
            File.Move(rendered, final, overwrite: true);
            var sidecar = new Sidecar(Revision, profile.Key, logoStamp, IntroSeconds, end, BumperService.LookStamp(channel.WarmUpLook));
            var sidecarTmp = SidecarPath(channel.Number) + ".tmp";
            await File.WriteAllTextAsync(sidecarTmp, JsonSerializer.Serialize(sidecar), CancellationToken.None).ConfigureAwait(false);
            File.Move(sidecarTmp, SidecarPath(channel.Number), overwrite: true);

            _logger.LogDebug(
                "Live Channels: rendered the tune-in card for {Name} ({Encoder}, ends at {End:F3}s) in {Seconds:F1}s",
                channel.Name,
                profile.Video.Name,
                end,
                stopwatch.Elapsed.TotalSeconds);
        }
        finally
        {
            TryDelete(source);
            TryDelete(rendered);
        }
    }

    /// <summary>A still of the warm up card in a look, for the settings page.</summary>
    /// <param name="channel">The channel, for its name and logo.</param>
    /// <param name="look">The look to draw.</param>
    /// <param name="logoPath">The channel's logo, or <c>null</c>.</param>
    /// <param name="cancellationToken">Stops the render.</param>
    /// <returns>A JPEG, or <c>null</c> when it could not be drawn.</returns>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Security", "CA3003:Review code for file path injection vulnerabilities", Justification = "An administrator's own setting: the card's custom file is read by ffmpeg, as the saved card reads it.")]
    internal async Task<byte[]?> RenderPreviewAsync(Channel channel, BreakLook look, string? logoPath, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(channel);
        ArgumentNullException.ThrowIfNull(look);
        var ffmpeg = _encoder.EncoderPath;
        if (string.IsNullOrEmpty(ffmpeg))
        {
            return null;
        }

        var directory = Path.Combine(_root, "preview");
        Directory.CreateDirectory(directory);
        var key = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(string.Join('|', Revision.ToString(CultureInfo.InvariantCulture), LogoStamp(logoPath), look.Style.ToString(), look.MediaPath ?? string.Empty))))[..16].ToLowerInvariant();
        var still = Path.Combine(directory, key + ".jpg");
        if (File.Exists(still))
        {
            return await File.ReadAllBytesAsync(still, cancellationToken).ConfigureAwait(false);
        }

        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _shutdown.Token);
        await _renderGate.WaitAsync(stop.Token).ConfigureAwait(false);
        var prefix = Path.Combine(directory, Guid.NewGuid().ToString("N"));
        var source = prefix + ".src.mp4";
        try
        {
            if (!await RenderSourceAsync(ffmpeg, channel, look, logoPath, BumperService.PreviewWidth, prefix, source, stop.Token).ConfigureAwait(false))
            {
                return null;
            }

            var args = new List<string> { "-hide_banner", "-loglevel", "error", "-y", "-ss", "5", "-i", source, "-frames:v", "1", "-q:v", "3", still };
            var (exit, error) = await RunAsync(ffmpeg, args, stop.Token).ConfigureAwait(false);
            if (exit != 0 || !File.Exists(still))
            {
                _logger.LogWarning("Live Channels: the warm up preview for {Name} failed (exit {Exit}): {Error}", channel.Name, exit, error.Trim());
                return null;
            }

            return await File.ReadAllBytesAsync(still, stop.Token).ConfigureAwait(false);
        }
        finally
        {
            _renderGate.Release();
            TryDelete(source);
        }
    }

    // The card's visual as an ordinary video file: the backdrop and lines (or a style's scene), the logo and its
    // caption, the countdown and the progress bar.
    private async Task<bool> RenderSourceAsync(string ffmpeg, Channel channel, BreakLook? look, string? logoPath, int frameWidth, string prefix, string source, CancellationToken cancellationToken)
    {
        var labelFile = prefix + ".countdown-label.txt";
        var numberFile = prefix + ".countdown-number.txt";
        var sceneClip = prefix + ".scene.mp4";
        var (width, height) = FrameSize(frameWidth);
        var strips = new LineStrips(prefix, width, height);
        var scene = BumperService.HasStyle(look) ? PlaceholderArguments.Layers(PlaceholderArguments.EffectiveStyle(look!.Style, look.MediaPath), prefix + ".scene", width, height) : null;
        try
        {
            int exit;
            string error;
            if (scene is null)
            {
                // The static line strips and the draw-in mask, one frame each at native resolution.
                (exit, error) = await RunAsync(ffmpeg, BuildStripArguments(strips), cancellationToken).ConfigureAwait(false);
                if (exit != 0 || !strips.AllExist())
                {
                    _logger.LogWarning("Live Channels: tune-in card line render failed for {Name} (exit {Exit}): {Error}", channel.Name, exit, error.Trim());
                    return false;
                }
            }
            else if (!await BumperService.RenderSceneAsync(ffmpeg, channel, scene, look!.MediaPath, sceneClip, _logger, cancellationToken).ConfigureAwait(false))
            {
                return false;
            }

            // The countdown's texts go to files beside the render (drawtext reads them; the number is an expansion).
            var countdown = default((PlacedText Label, PlacedText Number, string LabelFile, string NumberFile)?);
            if (BumperFonts.Extract(_fontsDir, null) is { } fonts)
            {
                var (label, number) = BumperLayout.Countdown(width, height, fonts);
                await File.WriteAllTextAsync(labelFile, label.Text, cancellationToken).ConfigureAwait(false);
                await File.WriteAllTextAsync(numberFile, BumperArguments.CountdownNumber(number, IntroSeconds).Text, cancellationToken).ConfigureAwait(false);
                countdown = (label, number, labelFile, numberFile);
            }

            var sceneInput = scene is null ? default((string Clip, double Dim)?) : (sceneClip, BumperArguments.DimFor(scene.Style));
            var sourceArgs = BuildSourceArguments(logoPath, strips, source, FontLocator.Find(), countdown, sceneInput);
            (exit, error) = await RunAsync(ffmpeg, sourceArgs, cancellationToken).ConfigureAwait(false);
            if (exit != 0 || !File.Exists(source) || new FileInfo(source).Length == 0)
            {
                _logger.LogWarning("Live Channels: tune-in card source render failed for {Name} (exit {Exit}): {Error}", channel.Name, exit, error.Trim());
                return false;
            }

            return true;
        }
        finally
        {
            TryDelete(labelFile);
            TryDelete(numberFile);
            TryDelete(sceneClip);
            foreach (var file in strips.Files.Concat(scene?.Files ?? []))
            {
                TryDelete(file);
            }
        }
    }

    // Draws each line's strip and the draw-in mask, a single frame each. A strip is the line's profile (a thin,
    // sharp core with a faint wider halo, both scaled with the frame so the look holds at any resolution) over
    // exactly one period plus the frame width, so any window one frame wide taken from it is one phase of the
    // wave and the window can slide forever without a seam. The mask is a soft left-to-right edge two frames wide
    // that the reveal slides across.
    internal static List<string> BuildStripArguments(LineStrips strips)
    {
        var args = new List<string> { "-hide_banner", "-loglevel", "error", "-y" };
        var h = strips.Height.ToString(CultureInfo.InvariantCulture);
        var scale = strips.Width / 1280.0;
        var core2 = (2 * Math.Pow(1.1 * scale, 2)).ToString("0.###", CultureInfo.InvariantCulture);
        var halo2 = (2 * Math.Pow(5.0 * scale, 2)).ToString("0.###", CultureInfo.InvariantCulture);
        for (var i = 0; i < Lines.Length; i++)
        {
            var line = Lines[i];
            var period = strips.Periods[i];
            var centre = "(" + F(line.Baseline) + "*H+" + F(line.Amplitude) + "*H*sin(" + F(line.Direction) + "*6.28318530718*X/" + period.ToString(CultureInfo.InvariantCulture) + "+" + F(line.Phase) + "))";
            var expression = "min(255,255*(exp(-pow(Y-" + centre + ",2)/" + core2 + ")+0.35*exp(-pow(Y-" + centre + ",2)/" + halo2 + ")))";
            args.AddRange(["-f", "lavfi", "-i", "nullsrc=s=" + (strips.Width + period).ToString(CultureInfo.InvariantCulture) + "x" + h + ":r=1:d=1,format=gray,geq=lum='" + expression + "'"]);
        }

        var reveal = strips.Width + DrawInEdgePixels;
        args.AddRange(["-f", "lavfi", "-i", "nullsrc=s=" + strips.MaskWidth.ToString(CultureInfo.InvariantCulture) + "x" + h + ":r=1:d=1,format=gray,geq=lum='255*clip((" + reveal.ToString(CultureInfo.InvariantCulture) + "-X)/" + DrawInEdgePixels.ToString(CultureInfo.InvariantCulture) + ",0,1)'"]);

        for (var i = 0; i < Lines.Length; i++)
        {
            args.AddRange(["-map", i.ToString(CultureInfo.InvariantCulture), "-frames:v", "1", strips.Strips[i]]);
        }

        args.AddRange(["-map", Lines.Length.ToString(CultureInfo.InvariantCulture), "-frames:v", "1", strips.Mask]);
        return args;
    }

    // The image type a file's leading bytes identify, or null when it is not a PNG, JPEG, WebP or GIF (or unreadable).
    private static string? ImageTypeOf(string path)
    {
        try
        {
            Span<byte> head = stackalloc byte[16];
            using var file = File.OpenRead(path);
            var read = file.Read(head);
            return ConfigurationValidator.ImageContentType(head[..read]);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// The card's last pass: its rendered visual through the channel's real encoder and arguments, written to a
    /// file instead of the segmenter. The card's own small H.264 file always decodes in software (it costs next to
    /// nothing), so only the encode uses the GPU: decoding it on the GPU-resident Intel path failed outright on some
    /// drivers, leaving the channel without a card. A burst longer than the card reads it flat out.
    /// </summary>
    /// <param name="source">The rendered visual.</param>
    /// <param name="width">The channel's output width.</param>
    /// <param name="bitrate">The channel's video bitrate.</param>
    /// <param name="video">The channel's video encoder.</param>
    /// <param name="audioEncoder">The channel's audio encoder.</param>
    /// <param name="audioBitrate">The channel's audio bitrate.</param>
    /// <param name="output">The MPEG-TS file to write.</param>
    /// <returns>The arguments.</returns>
    internal static List<string> BuildEncodeArguments(string source, int width, int bitrate, VideoEncoderProfile video, string audioEncoder, int audioBitrate, string output)
    {
        var args = StreamArguments.Build(source, TimeSpan.Zero, TimeSpan.Zero, width, bitrate, video, audioEncoder, audioBitrate, null, softwareDecode: true, initialBurstSeconds: IntroSeconds * 10);
        args[args.Count - 1] = output;
        args.Insert(0, "-y");
        return args;
    }

    // One line of the countdown as a drawtext filter, its text read from a file (the number's as an expansion).
    private static string Countdown(PlacedText text, string file, bool expand, string x)
        => "drawtext=fontfile=" + StreamArguments.QuoteFilterValue(text.FontPath) + ":textfile=" + StreamArguments.QuoteFilterValue(file)
            + ":expansion=" + (expand ? "normal" : "none") + ":fontsize=" + text.Size.ToString(CultureInfo.InvariantCulture) + ":fontcolor=" + text.Color
            + ":x=" + x + ":y=" + text.Baseline.ToString(CultureInfo.InvariantCulture) + "-ascent";

    /// <summary>
    /// The card's moving lines laid over its backdrop, as a filtergraph fragment ending in the pad
    /// <paramref name="output"/>. Each strip scrolls at its line's speed; the two lines of a layer screen together;
    /// the layer is then gated by the sliding reveal (layer B a beat behind layer A), coloured through its own
    /// alpha, and laid over the backdrop. Shared with the Next up card, which dims the lines so text reads over
    /// them.
    /// </summary>
    /// <param name="strips">The rendered strips and mask.</param>
    /// <param name="backdrop">The backdrop's pad (<c>[bd]</c>).</param>
    /// <param name="stripInputs">Each strip's pad.</param>
    /// <param name="mask">The mask's pad.</param>
    /// <param name="lineOpacity">How opaque the lines are (1 on the card).</param>
    /// <param name="output">The pad the result is written to.</param>
    /// <returns>The fragment, ending in a <c>;</c>.</returns>
    internal static string LinesFilter(LineStrips strips, string backdrop, string[] stripInputs, string mask, double lineOpacity, string output)
    {
        ArgumentNullException.ThrowIfNull(strips);
        ArgumentNullException.ThrowIfNull(stripInputs);
        var width = strips.Width;
        var w = width.ToString(CultureInfo.InvariantCulture);
        var h = strips.Height.ToString(CultureInfo.InvariantCulture);
        var fps = StreamArguments.OutputFps.ToString(CultureInfo.InvariantCulture);
        var size = w + "x" + h;
        var dim = lineOpacity < 1 ? ",colorchannelmixer=aa=" + F(Math.Max(0, lineOpacity)) : string.Empty;
        var filter = string.Empty;
        for (var i = 0; i < Lines.Length; i++)
        {
            filter += stripInputs[i] + "format=gray,crop=w=" + w + ":h=" + h + ":x='mod(" + strips.PixelsPerSecond[i].ToString("0.####", CultureInfo.InvariantCulture) + "*t," + strips.Periods[i].ToString(CultureInfo.InvariantCulture) + ")':y=0[s" + i.ToString(CultureInfo.InvariantCulture) + "];";
        }

        var reveal = (width + DrawInEdgePixels).ToString(CultureInfo.InvariantCulture);
        var drawIn = LineDrawInSeconds.ToString(CultureInfo.InvariantCulture);
        var delay = LayerBDrawInDelay.ToString(CultureInfo.InvariantCulture);
        filter += mask + "format=gray,split[m0][m1];"
            + "[m0]crop=w=" + w + ":h=" + h + ":x='min(" + reveal + ",max(0," + reveal + "*(1-t/" + drawIn + ")))':y=0[mA];"
            + "[m1]crop=w=" + w + ":h=" + h + ":x='min(" + reveal + ",max(0," + reveal + "*(1-(t-" + delay + ")/" + drawIn + ")))':y=0[mB];"
            + "[s0][s1]blend=all_mode=screen[a0];[a0][mA]blend=all_mode=multiply[laf];"
            + "[s2][s3]blend=all_mode=screen[b0];[b0][mB]blend=all_mode=multiply[lbf];"
            + "color=c=" + LineColorA + ":s=" + size + ":r=" + fps + "[ca];"
            + "color=c=" + LineColorB + ":s=" + size + ":r=" + fps + "[cb];"
            + "[ca][laf]alphamerge" + dim + "[lineA];[cb][lbf]alphamerge" + dim + "[lineB];"
            + backdrop + "[lineA]overlay=format=auto[bg1];[bg1][lineB]overlay=format=auto[" + output + "];";
        return filter;
    }

    /// <summary>
    /// A still image read once and held for the clip: its single frame repeated at the output rate (for
    /// <paramref name="seconds"/>, or as long as the output runs). Looping the image file itself (<c>-loop 1</c>)
    /// decodes it again for every frame, which for the card's full-frame strips and scrim was most of a render's
    /// time.
    /// </summary>
    /// <param name="input">The image's input index.</param>
    /// <param name="label">The pad name to write it to, without brackets.</param>
    /// <param name="seconds">How long to hold it, or <c>null</c> for as long as the output runs.</param>
    /// <returns>The filtergraph fragment, ending in a <c>;</c>.</returns>
    internal static string Held(int input, string label, double? seconds)
        => "[" + input.ToString(CultureInfo.InvariantCulture) + ":v]loop=loop=-1:size=1:start=0,fps=" + StreamArguments.OutputFps.ToString(CultureInfo.InvariantCulture)
            + (seconds is { } value ? ",trim=duration=" + F(value) : string.Empty) + ",setpts=PTS-STARTPTS[" + label + "];";

    /// <summary>
    /// The backdrop: the drifting gradient, drawn at a quarter of the frame size and scaled up. The gradient is
    /// smooth, so it looks the same, and drawing it costs a sixteenth.
    /// </summary>
    /// <param name="width">The frame width.</param>
    /// <param name="height">The frame height.</param>
    /// <param name="seconds">How long it runs, or <c>null</c> for as long as the output runs.</param>
    /// <returns>The lavfi source description.</returns>
    internal static string BackdropSource(int width, int height, double? seconds)
        => "gradients=s=" + Math.Max(16, width / 4).ToString(CultureInfo.InvariantCulture) + "x" + Math.Max(16, height / 4).ToString(CultureInfo.InvariantCulture)
            + ":" + BackdropColorSpec + ":r=" + StreamArguments.OutputFps.ToString(CultureInfo.InvariantCulture)
            + (seconds is { } value ? ":d=" + F(value) : string.Empty)
            + ",scale=" + width.ToString(CultureInfo.InvariantCulture) + ":" + height.ToString(CultureInfo.InvariantCulture) + ":flags=bicubic";

    /// <summary>
    /// The input arguments that read an image (a channel logo, or a Next up card's artwork) strictly as an image
    /// (never with a demuxer ffmpeg picks from the file's content), or <c>null</c> when the file is missing or its own
    /// bytes do not say it is a PNG, JPEG, WebP or GIF. A still image is read once, for the caller to hold (see
    /// <see cref="Held"/>); a GIF, which may be animated, loops through its own demuxer for
    /// <paramref name="seconds"/>.
    /// </summary>
    /// <param name="logoPath">The image file, or <c>null</c>.</param>
    /// <param name="seconds">How long an animated image runs, or <c>null</c> to leave it to the output's length.</param>
    /// <returns>The arguments and whether the image is still (to be held), or <c>null</c>.</returns>
    internal static (List<string> Args, bool Still)? LogoInput(string? logoPath, double? seconds)
    {
        var type = !string.IsNullOrEmpty(logoPath) && File.Exists(logoPath) ? ImageTypeOf(logoPath) : null;
        if (type is null)
        {
            return null;
        }

        if (type == "image/gif")
        {
            var length = seconds is { } value ? new List<string> { "-t", F(value) } : new List<string>();
            return (["-f", "gif", "-stream_loop", "-1", .. length, "-i", logoPath!], false);
        }

        // A single file, never an image sequence: a "%" in its path is part of the name.
        return (["-f", "image2", "-pattern_type", "none", "-i", logoPath!], true);
    }

    // Renders the card's visual as a plain 8-bit progressive video at the channel's frame size and rate with the
    // soft chord the Next up card also plays. Any codec would do here since the next pass re-encodes it; x264 is
    // universally present. Inputs: the logo (when present), the gradient backdrop, the four strips, the mask, and
    // the chord.
    internal static List<string> BuildSourceArguments(string? logoPath, LineStrips strips, string output)
        => BuildSourceArguments(logoPath, strips, output, FontLocator.Find());

    internal static List<string> BuildSourceArguments(string? logoPath, LineStrips strips, string output, string? fontPath)
        => BuildSourceArguments(logoPath, strips, output, fontPath, null);

    /// <summary>
    /// The card's visual (see the overload above), with the "Starting in" countdown to the channel's content in the
    /// bottom right and the progress bar along the bottom when <paramref name="countdown"/> is given: the same
    /// placement, fonts, count and bar as a Next up card's, each text read from a file.
    /// </summary>
    /// <param name="logoPath">The channel logo, or <c>null</c>.</param>
    /// <param name="strips">The rendered strips and mask.</param>
    /// <param name="output">The video to write.</param>
    /// <param name="fontPath">The caption's font, or <c>null</c> to leave the caption out.</param>
    /// <param name="countdown">The countdown's label and number (see <see cref="BumperLayout.Countdown"/>) with the files holding their text, or <c>null</c> for none.</param>
    /// <returns>The arguments.</returns>
    /// <param name="scene">A style's scene clip and how far to dim it, drawn in place of the backdrop and lines, or <c>null</c>.</param>
    internal static List<string> BuildSourceArguments(string? logoPath, LineStrips strips, string output, string? fontPath, (PlacedText Label, PlacedText Number, string LabelFile, string NumberFile)? countdown, (string Clip, double Dim)? scene = null)
    {
        var width = strips.Width;
        var height = strips.Height;
        var w = width.ToString(CultureInfo.InvariantCulture);
        var h = height.ToString(CultureInfo.InvariantCulture);
        var fps = StreamArguments.OutputFps.ToString(CultureInfo.InvariantCulture);
        var size = w + "x" + h;
        var seconds = IntroSeconds.ToString(CultureInfo.InvariantCulture);
        var fadeOutAt = (IntroSeconds - FadeOutSeconds).ToString(CultureInfo.InvariantCulture);

        // Only a file whose own bytes say it is a PNG, JPEG, WebP or GIF is drawn: it is read with that image
        // format named outright (below), never one ffmpeg would pick from the file's content.
        var logoInput = LogoInput(logoPath, null);
        var hasLogo = logoInput is not null;
        var args = new List<string> { "-hide_banner", "-loglevel", "error", "-y" };
        var next = 0;
        var held = string.Empty;
        var logoPad = string.Empty;
        if (logoInput is { } logoRead)
        {
            args.AddRange(logoRead.Args);
            var logo = next++;
            if (logoRead.Still)
            {
                held += Held(logo, "logoimg", null);
                logoPad = "[logoimg]";
            }
            else
            {
                logoPad = "[" + logo.ToString(CultureInfo.InvariantCulture) + ":v]";
            }
        }

        string background;
        if (scene is { } styled)
        {
            // A style's scene, already the card's length and frame size, dimmed so the logo and countdown read.
            args.AddRange(["-i", styled.Clip]);
            background = "[" + (next++).ToString(CultureInfo.InvariantCulture) + ":v]" + BumperArguments.FromBt709 + ",format=rgba,drawbox=x=0:y=0:w=iw:h=ih:t=fill:color=black@" + F(styled.Dim) + "[bg2];";
        }
        else
        {
            args.AddRange(["-f", "lavfi", "-i", BackdropSource(width, height, null)]);
            var backdrop = "[" + (next++).ToString(CultureInfo.InvariantCulture) + ":v]";
            var stripInputs = new string[Lines.Length];
            for (var i = 0; i < Lines.Length; i++)
            {
                args.AddRange(["-i", strips.Strips[i]]);
                held += Held(next++, "strip" + i.ToString(CultureInfo.InvariantCulture), null);
                stripInputs[i] = "[strip" + i.ToString(CultureInfo.InvariantCulture) + "]";
            }

            args.AddRange(["-i", strips.Mask]);
            held += Held(next++, "mask", null);
            background = LinesFilter(strips, backdrop, stripInputs, "[mask]", lineOpacity: 1.0, output: "bg2");
        }

        args.AddRange(["-f", "lavfi", "-i", BumperArguments.ChordSource(IntroSeconds)]);
        var audio = next++;

        var filter = held + background;

        if (hasLogo)
        {
            // The logo in the header every card shares (see BumperLayout.Header), fading in. The caption sits on the
            // same line, vertically centred on the logo's frame: the logo layer is widened to the right by a text
            // budget so the caption is drawn onto it (its x measured back from that budget, which is how the logo's
            // own width, unknown until ffmpeg scales it, is found) and the two fade in as one.
            var header = BumperLayout.Header(height / 720.0);
            var logoHeight = header.LogoHeight;
            var gutter = header.Gutter;
            var border = header.Border;
            var caption = string.Empty;
            if (!string.IsNullOrEmpty(fontPath) && File.Exists(fontPath))
            {
                var budget = width / 2;
                var gap = header.CaptionGap;
                var fontSize = header.CaptionSize;
                caption = "pad=iw+" + budget.ToString(CultureInfo.InvariantCulture) + ":ih:0:0:color=#00000000,"
                    + "drawtext=fontfile=" + StreamArguments.QuoteFilterValue(fontPath) + ":text='" + CaptionText + "':fontcolor=white@0.9:fontsize=" + fontSize.ToString(CultureInfo.InvariantCulture)
                    + ":x=w-" + budget.ToString(CultureInfo.InvariantCulture) + "+" + gap.ToString(CultureInfo.InvariantCulture) + ":y=(h-th)/2-(descent/2),";
            }

            filter += logoPad + "format=rgba,scale=-2:" + logoHeight.ToString(CultureInfo.InvariantCulture) + ":flags=lanczos,"
                + "pad=iw+" + (2 * gutter).ToString(CultureInfo.InvariantCulture) + ":ih+" + (2 * gutter).ToString(CultureInfo.InvariantCulture) + ":" + gutter.ToString(CultureInfo.InvariantCulture) + ":" + gutter.ToString(CultureInfo.InvariantCulture) + ":color=#00000000,"
                + "pad=iw+" + (2 * border).ToString(CultureInfo.InvariantCulture) + ":ih+" + (2 * border).ToString(CultureInfo.InvariantCulture) + ":" + border.ToString(CultureInfo.InvariantCulture) + ":" + border.ToString(CultureInfo.InvariantCulture) + ":color=white@" + F(BumperArguments.FrameOpacity) + ","
                + caption
                + "fade=t=in:st=" + LogoFadeInAt.ToString(CultureInfo.InvariantCulture) + ":d=" + LogoFadeInSeconds.ToString(CultureInfo.InvariantCulture) + ":alpha=1[logo];"
                + "[bg2][logo]overlay=x=" + header.Margin.ToString(CultureInfo.InvariantCulture) + ":y=" + header.Margin.ToString(CultureInfo.InvariantCulture) + ":format=auto[bg3];";
        }
        else
        {
            filter += "[bg2]null[bg3];";
        }

        if (countdown is { } count)
        {
            filter += "[bg3]" + Countdown(count.Label, count.LabelFile, expand: false, x: count.Label.X.ToString(CultureInfo.InvariantCulture))
                + "," + Countdown(BumperArguments.CountdownNumber(count.Number, IntroSeconds), count.NumberFile, expand: true, x: count.Number.X.ToString(CultureInfo.InvariantCulture) + "-tw")
                + "[bg3t];";

            // The progress bar under the countdown, as on the Next up card.
            var barHeight = BumperLayout.BarHeightFor(height);
            filter += BumperArguments.BarSource(width, barHeight, IntroSeconds) + "[bar];"
                + "[bg3t][bar]overlay=x=" + BumperArguments.BarX(IntroSeconds) + ":y=" + (height - barHeight).ToString(CultureInfo.InvariantCulture) + ":format=auto[bg3c];";
        }
        else
        {
            filter += "[bg3]null[bg3c];";
        }

        // A whisper of temporal noise keeps the channel encoder from banding the dark gradient into blotches.
        filter += "[bg3c]noise=alls=3:allf=t+u,fade=t=out:st=" + fadeOutAt + ":d=" + FadeOutSeconds.ToString(CultureInfo.InvariantCulture) + ",format=yuv420p[v]";

        filter += ";[" + audio.ToString(CultureInfo.InvariantCulture) + ":a]" + BumperArguments.ChordFilter + "[a]";
        args.AddRange(["-filter_complex", filter, "-map", "[v]", "-map", "[a]"]);
        args.AddRange([
            "-t", seconds,
            "-c:v", "libx264", "-preset", "veryfast", "-crf", "16", "-pix_fmt", "yuv420p", "-g", (StreamArguments.OutputFps * StreamArguments.SegmentSeconds).ToString(CultureInfo.InvariantCulture),
            "-c:a", "aac", "-b:a", "128k", "-ar", "48000", "-ac", "2",
            "-movflags", "+faststart",
            output
        ]);
        return args;
    }

    /// <summary>A line's spatial frequency and angular speed, for the strip geometry.</summary>
    /// <param name="index">The line index.</param>
    /// <returns>Wavelengths per frame width, and radians per second.</returns>
    internal static (double Frequency, double Speed) LineMotion(int index) => (Lines[index].Frequency, Lines[index].Speed);

    private static string F(double value) => value.ToString("0.####", CultureInfo.InvariantCulture);

    /// <summary>
    /// The true end of a rendered card on its own timeline: the latest packet end over both streams (the last
    /// picture's timestamp plus a frame, or the last sound's plus its frame), read off the MPEG-TS packet headers in
    /// process. The first real producer chains its timeline from here; chaining from the nominal length instead
    /// overlaps the last audio frame.
    /// </summary>
    /// <param name="file">The rendered card.</param>
    /// <returns>The end in seconds, or <c>null</c> when the file holds no timestamps.</returns>
    internal static double? ScanEndSeconds(string file)
    {
        var scanner = new TsEndScanner();
        using (var stream = File.OpenRead(file))
        {
            var buffer = new byte[188 * 1024];
            int read;
            while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
            {
                scanner.Feed(buffer.AsSpan(0, read));
            }
        }

        var video = scanner.MaxVideoPts is { } picture ? picture + (1.0 / StreamArguments.OutputFps) : (double?)null;
        var audio = scanner.LastAudioPts is { } sound && scanner.AudioFrameSeconds is { } frame ? sound + frame : (double?)null;
        var end = Math.Max(video ?? -1, audio ?? -1);
        return end > 0 ? end : null;
    }

    private static async Task<(int Exit, string Error)> RunAsync(string ffmpeg, IReadOnlyList<string> args, CancellationToken cancellationToken)
    {
        var (exit, _, error) = await RunProcessAsync(ffmpeg, args, captureOutput: false, RenderPassTimeout, background: true, cancellationToken).ConfigureAwait(false);
        return (exit, error);
    }

    /// <summary>
    /// Runs a child process to completion, bounded by a timeout. A render runs under the one-at-a-time render
    /// gate, so an ffmpeg that hangs (a wedged hardware encoder, a stalled filesystem) would otherwise
    /// hold the gate forever and no card would ever render again until a restart. On timeout or cancellation the
    /// whole process tree is killed. A timeout reports failure, and a cancellation throws.
    /// </summary>
    /// <param name="fileName">The executable.</param>
    /// <param name="args">Its arguments.</param>
    /// <param name="captureOutput">Whether to capture standard output (otherwise it is left to the parent).</param>
    /// <param name="timeout">How long the process may run.</param>
    /// <param name="background">Whether the process runs at idle CPU priority: a render nobody is waiting on yields
    /// the CPU to every live encode, so preparing cards and bumpers can never make a channel stutter.</param>
    /// <param name="cancellationToken">Ends the run, such as when the plugin stops or its task is cancelled.</param>
    /// <returns>The exit code (<c>-1</c> when it timed out), the captured output, and standard error.</returns>
    internal static async Task<(int Exit, string Output, string Error)> RunProcessAsync(string fileName, IReadOnlyList<string> args, bool captureOutput, TimeSpan timeout, bool background = false, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var startInfo = new ProcessStartInfo
        {
            FileName = fileName,
            RedirectStandardOutput = captureOutput,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        foreach (var arg in args)
        {
            startInfo.ArgumentList.Add(arg);
        }

        using var process = new Process { StartInfo = startInfo };
        process.Start();
        if (background)
        {
            try
            {
                process.PriorityClass = ProcessPriorityClass.Idle;
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or PlatformNotSupportedException)
            {
                // It exited already, or the platform will not lower it: it still runs, just at normal priority.
            }
        }

        // Both pipes drain from the start so a chatty process can never block on a full pipe.
        var stderr = process.StandardError.ReadToEndAsync(CancellationToken.None);
        var stdout = captureOutput ? process.StandardOutput.ReadToEndAsync(CancellationToken.None) : Task.FromResult(string.Empty);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(timeout);
        try
        {
            await process.WaitForExitAsync(deadline.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException)
            {
                // It exited between the timeout and the kill.
            }

            // Reap it (killing closes its pipes, so the drains finish too), but only briefly: a process stuck in
            // uninterruptible IO cannot die until the IO returns, and waiting on it unbounded would hold the render
            // gate exactly as the hang did. The pipes are then left to close on their own.
            var drained = Task.WhenAll(process.WaitForExitAsync(CancellationToken.None), stderr, stdout);
            var finished = await Task.WhenAny(drained, Task.Delay(ReapTimeout, CancellationToken.None)).ConfigureAwait(false) == drained;
            cancellationToken.ThrowIfCancellationRequested();
            var partial = stderr.IsCompletedSuccessfully ? await stderr.ConfigureAwait(false) : string.Empty;
            var note = finished ? "killed" : "killed, but had not exited " + ReapTimeout.TotalSeconds.ToString("0", CultureInfo.InvariantCulture) + "s later";
            return (-1, string.Empty, "timed out after " + timeout.TotalSeconds.ToString("0", CultureInfo.InvariantCulture) + "s and was " + note + ". " + partial);
        }

        return (process.ExitCode, await stdout.ConfigureAwait(false), await stderr.ConfigureAwait(false));
    }

    // The channel output profile the card must match, keyed so any change (size, bitrate, codec, the concrete
    // encoder or its arguments) invalidates the cache.
    private (string Key, int Width, int Bitrate, VideoEncoderProfile Video, string AudioEncoder, int AudioBitrate) CurrentProfile()
    {
        var (width, bitrate, videoCodec, audioCodec) = Plugin.Instance?.ReadConfiguration(c =>
            (c.TranscodeWidth, c.TranscodeVideoBitrateKbps, c.VideoCodec, c.AudioCodec))
            ?? (1280, 4000, VideoCodec.H264, AudioCodec.Aac);
        var video = _encoders.ResolveVideo(videoCodec, allowHardware: true);
        var (audioEncoder, audioBitrate) = EncoderResolver.ResolveAudio(audioCodec);
        var key = Hash(string.Join(
            '|',
            "i" + Revision.ToString(CultureInfo.InvariantCulture),
            width.ToString(CultureInfo.InvariantCulture),
            bitrate.ToString(CultureInfo.InvariantCulture),
            ((int)videoCodec).ToString(CultureInfo.InvariantCulture),
            ((int)audioCodec).ToString(CultureInfo.InvariantCulture),
            video.Name,
            video.PixelStage,
            string.Join(' ', video.ExtraEncoderArgs),
            string.Join(' ', video.InitArgs),
            video.Preset));
        return (key, width, bitrate, video, audioEncoder, audioBitrate);
    }

    /// <summary>The channel's frame size for an output width: 16:9, the height rounded up to even.</summary>
    /// <param name="width">The output width.</param>
    /// <returns>The frame size.</returns>
    internal static (int Width, int Height) FrameSize(int width)
    {
        var height = (int)Math.Round(width * 9.0 / 16.0);
        if (height % 2 != 0)
        {
            height++;
        }

        return (width, height);
    }

    /// <summary>A stamp that changes whenever the logo file does (its path, write time and size), or <c>none</c>.</summary>
    /// <param name="logoPath">The logo file, or <c>null</c>.</param>
    /// <returns>The stamp.</returns>
    internal static string LogoStamp(string? logoPath)
    {
        if (string.IsNullOrEmpty(logoPath))
        {
            return "none";
        }

        try
        {
            var info = new FileInfo(logoPath);
            return info.Exists
                ? string.Join('|', logoPath, info.LastWriteTimeUtc.Ticks.ToString(CultureInfo.InvariantCulture), info.Length.ToString(CultureInfo.InvariantCulture))
                : "none";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return "none";
        }
    }

    private string TsPath(int number) => Path.Combine(_root, number.ToString(CultureInfo.InvariantCulture) + ".ts");

    private string SidecarPath(int number) => Path.Combine(_root, number.ToString(CultureInfo.InvariantCulture) + ".json");

    private Sidecar? ReadSidecar(int number)
    {
        var path = SidecarPath(number);
        if (!File.Exists(path))
        {
            return null;
        }

        return JsonSerializer.Deserialize<Sidecar>(File.ReadAllText(path));
    }

    private void TryDelete(string path)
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
            _logger.LogDebug(ex, "Live Channels: could not delete {Path}", path);
        }
    }

    /// <summary>
    /// Deletes every cached card and its sidecar, so the next generation renders them all afresh. A render in flight
    /// finishes and writes its card as usual.
    /// </summary>
    public void ClearCache()
    {
        try
        {
            if (!Directory.Exists(_root))
            {
                return;
            }

            foreach (var file in Directory.EnumerateFiles(_root))
            {
                TryDelete(file);
            }

            _logger.LogInformation("Live Channels: cleared the cached tune-in cards");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Live Channels: could not clear the cached tune-in cards");
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _shutdown.Cancel();
        _shutdown.Dispose();
        _renderGate.Dispose();
    }

    private static string Hash(string value)
    {
        unchecked
        {
            var hash = 2166136261u;
            foreach (var c in value)
            {
                hash = (hash ^ (byte)c) * 16777619u;
            }

            return hash.ToString("x8", CultureInfo.InvariantCulture);
        }
    }

    // What the cache knows about a rendered card: which output profile and logo it was rendered for (so it can be
    // judged stale), and where its timeline really ends.
    private sealed record Sidecar(int Revision, string Profile, string LogoStamp, double DurationSeconds, double EndSeconds, string LookStamp = "");
}

/// <summary>
/// A cached tune-in card ready to be played.
/// </summary>
/// <param name="Path">The MPEG-TS file holding the card.</param>
/// <param name="Duration">The card's nominal length.</param>
/// <param name="EndSeconds">The card's true end on its own timeline (the latest packet end across both streams), which the first real producer chains from.</param>
public sealed record CachedIntro(string Path, TimeSpan Duration, double EndSeconds);

/// <summary>One of the card's lines: a sine wave described relative to the frame.</summary>
/// <param name="Baseline">Vertical centre as a fraction of the frame height.</param>
/// <param name="Amplitude">Swing as a fraction of the frame height.</param>
/// <param name="Frequency">How many wavelengths span the frame width.</param>
/// <param name="Speed">Angular speed in radians per second.</param>
/// <param name="Phase">Phase offset in radians.</param>
/// <param name="Direction">Travel direction, 1 or -1.</param>
internal sealed record LineSpec(double Baseline, double Amplitude, double Frequency, double Speed, double Phase, int Direction);

/// <summary>
/// The static strips a card's lines are cut from, and where they live on disk during a render.
/// </summary>
internal sealed class LineStrips
{
    /// <summary>
    /// Initializes a new instance of the <see cref="LineStrips"/> class.
    /// </summary>
    /// <param name="prefix">Path prefix (directory plus a per-render token) the strip files are named under.</param>
    /// <param name="width">The frame width.</param>
    /// <param name="height">The frame height.</param>
    public LineStrips(string prefix, int width, int height)
    {
        Width = width;
        Height = height;
        var lines = IntroService.LineCount;
        Strips = new string[lines];
        Periods = new int[lines];
        PixelsPerSecond = new double[lines];
        for (var i = 0; i < lines; i++)
        {
            Strips[i] = prefix + ".line" + i.ToString(CultureInfo.InvariantCulture) + ".png";
            var (frequency, speed) = IntroService.LineMotion(i);

            // One period in whole pixels (so the strip tiles seamlessly), and the scroll speed that reproduces the
            // wave's angular speed: a phase advance of w radians per second is w/(2pi) periods per second.
            Periods[i] = Math.Max(2, (int)Math.Round(width / frequency));
            PixelsPerSecond[i] = Periods[i] * speed / (2 * Math.PI);
        }

        Mask = prefix + ".mask.png";
        MaskWidth = (2 * width) + IntroService.DrawInEdge;
    }

    /// <summary>Gets the frame width.</summary>
    public int Width { get; }

    /// <summary>Gets the frame height.</summary>
    public int Height { get; }

    /// <summary>Gets the strip file per line.</summary>
    public string[] Strips { get; }

    /// <summary>Gets each line's period in pixels.</summary>
    public int[] Periods { get; }

    /// <summary>Gets each line's scroll speed in pixels per second.</summary>
    public double[] PixelsPerSecond { get; }

    /// <summary>Gets the draw-in mask file.</summary>
    public string Mask { get; }

    /// <summary>Gets the mask strip's width: two frames plus the soft edge.</summary>
    public int MaskWidth { get; }

    /// <summary>Gets every file a render writes.</summary>
    public IEnumerable<string> Files => Strips.Concat([Mask]);

    /// <summary>Whether every strip and the mask exist on disk.</summary>
    /// <returns>True when all were rendered.</returns>
    public bool AllExist() => Files.All(File.Exists);
}
