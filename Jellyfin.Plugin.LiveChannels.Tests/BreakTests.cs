using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Jellyfin.Plugin.LiveChannels.Configuration;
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
/// Tests for breaks: where the daypart chain places transition breaks, how break looks are checked and saved, and
/// the arguments and folder reads behind them.
/// </summary>
public sealed class BreakTests : IDisposable
{
    private static readonly DateTime Midnight = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
    private static readonly TimeSpan Hour = TimeSpan.FromHours(1);
    private static readonly long Break = TimeSpan.FromSeconds(10).Ticks;

    // One custom window, 02:00 to 04:00, so the chain changes window twice in its first six hours.
    private static readonly ResolvedRatingBlock[] Blocks =
    {
        new(RatingWindow.Unrestricted, AllDay: false, 2 * 60, 4 * 60),
    };

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "lc-breaks-" + Guid.NewGuid().ToString("N")[..8]);

    public BreakTests()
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

    [Fact]
    public void Transitions_OpenTheFirstSlotInEachNewWindow()
    {
        var loop = Enumerable.Range(0, 8).Select(i => Item("item" + i, Hour)).ToList();

        var schedule = Walk(loop, transitionTicks: Break);

        var transitions = schedule.Where(s => s.IsTransition).ToList();
        Assert.Equal([Midnight.AddHours(2), Midnight.AddHours(4) + TimeSpan.FromTicks(Break)], transitions.Select(s => s.Start));
        Assert.All(transitions, s => Assert.Equal(TimeSpan.FromTicks(Break), s.Lead));
        Assert.All(schedule.Where(s => !s.IsTransition), s => Assert.Equal(TimeSpan.Zero, s.Lead));

        // The transition's slot grows by its break, so the item itself still airs whole.
        var first = transitions[0];
        Assert.Equal(first.Start + Hour + TimeSpan.FromTicks(Break), first.Stop);
    }

    [Fact]
    public void Transitions_Off_PlaceNoBreaks()
    {
        var loop = Enumerable.Range(0, 8).Select(i => Item("item" + i, Hour)).ToList();

        var schedule = Walk(loop, transitionTicks: 0);

        Assert.DoesNotContain(schedule, s => s.IsTransition || s.Lead > TimeSpan.Zero);
    }

    [Fact]
    public void Transitions_TakeThePlaceOfTheUpNextBreak()
    {
        var loop = new ProgramLoop(Enumerable.Range(0, 8).Select(i => Item("item" + i, Hour)).ToList(), null, Break);

        var schedule = Walk(loop, transitionTicks: Break);

        Assert.All(schedule, s => Assert.Equal(TimeSpan.FromTicks(Break), s.Lead));
        Assert.Equal(2, schedule.Count(s => s.IsTransition));
    }

    [Fact]
    public void Transitions_FollowAPlaceholderWindow()
    {
        var loop = Enumerable.Range(0, 8).Select(i => Item("item" + i, Hour)).ToList();
        var windows = new PlaceholderWindows([new RatingBlock { IsPlaceholder = true, Period = RatingBlockPeriod.Custom, StartMinutes = 60, EndMinutes = 90 }], TimeZoneInfo.Utc);

        var schedule = DaypartSchedule.BuildResumable(loop, [], 0, TimeZoneInfo.Utc, Midnight, Midnight, Midnight.AddHours(4), "ch", null, out _, exactStart: true, placeholders: windows, transitionTicks: Break);

        var after = schedule.Single(s => s.Start == Midnight.AddMinutes(90));
        Assert.True(after.IsTransition);
        Assert.Single(schedule, s => s.IsTransition);
    }

    [Fact]
    public void Transitions_AResumedWalkMatchesAFreshOne()
    {
        var loop = Enumerable.Range(0, 5).Select(i => Item("item" + i, TimeSpan.FromMinutes(50))).ToList();
        var whole = Walk(loop, transitionTicks: Break, hours: 12);

        var first = DaypartSchedule.BuildResumable(loop, Blocks, 0, TimeZoneInfo.Utc, Midnight, Midnight, Midnight.AddHours(3), "ch", null, out var state, transitionTicks: Break);
        var second = DaypartSchedule.BuildResumable(loop, Blocks, 0, TimeZoneInfo.Utc, Midnight, state.TimeUtc, Midnight.AddHours(12), "ch", state, out _, transitionTicks: Break);

        var joined = first.Concat(second).ToList();
        Assert.Equal(whole.Select(s => (s.Start, s.IsTransition, s.Lead)), joined.Select(s => (s.Start, s.IsTransition, s.Lead)));
    }

    [Fact]
    public void WindowKey_TellsWindowsApart()
    {
        Assert.Equal(0, DaypartSchedule.WindowKey(Blocks, 60));
        Assert.NotEqual(0, DaypartSchedule.WindowKey(Blocks, 150));
        Assert.Equal(0, DaypartSchedule.WindowKey([new(RatingWindow.Unrestricted, AllDay: true, 0, 0)], 150));
    }

    [Fact]
    public void Validator_AcceptsTheDefaults()
        => ConfigurationValidator.Validate(WithChannel(Channel()));

    [Fact]
    public void Validator_RejectsAVideoBreakWithNoFolder()
    {
        var channel = Channel();
        channel.TransitionLook = new BreakLook { Source = BreakSource.Videos };
        Assert.Throws<ArgumentException>(() => ConfigurationValidator.Validate(WithChannel(channel)));
    }

    [Fact]
    public void Validator_RejectsACustomCardWithNoFile()
    {
        var channel = Channel();
        channel.UpNextLook = new BreakLook { Style = PlaceholderStyle.Custom };
        Assert.Throws<ArgumentException>(() => ConfigurationValidator.Validate(WithChannel(channel)));
    }

    [Fact]
    public void Validator_RejectsAnUnknownSource()
    {
        var channel = Channel();
        channel.UpNextLook = new BreakLook { Source = (BreakSource)7 };
        Assert.Throws<ArgumentException>(() => ConfigurationValidator.Validate(WithChannel(channel)));
    }

    [Fact]
    public void Validator_FillsALookAClientLeftOut_AndTrimsItsPaths()
    {
        var channel = Channel();
        channel.UpNextLook = null!;
        channel.TransitionLook = new BreakLook { Source = BreakSource.Videos, VideoFolder = "  /breaks  " };

        ConfigurationValidator.Validate(WithChannel(channel));

        Assert.NotNull(channel.UpNextLook);
        Assert.Equal("/breaks", channel.TransitionLook.VideoFolder);
    }

    [Fact]
    public void Looks_DoNotAffectTheSchedule_ButTransitionsDo()
    {
        var stored = WithChannel(Channel());
        var looks = WithChannel(Channel());
        looks.Channels[0].UpNextLook.Style = PlaceholderStyle.Rain;
        looks.Channels[0].TransitionLook = new BreakLook { Source = BreakSource.Videos, VideoFolder = "/breaks" };
        Assert.False(Plugin.AffectsSchedule(looks, stored));

        var transitions = WithChannel(Channel());
        transitions.Channels[0].ShowTransitions = true;
        Assert.True(Plugin.AffectsSchedule(transitions, stored));
    }

    [Fact]
    public void LookFor_PicksTheBreaksLook()
    {
        var channel = Channel();
        Assert.Same(channel.UpNextLook, channel.LookFor(false));
        Assert.Same(channel.TransitionLook, channel.LookFor(true));
        Assert.Equal(PlaceholderStyle.Default, channel.UpNextLook.Style);
        Assert.Equal(PlaceholderStyle.Static, channel.TransitionLook.Style);
        Assert.False(channel.ShowTransitions);
    }

    [Fact]
    public void VideoClipArguments_FitTheFrameAndHoldTheLength()
    {
        var withSound = string.Join(' ', BumperArguments.BuildVideoClipArguments("/v/a.mp4", 1280, 720, ownSound: true, "/out.mp4"));
        Assert.Contains("-t 10 -i /v/a.mp4", withSound, StringComparison.Ordinal);
        Assert.Contains("force_original_aspect_ratio=decrease", withSound, StringComparison.Ordinal);
        Assert.Contains("pad=1280:720", withSound, StringComparison.Ordinal);
        Assert.Contains("tpad=stop_mode=add:stop_duration=10", withSound, StringComparison.Ordinal);
        Assert.Contains("[0:a:0]", withSound, StringComparison.Ordinal);
        Assert.DoesNotContain("anullsrc", withSound, StringComparison.Ordinal);

        var silent = string.Join(' ', BumperArguments.BuildVideoClipArguments("/v/a.mp4", 1280, 720, ownSound: false, "/out.mp4"));
        Assert.Contains("anullsrc", silent, StringComparison.Ordinal);
        Assert.DoesNotContain("[0:a", silent, StringComparison.Ordinal);
    }

    [Fact]
    public void BackgroundArguments_DrawNoPanelOrLogo()
    {
        var layers = PlaceholderArguments.Layers(PlaceholderStyle.Static, Path.Combine(_dir, "s"), 1280, 720);
        var bare = string.Join(' ', PlaceholderArguments.BuildBackgroundArguments(layers, null, "/out.mp4"));
        var scene = string.Join(' ', PlaceholderArguments.BuildSceneArguments(layers, null, null, true, true, "/out.mp4"));

        Assert.Contains("color=black@0.85", scene, StringComparison.Ordinal);
        Assert.DoesNotContain("color=black@0.85", bare, StringComparison.Ordinal);
    }

    [Fact]
    public void ListVideos_TakesVideosInNameOrder()
    {
        foreach (var name in new[] { "b.mkv", "A.mp4", "notes.txt", "c.MOV", "cover.jpg" })
        {
            File.WriteAllText(Path.Combine(_dir, name), string.Empty);
        }

        Assert.Equal(["A.mp4", "b.mkv", "c.MOV"], BumperService.ListVideos(_dir).Select(Path.GetFileName));
        Assert.Empty(BumperService.ListVideos(Path.Combine(_dir, "missing")));
    }

    [Fact]
    public void NextInOrder_StartsOverAfterTheLast()
    {
        var service = Service();
        Assert.Equal([0, 1, 2, 0, 1], Enumerable.Range(0, 5).Select(_ => service.NextInOrder("ch|transition|/breaks", 3)));
        Assert.Equal(0, service.NextInOrder("other", 3));
    }

    private static IReadOnlyList<ScheduledProgram> Walk(IReadOnlyList<ProgramEntry> loop, long transitionTicks, int hours = 6)
        => DaypartSchedule.BuildResumable(loop, Blocks, 0, TimeZoneInfo.Utc, Midnight, Midnight, Midnight.AddHours(hours), "ch", null, out _, exactStart: true, transitionTicks: transitionTicks);

    private static ProgramEntry Item(string title, TimeSpan length)
        => new(Guid.NewGuid(), title, null, length.Ticks, "/media/" + title + ".mkv");

    private static Channel Channel()
        => new() { Id = "id1", Name = "Ch1", Number = 1, Sources = { new LibrarySource { LibraryId = "lib" } } };

    private static PluginConfiguration WithChannel(Channel channel)
    {
        var config = new PluginConfiguration();
        config.Channels.Add(channel);
        return config;
    }

    private BumperService Service()
    {
        var paths = Substitute.For<IApplicationPaths>();
        paths.CachePath.Returns(Path.Combine(_dir, "cache"));
        paths.DataPath.Returns(Path.Combine(_dir, "data"));
        return new BumperService(Substitute.For<IMediaEncoder>(), paths, NullLogger<BumperService>.Instance);
    }
}
