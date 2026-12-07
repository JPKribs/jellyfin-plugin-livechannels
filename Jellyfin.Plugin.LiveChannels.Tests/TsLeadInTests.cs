using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Jellyfin.Plugin.LiveChannels.Utilities;
using Xunit;

namespace Jellyfin.Plugin.LiveChannels.Tests;

/// <summary>Tests for fitting the warm up card in front of a running stream (<see cref="TsLeadIn"/>, <see cref="LeadInStream"/>).</summary>
public class TsLeadInTests
{
    private const long Wrap = 1L << 33;

    [Fact]
    public void ReadStart_TakesTheEarliestTimeAndEachFirstCounter()
    {
        var head = Packets(Pes(0x100, 5, pts: 3000, dts: 2000, pcr: 1000), Pes(0x101, 9, pts: 1800), Pes(0x100, 6, pts: 6000, dts: 5000));

        var start = TsLeadIn.ReadStart(head);

        Assert.Equal(1800, start.StartTicks);
        Assert.Equal(5, start.Counters[0x100]);
        Assert.Equal(9, start.Counters[0x101]);
    }

    [Fact]
    public void Rewrite_MovesEveryTimestamp_AndRunsTheCountersIntoTheStream()
    {
        var clip = Packets(Pes(0x100, 0, pts: 3000, dts: 2000, pcr: 1000), Pes(0x100, 1, pts: 6000, dts: 5000), Pes(0x101, 7, pts: 4000));

        TsLeadIn.Rewrite(clip, 500, new Dictionary<int, int> { [0x100] = 3, [0x101] = 0 });

        Assert.Equal(1500, Pcr(clip, 0));
        Assert.Equal((3500L, (long?)2500), Times(clip, 0));
        Assert.Equal((6500L, (long?)5500), Times(clip, 1));
        Assert.Equal((4500L, (long?)null), Times(clip, 2));

        // The clip's last packet on each PID comes right before the stream's first.
        Assert.Equal(1, clip[3] & 0x0F);
        Assert.Equal(2, clip[188 + 3] & 0x0F);
        Assert.Equal(15, clip[376 + 3] & 0x0F);
    }

    [Fact]
    public void Rewrite_WrapsPastThe33BitLimit()
    {
        var clip = Packets(Pes(0x100, 0, pts: Wrap - 100, dts: Wrap - 200, pcr: Wrap - 300));

        TsLeadIn.Rewrite(clip, 1000, new Dictionary<int, int>());

        Assert.Equal(700, Pcr(clip, 0));
        Assert.Equal((900L, (long?)800), Times(clip, 0));
    }

    [Fact]
    public void ShiftFor_EndsTheClipWhereTheStreamStarts()
    {
        Assert.Equal((90000L * 500) - (90000L * 11), TsLeadIn.ShiftFor(11, 90000L * 500));
        Assert.Equal(Wrap - 90000L, TsLeadIn.ShiftFor(2, 90000L));
    }

    [Fact]
    public void TheLeadIn_ServesTheFittedClip_ThenTheStream()
    {
        var stream = Enumerable.Range(0, 1100).SelectMany(i => Pes(i % 2 == 0 ? 0x100 : 0x101, i % 16, pts: 900000 + (i * 100))).ToArray();
        var clip = Packets(Pes(0x100, 0, pts: 100), Pes(0x101, 0, pts: 200));

        using var reader = new LeadInStream(new MemoryStream(stream), () => (byte[])clip.Clone(), 10, null);
        var served = new MemoryStream();
        reader.CopyTo(served);
        var bytes = served.ToArray();

        Assert.Equal(clip.Length + stream.Length, bytes.Length);
        Assert.Equal(stream, bytes[clip.Length..]);
        var shift = TsLeadIn.ShiftFor(10, 900000);
        Assert.Equal(100 + shift, Times(bytes, 0).Pts);
        Assert.Equal(15, bytes[3] & 0x0F);
    }

    [Fact]
    public void TheLeadIn_ReadsOnUntilTheStreamsFirstSound()
    {
        // A keyframe thousands of packets long comes before the stream's first sound.
        var video = Enumerable.Range(0, 4000).SelectMany(i => Pes(0x100, i % 16, pts: 900000 + i)).ToArray();
        var stream = video.Concat(Pes(0x101, 6, pts: 900100)).ToArray();
        var clip = Packets(Pes(0x100, 0, pts: 100), Pes(0x101, 0, pts: 200));

        using var reader = new LeadInStream(new MemoryStream(stream), () => (byte[])clip.Clone(), 10, null);
        var served = new MemoryStream();
        reader.CopyTo(served);
        var bytes = served.ToArray();

        Assert.Equal(15, bytes[3] & 0x0F);
        Assert.Equal(5, bytes[188 + 3] & 0x0F);
    }

    [Fact]
    public void TheLeadIn_WaitsForTheStreamsStart()
    {
        using var reader = new LeadInStream(new MemoryStream([]), () => [], 10, null);
        Assert.Equal(0, reader.Read(new byte[188], 0, 188));
    }

    [Fact]
    public void TheLeadIn_GivesUp_WhenTheStreamsStartTakesTooLong()
    {
        // A stream whose start never shows a timestamp: after the wait, it is served as it is, without the card.
        var filler = new byte[188];
        filler[0] = 0x47;
        filler[1] = 0x1F;
        filler[2] = 0xFF;
        filler[3] = 0x10;
        var clock = new SteppedClock();
        using var reader = new LeadInStream(new MemoryStream(filler), () => Pes(0x100, 0, pts: 3000), 10, null, clock);
        var buffer = new byte[188];

        Assert.Equal(0, reader.Read(buffer, 0, 188));
        clock.Advance(LeadInStream.GiveUpAfter - TimeSpan.FromSeconds(1));
        Assert.Equal(0, reader.Read(buffer, 0, 188));
        clock.Advance(TimeSpan.FromSeconds(2));
        Assert.Equal(188, reader.Read(buffer, 0, 188));
        Assert.Equal(filler, buffer);
    }

    private static byte[] Packets(params byte[][] packets) => packets.SelectMany(p => p).ToArray();

    // One 188-byte packet starting a PES packet, with an optional PCR in its adaptation field.
    private static byte[] Pes(int pid, int counter, long pts, long? dts = null, long? pcr = null)
    {
        var packet = new byte[188];
        packet[0] = 0x47;
        packet[1] = (byte)(0x40 | (pid >> 8));
        packet[2] = (byte)pid;
        var at = 4;
        if (pcr is { } clock)
        {
            packet[3] = (byte)(0x30 | counter);
            packet[4] = 7;
            packet[5] = 0x10;
            packet[6] = (byte)(clock >> 25);
            packet[7] = (byte)(clock >> 17);
            packet[8] = (byte)(clock >> 9);
            packet[9] = (byte)(clock >> 1);
            packet[10] = (byte)(((clock & 1) << 7) | 0x7E);
            at = 12;
        }
        else
        {
            packet[3] = (byte)(0x10 | counter);
        }

        byte[] head = [0, 0, 1, (byte)(pid == 0x100 ? 0xE0 : 0xC0), 0, 0, 0x80, (byte)(dts is null ? 0x80 : 0xC0), (byte)(dts is null ? 5 : 10)];
        head.CopyTo(packet, at);
        Time(packet.AsSpan(at + 9), pts, dts is null ? 0x2 : 0x3);
        if (dts is { } decode)
        {
            Time(packet.AsSpan(at + 14), decode, 0x1);
        }

        return packet;
    }

    private static void Time(Span<byte> t, long value, int prefix)
    {
        t[0] = (byte)((prefix << 4) | (int)((value >> 29) & 0x0E) | 1);
        t[1] = (byte)(value >> 22);
        t[2] = (byte)(((value >> 14) & 0xFE) | 1);
        t[3] = (byte)(value >> 7);
        t[4] = (byte)(((value << 1) & 0xFE) | 1);
    }

    private static long Read(ReadOnlySpan<byte> t)
        => ((long)((t[0] >> 1) & 0x07) << 30) | ((long)t[1] << 22) | ((long)(t[2] >> 1) << 15) | ((long)t[3] << 7) | ((long)t[4] >> 1);

    private static long Pcr(byte[] bytes, int index)
    {
        var b = bytes.AsSpan((index * 188) + 6);
        return ((long)b[0] << 25) | ((long)b[1] << 17) | ((long)b[2] << 9) | ((long)b[3] << 1) | ((long)b[4] >> 7);
    }

    private static (long Pts, long? Dts) Times(byte[] bytes, int index)
    {
        var packet = bytes.AsSpan(index * 188, 188);
        var at = (packet[3] & 0x20) != 0 ? 5 + packet[4] : 4;
        var pes = packet[at..];
        return (Read(pes[9..]), (pes[7] >> 6) == 0x3 ? Read(pes[14..]) : null);
    }

    // A clock that moves only when told to.
    private sealed class SteppedClock : TimeProvider
    {
        private long _ticks;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public void Advance(TimeSpan by) => _ticks += by.Ticks;

        public override long GetTimestamp() => _ticks;
    }
}
