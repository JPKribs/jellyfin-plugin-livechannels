using System;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.LiveChannels.Models;
using Jellyfin.Plugin.LiveChannels.Services;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.MediaEncoding;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Xunit;

namespace Jellyfin.Plugin.LiveChannels.Tests;

/// <summary>
/// Renders real breaks with jellyfin-ffmpeg: cards over placeholder styles and a custom image, and videos from a
/// folder turned into break clips, with and without their own sound. Set <c>LIVECHANNELS_BUMPER_PREVIEW</c> to a
/// folder to also save a still of each card, for looking at. Skipped quietly without jellyfin-ffmpeg.
/// </summary>
public sealed class BreakRenderTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "lc-break-" + Guid.NewGuid().ToString("N")[..8]);

    public BreakRenderTests()
    {
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    [Theory]
    [InlineData(PlaceholderStyle.Static)]
    [InlineData(PlaceholderStyle.Rain)]
    [InlineData(PlaceholderStyle.Custom)]
    public async Task RendersACardOverAStyle(PlaceholderStyle style)
    {
        if (FfmpegHarness.Instance is not { } ffmpeg)
        {
            return;
        }

        var look = new BreakLook { Style = style, MediaPath = style == PlaceholderStyle.Custom ? Image(ffmpeg, "custom.png") : string.Empty };
        var output = Path.Combine(_dir, style + ".mp4");

        Assert.True(await Service(ffmpeg).RenderAsync(Channel(), Episode(), 1280, null, output, look));

        AssertBreak(ffmpeg, output);
        if (Environment.GetEnvironmentVariable("LIVECHANNELS_BUMPER_PREVIEW") is { Length: > 0 } folder)
        {
            Directory.CreateDirectory(folder);
            ffmpeg.Frame(output, Path.Combine(folder, "break-" + style + ".png"), 8.0);
        }
    }

    [Fact]
    public void StyledCardsAreKeptApartFromTheUpNextCard()
    {
        if (FfmpegHarness.Instance is not { } ffmpeg)
        {
            return;
        }

        var service = Service(ffmpeg);
        var program = Episode();
        service.Prepare(Channel(), program, 1280, null);
        string? plain = null;
        for (var i = 0; i < 600 && plain is null; i++)
        {
            Thread.Sleep(100);
            plain = service.TryGetCached(Channel(), program, 1280, null);
        }

        Assert.NotNull(plain);

        // A styled card has its own place in the cache, so the Up Next card is never played in its stead.
        Assert.Null(service.TryGetCached(Channel(), program, 1280, null, new BreakLook { Style = PlaceholderStyle.Rain }));
        Assert.Equal(plain, service.TryGetCached(Channel(), program, 1280, null, new BreakLook()));
    }

    [Theory]
    [InlineData(false, 4)]
    [InlineData(true, 15)]
    public async Task TurnsAFolderVideoIntoABreak(bool withSound, int seconds)
    {
        if (FfmpegHarness.Instance is not { } ffmpeg)
        {
            return;
        }

        var folder = Path.Combine(_dir, "breaks");
        Directory.CreateDirectory(folder);
        var source = Path.Combine(folder, "ident.mp4");
        var args = new System.Collections.Generic.List<string> { "-hide_banner", "-loglevel", "error", "-y", "-f", "lavfi", "-i", "testsrc2=s=640x480:r=25:d=" + seconds.ToString(CultureInfo.InvariantCulture) };
        if (withSound)
        {
            args.AddRange(["-f", "lavfi", "-i", "sine=frequency=440:d=" + seconds.ToString(CultureInfo.InvariantCulture)]);
        }

        args.AddRange(["-c:v", "libx264", "-pix_fmt", "yuv420p", source]);
        ffmpeg.Exec([.. args]);

        var channel = Channel();
        channel.UpNextLook = new BreakLook { Source = BreakSource.Videos, VideoFolder = folder, VideoOrder = VideoOrder.InOrder };
        var program = Episode();
        var service = Service(ffmpeg);
        service.PrepareBreak(channel, program, transition: false, 1280, null, TimeSpan.Zero, CancellationToken.None);

        string? clip = null;
        var card = true;
        for (var i = 0; i < 600 && clip is null; i++)
        {
            await Task.Delay(100);
            clip = service.TryGetBreak(channel, program, transition: false, 1280, null, out card);
        }

        Assert.NotNull(clip);
        Assert.False(card);
        AssertBreak(ffmpeg, clip!);

        // A pick is played once; the next break picks again.
        Assert.Null(service.TryGetBreak(channel, program, transition: false, 1280, null, out _));
    }

    private static void AssertBreak(FfmpegHarness ffmpeg, string path)
    {
        var video = ffmpeg.Stream(path, "video")!.Value;
        Assert.Equal(1280, video.GetProperty("width").GetInt32());
        Assert.Equal(720, video.GetProperty("height").GetInt32());
        Assert.Equal("30/1", video.GetProperty("r_frame_rate").GetString());
        var duration = double.Parse(video.GetProperty("duration").GetString()!, CultureInfo.InvariantCulture);
        Assert.InRange(duration, 9.9, 10.1);
        var audio = ffmpeg.Stream(path, "audio")!.Value;
        Assert.Equal(2, audio.GetProperty("channels").GetInt32());
        Assert.Equal(string.Empty, ffmpeg.DecodeErrors(path));
    }

    private static Channel Channel() => new() { Id = "c1", Name = "Test", Number = 7 };

    private static ProgramEntry Episode()
        => new(Guid.NewGuid(), "Show - Pilot", null, TimeSpan.FromMinutes(44).Ticks, "/media/e.mkv")
        {
            ItemKind = "Episode",
            SeriesId = Guid.NewGuid(),
            SeriesName = "Show",
            RawName = "Pilot",
            SeasonNumber = 1,
            EpisodeNumber = 1,
            SeriesOfficialRating = "TV-PG",
        };

    private string Image(FfmpegHarness ffmpeg, string name)
    {
        var path = Path.Combine(_dir, name);
        ffmpeg.Exec("-hide_banner", "-loglevel", "error", "-y", "-f", "lavfi", "-i", "testsrc2=s=1280x720:d=1", "-frames:v", "1", path);
        return path;
    }

    private BumperService Service(FfmpegHarness ffmpeg)
    {
        var encoder = Substitute.For<IMediaEncoder>();
        encoder.EncoderPath.Returns(ffmpeg.Ffmpeg);
        encoder.ProbePath.Returns(ffmpeg.Ffprobe);
        var paths = Substitute.For<IApplicationPaths>();
        paths.CachePath.Returns(Path.Combine(_dir, "cache"));
        paths.DataPath.Returns(Path.Combine(_dir, "data"));
        return new BumperService(encoder, paths, NullLogger<BumperService>.Instance);
    }
}
