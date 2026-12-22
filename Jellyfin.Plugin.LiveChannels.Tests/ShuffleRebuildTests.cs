using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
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
/// Tests that a shuffled channel keeps its place across the daily rebuild: what is airing never moves, the guide
/// already published stays true, and every series goes on to its next episode.
/// </summary>
[Collection(ScheduleCacheCollection.Name)]
public sealed class ShuffleRebuildTests : IDisposable
{
    private static readonly DateTime Start = new(2026, 1, 1, 5, 7, 0, DateTimeKind.Utc);

    // The order of a shuffle depends on the item ids, so each setup runs on several fixed sets of them.
    private const int Seeds = 3;

    private Random _ids = new(1);

    private readonly string _root = Path.Combine(Path.GetTempPath(), "lc-rebuild-" + Guid.NewGuid().ToString("N"));
    private readonly ChannelService _service;

    public ShuffleRebuildTests()
    {
        var paths = Substitute.For<IApplicationPaths>();
        paths.CachePath.Returns(_root);
        paths.DataPath.Returns(Path.Combine(_root, "data"));
        _service = new ChannelService(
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

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    public static TheoryData<string, int, bool, BumperPlacement, NextUpPlacement, int> Setups()
    {
        var data = new TheoryData<string, int, bool, BumperPlacement, NextUpPlacement, int>();
        foreach (var library in new[] { "solo", "two", "three", "mixed", "multipart" })
        {
            foreach (var block in new[] { 1, 3, 4 })
            {
                for (var seed = 0; seed < Seeds; seed++)
                {
                    data.Add(library, block, false, BumperPlacement.Disabled, NextUpPlacement.Disabled, seed);
                    data.Add(library, block, true, BumperPlacement.Disabled, NextUpPlacement.BeforeBumpers, seed);
                    data.Add(library, block, true, BumperPlacement.BetweenBlocks, NextUpPlacement.BeforeBumpers, seed);
                }
            }
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(Setups))]
    public void NinetyDailyRebuilds_KeepTheScheduleAndWorkThroughEverySeries(string library, int block, bool shuffleEpisodes, BumperPlacement placement, NextUpPlacement nextUp, int seed)
    {
        _ids = new Random(seed);
        var items = Library(library);
        var channel = ChannelOf(block, shuffleEpisodes, placement, nextUp);

        var aired = Simulate(channel, _ => items, days: 90, stable: true);

        AssertNoEarlyRepeats(aired, items);
        AssertWellSpaced(aired, items);
    }

    [Theory]
    [InlineData(FavorKind.Movies, FavorStrength.Heavy)]
    [InlineData(FavorKind.Movies, FavorStrength.Slight)]
    [InlineData(FavorKind.Shows, FavorStrength.Heavy)]
    public void FavoredContent_KeepsTheScheduleAcrossRebuilds(FavorKind kind, FavorStrength strength)
    {
        var items = Library("mixed");
        var channel = ChannelOf(1, true, BumperPlacement.Disabled, NextUpPlacement.Disabled);
        channel.FavorKind = kind;
        channel.FavorStrength = strength;

        Simulate(channel, _ => items, days: 60, stable: true);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    public void EpisodesAddedAndRemovedDaily_NeverMoveWhatIsAiring_NorSendASeriesBack(int block)
    {
        var a = Show("A", 400);
        var b = Show("B", 400);
        var channel = ChannelOf(block, false, BumperPlacement.Disabled, NextUpPlacement.Disabled);

        // A gains an episode a day, and B loses one from the front of its run a day.
        var aired = Simulate(channel, day => a.Take(300 + day).Concat(b.Skip(day)).ToList(), days: 60, stable: false);

        foreach (var series in new[] { a[0].SeriesId, b[0].SeriesId })
        {
            var order = aired.Where(s => s.Program.SeriesId == series).Select(s => s.Program.EpisodeNumber!.Value).ToList();
            var steps = order.Zip(order.Skip(1), (x, y) => y - x).ToList();
            Assert.All(steps, step => Assert.True(step == 1 || step < -200, $"series jumped by {step}"));
            Assert.True(steps.Count(step => step < 0) <= order.Count / 250 + 1, "series kept starting over");
        }
    }

    [Fact]
    public void DeletingTheAiringEpisode_GoesOnWithTheNextOne()
    {
        var show = Show("Solo", 30);
        var channel = ChannelOf(1, false, BumperPlacement.Disabled, NextUpPlacement.Disabled);
        var first = Rebuild(channel, null, show, Start);
        var before = _service.BuildTimeline(channel, first, Start, Start.AddHours(3));

        var second = Rebuild(channel, first, show.Where(e => e.ItemId != before[0].Program.ItemId).ToList(), Start);
        var after = _service.BuildTimeline(channel, second, Start, Start.AddHours(3));

        Assert.Equal(before[1].Program.ItemId, after[0].Program.ItemId);
    }

    [Fact]
    public void ALoopCachedBeforeRounds_CarriesOnFromItsEpisodes()
    {
        // The one-block-per-series loop earlier versions cached, with every entry in round zero.
        var shows = new[] { Show("A", 20), Show("B", 20), Show("C", 20) };
        var channel = ChannelOf(1, false, BumperPlacement.Disabled, NextUpPlacement.Disabled);
        var legacy = new ProgramLoop(shows.Select(s => s[7]).ToList(), Start.AddMinutes(-40));

        var loop = Rebuild(channel, legacy, shows.SelectMany(s => s).ToList(), Start);
        var slots = _service.BuildTimeline(channel, loop, Start, Start.AddDays(2));

        Assert.Equal(_service.BuildTimeline(channel, legacy, Start, Start.AddTicks(1))[0].Program.ItemId, slots[0].Program.ItemId);
        foreach (var show in shows)
        {
            var order = slots.Where(s => s.Program.SeriesId == show[0].SeriesId).Select(s => s.Program.EpisodeNumber!.Value).Take(5).ToList();
            Assert.True(order[0] is 8 or 9, "series lost its place: " + order[0]);
            Assert.Equal(Enumerable.Range(order[0], 5), order);
        }
    }

    [Fact]
    public void TimeOfDayChannel_AirsManyEpisodesInEveryWindow_AndOnlyWhatTheWindowAllows()
    {
        const int Kids = 100;
        const int Adult = 400;
        var items = Enumerable.Range(0, 3).SelectMany(i => Show("Kids" + i, 60, Kids))
            .Concat(Enumerable.Range(0, 12).SelectMany(i => Show("Adult" + i, 60, Adult))).ToList();
        var blocks = new[]
        {
            new ResolvedRatingBlock(new RatingWindow(null, Kids, true), AllDay: false, 6 * 60, 18 * 60),
            new ResolvedRatingBlock(new RatingWindow(null, Adult, true), AllDay: false, 18 * 60, 6 * 60)
        };
        var loop = ProgramLoopBuilder.Build(items, new ChannelLoopOptions(2, true, LoopMode.Shuffle, false, "chan", MinimumAirtime: ProgramLoopBuilder.DefaultAirtime * 4));

        var day = Start.Date;
        var schedule = DaypartSchedule.Build(loop, blocks, 0, TimeZoneInfo.Utc, day, day, day.AddDays(14), "chan", keepMultiPart: true);

        var daytime = schedule.Where(s => s.Start.Hour is >= 6 and < 18).ToList();
        Assert.All(daytime, s => Assert.Equal(Kids, s.Program.ParentalRatingValue));
        Assert.Equal(180, daytime.Select(s => s.Program.ItemId).Distinct().Count());
        Assert.True(schedule.Where(s => s.Program.ParentalRatingValue == Adult).Select(s => s.Program.ItemId).Distinct().Count() > 150);
    }

    [Fact]
    public void OneShowWithTimeWindows_IsPlacedBlockByBlock()
    {
        // The rounds of a lone series run on from each other. Taken as one block they would span days and never fit.
        var loop = ProgramLoopBuilder.Build(Show("Solo", 40, 100), new ChannelLoopOptions(4, true, LoopMode.Shuffle, false, "chan"));
        var blocks = new[]
        {
            new ResolvedRatingBlock(new RatingWindow(null, 100, true), AllDay: false, 0, 12 * 60),
            new ResolvedRatingBlock(new RatingWindow(null, 400, true), AllDay: false, 12 * 60, 0)
        };

        var schedule = DaypartSchedule.Build(loop, blocks, 0, TimeZoneInfo.Utc, Start, Start, Start.AddDays(3), "chan");

        Assert.Equal(40, schedule.Take(40).Select(s => s.Program.ItemId).Distinct().Count());
    }

    [Fact]
    public void FavoredMovies_StillFillTheirShare_AndTheSeriesStillMovesOn()
    {
        var show = Show("Show", 40);
        var items = Enumerable.Range(0, 4).Select(i => Movie("M" + i)).Concat(show).ToList();
        var loop = ProgramLoopBuilder.Build(items, new ChannelLoopOptions(1, true, LoopMode.Shuffle, false, "chan", FavorKind.Movies, FavorStrength.Heavy));

        Assert.True(loop.Count(e => e.IsMovie) > loop.Count * 0.85);
        var episodes = loop.Where(e => !e.IsMovie).ToList();
        Assert.True(episodes.Take(40).Select(e => e.ItemId).Distinct().Count() == Math.Min(40, episodes.Count));
    }

    // Rebuilds a channel every day at a different minute and returns what aired, checking each rebuild on the way.
    private List<ScheduledProgram> Simulate(Channel channel, Func<int, List<ProgramEntry>> library, int days, bool stable)
    {
        var aired = new List<ScheduledProgram>();
        ProgramLoop? loop = null;
        for (var day = 0; day < days; day++)
        {
            var now = Start.AddDays(day).AddMinutes(day * 37 % 600);
            var next = Rebuild(channel, loop, library(day), now);
            var upcoming = _service.BuildTimeline(channel, next, now, now.AddDays(14));

            if (loop is not null)
            {
                var published = _service.BuildTimeline(channel, loop, now, now.AddDays(14));
                if (library(day).Any(i => i.ItemId == published[0].Program.ItemId) || published[0].Program.IsBumper)
                {
                    Assert.Equal((published[0].Program.ItemId, published[0].Start, published[0].Stop), (upcoming[0].Program.ItemId, upcoming[0].Start, upcoming[0].Stop));
                }

                // Bumpers are placed afresh by each build and shift the times, never the order of the content.
                if (stable)
                {
                    var before = Content(published);
                    var after = Content(upcoming);
                    var shared = Math.Min(before.Count, after.Count);
                    Assert.True(before.Take(shared).SequenceEqual(after.Take(shared)), $"day {day}: on air {published[0].Program.Title} (bumper {published[0].Program.IsBumper}), then {Titles(published)} became {Titles(upcoming)}");
                    if (channel.BumperPlacement == BumperPlacement.Disabled)
                    {
                        Assert.Equal(published.Select(s => (s.Program.ItemId, s.Start)), upcoming.Select(s => (s.Program.ItemId, s.Start)));
                    }
                }
            }

            for (var i = 1; i < upcoming.Count; i++)
            {
                Assert.Equal(upcoming[i - 1].Stop, upcoming[i].Start);
            }

            loop = next;
            var end = Start.AddDays(day + 1).AddMinutes((day + 1) * 37 % 600);
            aired.AddRange(upcoming.Where(s => s.Start < end && (aired.Count == 0 || s.Start >= aired[^1].Stop)));
        }

        return aired.Where(s => !s.Program.IsBumper).ToList();
    }

    private static List<Guid> Content(IReadOnlyList<ScheduledProgram> slots)
        => slots.Where(s => !s.Program.IsBumper).Select(s => s.Program.ItemId).ToList();

    private static string Titles(IReadOnlyList<ScheduledProgram> slots)
        => string.Join(", ", slots.Take(12).Select(s => s.Program.Title + "@" + s.Program.Round));

    private ProgramLoop Rebuild(Channel channel, ProgramLoop? previous, List<ProgramEntry> items, DateTime now)
    {
        var resume = _service.ResumePoint(channel, previous, now);
        var built = ProgramLoopBuilder.Build(items, new ChannelLoopOptions(channel.EpisodesPerBlock, true, LoopMode.Shuffle, channel.ShuffleEpisodes, channel.Id, channel.FavorKind, channel.FavorStrength, resume));
        built = BumperPicks.Interleave(built, _bumpers, channel.BumperPlacement, channel.BumperOrder, channel.Id, channel.EpisodesPerBlock);
        return _service.Splice(channel, previous, built, now, ChannelService.LeadFor(channel), _bumpers);
    }

    // No episode airs again until every episode of its series has.
    private static void AssertNoEarlyRepeats(List<ScheduledProgram> aired, List<ProgramEntry> items)
    {
        foreach (var series in items.Where(i => i.SeriesId is not null).GroupBy(i => i.SeriesId))
        {
            var order = aired.Where(s => s.Program.SeriesId == series.Key).Select(s => s.Program.ItemId).ToList();
            var count = series.Count();
            Assert.True(order.Count > count, "the simulation is too short to prove anything");
            for (var i = count; i < order.Count; i++)
            {
                Assert.True(order[i - count] == order[i], $"{series.First().SeriesName} broke its order at {i} of {order.Count}");
            }

            Assert.Equal(count, order.Take(count).Distinct().Count());
        }
    }

    // Every movie airs as often as the others (give or take the cut rounds at either end), and never again within half the channel.
    private static void AssertWellSpaced(List<ScheduledProgram> aired, List<ProgramEntry> items)
    {
        var movies = items.Where(i => i.IsMovie).ToList();
        var groups = movies.Count + items.Where(i => i.SeriesId is not null).Select(i => i.SeriesId).Distinct().Count();
        var counts = movies.Select(m => aired.Count(s => s.Program.ItemId == m.ItemId)).ToList();
        Assert.True(counts.Count == 0 || counts.Max() - counts.Min() <= 2, "movies aired unevenly");
        foreach (var movie in movies)
        {
            var at = Enumerable.Range(0, aired.Count).Where(i => aired[i].Program.ItemId == movie.ItemId).ToList();
            Assert.All(at.Zip(at.Skip(1), (x, y) => y - x), gap => Assert.True(gap >= groups / 2, $"a movie came back after {gap} items"));
        }
    }

    private readonly List<ProgramEntry> _bumpers = Enumerable.Range(0, 3)
        .Select(i => new ProgramEntry(Guid.NewGuid(), "Bumper " + i, null, TimeSpan.FromSeconds(15 + i).Ticks, "/b.mkv") { IsBumper = true }).ToList();

    private static Channel ChannelOf(int block, bool shuffleEpisodes, BumperPlacement placement, NextUpPlacement nextUp)
        => new() { Id = "chan", Number = 71, Name = "Seventy one", EpisodesPerBlock = block, ShuffleEpisodes = shuffleEpisodes, BumperPlacement = placement, NextUpPlacement = nextUp };

    private Guid NewId()
    {
        var bytes = new byte[16];
        _ids.NextBytes(bytes);
        return new Guid(bytes);
    }

    private List<ProgramEntry> Library(string name) => name switch
    {
        "solo" => Show("Solo", 50),
        "two" => Show("A", 9).Concat(Show("B", 31)).ToList(),
        "three" => Show("A", 10).Concat(Show("B", 25)).Concat(Show("C", 60)).ToList(),
        "multipart" => Show("A", 33, parts: true).Concat(Show("B", 47, parts: true)).Concat(Show("C", 5)).ToList(),
        _ => Show("A", 60).Concat(Show("B", 3)).Concat(Enumerable.Range(0, 12).Select(i => Movie("M" + i))).ToList()
    };

    private ProgramEntry Movie(string title)
        => new(NewId(), title, null, TimeSpan.FromMinutes(101).Ticks, "/m.mkv") { IsMovie = true };

    // Episodes of slightly different lengths. With parts, every seventh one opens a three-part story.
    private List<ProgramEntry> Show(string name, int count, int? rating = null, bool parts = false)
    {
        var id = NewId();
        return Enumerable.Range(1, count).Select(i => new ProgramEntry(NewId(), name + " " + i, null, TimeSpan.FromSeconds(1320 + (i * 13 % 90)).Ticks, "/e.mkv")
        {
            SeriesId = id,
            SeriesName = name,
            SeasonNumber = 1,
            EpisodeNumber = i,
            RawName = parts && i % 7 < 3 && i >= 7 ? $"Saga {i / 7} ({(i % 7) + 1})" : "Tale of " + name,
            ParentalRatingValue = rating
        }).ToList();
    }
}
