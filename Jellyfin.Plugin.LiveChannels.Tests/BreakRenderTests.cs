using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.LiveChannels.Models;
using Jellyfin.Plugin.LiveChannels.Services;
using Jellyfin.Plugin.LiveChannels.Utilities;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.MediaEncoding;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Xunit;

namespace Jellyfin.Plugin.LiveChannels.Tests;

/// <summary>
/// Renders real Next up cards with jellyfin-ffmpeg: over placeholder styles and a custom image, and as a still for
/// the settings preview. Set <c>LIVECHANNELS_BUMPER_PREVIEW</c> to a folder to also save a still of each card, for
/// looking at. Skipped quietly without jellyfin-ffmpeg.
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
        for (var i = 0; i < 2400 && plain is null; i++)
        {
            Thread.Sleep(100);
            plain = service.TryGetCached(Channel(), program, 1280, null);
        }

        Assert.NotNull(plain);

        // A styled card has its own place in the cache, so the Up Next card is never played in its stead.
        Assert.Null(service.TryGetCached(Channel(), program, 1280, null, new BreakLook { Style = PlaceholderStyle.Rain }));
        Assert.Equal(plain, service.TryGetCached(Channel(), program, 1280, null, new BreakLook()));
    }

    [Fact]
    public void PlayedCardsAreDeleted_AndAChannelKeepsOnlyItsNewestFew()
    {
        var paths = Substitute.For<IApplicationPaths>();
        paths.CachePath.Returns(Path.Combine(_dir, "cache"));
        paths.DataPath.Returns(Path.Combine(_dir, "data"));
        using var service = new BumperService(Substitute.For<IMediaEncoder>(), paths, NullLogger<BumperService>.Instance);
        var channel = Path.Combine(PluginPaths.AssetsDir(paths), "bumpers", "ch5");
        Directory.CreateDirectory(channel);

        string Card(int age)
        {
            var card = Path.Combine(channel, Guid.NewGuid().ToString("N") + "-" + age.ToString("x8", CultureInfo.InvariantCulture) + ".mp4");
            File.WriteAllText(card, "card");
            File.WriteAllText(card + ".shape", "Poster");
            File.SetLastWriteTimeUtc(card, DateTime.UtcNow.AddMinutes(-age));
            return card;
        }

        var cards = Enumerable.Range(0, 6).Select(Card).ToList();
        var layer = Path.Combine(channel, "layer-0123abcd.mp4");
        File.WriteAllText(layer, "layer");
        Assert.True(BumperService.IsCard(cards[0]));
        Assert.False(BumperService.IsCard(layer));

        // Only the newest cards stay; the layer is not a card and is left alone.
        service.TrimCards(channel);
        Assert.Equal(cards.Take(BumperService.CardsKept), cards.Where(File.Exists));
        Assert.True(File.Exists(layer));
        Assert.False(File.Exists(cards[^1] + ".shape"));

        // Only the newest layers stay too.
        var layers = Enumerable.Range(1, 3).Select(age =>
        {
            var older = Path.Combine(channel, "layer-" + age.ToString("x8", CultureInfo.InvariantCulture) + ".mp4");
            File.WriteAllText(older, "layer");
            File.SetLastWriteTimeUtc(older, DateTime.UtcNow.AddMinutes(-age));
            return older;
        }).ToList();
        service.TrimLayers(channel);
        Assert.Equal(new[] { layer, layers[0] }, new[] { layer }.Concat(layers).Where(File.Exists));

        // A card that has played is deleted with its sidecar.
        service.Release(cards[0]);
        Assert.False(File.Exists(cards[0]));
        Assert.False(File.Exists(cards[0] + ".shape"));

        // Nothing outside the cards' own folder is ever deleted.
        var outside = Path.Combine(_dir, Guid.NewGuid().ToString("N") + "-00000000.mp4");
        File.WriteAllText(outside, "x");
        service.Release(outside);
        Assert.True(File.Exists(outside));
    }

    [Fact]
    public async Task RendersAGifForThePreview()
    {
        if (FfmpegHarness.Instance is not { } ffmpeg)
        {
            return;
        }

        var gif = await Service(ffmpeg).RenderPreviewAsync(Channel(), Episode(), new BreakLook { Style = PlaceholderStyle.Rain }, null, CancellationToken.None);

        Assert.NotNull(gif);
        Assert.True(gif!.Length > 1000);
        Assert.Equal("GIF8"u8.ToArray(), gif[..4]);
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
