using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using Jellyfin.Plugin.LiveChannels.Models;

namespace Jellyfin.Plugin.LiveChannels.Services;

/// <summary>
/// Options controlling how a channel's resolved items are ordered into its looping schedule.
/// </summary>
/// <param name="EpisodesPerBlock">Consecutive episodes of a series to play before moving on (minimum 1).</param>
/// <param name="KeepMultiPartTogether">Keep every part of a multi-part story ((1), (2), (3)...) adjacent and never split across a block.</param>
/// <param name="Mode">How block order is arranged: shuffle (deterministically), alphabetical by name, or chronological by date.</param>
/// <param name="ShuffleEpisodes">Shuffle episodes within a series instead of playing them in air order.</param>
/// <param name="ChannelId">Channel id, seeding the deterministic shuffle so the guide and stream agree.</param>
/// <param name="FavorKind">A content type to weight more heavily in the shuffled loop, or <see cref="Models.FavorKind.None"/>.</param>
/// <param name="FavorStrength">How strongly <paramref name="FavorKind"/> is favoured.</param>
/// <param name="Resume">Where the channel's previous loop had reached, so each series in a shuffled loop goes on with
/// its next episode, or <c>null</c> to start afresh.</param>
/// <param name="MinimumAirtime">How long a shuffled loop runs before it repeats when a series has more than one block,
/// or <c>null</c> for <see cref="ProgramLoopBuilder.DefaultAirtime"/>.</param>
public readonly record struct ChannelLoopOptions(
    int EpisodesPerBlock,
    bool KeepMultiPartTogether,
    LoopMode Mode,
    bool ShuffleEpisodes,
    string ChannelId,
    FavorKind FavorKind = FavorKind.None,
    FavorStrength FavorStrength = FavorStrength.Moderate,
    LoopResume? Resume = null,
    TimeSpan? MinimumAirtime = null);

/// <summary>
/// Turns a channel's resolved items into the ordered loop it cycles through: episodes are grouped by series
/// (in air order, multi-parters kept whole), chunked into blocks, and the blocks are ordered for the channel.
/// Pure and deterministic so the guide projection and the live stream always agree.
/// </summary>
public static class ProgramLoopBuilder
{
    /// <summary>
    /// How long a shuffled loop runs before it repeats. It covers Jellyfin's longest guide (14 days) with a week to
    /// spare for missed refreshes, and every guide refresh moves the loop on.
    /// </summary>
    public static readonly TimeSpan DefaultAirtime = TimeSpan.FromDays(21);

    // Stops a channel of very short items from dealing rounds without end to reach its airtime.
    private const int MaxEntries = 10000;

    // Trailing part markers: "Title (2)", "Title [2]", "Title - Part 2", "Title Pt. 2". Non-backtracking, so the
    // match runs in time linear in the title however it is written (a backtracking match of this pattern grows with
    // the square of the title's length).
    private static readonly Regex PartSuffix = new(
        @"^(?<base>.*?)[\s:\-]*(?:\((?<n1>\d{1,2})\)|\[(?<n2>\d{1,2})\]|(?:part|pt\.?)\s*(?<n3>\d{1,2}))\s*$",
        RegexOptions.IgnoreCase | RegexOptions.NonBacktracking);

    /// <summary>
    /// Builds the ordered program loop.
    /// </summary>
    /// <param name="items">The channel's resolved items.</param>
    /// <param name="options">The ordering options.</param>
    /// <returns>The ordered loop.</returns>
    public static IReadOnlyList<ProgramEntry> Build(IReadOnlyList<ProgramEntry> items, ChannelLoopOptions options)
    {
        ArgumentNullException.ThrowIfNull(items);
        if (items.Count == 0)
        {
            return Array.Empty<ProgramEntry>();
        }

        var blockSize = Math.Max(1, options.EpisodesPerBlock);
        var blocks = new List<Block>();
        var seriesUnits = new Dictionary<string, List<List<ProgramEntry>>>(StringComparer.Ordinal);

        // Standalone items (movies, videos) each become a one-item block.
        foreach (var item in items.Where(i => i.SeriesId is null))
        {
            blocks.Add(new Block("item:" + item.ItemId.ToString("N"), item.Title ?? string.Empty, 0, new List<ProgramEntry> { item }));
        }

        // Episodes are grouped per series, ordered, split into multi-part-aware units, then chunked.
        foreach (var series in items.Where(i => i.SeriesId is not null).GroupBy(i => i.SeriesId!.Value))
        {
            var ordered = series
                .OrderBy(e => e.SeasonNumber ?? int.MaxValue)
                .ThenBy(e => e.EpisodeNumber ?? int.MaxValue)
                .ThenBy(e => e.RawName ?? e.Title, StringComparer.OrdinalIgnoreCase)
                .ToList();

            var units = GroupUnits(ordered, options.KeepMultiPartTogether);

            if (options.ShuffleEpisodes)
            {
                var seriesKey = series.Key.ToString("N");
                units = units
                    .OrderBy(u => ShuffleKey(options.ChannelId, seriesKey + ":" + u[0].ItemId.ToString("N")))
                    .ToList();
            }

            var name = ordered[0].SeriesName ?? ordered[0].Title ?? string.Empty;
            var groupKey = SeriesKey(series.Key);
            seriesUnits[groupKey] = units;
            var seq = 0;
            var current = new List<ProgramEntry>();
            foreach (var unit in units)
            {
                current.AddRange(unit);
                if (current.Count >= blockSize)
                {
                    blocks.Add(new Block(groupKey, name, seq++, current));
                    current = new List<ProgramEntry>();
                }
            }

            if (current.Count > 0)
            {
                blocks.Add(new Block(groupKey, name, seq, current));
            }
        }

        if (options.Mode != LoopMode.Shuffle)
        {
            // Chronological orders blocks by their earliest release/air date; alphabetical (the default non-shuffle
            // order) by title. Both fall back to name then sequence so the order is stable and series stay in order.
            var ordered = options.Mode == LoopMode.Chronological
                ? blocks.OrderBy(BlockDate).ThenBy(b => b.SortName, StringComparer.OrdinalIgnoreCase).ThenBy(b => b.Seq)
                : blocks.OrderBy(b => b.SortName, StringComparer.OrdinalIgnoreCase).ThenBy(b => b.Seq);

            return ordered.SelectMany(b => b.Items).ToList();
        }

        return Shuffle(blocks, seriesUnits, blockSize, options);
    }

    // Deals the shuffled loop in rounds. Every series airs one block a round and every movie or video airs once, so
    // One Piece and a twelve-episode show get equal footing and no series can dominate. Each series goes on where its
    // last block ended, so it airs all of its episodes before any repeats. A favoured content type is the one
    // exception to the equal footing: a pass is then several rounds, the favoured groups air in all of them, and every
    // other group airs in the one its phase picks. A rebuild starts from the round on air (see LoopResume) and
    // deals the same rounds again, so an unchanged library gives an unchanged schedule.
    private static List<ProgramEntry> Shuffle(List<Block> blocks, Dictionary<string, List<List<ProgramEntry>>> seriesUnits, int blockSize, ChannelLoopOptions options)
    {
        var favorMultiplier = FavorMultiplier(blocks, options);
        var roundsPerPass = options.FavorKind != FavorKind.None && blocks.Exists(b => KindOf(b) == options.FavorKind)
            ? Math.Max(1, (int)Math.Round(favorMultiplier))
            : 1;

        var groups = new List<ShuffleGroup>();
        foreach (var g in blocks.GroupBy(b => b.GroupKey, StringComparer.Ordinal))
        {
            var all = g.OrderBy(b => b.Seq).ToList();
            var phase = (uint)ShuffleKey(options.ChannelId, "phase:" + g.Key) / (double)uint.MaxValue;
            var group = new ShuffleGroup(
                g.Key,
                seriesUnits.TryGetValue(g.Key, out var units) ? units : new List<List<ProgramEntry>> { all[0].Items },
                ShuffleKey(options.ChannelId, "order:" + g.Key),
                KindOf(all[0]) == options.FavorKind ? null : Math.Min(roundsPerPass - 1, (int)(phase * roundsPerPass)));

            // Series with nothing to resume start at different points, so they do not all open on episode one.
            var first = all[(int)((uint)ShuffleKey(options.ChannelId, "rot:" + g.Key) % (uint)all.Count)].Items[0];
            group.MoveTo(first.ItemId);
            groups.Add(group);
        }

        groups = groups.OrderBy(g => g.Order).ThenBy(g => g.Key, StringComparer.Ordinal).ToList();

        var firstRound = Math.Max(0, options.Resume?.Round ?? 0);
        if (options.Resume is { } resume)
        {
            ResumeSeries(groups, resume, firstRound, roundsPerPass, blockSize);
        }

        // Items that all fit in one pass need no more: the loop is the whole channel. Otherwise the loop holds at
        // least two passes, so a rebuild always finds itself in a later round before the loop wraps.
        var needsMore = blocks.Exists(b => b.Seq > 0);
        var airtime = (options.MinimumAirtime ?? DefaultAirtime).Ticks;
        var loop = new List<ProgramEntry>();
        long aired = 0;
        for (var pass = 0; pass == 0 || (needsMore && (pass == 1 || (aired < airtime && loop.Count < MaxEntries))); pass++)
        {
            for (var r = 0; r < roundsPerPass; r++)
            {
                var round = firstRound + (pass * roundsPerPass) + r;
                foreach (var group in DealOrder(groups, round, roundsPerPass, options.ChannelId))
                {
                    foreach (var item in group.Take(blockSize))
                    {
                        loop.Add(item.InRound(round));
                        aired += item.DurationTicks;
                    }
                }
            }
        }

        return loop;
    }

    // Puts each series at the episode the previous loop would have aired next. An episode that has left the library is
    // passed over for the one after it. A series whose next block belongs to a later round has already aired in the
    // round on air, so it steps back one block to fill its place in that round.
    private static void ResumeSeries(List<ShuffleGroup> groups, LoopResume resume, int firstRound, int roundsPerPass, int blockSize)
    {
        var byKey = groups.ToDictionary(g => g.Key, StringComparer.Ordinal);
        var placed = new HashSet<Guid>();
        foreach (var next in resume.Upcoming)
        {
            if (next.SeriesId is not { } series || placed.Contains(series)
                || !byKey.TryGetValue(SeriesKey(series), out var group) || !group.MoveTo(next.ItemId))
            {
                continue;
            }

            placed.Add(series);
            if (next.Round > firstRound && group.AirsIn(firstRound, roundsPerPass))
            {
                group.StepBack(blockSize);
            }
        }
    }

    // The groups that air in a round, in order. Each half of the channel is shuffled on its own every round, so the
    // order keeps changing and still at least half the channel airs between two airings of the same movie or series.
    // The first round, and every round of a favoured loop (whose rounds hold different groups), keep the base order.
    private static IEnumerable<ShuffleGroup> DealOrder(List<ShuffleGroup> groups, int round, int roundsPerPass, string channelId)
    {
        if (roundsPerPass > 1)
        {
            return groups.Where(g => g.AirsIn(round, roundsPerPass));
        }

        if (round == 0 || groups.Count < 3)
        {
            return groups;
        }

        var salt = "round:" + round.ToString(CultureInfo.InvariantCulture) + ":";
        var half = groups.Count / 2;
        return groups.Take(half).OrderBy(g => Mix(ShuffleKey(channelId, salt + g.Key)))
            .Concat(groups.Skip(half).OrderBy(g => Mix(ShuffleKey(channelId, salt + g.Key))));
    }

    // Spreads a hash over all of its bits, since keys that share most of their text hash alike in the high ones.
    private static uint Mix(int hash)
    {
        unchecked
        {
            var h = (uint)hash;
            h = (h ^ (h >> 16)) * 0x85ebca6bu;
            h = (h ^ (h >> 13)) * 0xc2b2ae35u;
            return h ^ (h >> 16);
        }
    }

    private static string SeriesKey(Guid series) => "series:" + series.ToString("N");

    // Groups a multi-part story into one unit, however many parts it has: (1)(2)(3)(4) stay together, and the block
    // holding them extends as far as the story needs. A part joins the run only when it directly follows the previous
    // part (same base title, next part number), so two unrelated "(1)" episodes are never glued together. Every other
    // episode is its own single-item unit.
    private static List<List<ProgramEntry>> GroupUnits(List<ProgramEntry> ordered, bool keepMultiPart)
    {
        var units = new List<List<ProgramEntry>>();
        List<ProgramEntry>? run = null;

        foreach (var e in ordered)
        {
            if (keepMultiPart && run is not null && ContinuesPart(run[^1], e))
            {
                run.Add(e);
                continue;
            }

            if (run is not null)
            {
                units.Add(run);
            }

            run = new List<ProgramEntry> { e };
        }

        if (run is not null)
        {
            units.Add(run);
        }

        return units;
    }

    /// <summary>
    /// Whether <paramref name="next"/> is the part directly after <paramref name="previous"/> in a multi-part story:
    /// the same series, the same base title, and the next part number ("The Trap (1)" then "The Trap (2)").
    /// </summary>
    /// <param name="previous">The earlier episode.</param>
    /// <param name="next">The episode that may continue it.</param>
    /// <returns><c>true</c> when the two belong together as consecutive parts.</returns>
    internal static bool ContinuesPart(ProgramEntry previous, ProgramEntry next)
    {
        ArgumentNullException.ThrowIfNull(previous);
        ArgumentNullException.ThrowIfNull(next);

        return previous.SeriesId is not null
            && previous.SeriesId == next.SeriesId
            && TryParsePart(previous.RawName, out var prevBase, out var prevPart)
            && TryParsePart(next.RawName, out var nextBase, out var nextPart)
            && nextPart == prevPart + 1
            && string.Equals(prevBase, nextBase, StringComparison.OrdinalIgnoreCase);
    }

    // Splits a title into its base and trailing part number (e.g. "The Trap (1)" -> "The Trap", 1). False when the
    // name has no part marker, or when the base is shorter than two characters (a guard against false matches).
    internal static bool TryParsePart(string? name, out string baseTitle, out int part)
    {
        baseTitle = string.Empty;
        part = 0;
        if (string.IsNullOrWhiteSpace(name) || !MayEndInPart(name))
        {
            return false;
        }

        var match = PartSuffix.Match(name);
        if (!match.Success)
        {
            return false;
        }

        var number = match.Groups["n1"].Success ? match.Groups["n1"] : match.Groups["n2"].Success ? match.Groups["n2"] : match.Groups["n3"];
        baseTitle = match.Groups["base"].Value.Trim();
        return baseTitle.Length >= 2 && int.TryParse(number.Value, NumberStyles.None, CultureInfo.InvariantCulture, out part);
    }

    // Whether a title ends the way every part marker does. It spares most titles the pattern match.
    private static bool MayEndInPart(string name)
    {
        var last = name.AsSpan().TrimEnd()[^1];
        return last is ')' or ']' || char.IsDigit(last);
    }

    // The content type of a block, from its first item: an episode (has a series), a movie, or otherwise a
    // standalone (music video).
    private static FavorKind KindOf(Block block)
    {
        var item = block.Items[0];
        return item.SeriesId is not null ? FavorKind.Shows : (item.IsMovie ? FavorKind.Movies : FavorKind.MusicVideos);
    }

    // A block's chronological key: the earliest release/air date across its items (a production-only year counts as
    // its 1 January), so undated content sorts last. A year outside DateTime's range (0 is a real scraper
    // artifact) is treated as undated rather than thrown, so one bad item cannot take down the channel build.
    private static DateTime BlockDate(Block block)
    {
        var earliest = DateTime.MaxValue;
        foreach (var item in block.Items)
        {
            var date = item.PremiereDate ?? (item.Year is >= 1 and <= 9999 ? new DateTime(item.Year.Value, 1, 1) : (DateTime?)null);
            if (date is { } value && value < earliest)
            {
                earliest = value;
            }
        }

        return earliest;
    }

    // How many times to inflate the favoured type's slots so it reaches its target share of the loop. Returns 1
    // (no change) when nothing is favoured, the type is absent, the type is already the whole channel, or it is
    // already above its target. Capped so a tiny favoured library does not repeat absurdly often.
    private static double FavorMultiplier(List<Block> blocks, ChannelLoopOptions options)
    {
        if (options.FavorKind == FavorKind.None)
        {
            return 1.0;
        }

        var favored = blocks.Count(b => KindOf(b) == options.FavorKind);
        var others = blocks.Count - favored;
        if (favored == 0 || others == 0)
        {
            return 1.0;
        }

        var target = options.FavorStrength switch
        {
            FavorStrength.Slight => 0.45,
            FavorStrength.Heavy => 0.85,
            _ => 0.65
        };

        if ((double)favored / blocks.Count >= target)
        {
            return 1.0;
        }

        // favored*m / (favored*m + others) = target  ->  m = target*others / (favored*(1-target))
        var m = target * others / (favored * (1 - target));
        return Math.Clamp(m, 1.0, 10.0);
    }

    // FNV-1a hash of channel id + key, giving a stable per-channel ordering that survives restarts.
    private static int ShuffleKey(string channelId, string key)
    {
        unchecked
        {
            var hash = 2166136261u;
            foreach (var c in channelId)
            {
                hash = (hash ^ (byte)c) * 16777619u;
            }

            foreach (var c in key)
            {
                hash = (hash ^ (byte)c) * 16777619u;
            }

            return (int)hash;
        }
    }

    private sealed record Block(string GroupKey, string SortName, int Seq, List<ProgramEntry> Items);

    // One series, movie or video in a shuffled loop, and the unit it airs next. OnlyIn is the one round of a pass it
    // airs in, or null for every round.
    private sealed class ShuffleGroup(string key, List<List<ProgramEntry>> units, int order, int? onlyIn)
    {
        private readonly Dictionary<Guid, int> _unitOf = units
            .SelectMany((unit, index) => unit.Select(item => (item.ItemId, index)))
            .DistinctBy(p => p.ItemId)
            .ToDictionary(p => p.ItemId, p => p.index);

        private int _next;

        // Where the group goes on after a block it stepped back for.
        private int? _resumeAt;

        public string Key { get; } = key;

        public int Order { get; } = order;

        public bool AirsIn(int round, int roundsPerPass) => onlyIn is not { } only || round % roundsPerPass == only;

        // Makes the unit holding an item the next to air. False when the group does not have the item.
        public bool MoveTo(Guid itemId)
        {
            if (!_unitOf.TryGetValue(itemId, out var unit))
            {
                return false;
            }

            _next = unit;
            return true;
        }

        // The next block: whole units until the block is full, never the same unit twice.
        public List<ProgramEntry> Take(int blockSize)
        {
            var block = new List<ProgramEntry>();
            for (var taken = 0; taken < units.Count && block.Count < blockSize; taken++)
            {
                block.AddRange(units[_next]);
                _next = (_next + 1) % units.Count;
            }

            _next = _resumeAt ?? _next;
            _resumeAt = null;
            return block;
        }

        // Moves back over one block for the next Take only. The one after it goes on from where the group stands now.
        public void StepBack(int blockSize)
        {
            _resumeAt = _next;
            var size = 0;
            for (var stepped = 0; stepped < units.Count && size < blockSize; stepped++)
            {
                _next = (_next - 1 + units.Count) % units.Count;
                size += units[_next].Count;
            }
        }
    }
}
