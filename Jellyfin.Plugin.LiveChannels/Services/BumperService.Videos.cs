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
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.LiveChannels.Services;

/// <summary>
/// Breaks of either kind, Up Next or transition, in whichever look the channel gives them: a rendered card, or a
/// video from a folder. A video is picked when its break is made ready, turned into a break clip in the background
/// like a card, and handed to the stream when its break comes.
/// </summary>
public sealed partial class BumperService
{
    // What a break folder offers, by extension.
    private static readonly HashSet<string> VideoExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp4", ".m4v", ".mkv", ".mov", ".webm", ".avi", ".ts", ".m2ts", ".mpg", ".mpeg", ".wmv",
    };

    // Picks made ready but not played yet. A pick is dropped once played; past this many, a stream that closed
    // before its breaks came has left the rest behind, and they are all dropped.
    private const int MaxPicks = 256;

    private readonly ConcurrentDictionary<string, string> _picks = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, int> _nextInOrder = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, byte> _folderWarned = new(StringComparer.Ordinal);

    /// <summary>
    /// The break that opens an item's slot, when it is ready. Never renders, and never reads a break folder: the
    /// stream must not wait for either.
    /// </summary>
    /// <param name="channel">The channel, as configured now.</param>
    /// <param name="program">The item the break opens.</param>
    /// <param name="transition">Whether it is the transition break rather than the Up Next break.</param>
    /// <param name="width">The channel's output width.</param>
    /// <param name="logoPath">The channel's logo, or <c>null</c>.</param>
    /// <param name="card">Whether the break is a card, which has room for the Then line.</param>
    /// <returns>The break's clip, or <c>null</c>.</returns>
    public string? TryGetBreak(Channel channel, ProgramEntry program, bool transition, int width, string? logoPath, out bool card)
    {
        ArgumentNullException.ThrowIfNull(channel);
        ArgumentNullException.ThrowIfNull(program);
        var look = channel.LookFor(transition);
        card = look.Source == BreakSource.Card;
        if (card)
        {
            return TryGetCached(channel, program, width, logoPath, look);
        }

        if (!_picks.TryRemove(PickKey(channel, transition, program, width), out var clip) || !File.Exists(clip))
        {
            return null;
        }

        Touch(clip);
        return clip;
    }

    /// <summary>
    /// Starts making an item's break ready in the background, after <paramref name="delay"/>: its card rendered, or a
    /// video picked from the folder and turned into a break clip. Renders run one at a time and at idle priority;
    /// this never blocks and never throws.
    /// </summary>
    /// <param name="channel">The channel, as configured now.</param>
    /// <param name="program">The item the break opens.</param>
    /// <param name="transition">Whether it is the transition break rather than the Up Next break.</param>
    /// <param name="width">The channel's output width.</param>
    /// <param name="logoPath">The channel's logo, or <c>null</c>.</param>
    /// <param name="delay">How long to wait before rendering (see <see cref="PrepareDelayFor"/>).</param>
    /// <param name="cancellationToken">Cancelled when the stream closes; a render still waiting out its delay is dropped.</param>
    public void PrepareBreak(Channel channel, ProgramEntry program, bool transition, int width, string? logoPath, TimeSpan delay, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(channel);
        ArgumentNullException.ThrowIfNull(program);
        var look = channel.LookFor(transition);
        if (look.Source == BreakSource.Card)
        {
            Prepare(channel, program, width, logoPath, delay, look, cancellationToken);
            return;
        }

        if (string.IsNullOrEmpty(_encoder.EncoderPath) || string.IsNullOrWhiteSpace(look.VideoFolder))
        {
            return;
        }

        MaybePrune();
        var key = PickKey(channel, transition, program, width);
        if (_picks.ContainsKey(key))
        {
            return;
        }

        var flight = "pick|" + key;
        var task = _inFlight.GetOrAdd(flight, _ => PickAndRenderAsync(channel, look, transition, key, flight, width, delay, cancellationToken));
        if (task.IsCompleted)
        {
            _inFlight.TryRemove(new KeyValuePair<string, Task>(flight, task));
        }
    }

    /// <summary>The videos a break folder offers, in name order. Empty when the folder is missing or holds none.</summary>
    /// <param name="folder">The folder.</param>
    /// <returns>The videos' paths.</returns>
    internal static IReadOnlyList<string> ListVideos(string folder)
        => Directory.Exists(folder)
            ? Directory.EnumerateFiles(folder).Where(f => VideoExtensions.Contains(Path.GetExtension(f))).Order(StringComparer.OrdinalIgnoreCase).ToList()
            : [];

    /// <summary>The position of the next video an in-order break plays, starting over after the last.</summary>
    /// <param name="key">The channel, kind of break and folder.</param>
    /// <param name="count">How many videos the folder holds.</param>
    /// <returns>The position.</returns>
    internal int NextInOrder(string key, int count)
    {
        var taken = _nextInOrder.AddOrUpdate(key, 1, (_, n) => n == int.MaxValue ? 1 : n + 1);
        return (taken - 1) % count;
    }

    // A break is known by its channel, kind, item and frame width.
    private static string PickKey(Channel channel, bool transition, ProgramEntry program, int width)
        => string.Join('|', channel.Id, transition ? "transition" : "upnext", program.ItemId.ToString("N", CultureInfo.InvariantCulture), width.ToString(CultureInfo.InvariantCulture));

    private async Task PickAndRenderAsync(Channel channel, BreakLook look, bool transition, string key, string flight, int width, TimeSpan delay, CancellationToken cancellationToken)
    {
        try
        {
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
                var videos = ListVideos(look.VideoFolder);
                if (videos.Count == 0)
                {
                    if (_folderWarned.TryAdd(look.VideoFolder, 0))
                    {
                        _logger.LogWarning("Live Channels: the break folder {Folder} for {Name} has no videos, so its breaks show black", look.VideoFolder, channel.Name);
                    }

                    return;
                }

                _folderWarned.TryRemove(look.VideoFolder, out _);
                var order = string.Join('|', channel.Id, transition ? "transition" : "upnext", look.VideoFolder);
                var source = videos[look.VideoOrder == VideoOrder.InOrder ? NextInOrder(order, videos.Count) : Random.Shared.Next(videos.Count)];
                var clip = await EnsureVideoClipAsync(channel, source, width, _shutdown.Token).ConfigureAwait(false);
                if (clip is null)
                {
                    return;
                }

                if (_picks.Count >= MaxPicks)
                {
                    _picks.Clear();
                }

                _picks[key] = clip;
            }
            finally
            {
                _renderGate.Release();
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException && _shutdown.IsCancellationRequested)
        {
            _logger.LogDebug("Live Channels: the break video for {Name} was stopped", channel.Name);
        }
        catch (Exception ex)
        {
            // A break is a nicety: a failed one only means its slot shows black, and must surface nowhere else.
            _logger.LogWarning(ex, "Live Channels: could not make the break video ready for {Name}", channel.Name);
        }
        finally
        {
            _inFlight.TryRemove(flight, out _);
        }
    }

    // The break clip of a video at this frame width, turned when missing. Named by the video's path, size and time
    // written, so a changed video is turned again.
    private async Task<string?> EnsureVideoClipAsync(Channel channel, string source, int width, CancellationToken cancellationToken)
    {
        var info = new FileInfo(source);
        var (w, h) = IntroService.FrameSize(width);
        var key = Hash(string.Join(
            '|',
            "video",
            Revision.ToString(CultureInfo.InvariantCulture),
            w.ToString(CultureInfo.InvariantCulture),
            source,
            info.Length.ToString(CultureInfo.InvariantCulture),
            info.LastWriteTimeUtc.Ticks.ToString(CultureInfo.InvariantCulture)));
        var directory = Path.Combine(_root, "videos");
        var path = Path.Combine(directory, key + ".mp4");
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

        Directory.CreateDirectory(directory);
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp.mp4";
        try
        {
            // The video's own sound first; a video with no sound fails that at once, and is turned again in silence.
            var (exit, _, error) = await IntroService.RunProcessAsync(ffmpeg, BumperArguments.BuildVideoClipArguments(source, w, h, ownSound: true, temp), captureOutput: false, RenderPassTimeout, background: true, cancellationToken).ConfigureAwait(false);
            if (exit != 0)
            {
                (exit, _, error) = await IntroService.RunProcessAsync(ffmpeg, BumperArguments.BuildVideoClipArguments(source, w, h, ownSound: false, temp), captureOutput: false, RenderPassTimeout, background: true, cancellationToken).ConfigureAwait(false);
            }

            if (exit != 0 || !File.Exists(temp) || new FileInfo(temp).Length == 0)
            {
                _logger.LogWarning("Live Channels: could not turn {Video} into a break for {Name} (exit {Exit}): {Error}", source, channel.Name, exit, error.Trim());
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
}
