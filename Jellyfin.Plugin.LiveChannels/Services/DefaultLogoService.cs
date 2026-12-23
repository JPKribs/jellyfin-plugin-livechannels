using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.LiveChannels.Models;
using Jellyfin.Plugin.LiveChannels.Utilities;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.MediaEncoding;
using Microsoft.Extensions.Logging;
using Siphonophore.Stolon;

namespace Jellyfin.Plugin.LiveChannels.Services;

/// <summary>
/// Generates a fallback channel logo when a channel has no uploaded image: a 1080x1080 square in a colour
/// derived deterministically from the channel name, with either the channel number or a Material Icons symbol
/// centred and, optionally, the channel name along the bottom. Rendered with ffmpeg once for everyone asking at the
/// same time, and cached in memory.
/// </summary>
public class DefaultLogoService
{
    private const int Size = 1080;

    // The most logos kept in memory. Past it, the one rendered longest ago is dropped and drawn again when asked for.
    internal const int MaxCachedLogos = 500;

    // Maximum characters per title line; a line wider than this is wrapped, abbreviated, or dropped.
    private const int TitleMaxCharsPerLine = 15;

    // How long a logo is kept, so those of renamed and deleted channels do not stay until the server restarts.
    private static readonly TimeSpan CacheLifetime = TimeSpan.FromDays(7);

    private static readonly char[] TitleSeparators = { ' ', '\t', '-', '_', '.', ':', '/' };

    // How long the one-frame logo render may run before it is treated as hung and killed.
    private static readonly TimeSpan GenerateTimeout = TimeSpan.FromSeconds(30);

    // The embedded Material Icons font and its name-to-codepoint map are loaded once, process-wide.
    private static readonly object IconLock = new();
    private static string? _iconFontPath;
    private static Dictionary<string, int>? _iconCodepoints;

    private readonly IMediaEncoder _encoder;
    private readonly ILogger<DefaultLogoService> _logger;
    private readonly string _assetsDir;
    private readonly ExpiringMap<string, byte[]> _cache = new(MaxCachedLogos, CacheLifetime, comparer: StringComparer.Ordinal);
    private readonly SingleFlight<string, byte[]?> _rendering = new(StringComparer.Ordinal);

    /// <summary>
    /// Initializes a new instance of the <see cref="DefaultLogoService"/> class.
    /// </summary>
    /// <param name="encoder">The media encoder, used to locate ffmpeg.</param>
    /// <param name="appPaths">The application paths; the extracted icon font lives in the assets folder of the plugin's stream root.</param>
    /// <param name="logger">The logger.</param>
    public DefaultLogoService(IMediaEncoder encoder, IApplicationPaths appPaths, ILogger<DefaultLogoService> logger)
    {
        ArgumentNullException.ThrowIfNull(appPaths);
        _encoder = encoder;
        _logger = logger;

        // The plugin's own assets folder in its stream root, not the shared system temp: a fixed path in a
        // world-writable temp dir can be pre-created or swapped by another local user before ffmpeg parses it as a font.
        _assetsDir = PluginPaths.AssetsDir(appPaths);
    }

    /// <summary>
    /// Returns the PNG bytes of the generated logo for a channel, or <c>null</c> when it cannot be produced.
    /// </summary>
    /// <param name="number">The channel number, drawn in the centre for the number style.</param>
    /// <param name="name">The channel name, hashed to pick the colour and (optionally) drawn along the bottom.</param>
    /// <param name="style">Whether the centre shows the number or a Material Icons symbol.</param>
    /// <param name="symbol">The Material Icons name drawn for the symbol style (e.g. <c>arrow_back</c>).</param>
    /// <param name="showName">Whether the channel name is drawn along the bottom.</param>
    /// <param name="cancellationToken">A cancellation token.</param>
    /// <returns>The PNG bytes, or <c>null</c>.</returns>
    public async Task<byte[]?> GetAsync(int number, string name, LogoStyle style, string symbol, bool showName, CancellationToken cancellationToken)
    {
        name ??= string.Empty;
        symbol ??= string.Empty;
        var key = string.Join('|', number.ToString(CultureInfo.InvariantCulture), name, (int)style, symbol, showName ? "1" : "0");
        if (_cache.TryGet(key, out var cached))
        {
            return cached;
        }

        return await _rendering.RunAsync(
            key,
            async token =>
            {
                var bytes = await GenerateAsync(number, name, style, symbol, showName, token).ConfigureAwait(false);
                if (bytes is not { Length: > 0 })
                {
                    return null;
                }

                _cache.Set(key, bytes);
                return bytes;
            },
            cancellationToken).ConfigureAwait(false);
    }

    private async Task<byte[]?> GenerateAsync(int number, string name, LogoStyle style, string symbol, bool showName, CancellationToken cancellationToken)
    {
        var ffmpeg = _encoder.EncoderPath;
        if (string.IsNullOrEmpty(ffmpeg))
        {
            return null;
        }

        var (background, text) = ColorsFor(name);
        var fc = "0x" + text;
        var textFont = FontLocator.Find();

        var args = new List<string>
        {
            "-hide_banner", "-loglevel", "error",
            "-f", "lavfi",
            "-i", "color=c=0x" + background + ":s=" + Size + "x" + Size
        };

        var filters = new List<string>();

        // Centre: a Material Symbols glyph when chosen and resolvable, otherwise the channel number. Symbols
        // read a touch small at the number's size, so draw them about 10% larger.
        var (centreFont, centreText, isSymbol) = ResolveCentre(number, style, symbol, textFont);
        if (centreFont is not null && centreText.Length > 0)
        {
            var centreSize = (isSymbol ? Size * 11 / 25 : Size * 2 / 5).ToString(CultureInfo.InvariantCulture);
            filters.Add(DrawText(centreFont, centreText) + ":fontcolor=" + fc + ":fontsize=" + centreSize + ":x=(w-tw)/2:y=(h-th)/2");
        }

        // Name along the bottom, on one or two lines (or dropped) so it never overflows.
        if (showName && textFont is not null)
        {
            var lines = FitTitleLines(name);
            var titleSize = (Size / 13).ToString(CultureInfo.InvariantCulture);
            var bottom = Size / 11;
            var lineHeight = Size * 7 / 90;
            for (var i = 0; i < lines.Length; i++)
            {
                // Stack upward from the bottom line so two rows sit just above the lower edge.
                var offset = bottom + ((lines.Length - 1 - i) * lineHeight);
                filters.Add(DrawText(textFont, lines[i]) + ":fontcolor=" + fc + ":fontsize=" + titleSize + ":x=(w-tw)/2:y=h-th-"
                    + offset.ToString(CultureInfo.InvariantCulture));
            }
        }

        if (filters.Count > 0)
        {
            args.Add("-vf");
            args.Add(string.Join(',', filters));
        }

        args.Add("-frames:v");
        args.Add("1");
        args.Add("-f");
        args.Add("image2");
        args.Add("-c:v");
        args.Add("png");
        args.Add("pipe:1");

        var startInfo = new ProcessStartInfo
        {
            FileName = ffmpeg,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        foreach (var arg in args)
        {
            startInfo.ArgumentList.Add(arg);
        }

        using var process = new Process { StartInfo = startInfo };
        try
        {
            process.Start();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not start ffmpeg to generate a default logo for channel {Number}", number);
            return null;
        }

        // Drain stderr concurrently with stdout from the moment the process starts: reading it only after
        // stdout ends deadlocks if ffmpeg ever fills the stderr pipe while the image is still being written
        // (it blocks on the stderr write, so stdout never reaches end of file).
        var stderrTask = ReadQuietlyAsync(process.StandardError);

        // A single synthesised frame takes well under a second; an ffmpeg still running after the deadline is hung,
        // and is killed below like a cancelled one, so a caller (the guide refresh) is never held by it.
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(GenerateTimeout);
        using var buffer = new MemoryStream();
        try
        {
            await process.StandardOutput.BaseStream.CopyToAsync(buffer, deadline.Token).ConfigureAwait(false);
            await process.WaitForExitAsync(deadline.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            if (!cancellationToken.IsCancellationRequested)
            {
                _logger.LogWarning("ffmpeg did not finish the default logo for channel {Number} within {Seconds}s; killed it", number, GenerateTimeout.TotalSeconds);
            }

            return null;
        }
        finally
        {
            // Ensure ffmpeg never lingers if the request was cancelled mid-generation.
            try
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                    // Reap the killed process so it doesn't linger (briefly) as a zombie on Unix. The logo ffmpeg
                    // synthesises an image (no media-file input), so a SIGKILL'd one exits at once.
                    await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
                }
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Could not kill the default-logo ffmpeg process");
            }
        }

        if (buffer.Length == 0)
        {
            // The process has exited or been killed, which closed its stderr pipe, so the drain completes.
            var stderr = await stderrTask.ConfigureAwait(false);
            _logger.LogWarning("ffmpeg produced no default logo for channel {Number}: {Error}", number, stderr.Trim());
            return null;
        }

        // The drain always finishes once the process is gone; awaiting it keeps its failure (if any) observed.
        await stderrTask.ConfigureAwait(false);
        return buffer.ToArray();
    }

    // Reads a pipe to end, quietly: the content is diagnostics, so a broken pipe on kill is not an error.
    private static async Task<string> ReadQuietlyAsync(StreamReader reader)
    {
        try
        {
            return await reader.ReadToEndAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (IOException)
        {
            return string.Empty;
        }
        catch (ObjectDisposedException)
        {
            return string.Empty;
        }
    }

    // The font and text drawn in the centre: the Material Icons glyph for a known symbol name, otherwise the
    // channel number in the regular font (also the fallback for an unknown symbol or a missing icon font).
    private (string? Font, string Text, bool IsSymbol) ResolveCentre(int number, LogoStyle style, string symbol, string? textFont)
    {
        if (style == LogoStyle.Symbol && !string.IsNullOrWhiteSpace(symbol)
            && GetIconCodepoints(_logger).TryGetValue(symbol.Trim(), out var codepoint))
        {
            var iconFont = GetMaterialIconFontPath(_logger, _assetsDir);
            if (iconFont is not null)
            {
                return (iconFont, char.ConvertFromUtf32(codepoint), true);
            }
        }

        return (textFont, number.ToString(CultureInfo.InvariantCulture), false);
    }

    // Extracts the embedded Material Icons font (once per process) into the plugin's assets folder so ffmpeg's
    // drawtext can read it by path. Rewritten rather than trusted when present, so a stale or tampered file
    // from an earlier run is never handed to the font parser.
    private static string? GetMaterialIconFontPath(ILogger logger, string assetsDir)
    {
        lock (IconLock)
        {
            if (_iconFontPath is not null && File.Exists(_iconFontPath))
            {
                return _iconFontPath;
            }

            try
            {
                var assembly = typeof(DefaultLogoService).Assembly;
                var resource = assembly.GetManifestResourceNames().FirstOrDefault(n => n.EndsWith("MaterialSymbolsOutlined.ttf", StringComparison.Ordinal));
                if (resource is null)
                {
                    return null;
                }

                using var stream = assembly.GetManifestResourceStream(resource);
                if (stream is null)
                {
                    return null;
                }

                Directory.CreateDirectory(assetsDir);
                var path = Path.Combine(assetsDir, "MaterialSymbolsOutlined.ttf");
                using (var file = new FileStream(path, FileMode.Create, FileAccess.Write))
                {
                    stream.CopyTo(file);
                }

                _iconFontPath = path;
                return path;
            }
            catch (Exception ex)
            {
                logger.LogDebug(ex, "Could not extract the Material Icons font");
                return null;
            }
        }
    }

    // Parses the embedded "name hexcode" codepoints list into a name-to-codepoint map (once).
    private static Dictionary<string, int> GetIconCodepoints(ILogger logger)
    {
        lock (IconLock)
        {
            if (_iconCodepoints is not null)
            {
                return _iconCodepoints;
            }

            var map = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            try
            {
                var assembly = typeof(DefaultLogoService).Assembly;
                var resource = assembly.GetManifestResourceNames().FirstOrDefault(n => n.EndsWith("MaterialSymbolsOutlined.codepoints", StringComparison.Ordinal));
                if (resource is not null)
                {
                    using var stream = assembly.GetManifestResourceStream(resource);
                    if (stream is not null)
                    {
                        using var reader = new StreamReader(stream);
                        string? line;
                        while ((line = reader.ReadLine()) is not null)
                        {
                            var space = line.IndexOf(' ', StringComparison.Ordinal);
                            if (space <= 0)
                            {
                                continue;
                            }

                            var iconName = line[..space];
                            var hex = line[(space + 1)..].Trim();
                            if (int.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var codepoint))
                            {
                                map[iconName] = codepoint;
                            }
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                logger.LogDebug(ex, "Could not read the Material Icons codepoints");
            }

            _iconCodepoints = map;
            return map;
        }
    }

    // Fits the channel title for the bottom strip: one line if it fits, otherwise two wrapped rows, otherwise
    // an initials abbreviation, otherwise nothing. Internal for unit testing.
    internal static string[] FitTitleLines(string name)
    {
        var title = (name ?? string.Empty).Trim().ToUpperInvariant();
        if (title.Length == 0)
        {
            return Array.Empty<string>();
        }

        if (title.Length <= TitleMaxCharsPerLine)
        {
            return new[] { title };
        }

        var words = title.Split(TitleSeparators, StringSplitOptions.RemoveEmptyEntries);
        if (words.Length >= 2)
        {
            // Two rows: greedily fill the first line, the remainder goes on the second.
            var line1 = string.Empty;
            var index = 0;
            while (index < words.Length)
            {
                var candidate = line1.Length == 0 ? words[index] : line1 + " " + words[index];
                if (candidate.Length <= TitleMaxCharsPerLine)
                {
                    line1 = candidate;
                    index++;
                }
                else
                {
                    break;
                }
            }

            if (line1.Length > 0 && index < words.Length)
            {
                var line2 = string.Join(" ", words, index, words.Length - index);
                if (line2.Length <= TitleMaxCharsPerLine)
                {
                    return new[] { line1, line2 };
                }
            }

            // Initials abbreviation.
            var acronym = string.Empty;
            foreach (var word in words)
            {
                acronym += char.ToUpperInvariant(word[0]);
            }

            if (acronym.Length is >= 2 and <= TitleMaxCharsPerLine)
            {
                return new[] { acronym };
            }
        }

        return Array.Empty<string>();
    }

    /// <summary>
    /// The start of a drawtext filter: the font file (escaped for the filtergraph, so a Windows drive colon or an
    /// apostrophe in the path cannot break the graph) and the sanitised text. Options follow from the caller.
    /// </summary>
    /// <param name="fontPath">The font file.</param>
    /// <param name="text">The text to draw.</param>
    /// <returns>The <c>drawtext=fontfile=...:text='...'</c> prefix.</returns>
    internal static string DrawText(string fontPath, string text)
        => "drawtext=fontfile=" + StreamArguments.QuoteFilterValue(fontPath) + ":text='" + SanitizeForDrawtext(text) + "'";

    // Removes or neutralises the characters that would break ffmpeg's drawtext text argument.
    private static string SanitizeForDrawtext(string s)
        => s.Replace("\\", string.Empty, StringComparison.Ordinal)
            .Replace("'", string.Empty, StringComparison.Ordinal)
            .Replace("%", string.Empty, StringComparison.Ordinal)
            .Replace(":", " ", StringComparison.Ordinal);

    // Maps the channel name to a stable pastel background and a darker same-hue foreground, matching the
    // client-side preview (defaultLogoDataUrl in livechannels_channels.js) so the box and the guide agree.
    private static (string Background, string Text) ColorsFor(string name)
    {
        var hue = (int)(Fnv1a(name) % 360u);
        return (Hex(HslToRgb(hue, 0.65, 0.82)), Hex(HslToRgb(hue, 0.50, 0.32)));
    }

    private static string Hex((int R, int G, int B) rgb)
        => rgb.R.ToString("X2", CultureInfo.InvariantCulture)
            + rgb.G.ToString("X2", CultureInfo.InvariantCulture)
            + rgb.B.ToString("X2", CultureInfo.InvariantCulture);

    private static uint Fnv1a(string value)
    {
        unchecked
        {
            var hash = 2166136261u;
            foreach (var c in value)
            {
                hash = (hash ^ (byte)c) * 16777619u;
            }

            return hash;
        }
    }

    private static (int R, int G, int B) HslToRgb(double h, double s, double l)
    {
        var c = (1 - Math.Abs((2 * l) - 1)) * s;
        var hp = h / 60.0;
        var x = c * (1 - Math.Abs((hp % 2) - 1));
        var m = l - (c / 2);

        double r1 = 0, g1 = 0, b1 = 0;
        if (hp < 1) { r1 = c; g1 = x; }
        else if (hp < 2) { r1 = x; g1 = c; }
        else if (hp < 3) { g1 = c; b1 = x; }
        else if (hp < 4) { g1 = x; b1 = c; }
        else if (hp < 5) { r1 = x; b1 = c; }
        else { r1 = c; b1 = x; }

        return (
            (int)Math.Round((r1 + m) * 255),
            (int)Math.Round((g1 + m) * 255),
            (int)Math.Round((b1 + m) * 255));
    }
}
