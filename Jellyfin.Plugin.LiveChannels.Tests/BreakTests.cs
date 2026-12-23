using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Jellyfin.Plugin.LiveChannels.Configuration;
using Jellyfin.Plugin.LiveChannels.Models;
using Jellyfin.Plugin.LiveChannels.Services;
using Jellyfin.Plugin.LiveChannels.Utilities;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.IO;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Model.Globalization;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Xunit;

namespace Jellyfin.Plugin.LiveChannels.Tests;

/// <summary>
/// Tests for Next up cards and bumpers: which slots open with a card, where bumpers go and which video each plays,
/// how both schedule paths place them, how a rebuild keeps a bumper on air, and how the settings are checked.
/// </summary>
[Collection(ScheduleCacheCollection.Name)]
public sealed class BreakTests : IDisposable
{
    private static readonly DateTime Midnight = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
    private static readonly TimeSpan Hour = TimeSpan.FromHours(1);
    private static readonly TimeSpan Card = BumperService.BumperLength;
    private static readonly TimeSpan BumperLength = TimeSpan.FromSeconds(30);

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

    [Theory]
    [InlineData(NextUpPlacement.BeforeBumpers, false, false, true)]
    [InlineData(NextUpPlacement.BeforeBumpers, false, true, true)]
    [InlineData(NextUpPlacement.BeforeBumpers, true, false, false)]
    [InlineData(NextUpPlacement.AfterBumpers, false, false, true)]
    [InlineData(NextUpPlacement.AfterBumpers, false, true, false)]
    [InlineData(NextUpPlacement.AfterBumpers, true, false, true)]
    [InlineData(NextUpPlacement.Disabled, false, false, false)]
    [InlineData(NextUpPlacement.Disabled, true, false, false)]
    public void NextUp_OpensTheSlotsItsPlacementNames(NextUpPlacement placement, bool afterBumper, bool isBumper, bool opens)
        => Assert.Equal(opens, placement.Opens(afterBumper, isBumper));

    [Fact]
    public void Interleave_AfterEveryItem_PutsABumperAfterEachItem()
    {
        var items = Items(4);
        var pool = Pool(2);

        var loop = BumperPicks.Interleave(items, pool, BumperPlacement.AfterEveryItem, VideoOrder.InOrder, "ch");

        Assert.Equal(8, loop.Count);
        Assert.Equal([false, true, false, true, false, true, false, true], loop.Select(e => e.IsBumper));
        Assert.Equal([pool[0], pool[1], pool[0], pool[1]], loop.Where(e => e.IsBumper));
    }

    [Fact]
    public void Interleave_Random_PutsAboutOneInThree_TheSameEveryBuild()
    {
        var items = Items(300);
        var pool = Pool(3);

        var first = BumperPicks.Interleave(items, pool, BumperPlacement.Random, VideoOrder.Random, "ch");
        var again = BumperPicks.Interleave(items, pool, BumperPlacement.Random, VideoOrder.Random, "ch");

        var bumpers = first.Count(e => e.IsBumper);
        Assert.InRange(bumpers, 60, 140);
        Assert.Equal(first, again);
        for (var i = 1; i < first.Count; i++)
        {
            Assert.False(first[i].IsBumper && first[i - 1].IsBumper);
        }
    }

    [Fact]
    public void Interleave_LeavesTheLoopAlone_WhenItPlacesNoBumpers()
    {
        var items = Items(4);
        Assert.Same(items, BumperPicks.Interleave(items, Pool(2), BumperPlacement.Disabled, VideoOrder.Random, "ch"));
        Assert.Same(items, BumperPicks.Interleave(items, Array.Empty<ProgramEntry>(), BumperPlacement.AfterEveryItem, VideoOrder.Random, "ch"));
    }

    [Fact]
    public void Interleave_BetweenBlocks_PutsABumperAfterEachSeriesBlockAndEachMovie()
    {
        var show = Guid.NewGuid();
        var other = Guid.NewGuid();
        ProgramEntry Episode(Guid series, string title) => new(Guid.NewGuid(), title, null, Hour.Ticks, "/media/" + title + ".mkv") { SeriesId = series };
        var items = new List<ProgramEntry> { Episode(show, "a1"), Episode(show, "a2"), Items(1)[0], Episode(other, "b1"), Items(1)[0] };

        var loop = BumperPicks.Interleave(items, Pool(2), BumperPlacement.BetweenBlocks, VideoOrder.InOrder, "ch", blockSize: 2);

        Assert.Equal(["a1", "a2", "Bumper", "item0", "Bumper", "b1", "Bumper", "item0", "Bumper"], loop.Select(e => e.IsBumper ? "Bumper" : e.Title));
    }

    [Fact]
    public void Interleave_BetweenBlocks_SplitsOneSeriesByEpisodesPerBlock()
    {
        var show = Guid.NewGuid();
        var items = Enumerable.Range(1, 6).Select(i => new ProgramEntry(Guid.NewGuid(), "e" + i, null, Hour.Ticks, "/media/e" + i + ".mkv") { SeriesId = show }).ToList();

        var loop = BumperPicks.Interleave(items, Pool(1), BumperPlacement.BetweenBlocks, VideoOrder.InOrder, "ch", blockSize: 2);

        Assert.Equal(["e1", "e2", "Bumper", "e3", "e4", "Bumper", "e5", "e6", "Bumper"], loop.Select(e => e.IsBumper ? "Bumper" : e.Title));
    }

    [Fact]
    public void Pick_InOrder_StartsOverAfterTheLast()
    {
        var pool = Pool(3);
        Assert.Equal([pool[0], pool[1], pool[2], pool[0], pool[1]], Enumerable.Range(0, 5).Select(i => BumperPicks.Pick(pool, VideoOrder.InOrder, i, "ch")));
    }

    [Fact]
    public void Pick_Random_NeverPlaysTheSameVideoTwiceInARow()
    {
        var pool = Pool(3);
        var picks = Enumerable.Range(0, 200).Select(i => BumperPicks.Pick(pool, VideoOrder.Random, i, "ch")).ToList();

        for (var i = 1; i < picks.Count; i++)
        {
            Assert.NotSame(picks[i - 1], picks[i]);
        }

        Assert.Equal(3, picks.Distinct().Count());
    }

    [Theory]
    [InlineData(NextUpPlacement.BeforeBumpers, true, false)]
    [InlineData(NextUpPlacement.AfterBumpers, false, true)]
    public void Loop_OpensEachSlotByWhatCameBefore(NextUpPlacement placement, bool cardAfterItem, bool cardAfterBumper)
    {
        var interleaved = BumperPicks.Interleave(Items(3), Pool(1), BumperPlacement.AfterEveryItem, VideoOrder.InOrder, "ch");
        var loop = new ProgramLoop(interleaved, Midnight, Card.Ticks, placement);

        var schedule = ScheduleCalculator.BuildSchedule(loop, Midnight, Midnight.AddHours(3), Midnight);

        // A bumper follows an item, and an item follows a bumper.
        Assert.All(schedule.Where(s => s.Program.IsBumper), s => Assert.Equal(cardAfterItem ? Card : TimeSpan.Zero, s.Lead));
        Assert.All(schedule.Where(s => !s.Program.IsBumper), s => Assert.Equal(cardAfterBumper ? Card : TimeSpan.Zero, s.Lead));
        for (var i = 1; i < schedule.Count; i++)
        {
            Assert.Equal(schedule[i - 1].Stop, schedule[i].Start);
        }
    }

    [Theory]
    [InlineData(NextUpPlacement.BeforeBumpers)]
    [InlineData(NextUpPlacement.AfterBumpers)]
    public void Loop_PlaysOneCardBetweenTwoItems_WithOrWithoutABumper(NextUpPlacement placement)
    {
        // An item's id decides whether a bumper follows it, so fixed ids keep some bumpers in every run.
        var items = Enumerable.Range(1, 12).Select(i => new ProgramEntry(new Guid(i, 0, 0, new byte[8]), "item" + i, null, Hour.Ticks, "/media/item" + i + ".mkv")).ToList();
        var interleaved = BumperPicks.Interleave(items, Pool(2), BumperPlacement.Random, VideoOrder.InOrder, "ch");
        var loop = new ProgramLoop(interleaved, Midnight, Card.Ticks, placement);

        var schedule = ScheduleCalculator.BuildSchedule(loop, Midnight, Midnight.AddHours(24), Midnight);

        // Every stretch from one item to the next (a bumper in between or not) holds exactly one card.
        var cards = 0;
        var gaps = 0;
        foreach (var slot in schedule.Skip(1))
        {
            cards += slot.Lead > TimeSpan.Zero ? 1 : 0;
            if (!slot.Program.IsBumper)
            {
                Assert.Equal(1, cards);
                cards = 0;
                gaps++;
            }
        }

        Assert.Contains(schedule, s => s.Program.IsBumper);
        Assert.True(gaps > 10);
    }

    [Fact]
    public void Loop_WithNextUpDisabled_CarriesNoLead()
    {
        var loop = new ProgramLoop(Items(2), Midnight, Card.Ticks, NextUpPlacement.Disabled);
        Assert.Equal(0, loop.LeadTicks);
    }

    [Fact]
    public void Daypart_BetweenBlocks_PutsABumperAfterEachBlock()
    {
        var series = Guid.NewGuid();
        var items = Enumerable.Range(0, 8).Select(i => new ProgramEntry(Guid.NewGuid(), "ep" + i, null, Hour.Ticks, "/media/ep" + i + ".mkv") { SeriesId = series, SeasonNumber = 1, EpisodeNumber = i + 1 }).ToList();
        var loop = new ProgramLoop(items, null, 0, NextUpPlacement.BeforeBumpers, Pool(2));

        var schedule = DaypartSchedule.BuildResumable(loop, [], 0, TimeZoneInfo.Utc, Midnight, Midnight, Midnight.AddHours(6), "ch", null, out _, maxBlock: 2, exactStart: true, bumperPlacement: BumperPlacement.BetweenBlocks);

        // The chain opens on its start item alone, then picks blocks of two.
        Assert.Equal(["ep0", "Bumper", "ep1", "ep2", "Bumper", "ep3", "ep4", "Bumper"], schedule.Take(8).Select(s => s.Program.IsBumper ? "Bumper" : s.Program.Title));
        Assert.All(schedule.Where(s => s.Program.IsBumper), s => Assert.Equal(s.Start + BumperLength, s.Stop));
        for (var i = 1; i < schedule.Count; i++)
        {
            Assert.Equal(schedule[i - 1].Stop, schedule[i].Start);
        }
    }

    [Fact]
    public void Daypart_AfterEveryItem_AlternatesItemsAndBumpers()
    {
        var schedule = Walk(Items(8), BumperPlacement.AfterEveryItem);

        Assert.Equal(schedule.Select((_, i) => i % 2 == 1), schedule.Select(s => s.Program.IsBumper));
    }

    [Fact]
    public void Daypart_Disabled_PlacesNoBumpers()
        => Assert.DoesNotContain(Walk(Items(8), BumperPlacement.Disabled), s => s.Program.IsBumper);

    [Theory]
    [InlineData(NextUpPlacement.BeforeBumpers, true, false)]
    [InlineData(NextUpPlacement.AfterBumpers, false, true)]
    public void Daypart_CardsFollowTheNextUpPlacement(NextUpPlacement placement, bool cardOnBumper, bool cardOnItem)
    {
        var loop = new ProgramLoop(Items(8), null, Card.Ticks, placement, Pool(2));

        var schedule = DaypartSchedule.BuildResumable(loop, Blocks, 0, TimeZoneInfo.Utc, Midnight, Midnight, Midnight.AddHours(6), "ch", null, out _, exactStart: true, bumperPlacement: BumperPlacement.AfterEveryItem);

        Assert.All(schedule.Where(s => s.Program.IsBumper), s => Assert.Equal(cardOnBumper ? Card : TimeSpan.Zero, s.Lead));
        Assert.All(schedule.Skip(1).Where(s => !s.Program.IsBumper), s => Assert.Equal(cardOnItem ? Card : TimeSpan.Zero, s.Lead));
    }

    [Fact]
    public void Daypart_LeavesOutABumperThatWouldRunIntoAPlaceholder()
    {
        var loop = new ProgramLoop(Items(8, TimeSpan.FromMinutes(30) - BumperLength), null, 0, NextUpPlacement.BeforeBumpers, Pool(1));
        var windows = new PlaceholderWindows([new RatingBlock { IsPlaceholder = true, Period = RatingBlockPeriod.Custom, StartMinutes = 60, EndMinutes = 90 }], TimeZoneInfo.Utc);

        var schedule = DaypartSchedule.BuildResumable(loop, [], 0, TimeZoneInfo.Utc, Midnight, Midnight, Midnight.AddHours(3), "ch", null, out _, exactStart: true, placeholders: windows, bumperPlacement: BumperPlacement.AfterEveryItem);

        var window = (Start: Midnight.AddMinutes(60), Stop: Midnight.AddMinutes(90));
        Assert.DoesNotContain(schedule, s => s.Program.IsBumper && s.Start < window.Stop && s.Stop > window.Start);
        Assert.Contains(schedule, s => s.Program.IsBumper);
    }

    [Fact]
    public void Daypart_AResumedWalkMatchesAFreshOne()
    {
        var loop = new ProgramLoop(Items(5, TimeSpan.FromMinutes(50)), null, Card.Ticks, NextUpPlacement.BeforeBumpers, Pool(3));
        var whole = DaypartSchedule.BuildResumable(loop, Blocks, 0, TimeZoneInfo.Utc, Midnight, Midnight, Midnight.AddHours(12), "ch", null, out _, bumperPlacement: BumperPlacement.Random);

        var first = DaypartSchedule.BuildResumable(loop, Blocks, 0, TimeZoneInfo.Utc, Midnight, Midnight, Midnight.AddHours(3), "ch", null, out var state, bumperPlacement: BumperPlacement.Random);
        var second = DaypartSchedule.BuildResumable(loop, Blocks, 0, TimeZoneInfo.Utc, Midnight, state.TimeUtc, Midnight.AddHours(12), "ch", state, out _, bumperPlacement: BumperPlacement.Random);

        var joined = first.Concat(second).ToList();
        Assert.Equal(whole.Select(s => (s.Start, s.Program.ItemId, s.Lead)), joined.Select(s => (s.Start, s.Program.ItemId, s.Lead)));
    }

    [Fact]
    public void WindowKey_TellsWindowsApart()
    {
        Assert.Equal(0, DaypartSchedule.WindowKey(Blocks, 60));
        Assert.NotEqual(0, DaypartSchedule.WindowKey(Blocks, 150));
        Assert.Equal(0, DaypartSchedule.WindowKey([new(RatingWindow.Unrestricted, AllDay: true, 0, 0)], 150));
    }

    [Fact]
    public void Splice_DuringABumper_KeepsItOnAirAndTheComingItemNext()
    {
        var service = Create();
        var channel = new Channel { Id = "c", Number = 51, BumperPlacement = BumperPlacement.AfterEveryItem };
        var items = Items(3);
        var pool = Pool(2);
        var before = new ProgramLoop(BumperPicks.Interleave(items, pool, BumperPlacement.AfterEveryItem, VideoOrder.InOrder, "c"), Midnight, Card.Ticks, NextUpPlacement.BeforeBumpers, pool);
        var airing = ScheduleCalculator.BuildSchedule(before, Midnight, Midnight.AddHours(2), Midnight).First(s => s.Program.IsBumper);
        var now = airing.Start + TimeSpan.FromSeconds(15);

        var rebuilt = BumperPicks.Interleave(items, pool, BumperPlacement.AfterEveryItem, VideoOrder.Random, "other");
        var after = service.Splice(channel, before, rebuilt, now, Card.Ticks, pool);

        var schedule = ScheduleCalculator.BuildSchedule(after, now, now.AddHours(1), ScheduleCalculator.AnchorFor(after));
        Assert.Same(airing.Program, schedule[0].Program);
        Assert.Equal(airing.Start, schedule[0].Start);
        Assert.Equal(airing.Stop, schedule[0].Stop);
        Assert.Same(items[1], schedule[1].Program);
        Assert.Equal(airing.Stop, schedule[1].Start);
    }

    [Fact]
    public void Library_ListsVideosInNameOrder()
    {
        foreach (var name in new[] { "b.mkv", "A.mp4", "notes.txt", "c.MOV", "cover.jpg" })
        {
            File.WriteAllText(Path.Combine(_dir, name), string.Empty);
        }

        Assert.Equal(["A.mp4", "b.mkv", "c.MOV"], BumperLibrary.ListVideos(_dir).Select(Path.GetFileName));
        Assert.Equal(["b.mkv"], BumperLibrary.ListVideos(Path.Combine(_dir, "b.mkv")).Select(Path.GetFileName));
        Assert.Empty(BumperLibrary.ListVideos(Path.Combine(_dir, "notes.txt")));
        Assert.Empty(BumperLibrary.ListVideos(Path.Combine(_dir, "missing")));
    }

    [Fact]
    public void Library_ReadsWhatAVideoHolds()
    {
        const string Json = """
            {
              "streams": [
                { "codec_type": "video", "codec_name": "mjpeg", "disposition": { "attached_pic": 1 } },
                { "codec_type": "video", "codec_name": "h264", "height": 1080, "pix_fmt": "yuv420p", "bits_per_raw_sample": "8", "color_transfer": "bt709", "disposition": { "attached_pic": 0 } },
                { "codec_type": "audio", "codec_name": "aac", "channels": 2 }
              ],
              "format": { "duration": "12.5" }
            }
            """;

        var probe = BumperLibrary.Parse(Json);

        Assert.NotNull(probe);
        Assert.Equal(TimeSpan.FromSeconds(12.5), probe!.Duration);
        Assert.Equal(1080, probe.Height);
        Assert.Equal("h264", probe.VideoCodec);
        Assert.Equal(8, probe.BitDepth);
        Assert.False(probe.IsHdr);
        Assert.True(probe.HasAudio);
        Assert.Equal("aac", probe.AudioCodec);
        Assert.Equal(2, probe.AudioChannels);
        Assert.Null(probe.Title);
        Assert.Equal("Our Ident", BumperLibrary.Parse("""{ "streams": [ { "codec_type": "video" } ], "format": { "duration": "3", "tags": { "TITLE": "Our Ident" } } }""")!.Title);

        Assert.Null(BumperLibrary.Parse("""{ "streams": [ { "codec_type": "audio" } ], "format": { "duration": "3" } }"""));
        Assert.Null(BumperLibrary.Parse("""{ "streams": [ { "codec_type": "video" } ] }"""));
        Assert.Null(BumperLibrary.Parse("not json"));
    }

    [Fact]
    public void Library_EntriesAreBumpers_KnownByTheirPath()
    {
        var probe = new BumperLibrary.Probe(BumperLength, 720, "h264", 8, "yuv420p", null, null, false, false, null, null);

        var entry = BumperLibrary.Entry("/bumpers/a.mp4", "Station ID", probe);

        Assert.True(entry.IsBumper);
        Assert.Equal("Bumper", entry.ItemKind);
        Assert.Equal("Station ID · a", entry.Title);
        Assert.Equal("Station ID · Big Night", BumperLibrary.Entry("/bumpers/a.mp4", "Station ID", probe with { Title = " Big Night " }).Title);
        Assert.Equal(BumperLength.Ticks, entry.DurationTicks);
        Assert.True(entry.IsVideoOnly);
        Assert.Equal(BumperLibrary.IdOf("/bumpers/a.mp4"), entry.ItemId);
        Assert.NotEqual(BumperLibrary.IdOf("/bumpers/b.mp4"), entry.ItemId);
    }

    [Fact]
    public void Library_HasNoBumpers_WhenTheChannelPlacesNone()
    {
        var library = new BumperLibrary(null, NullLogger<BumperLibrary>.Instance);
        Assert.Empty(library.PoolFor(new Channel { BumperPath = _dir }));
        Assert.Empty(library.PoolFor(new Channel { BumperPlacement = BumperPlacement.Random }));
    }

    [Fact]
    public void Library_HasNoBumpers_WhenTheFolderCannotBeRead()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var locked = Path.Combine(_dir, "locked");
        Directory.CreateDirectory(locked);
        File.WriteAllText(Path.Combine(locked, "a.mp4"), "x");
        File.SetUnixFileMode(locked, UnixFileMode.None);
        try
        {
            if (Environment.UserName == "root")
            {
                return; // Root reads it anyway.
            }

            var library = new BumperLibrary(null, NullLogger<BumperLibrary>.Instance);
            Assert.Empty(library.PoolFor(new Channel { Name = "Locked", BumperPlacement = BumperPlacement.Random, BumperPath = locked }));
        }
        finally
        {
            File.SetUnixFileMode(locked, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    [Fact]
    public void Validator_AcceptsTheDefaults()
        => ConfigurationValidator.Validate(WithChannel(Channel()));

    [Fact]
    public void Validator_RejectsBumpersWithNoPath()
    {
        var channel = Channel();
        channel.BumperPlacement = BumperPlacement.Random;
        Assert.Throws<ArgumentException>(() => ConfigurationValidator.Validate(WithChannel(channel)));
    }

    [Fact]
    public void Validator_RejectsACustomCardWithNoFile_UnlessCardsAreOff()
    {
        var channel = Channel();
        channel.NextUpLook = new BreakLook { Style = PlaceholderStyle.Custom };
        Assert.Throws<ArgumentException>(() => ConfigurationValidator.Validate(WithChannel(channel)));

        channel.NextUpPlacement = NextUpPlacement.Disabled;
        ConfigurationValidator.Validate(WithChannel(channel));
    }

    [Fact]
    public void Validator_RejectsAnUnknownPlacement()
    {
        var channel = Channel();
        channel.BumperPlacement = (BumperPlacement)7;
        Assert.Throws<ArgumentException>(() => ConfigurationValidator.Validate(WithChannel(channel)));
    }

    [Fact]
    public void Validator_FillsALookAClientLeftOut_AndTrimsThePath()
    {
        var channel = Channel();
        channel.NextUpLook = null!;
        channel.BumperPlacement = BumperPlacement.AfterEveryItem;
        channel.BumperPath = "  /bumpers  ";

        ConfigurationValidator.Validate(WithChannel(channel));

        Assert.NotNull(channel.NextUpLook);
        Assert.Equal("/bumpers", channel.BumperPath);
    }

    [Fact]
    public void TheCardLook_DoesNotAffectTheSchedule_ButPlacementsDo()
    {
        var stored = WithChannel(Channel());
        var looks = WithChannel(Channel());
        looks.Channels[0].NextUpLook.Style = PlaceholderStyle.Rain;
        Assert.False(Plugin.AffectsSchedule(looks, stored));

        var nextUp = WithChannel(Channel());
        nextUp.Channels[0].NextUpPlacement = NextUpPlacement.AfterBumpers;
        Assert.True(Plugin.AffectsSchedule(nextUp, stored));

        var bumpers = WithChannel(Channel());
        bumpers.Channels[0].BumperPlacement = BumperPlacement.Random;
        Assert.True(Plugin.AffectsSchedule(bumpers, stored));
    }

    [Fact]
    public void Validator_RejectsACustomWarmUpWithNoFile_UnlessItIsOff()
    {
        var channel = Channel();
        channel.WarmUpLook = new BreakLook { Style = PlaceholderStyle.Custom };
        Assert.Throws<ArgumentException>(() => ConfigurationValidator.Validate(WithChannel(channel)));

        channel.WarmUpPlacement = WarmUpPlacement.Disabled;
        ConfigurationValidator.Validate(WithChannel(channel));
    }

    [Fact]
    public void TheWarmUpCard_DoesNotAffectTheSchedule()
    {
        var changed = WithChannel(Channel());
        changed.Channels[0].WarmUpPlacement = WarmUpPlacement.Disabled;
        changed.Channels[0].WarmUpLook.Style = PlaceholderStyle.Ocean;
        Assert.False(Plugin.AffectsSchedule(changed, WithChannel(Channel())));
    }

    [Fact]
    public void Defaults_ShowCardsBeforeBumpers_AndNoBumpers()
    {
        var channel = Channel();
        Assert.Equal(WarmUpPlacement.OnChannelStart, channel.WarmUpPlacement);
        Assert.Equal(NextUpPlacement.BeforeBumpers, channel.NextUpPlacement);
        Assert.Equal(BumperPlacement.Disabled, channel.BumperPlacement);
        Assert.Equal("Bumper", channel.BumperName);
    }

    [Fact]
    public void ASavedShowBumpersOff_TurnsTheCardsOff()
    {
        var channel = new Channel { ShowBumpers = false };
        Assert.Equal(NextUpPlacement.Disabled, channel.NextUpPlacement);
        Assert.Equal(NextUpPlacement.BeforeBumpers, new Channel { ShowBumpers = true }.NextUpPlacement);
    }

    [Fact]
    public void LeadFor_CountsTheCard_UnlessItIsOff()
    {
        Assert.Equal(Card.Ticks, ChannelService.LeadFor(new Channel()));
        Assert.Equal(Card.Ticks, ChannelService.LeadFor(new Channel { NextUpPlacement = NextUpPlacement.AfterBumpers }));
        Assert.Equal(0, ChannelService.LeadFor(new Channel { NextUpPlacement = NextUpPlacement.Disabled }));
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

    private static IReadOnlyList<ScheduledProgram> Walk(IReadOnlyList<ProgramEntry> items, BumperPlacement placement, int hours = 6)
    {
        var loop = new ProgramLoop(items, null, 0, NextUpPlacement.BeforeBumpers, Pool(2));
        return DaypartSchedule.BuildResumable(loop, Blocks, 0, TimeZoneInfo.Utc, Midnight, Midnight, Midnight.AddHours(hours), "ch", null, out _, exactStart: true, bumperPlacement: placement);
    }

    private static List<ProgramEntry> Items(int count, TimeSpan? length = null)
        => Enumerable.Range(0, count).Select(i => new ProgramEntry(Guid.NewGuid(), "item" + i, null, (length ?? Hour).Ticks, "/media/item" + i + ".mkv")).ToList();

    private static List<ProgramEntry> Pool(int count)
    {
        var probe = new BumperLibrary.Probe(BumperLength, 720, "h264", 8, "yuv420p", null, null, false, true, "aac", 2);
        return Enumerable.Range(0, count).Select(i => BumperLibrary.Entry("/bumpers/" + i + ".mp4", "Bumper", probe)).ToList();
    }

    [Fact]
    public void BumpersHiddenFromTheGuide_FoldIntoTheItemBeforeThem()
    {
        var t0 = new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
        ProgramEntry Entry(string title, bool bumper = false) => new(Guid.NewGuid(), title, null, TimeSpan.FromMinutes(1).Ticks, null) { IsBumper = bumper };
        var schedule = new List<ScheduledProgram>
        {
            new(Entry("Opening bumper", bumper: true), t0, t0.AddMinutes(1)),
            new(Entry("A"), t0.AddMinutes(1), t0.AddMinutes(31)) { Lead = TimeSpan.FromSeconds(10) },
            new(Entry("Bumper", bumper: true), t0.AddMinutes(31), t0.AddMinutes(32)),
            new(Entry("B"), t0.AddMinutes(32), t0.AddMinutes(62)),
        };

        Assert.Same(schedule, LiveChannelsTvService.GuideSlots(schedule, showBumpers: true));

        var slots = LiveChannelsTvService.GuideSlots(schedule, showBumpers: false);
        Assert.Equal(new[] { "A", "B" }, slots.Select(s => s.Program.Title));

        // A bumper that opens the window joins the item after it, whose entry still starts on time.
        Assert.Equal(t0, slots[0].Start);
        Assert.Equal(t0.AddMinutes(1).AddSeconds(10), slots[0].ContentStart);

        // Any other joins the end of the item before it, so the guide still covers every minute.
        Assert.Equal(t0.AddMinutes(32), slots[0].Stop);
        Assert.Equal(t0.AddMinutes(32), slots[1].Start);
    }

    private static Channel Channel()
        => new() { Id = "id1", Name = "Ch1", Number = 1, Sources = { new LibrarySource { LibraryId = "lib" } } };

    private static PluginConfiguration WithChannel(Channel channel)
    {
        var config = new PluginConfiguration();
        config.Channels.Add(channel);
        return config;
    }

    private ChannelService Create()
    {
        var paths = Substitute.For<IApplicationPaths>();
        paths.CachePath.Returns(Path.Combine(_dir, "cache"));
        paths.DataPath.Returns(Path.Combine(_dir, "data"));
        return new(
            Substitute.For<ILibraryManager>(),
            Substitute.For<IMediaSourceManager>(),
            Substitute.For<ISubtitleEncoder>(),
            Substitute.For<IPathManager>(),
            Substitute.For<ILocalizationManager>(),
            Substitute.For<IUserManager>(),
            Substitute.For<IUserDataManager>(),
            paths,
            NullLogger<ChannelService>.Instance);
    }
}
