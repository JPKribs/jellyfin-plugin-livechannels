using System;
using System.Collections.Generic;
using System.Linq;
using Jellyfin.Plugin.LiveChannels.Models;
using Jellyfin.Plugin.LiveChannels.Services;
using Xunit;

namespace Jellyfin.Plugin.LiveChannels.Tests;

/// <summary>
/// Tests that a shuffled channel works through every episode it has rather than looping one block per series.
/// </summary>
public class ShuffleCoverageTests
{
    private static readonly long HalfHour = TimeSpan.FromMinutes(30).Ticks;

    private static List<ProgramEntry> Show(string name, int count)
    {
        var id = Guid.NewGuid();
        return Enumerable.Range(1, count).Select(i => new ProgramEntry(Guid.NewGuid(), name + " " + i, null, HalfHour, "/e.mkv")
        {
            SeriesId = id, SeriesName = name, SeasonNumber = 1, EpisodeNumber = i, RawName = "e" + i
        }).ToList();
    }

    private static ChannelLoopOptions Shuffled(int block = 1, bool episodes = false)
        => new(block, true, LoopMode.Shuffle, episodes, "ch1");

    [Theory]
    [InlineData(1, false)]
    [InlineData(1, true)]
    [InlineData(4, false)]
    [InlineData(4, true)]
    public void OneShow_AirsEveryEpisodeBeforeAnyRepeats(int block, bool shuffleEpisodes)
    {
        var show = Show("Solo", 50);

        var loop = ProgramLoopBuilder.Build(show, Shuffled(block, shuffleEpisodes));

        Assert.Equal(50, loop.Take(50).Select(e => e.ItemId).Distinct().Count());
    }

    [Fact]
    public void ThreeShows_EachAirsEveryEpisodeBeforeAnyRepeats()
    {
        var shows = new[] { Show("A", 10), Show("B", 25), Show("C", 60) };

        var loop = ProgramLoopBuilder.Build(shows.SelectMany(s => s).ToList(), Shuffled(episodes: true));

        foreach (var show in shows)
        {
            var aired = loop.Where(e => e.SeriesId == show[0].SeriesId).Take(show.Count).ToList();
            Assert.Equal(show.Count, aired.Select(e => e.ItemId).Distinct().Count());
        }
    }
}
