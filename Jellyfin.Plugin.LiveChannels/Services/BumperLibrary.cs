using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Jellyfin.Plugin.LiveChannels.Models;
using MediaBrowser.Controller.MediaEncoding;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.LiveChannels.Services;

/// <summary>
/// A channel's bumper videos as schedule entries: the video at the bumper path, or every video in that folder, each
/// probed once (and again only when the file changes) for its length and formats, so a bumper airs and streams like
/// any scheduled item. Read when the loop is built. A video that could not be read is tried again after
/// <see cref="RetryFailedAfter"/>, so one starved probe on a busy server does not drop it for good.
/// </summary>
public sealed class BumperLibrary
{
    /// <summary>The most videos one bumper folder contributes.</summary>
    internal const int MaxVideos = 500;

    // The file types a bumper may be.
    private static readonly HashSet<string> VideoExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp4", ".m4v", ".mkv", ".mov", ".webm", ".avi", ".ts", ".m2ts", ".mpg", ".mpeg", ".wmv"
    };

    /// <summary>How long a video that could not be read is left out before it is probed again.</summary>
    internal static readonly TimeSpan RetryFailedAfter = TimeSpan.FromMinutes(10);

    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(20);

    // How many videos are probed at once when a folder is first read.
    private const int ProbesAtOnce = 4;

    private readonly IMediaEncoder? _encoder;
    private readonly ILogger<BumperLibrary> _logger;
    private readonly ConcurrentDictionary<string, (Probe? Probe, DateTime At)> _probes = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, byte> _warned = new(StringComparer.Ordinal);

    /// <summary>Initializes a new instance of the <see cref="BumperLibrary"/> class.</summary>
    /// <param name="encoder">Jellyfin's media encoder, for ffprobe.</param>
    /// <param name="logger">The logger.</param>
    public BumperLibrary(IMediaEncoder? encoder, ILogger<BumperLibrary> logger)
    {
        _encoder = encoder;
        _logger = logger;
    }

    /// <summary>
    /// The channel's bumper videos in name order, or none when the channel airs no bumpers. A video that cannot be
    /// read is left out, and a path with no videos is logged once.
    /// </summary>
    /// <param name="channel">The channel.</param>
    /// <returns>The bumpers.</returns>
    public IReadOnlyList<ProgramEntry> PoolFor(Channel channel)
    {
        ArgumentNullException.ThrowIfNull(channel);
        if (channel.BumperPlacement == BumperPlacement.Disabled || string.IsNullOrWhiteSpace(channel.BumperPath))
        {
            return Array.Empty<ProgramEntry>();
        }

        var path = channel.BumperPath.Trim();
        var name = string.IsNullOrWhiteSpace(channel.BumperName) ? Channel.DefaultBumperName : channel.BumperName.Trim();
        IReadOnlyList<string> files;
        try
        {
            files = ListVideos(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            if (_warned.TryAdd(path, 0))
            {
                _logger.LogWarning(ex, "Live Channels: the bumper path {Path} for {Name} could not be read, so it airs no bumpers", path, channel.Name);
            }

            return Array.Empty<ProgramEntry>();
        }

        // Each video is probed on its own worker, a few at a time, and the pool keeps the folder's name order.
        var probes = new Probe?[files.Count];
        Parallel.For(0, files.Count, new ParallelOptions { MaxDegreeOfParallelism = ProbesAtOnce }, i => probes[i] = ProbeOf(files[i]));
        ForgetUnlisted(files);
        var pool = new List<ProgramEntry>();
        for (var i = 0; i < files.Count; i++)
        {
            if (probes[i] is { } probe)
            {
                pool.Add(Entry(files[i], name, probe));
            }
        }

        if (pool.Count == 0)
        {
            if (_warned.TryAdd(path, 0))
            {
                _logger.LogWarning("Live Channels: the bumper path {Path} for {Name} has no videos that can be read, so it airs no bumpers", path, channel.Name);
            }
        }
        else
        {
            _warned.TryRemove(path, out _);
        }

        return pool;
    }

    /// <summary>The video at a path, or the videos in a folder (not its subfolders) in name order, at most <see cref="MaxVideos"/>.</summary>
    /// <param name="path">A video or a folder.</param>
    /// <returns>The videos.</returns>
    internal static IReadOnlyList<string> ListVideos(string path)
    {
        if (File.Exists(path))
        {
            return VideoExtensions.Contains(Path.GetExtension(path)) ? new[] { path } : Array.Empty<string>();
        }

        return Directory.Exists(path)
            ? Directory.EnumerateFiles(path).Where(f => VideoExtensions.Contains(Path.GetExtension(f))).Order(StringComparer.OrdinalIgnoreCase).Take(MaxVideos).ToList()
            : Array.Empty<string>();
    }

    /// <summary>
    /// A bumper's schedule entry, known by its path so the same video is the same entry in every build. The guide
    /// shows the channel's name for bumpers, a dot, and the video's own title, or its file name without the
    /// extension when it has none.
    /// </summary>
    /// <param name="path">The video.</param>
    /// <param name="name">The channel's guide name for bumpers.</param>
    /// <param name="probe">What the video holds.</param>
    /// <returns>The entry.</returns>
    internal static ProgramEntry Entry(string path, string name, Probe probe)
        => new(IdOf(path), TitleOf(path, name, probe), null, probe.Duration.Ticks, path)
        {
            IsBumper = true,
            ItemKind = "Bumper",
            SourceHeight = probe.Height,
            SourceVideoCodec = probe.VideoCodec,
            SourceBitDepth = probe.BitDepth,
            SourcePixelFormat = probe.PixelFormat,
            SourceColorSpace = probe.ColorSpace,
            SourceRotation = ChannelService.NormalizeRotation(probe.Rotation),
            IsHdr = probe.IsHdr,
            IsVideoOnly = !probe.HasAudio,
            DefaultAudioOrdinal = 0,
            SourceAudioCodec = probe.AudioCodec,
            SourceAudioChannels = probe.AudioChannels,
        };

    /// <summary>What the guide calls a bumper: the channel's name for bumpers, a dot, then the video's title.</summary>
    /// <param name="path">The video.</param>
    /// <param name="name">The channel's guide name for bumpers.</param>
    /// <param name="probe">What the video holds.</param>
    /// <returns>The title.</returns>
    internal static string TitleOf(string path, string name, Probe probe)
    {
        var own = string.IsNullOrWhiteSpace(probe.Title) ? Path.GetFileNameWithoutExtension(path) : probe.Title.Trim();
        return string.IsNullOrWhiteSpace(own) ? name : name + " · " + own;
    }

    /// <summary>The id a bumper's entry carries: derived from its path.</summary>
    /// <param name="path">The video.</param>
    /// <returns>The id.</returns>
    internal static Guid IdOf(string path)
        => new(SHA256.HashData(Encoding.UTF8.GetBytes("bumper:" + path)).AsSpan(0, 16));

    /// <summary>Reads what a video holds from ffprobe's JSON, or <c>null</c> when it has no video or no length.</summary>
    /// <param name="json">ffprobe's <c>-show_format -show_streams</c> output.</param>
    /// <returns>The probe, or <c>null</c>.</returns>
    internal static Probe? Parse(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            JsonElement? video = null;
            JsonElement? audio = null;
            if (root.TryGetProperty("streams", out var streams) && streams.ValueKind == JsonValueKind.Array)
            {
                foreach (var stream in streams.EnumerateArray())
                {
                    var type = Text(stream, "codec_type");
                    var attached = stream.TryGetProperty("disposition", out var d) && d.TryGetProperty("attached_pic", out var a) && a.ValueKind == JsonValueKind.Number && a.GetInt32() == 1;
                    if (type == "video" && video is null && !attached)
                    {
                        video = stream;
                    }
                    else if (type == "audio" && audio is null)
                    {
                        audio = stream;
                    }
                }
            }

            var seconds = root.TryGetProperty("format", out var format) ? Number(format, "duration") : null;
            if (video is not { } v || seconds is not > 0)
            {
                return null;
            }

            var transfer = Text(v, "color_transfer");
            var bits = Number(v, "bits_per_raw_sample");
            return new Probe(
                TimeSpan.FromSeconds(seconds.Value),
                (int)(Number(v, "height") ?? 0),
                Text(v, "codec_name"),
                bits is > 0 ? (int)bits.Value : null,
                Text(v, "pix_fmt"),
                Text(v, "color_space"),
                RotationOf(v),
                string.Equals(transfer, "smpte2084", StringComparison.OrdinalIgnoreCase) || string.Equals(transfer, "arib-std-b67", StringComparison.OrdinalIgnoreCase),
                audio is not null,
                audio is { } au ? Text(au, "codec_name") : null,
                audio is { } ac && Number(ac, "channels") is { } ch ? (int)ch : null,
                TagTitle(format));
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private Probe? ProbeOf(string path)
    {
        FileInfo info;
        try
        {
            info = new FileInfo(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }

        var key = string.Join('|', path, info.Length.ToString(CultureInfo.InvariantCulture), info.LastWriteTimeUtc.Ticks.ToString(CultureInfo.InvariantCulture));
        if (_probes.TryGetValue(key, out var known) && (known.Probe is not null || DateTime.UtcNow - known.At < RetryFailedAfter))
        {
            return known.Probe;
        }

        var probe = RunProbe(path);
        _probes[key] = (probe, DateTime.UtcNow);
        return probe;
    }

    // Drops what is remembered about videos that were in a listed folder but are gone or have changed, so the
    // memory follows the folders as they are.
    private void ForgetUnlisted(IReadOnlyList<string> files)
    {
        var listed = new HashSet<string>(files, StringComparer.Ordinal);
        var folders = new HashSet<string>(files.Select(f => Path.GetDirectoryName(f) ?? string.Empty), StringComparer.Ordinal);
        foreach (var key in _probes.Keys)
        {
            var path = key[..key.IndexOf('|', StringComparison.Ordinal)];
            if (folders.Contains(Path.GetDirectoryName(path) ?? string.Empty) && !listed.Contains(path))
            {
                _probes.TryRemove(key, out _);
            }
        }
    }

    // Runs ffprobe on one video at idle priority, waiting at most ProbeTimeout. The schedule build that asks is
    // itself synchronous, so this blocks only its own worker thread and never waits on a task.
    private Probe? RunProbe(string path)
    {
        var ffprobe = _encoder?.ProbePath;
        if (string.IsNullOrEmpty(ffprobe))
        {
            return null;
        }

        try
        {
            var startInfo = new ProcessStartInfo
            {
                FileName = ffprobe,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            foreach (var arg in new[] { "-v", "error", "-print_format", "json", "-show_format", "-show_streams", path })
            {
                startInfo.ArgumentList.Add(arg);
            }

            using var process = new Process { StartInfo = startInfo };
            var output = new StringBuilder();
            process.OutputDataReceived += (_, e) => output.AppendLine(e.Data);
            process.ErrorDataReceived += (_, _) => { };
            process.Start();
            try
            {
                process.PriorityClass = ProcessPriorityClass.Idle;
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or PlatformNotSupportedException)
            {
                // It exited already, or the platform will not lower it: it still runs, just at normal priority.
            }

            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
            if (!process.WaitForExit(ProbeTimeout))
            {
                process.Kill(entireProcessTree: true);
                process.WaitForExit(IntroService.ReapTimeout);
                _logger.LogWarning("Live Channels: the bumper {Path} took longer than {Seconds}s to read, so it is left out for now", path, ProbeTimeout.TotalSeconds);
                return null;
            }

            // The timed wait returns before the output handlers drain; this one waits for them.
            process.WaitForExit();
            var probe = process.ExitCode == 0 ? Parse(output.ToString()) : null;
            if (probe is null)
            {
                _logger.LogWarning("Live Channels: the bumper {Path} could not be read, so it is left out", path);
            }

            return probe;
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            _logger.LogWarning(ex, "Live Channels: the bumper {Path} could not be read, so it is left out", path);
            return null;
        }
    }

    // The title tag in the file's own metadata, whatever its case, or null.
    private static string? TagTitle(JsonElement format)
    {
        if (format.ValueKind != JsonValueKind.Object || !format.TryGetProperty("tags", out var tags) || tags.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        foreach (var tag in tags.EnumerateObject())
        {
            if (string.Equals(tag.Name, "title", StringComparison.OrdinalIgnoreCase) && tag.Value.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(tag.Value.GetString()))
            {
                return tag.Value.GetString();
            }
        }

        return null;
    }

    private static string? Text(JsonElement element, string name)
        => element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static double? Number(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out var value))
        {
            return null;
        }

        return value.ValueKind switch
        {
            JsonValueKind.Number => value.GetDouble(),
            JsonValueKind.String when double.TryParse(value.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) => parsed,
            _ => null
        };
    }

    // The display rotation: the side data a phone writes, or the older rotate tag.
    private static int? RotationOf(JsonElement video)
    {
        if (video.TryGetProperty("side_data_list", out var side) && side.ValueKind == JsonValueKind.Array)
        {
            foreach (var entry in side.EnumerateArray())
            {
                if (Number(entry, "rotation") is { } r)
                {
                    return (int)-r;
                }
            }
        }

        return video.TryGetProperty("tags", out var tags) && Number(tags, "rotate") is { } tag ? (int)tag : null;
    }

    /// <summary>What a bumper video holds.</summary>
    /// <param name="Duration">Its length.</param>
    /// <param name="Height">Its picture height.</param>
    /// <param name="VideoCodec">Its video codec.</param>
    /// <param name="BitDepth">Its video bit depth, or <c>null</c>.</param>
    /// <param name="PixelFormat">Its pixel format, or <c>null</c>.</param>
    /// <param name="ColorSpace">Its colour matrix, or <c>null</c>.</param>
    /// <param name="Rotation">Its display rotation in degrees, or <c>null</c>.</param>
    /// <param name="IsHdr">Whether it is HDR.</param>
    /// <param name="HasAudio">Whether it has sound.</param>
    /// <param name="AudioCodec">Its audio codec, or <c>null</c>.</param>
    /// <param name="AudioChannels">Its audio channel count, or <c>null</c>.</param>
    /// <param name="Title">The title in its own metadata, or <c>null</c>.</param>
    internal sealed record Probe(TimeSpan Duration, int Height, string? VideoCodec, int? BitDepth, string? PixelFormat, string? ColorSpace, int? Rotation, bool IsHdr, bool HasAudio, string? AudioCodec, int? AudioChannels, string? Title = null);
}
