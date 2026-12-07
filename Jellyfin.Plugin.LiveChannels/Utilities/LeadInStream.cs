using System;
using System.Collections.Generic;
using System.Linq;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace Jellyfin.Plugin.LiveChannels.Utilities;

/// <summary>
/// A reader's stream with a clip played first: it reads the start of the stream it wraps, fits the clip in front
/// of it (see <see cref="TsLeadIn"/>), then serves the clip, the start it read, and the rest of the stream. Like the
/// stream it wraps, a read never blocks: a zero return means nothing is ready yet.
/// </summary>
internal sealed class LeadInStream : Stream
{
    // How much of the stream is read at first; more is read while its first picture or sound is still to come.
    private const int HeadBytes = 188 * 1024;

    // Past this much without a timestamp the clip is left out and the stream is served as it is.
    private const int GiveUpBytes = 188 * 65536;

    // Past this long waiting on the stream's start the clip is left out too, well inside the 30 seconds a player
    // waits on a stream that returns nothing.
    internal static readonly TimeSpan GiveUpAfter = TimeSpan.FromSeconds(10);

    private readonly Stream _inner;
    private readonly TimeProvider _time;
    private long? _waitingSince;
    private readonly Func<byte[]?> _clip;
    private readonly double _clipEndSeconds;
    private readonly Action<string>? _log;
    private byte[] _head = new byte[HeadBytes];
    private int _headLength;
    private byte[]? _pending;
    private byte[]? _clipBytes;
    private bool _clipRead;
    private HashSet<int> _clipPids = [];
    private int _pendingAt;
    private bool _ready;

    /// <summary>Initializes a new instance of the <see cref="LeadInStream"/> class.</summary>
    /// <param name="inner">The stream the clip goes in front of, read from its first packet.</param>
    /// <param name="clip">Reads the clip's bytes, or returns <c>null</c> when it cannot be read.</param>
    /// <param name="clipEndSeconds">Where the clip ends on its own timeline.</param>
    /// <param name="log">Optional sink for what was fitted.</param>
    /// <param name="time">The clock the wait is timed on, or <c>null</c> for the system's.</param>
    public LeadInStream(Stream inner, Func<byte[]?> clip, double clipEndSeconds, Action<string>? log = null, TimeProvider? time = null)
    {
        ArgumentNullException.ThrowIfNull(inner);
        ArgumentNullException.ThrowIfNull(clip);
        _inner = inner;
        _time = time ?? TimeProvider.System;
        _clip = clip;
        _clipEndSeconds = clipEndSeconds;
        _log = log;
    }

    /// <inheritdoc />
    public override bool CanRead => true;

    /// <inheritdoc />
    public override bool CanSeek => false;

    /// <inheritdoc />
    public override bool CanWrite => false;

    /// <inheritdoc />
    public override long Length => throw new NotSupportedException();

    /// <inheritdoc />
    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    /// <inheritdoc />
    public override void Flush()
    {
    }

    /// <inheritdoc />
    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    /// <inheritdoc />
    public override int Read(Span<byte> buffer)
    {
        if (!_ready && !Prepare())
        {
            return 0;
        }

        if (_pending is { } pending)
        {
            var take = Math.Min(buffer.Length, pending.Length - _pendingAt);
            pending.AsSpan(_pendingAt, take).CopyTo(buffer);
            _pendingAt += take;
            if (_pendingAt >= pending.Length)
            {
                _pending = null;
            }

            return take;
        }

        return _inner.Read(buffer);
    }

    /// <inheritdoc />
    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return new ValueTask<int>(Read(buffer.Span));
    }

    /// <inheritdoc />
    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    /// <inheritdoc />
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    /// <inheritdoc />
    public override void SetLength(long value) => throw new NotSupportedException();

    /// <inheritdoc />
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    /// <inheritdoc />
    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _inner.Dispose();
        }

        base.Dispose(disposing);
    }

    // Reads the start of the stream and fits the clip in front of it: once the stream's start has shown a
    // timestamp and a packet of each of the clip's picture and sound streams (a segment can open on a keyframe
    // thousands of packets long before its first sound). False while too little of it is ready.
    private bool Prepare()
    {
        if (_clipBytes is null && !_clipRead)
        {
            _clipRead = true;
            try
            {
                _clipBytes = _clip();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _log?.Invoke("could not read the warm up card: " + ex.Message);
            }

            _clipPids = _clipBytes is null ? [] : TsLeadIn.PesPids(_clipBytes);
        }

        if (_clipBytes is null)
        {
            Serve(null);
            return true;
        }

        while (true)
        {
            while (_headLength < _head.Length)
            {
                var read = _inner.Read(_head.AsSpan(_headLength));
                if (read == 0)
                {
                    break;
                }

                _headLength += read;
            }

            var start = TsLeadIn.ReadStart(_head.AsSpan(0, _headLength - (_headLength % 188)));
            if (start.StartTicks is { } ticks && _clipPids.All(start.Counters.ContainsKey))
            {
                var clip = _clipBytes;
                TsLeadIn.Rewrite(clip.AsSpan(0, clip.Length - (clip.Length % 188)), TsLeadIn.ShiftFor(_clipEndSeconds, ticks), start.Counters);
                _log?.Invoke("opened on the warm up card, fitted to the stream's start at " + (ticks / 90000.0).ToString("F3", System.Globalization.CultureInfo.InvariantCulture) + "s");
                Serve(clip);
                return true;
            }

            if (_headLength < _head.Length)
            {
                // The stream has nothing more ready yet: wait, but not past the point a player gives up on it.
                _waitingSince ??= _time.GetTimestamp();
                if (_time.GetElapsedTime(_waitingSince.Value) < GiveUpAfter)
                {
                    return false;
                }

                _log?.Invoke("the stream's start took too long to show its picture and sound; serving it without the warm up card");
                Serve(null);
                return true;
            }

            if (_head.Length >= GiveUpBytes)
            {
                _log?.Invoke("the stream's start shows no picture and sound; serving it without the warm up card");
                Serve(null);
                return true;
            }

            Array.Resize(ref _head, _head.Length * 2);
        }
    }

    // Queues the clip (when there is one) and the start already read, ahead of the rest of the stream.
    private void Serve(byte[]? clip)
    {
        var pending = new byte[(clip?.Length ?? 0) + _headLength];
        clip?.CopyTo(pending, 0);
        _head.AsSpan(0, _headLength).CopyTo(pending.AsSpan(clip?.Length ?? 0));
        _pending = pending.Length > 0 ? pending : null;
        _pendingAt = 0;
        _head = [];
        _ready = true;
    }
}
