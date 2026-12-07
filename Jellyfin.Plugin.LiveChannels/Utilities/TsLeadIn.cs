using System;
using System.Collections.Generic;

namespace Jellyfin.Plugin.LiveChannels.Utilities;

/// <summary>
/// Fits a rendered MPEG-TS clip in front of a stream that is already under way, so a reader can play the clip and
/// carry straight on into the stream. Every timestamp of the clip (PCR, PTS and DTS) is moved so the clip ends
/// where the stream's first packet starts, and each stream's continuity counters are renumbered to run into the
/// stream's own, so the join has no jump in time and no continuity break.
/// </summary>
internal static class TsLeadIn
{
    private const int PacketSize = 188;
    private const byte SyncByte = 0x47;
    private const long Wrap = 1L << 33;

    /// <summary>What the start of a stream holds: its earliest timestamp and each stream's first continuity counter.</summary>
    /// <param name="StartTicks">The earliest PTS or DTS of its first packets, in 90 kHz ticks, or <c>null</c> when none was seen.</param>
    /// <param name="Counters">The first continuity counter of each PID that carries a payload.</param>
    public sealed record StreamStart(long? StartTicks, IReadOnlyDictionary<int, int> Counters);

    /// <summary>Reads where a stream starts from its first bytes.</summary>
    /// <param name="head">The first bytes of the stream, whole packets from a sync byte.</param>
    /// <returns>The stream's start.</returns>
    public static StreamStart ReadStart(ReadOnlySpan<byte> head)
    {
        long? start = null;
        var counters = new Dictionary<int, int>();
        for (var at = 0; at + PacketSize <= head.Length; at += PacketSize)
        {
            var packet = head.Slice(at, PacketSize);
            if (packet[0] != SyncByte)
            {
                break;
            }

            var pid = Pid(packet);
            if (HasPayload(packet))
            {
                counters.TryAdd(pid, packet[3] & 0x0F);
            }

            if (PesOffset(packet) is { } pes && ReadPesTimes(packet[pes..]) is { } times)
            {
                var earliest = times.Dts ?? times.Pts;
                start = start is { } known ? Math.Min(known, earliest) : earliest;
            }
        }

        return new StreamStart(start, counters);
    }

    /// <summary>
    /// The ticks a clip's timestamps move by so that it ends where a stream starts.
    /// </summary>
    /// <param name="clipEndSeconds">Where the clip ends on its own timeline (its latest packet end).</param>
    /// <param name="streamStartTicks">Where the stream starts, in 90 kHz ticks.</param>
    /// <returns>The shift, in 90 kHz ticks, within one 33-bit lap.</returns>
    public static long ShiftFor(double clipEndSeconds, long streamStartTicks)
        => Mod((streamStartTicks - (long)Math.Round(clipEndSeconds * 90000)));

    /// <summary>
    /// Rewrites a clip in place: every timestamp moved by <paramref name="shiftTicks"/>, and each PID's continuity
    /// counters renumbered so the clip's last packet on it comes right before the stream's first.
    /// </summary>
    /// <param name="clip">The clip, whole packets.</param>
    /// <param name="shiftTicks">How far to move every timestamp, in 90 kHz ticks.</param>
    /// <param name="next">Each PID's first continuity counter in the stream that follows.</param>
    public static void Rewrite(Span<byte> clip, long shiftTicks, IReadOnlyDictionary<int, int> next)
    {
        ArgumentNullException.ThrowIfNull(next);

        // How many payload packets each PID has, so its counters can be numbered back from the stream's.
        var remaining = new Dictionary<int, int>();
        for (var at = 0; at + PacketSize <= clip.Length; at += PacketSize)
        {
            var packet = clip.Slice(at, PacketSize);
            if (packet[0] == SyncByte && HasPayload(packet))
            {
                var pid = Pid(packet);
                remaining[pid] = remaining.GetValueOrDefault(pid) + 1;
            }
        }

        for (var at = 0; at + PacketSize <= clip.Length; at += PacketSize)
        {
            var packet = clip.Slice(at, PacketSize);
            if (packet[0] != SyncByte)
            {
                continue;
            }

            var pid = Pid(packet);
            if (HasPayload(packet) && next.TryGetValue(pid, out var following))
            {
                var left = remaining[pid];
                remaining[pid] = left - 1;
                packet[3] = (byte)((packet[3] & 0xF0) | (((following - left) % 16 + 16) % 16));
            }

            ShiftPcr(packet, shiftTicks);
            if (PesOffset(packet) is { } pes)
            {
                ShiftPes(packet[pes..], shiftTicks);
            }
        }
    }

    /// <summary>The PIDs that carry PES packets (the picture and sound) in a clip.</summary>
    /// <param name="clip">The clip, whole packets.</param>
    /// <returns>The PIDs.</returns>
    public static HashSet<int> PesPids(ReadOnlySpan<byte> clip)
    {
        var pids = new HashSet<int>();
        for (var at = 0; at + PacketSize <= clip.Length; at += PacketSize)
        {
            var packet = clip.Slice(at, PacketSize);
            if (packet[0] == SyncByte && PesOffset(packet) is not null)
            {
                pids.Add(Pid(packet));
            }
        }

        return pids;
    }

    private static int Pid(ReadOnlySpan<byte> packet) => ((packet[1] & 0x1F) << 8) | packet[2];

    private static bool HasPayload(ReadOnlySpan<byte> packet) => (packet[3] & 0x10) != 0;

    // Where a packet's PES header starts, when the packet starts a PES packet.
    private static int? PesOffset(ReadOnlySpan<byte> packet)
    {
        if ((packet[1] & 0x40) == 0 || !HasPayload(packet))
        {
            return null;
        }

        var offset = 4;
        if ((packet[3] & 0x20) != 0)
        {
            offset += 1 + packet[4];
        }

        if (offset + 19 > packet.Length)
        {
            return null;
        }

        var pes = packet[offset..];
        return pes[0] == 0 && pes[1] == 0 && pes[2] == 1 && (pes[7] & 0x80) != 0 ? offset : null;
    }

    private static (long Pts, long? Dts)? ReadPesTimes(ReadOnlySpan<byte> pes)
    {
        var flags = pes[7] >> 6;
        if ((flags & 0x2) == 0)
        {
            return null;
        }

        var pts = ReadTime(pes[9..]);
        return (pts, flags == 0x3 ? ReadTime(pes[14..]) : null);
    }

    private static void ShiftPes(Span<byte> pes, long shift)
    {
        var flags = pes[7] >> 6;
        WriteTime(pes[9..], Mod(ReadTime(pes[9..]) + shift));
        if (flags == 0x3)
        {
            WriteTime(pes[14..], Mod(ReadTime(pes[14..]) + shift));
        }
    }

    private static void ShiftPcr(Span<byte> packet, long shift)
    {
        // An adaptation field long enough for a PCR, with the PCR flag set.
        if ((packet[3] & 0x20) == 0 || packet[4] < 7 || (packet[5] & 0x10) == 0)
        {
            return;
        }

        var b = packet[6..];
        var basis = ((long)b[0] << 25) | ((long)b[1] << 17) | ((long)b[2] << 9) | ((long)b[3] << 1) | ((long)b[4] >> 7);
        var moved = Mod(basis + shift);
        b[0] = (byte)(moved >> 25);
        b[1] = (byte)(moved >> 17);
        b[2] = (byte)(moved >> 9);
        b[3] = (byte)(moved >> 1);
        b[4] = (byte)((int)((moved & 1) << 7) | (b[4] & 0x7F));
    }

    // A 33-bit timestamp in its five PES bytes (each part followed by a marker bit).
    private static long ReadTime(ReadOnlySpan<byte> t)
        => ((long)((t[0] >> 1) & 0x07) << 30) | ((long)t[1] << 22) | ((long)(t[2] >> 1) << 15) | ((long)t[3] << 7) | ((long)t[4] >> 1);

    private static void WriteTime(Span<byte> t, long value)
    {
        t[0] = (byte)((t[0] & 0xF0) | (int)((value >> 29) & 0x0E) | 1);
        t[1] = (byte)(value >> 22);
        t[2] = (byte)(((value >> 14) & 0xFE) | 1);
        t[3] = (byte)(value >> 7);
        t[4] = (byte)(((value << 1) & 0xFE) | 1);
    }

    private static long Mod(long value) => ((value % Wrap) + Wrap) % Wrap;
}
