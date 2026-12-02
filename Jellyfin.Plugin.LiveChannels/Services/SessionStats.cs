using System;
using System.Globalization;
using System.IO;
using System.Threading;

namespace Jellyfin.Plugin.LiveChannels.Services;

/// <summary>
/// Live, mutable statistics for one active channel stream. The producer writes to it as ffmpeg reports
/// progress and the configuration page's Sessions tool reads it, so the value is exchanged atomically
/// because the two run on different threads. Also carries the session's ffmpeg diagnostic log: every process
/// the session spawns appends its command line and exit summary, giving the Sessions tool a reviewable history.
/// </summary>
public sealed class SessionStats
{
    // The log lives inside the session directory, so it is deleted with the session (close, kill, orphan
    // sweep, and the cleanup task all remove the whole directory) — no separate log cleanup exists or is
    // needed. Bounded: when it outgrows the cap, the OLDER half is dropped (recent history is what diagnoses
    // a live problem), so a per-item channel running for days cannot grow it without limit.
    private const long MaxLogBytes = 1_500_000;

    private readonly object _logLock = new();
    private long _speedBits;
    private long _timelineBits;
    private long _anchorTicks;
    private Models.OutputSettings? _output;
    private string? _logoPath;

    /// <summary>
    /// Gets or sets the most recent encode speed as a realtime multiple, parsed from the producer ffmpeg's
    /// progress output. 1.0 is realtime; below that the box is not keeping up. Zero until ffmpeg reports one.
    /// </summary>
    public double Speed
    {
        get => BitConverter.Int64BitsToDouble(Interlocked.Read(ref _speedBits));
        set => Interlocked.Exchange(ref _speedBits, BitConverter.DoubleToInt64Bits(value));
    }

    /// <summary>
    /// Gets the furthest point on the channel timeline the session has produced, in seconds (zero until a
    /// producer reports progress): the end of the last output frame, i.e. its timestamp plus one frame. A
    /// producer restarted under a viewer who is still watching resumes from here, so the timestamps it appends
    /// continue strictly forward instead of repeating the last one or rewinding to the start of the channel.
    /// </summary>
    public double TimelineSeconds
    {
        get
        {
            var last = BitConverter.Int64BitsToDouble(Interlocked.Read(ref _timelineBits));
            return last > 0 ? last + (1.0 / Utilities.StreamArguments.OutputFps) : 0;
        }
    }

    /// <summary>
    /// Gets the wall-clock (guide) time that channel timeline zero corresponds to, or <c>null</c> until the
    /// session's first producer starts content. Timeline position <c>t</c> then airs what the guide shows at
    /// <c>anchor + t</c>, so a producer restarted mid-session can resume the schedule where the dead one's output
    /// actually ended (it ran ahead of the wall clock by its head start) instead of replaying that lead.
    /// </summary>
    public DateTime? ContentAnchorUtc
    {
        get
        {
            var ticks = Interlocked.Read(ref _anchorTicks);
            return ticks == 0 ? null : new DateTime(ticks, DateTimeKind.Utc);
        }
    }

    /// <summary>
    /// Records the session's content anchor (see <see cref="ContentAnchorUtc"/>) unless one is already set, so a
    /// restarted producer keeps the anchor its session started with.
    /// </summary>
    /// <param name="anchorUtc">The guide time that timeline zero corresponds to.</param>
    /// <returns>The anchor in effect after the call.</returns>
    public DateTime SetContentAnchorOnce(DateTime anchorUtc)
    {
        Interlocked.CompareExchange(ref _anchorTicks, anchorUtc.ToUniversalTime().Ticks, 0);
        return ContentAnchorUtc ?? anchorUtc;
    }

    /// <summary>
    /// The output settings this session encodes with: the first call's reading, kept for the session's life, so
    /// every producer it runs (later items, a restarted encoder, standby) matches what its viewers set up for.
    /// </summary>
    /// <param name="current">Reads the current settings; called only while none is pinned.</param>
    /// <returns>The pinned settings.</returns>
    public Models.OutputSettings PinOutput(Func<Models.OutputSettings> current)
    {
        ArgumentNullException.ThrowIfNull(current);
        return Volatile.Read(ref _output) ?? Interlocked.CompareExchange(ref _output, current(), null) ?? _output!;
    }

    /// <summary>
    /// Gets or sets the path of the session's ffmpeg diagnostic log (inside the session directory), or
    /// <c>null</c> to disable logging (e.g. tests).
    /// </summary>
    public string? LogPath { get; set; }

    /// <summary>
    /// Gets or sets the channel logo the session resolved (uploaded or generated), or <c>null</c> until it has one.
    /// The Up Next bumpers this session renders show it in their header.
    /// </summary>
    public string? LogoPath
    {
        get => Volatile.Read(ref _logoPath);
        set => Volatile.Write(ref _logoPath, value);
    }

    /// <summary>
    /// Records how far the session's output has reached on the channel timeline, keeping the furthest reading
    /// seen. Producers run one at a time per session, so the compare-and-swap only guards against the reader.
    /// </summary>
    /// <param name="seconds">The producer's latest output timestamp, in seconds on the channel timeline.</param>
    public void ObserveTimeline(double seconds)
    {
        if (double.IsNaN(seconds) || seconds <= 0)
        {
            return;
        }

        var candidate = BitConverter.DoubleToInt64Bits(seconds);
        while (true)
        {
            var current = Interlocked.Read(ref _timelineBits);
            if (BitConverter.Int64BitsToDouble(current) >= seconds)
            {
                return;
            }

            if (Interlocked.CompareExchange(ref _timelineBits, candidate, current) == current)
            {
                return;
            }
        }
    }

    /// <summary>
    /// Appends a timestamped block to the session's ffmpeg log. Best effort by design: diagnostics must never
    /// be able to break the stream they describe.
    /// </summary>
    /// <param name="text">The block to append (a command line, or an exit summary with its stderr tail).</param>
    public void AppendLog(string text)
    {
        var path = LogPath;
        if (string.IsNullOrEmpty(path) || string.IsNullOrWhiteSpace(text))
        {
            return;
        }

        try
        {
            lock (_logLock)
            {
                var info = new FileInfo(path);
                if (info.Exists && info.Length > MaxLogBytes)
                {
                    var existing = File.ReadAllText(path);
                    var keepFrom = existing.IndexOf('\n', existing.Length / 2);
                    File.WriteAllText(path, "[… older log trimmed …]\n" + (keepFrom > 0 ? existing[keepFrom..] : string.Empty));
                }

                var stamp = DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture);
                File.AppendAllText(path, "[" + stamp + "] " + text.Trim() + "\n\n");
            }
        }
        catch (Exception)
        {
            // Diagnostics only; the stream must not care.
        }
    }
}
