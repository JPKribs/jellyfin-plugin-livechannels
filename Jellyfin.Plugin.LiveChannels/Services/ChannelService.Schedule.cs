using System;
using System.Collections.Generic;
using System.Linq;
using Jellyfin.Plugin.LiveChannels.Models;
using Jellyfin.Plugin.LiveChannels.Utilities;

namespace Jellyfin.Plugin.LiveChannels.Services;

// ChannelService: projecting a resolved channel onto the wall clock -- the free-running loop for ordinary
// channels, or a time-of-day-aware daypart schedule for channels that carry custom rating blocks.
public partial class ChannelService
{
    /// <summary>
    /// Projects a channel's resolved loop onto wall-clock time for <c>[fromUtc, toUtc)</c>. Ordinary channels use
    /// the free-running epoch loop; a channel with time-of-day rating blocks uses a daypart-aware schedule so the
    /// content that airs respects the rating window active then.
    /// </summary>
    /// <param name="channel">The channel.</param>
    /// <param name="programs">The channel's resolved loop (from <see cref="ResolvePrograms"/> or <see cref="RefreshPrograms"/>).</param>
    /// <param name="fromUtc">The inclusive UTC start of the window.</param>
    /// <param name="toUtc">The exclusive UTC end of the window.</param>
    /// <returns>The ordered programmes covering the window.</returns>
    public IReadOnlyList<ScheduledProgram> BuildTimeline(Channel channel, IReadOnlyList<ProgramEntry> programs, DateTime fromUtc, DateTime toUtc)
        => BuildTimelineResumable(channel, programs, fromUtc, toUtc, resume: null).Schedule;

    // The resumable form the live daypart stream uses: it hands back the chain state its walk stopped at, so the
    // next refill continues from there instead of re-simulating the whole chain from the anchor (a walk that
    // grows without bound over a long session). For a channel without time-of-day blocks the state is inert.
    internal (IReadOnlyList<ScheduledProgram> Schedule, DaypartChainState Chain) BuildTimelineResumable(Channel channel, IReadOnlyList<ProgramEntry> programs, DateTime fromUtc, DateTime toUtc, DaypartChainState? resume)
    {
        ArgumentNullException.ThrowIfNull(channel);
        ArgumentNullException.ThrowIfNull(programs);

        var blocks = ResolveRatingBlocks(channel);
        var placeholders = PlaceholderWindowsFor(channel);
        if (!HasTimeOfDayRating(blocks) && placeholders.IsEmpty)
        {
            return (ScheduleCalculator.BuildSchedule(programs, fromUtc, toUtc, ScheduleCalculator.AnchorFor(programs)), default);
        }

        // A spliced loop chains from its splice anchor (the start of the item airing when it was rebuilt), so a
        // rebuild continues what is on now. An unspliced loop anchors at the last configuration save (stamped by
        // Plugin.UpdateConfiguration and backfilled at startup), so every caller simulates the same chain. The
        // final fallback only exists for unit tests.
        var spliced = ProgramLoop.AnchorOf(programs);
        var anchorUtc = spliced ?? Plugin.Instance?.ReadConfiguration(c => c.ScheduleAnchorUtc) ?? default;
        if (anchorUtc == default)
        {
            anchorUtc = fromUtc;
        }

        // A loop built before the channel had time-of-day windows carries its bumpers as entries; the chain places
        // its own, so those are left out until the rebuild the save started lands.
        if (programs is ProgramLoop { HasBumperEntries: true } interleaved)
        {
            programs = new ProgramLoop(interleaved.Where(p => !p.IsBumper).ToList(), interleaved.AnchorUtc, interleaved.LeadTicks, interleaved.NextUp, interleaved.Bumpers);
        }

        var schedule = DaypartSchedule.BuildResumable(programs, blocks, channel.TransitionWindowMinutes, TimeZoneInfo.Local, anchorUtc, fromUtc, toUtc, channel.Id, resume, out var state, MaxDaypartBlock(channel), exactStart: spliced is not null, keepMultiPart: channel.KeepMultiPartTogether, placeholders: placeholders, bumperPlacement: channel.BumperPlacement, bumperOrder: channel.BumperOrder);
        return (schedule, state);
    }

    // The longest same-series run the daypart chain places as one block. A shuffled loop deals one block per series
    // per round, so each run within a round already is exactly one block; an ordered loop plays a series straight through, so it
    // is cut into the channel's episodes-per-block batches.
    private static int MaxDaypartBlock(Channel channel)
        => channel.EffectiveLoopMode() == LoopMode.Shuffle ? int.MaxValue : Math.Max(1, channel.EpisodesPerBlock);

    /// <summary>
    /// Whether the channel's rating limits vary by time of day (it carries at least one custom block) or it has a
    /// placeholder window, so it needs the daypart schedule and the per-item stream path rather than the
    /// free-running loop.
    /// </summary>
    /// <param name="channel">The channel.</param>
    /// <returns><c>true</c> when the channel has a time-of-day rating block or a placeholder window.</returns>
    internal bool IsTimeOfDayChannel(Channel channel) => HasTimeOfDayRating(ResolveRatingBlocks(channel)) || !PlaceholderWindowsFor(channel).IsEmpty;

    /// <summary>The channel's placeholder windows in the server's local time.</summary>
    /// <param name="channel">The channel.</param>
    /// <returns>The windows.</returns>
    internal static PlaceholderWindows PlaceholderWindowsFor(Channel channel)
    {
        ArgumentNullException.ThrowIfNull(channel);
        return new PlaceholderWindows(channel.PlaceholderBlocks(), TimeZoneInfo.Local);
    }

    /// <summary>
    /// Whether a kids-tagged rating block is active at the given UTC instant (in the server's local time), so the
    /// guide can tag the program airing then as kids content.
    /// </summary>
    /// <param name="channel">The channel.</param>
    /// <param name="utc">The program's UTC start.</param>
    /// <returns><c>true</c> when a kids block covers that time.</returns>
    internal bool KidsActiveAt(Channel channel, DateTime utc)
    {
        ArgumentNullException.ThrowIfNull(channel);
        var local = TimeZoneInfo.ConvertTimeFromUtc(utc, TimeZoneInfo.Local);
        var minute = (local.Hour * 60) + local.Minute;
        foreach (var block in channel.EffectiveRatingBlocks())
        {
            if (block.IsKids && block.ActiveAt(minute))
            {
                return true;
            }
        }

        return false;
    }

    // Resolves a channel's configured rating blocks (rating names) into numeric windows for schedule maths.
    internal List<ResolvedRatingBlock> ResolveRatingBlocks(Channel channel)
    {
        ArgumentNullException.ThrowIfNull(channel);
        var result = new List<ResolvedRatingBlock>();
        foreach (var block in channel.EffectiveRatingBlocks())
        {
            var window = new RatingWindow(
                ResolveRatingScore(block.MinOfficialRating),
                ResolveRatingScore(block.MaxOfficialRating),
                block.IncludeUnrated);
            result.Add(new ResolvedRatingBlock(
                window,
                block.Period == RatingBlockPeriod.AllDay,
                RatingSchedule.NormalizeMinute(block.StartMinutes),
                RatingSchedule.NormalizeMinute(block.EndMinutes)));
        }

        return result;
    }

    // Whether any block is time-of-day (custom); only then does the channel need the daypart schedule instead of
    // the free-running loop.
    private static bool HasTimeOfDayRating(IReadOnlyList<ResolvedRatingBlock> blocks)
    {
        foreach (var block in blocks)
        {
            if (!block.AllDay)
            {
                return true;
            }
        }

        return false;
    }

    // The single rating band for a channel whose blocks are all all-day: the overlap-combined window (lowest min,
    // lowest max, unrated only if all allow), applied once at build time exactly like the legacy min/max fields.
    private RatingFilter EffectiveSingleBandFilter(IReadOnlyList<ResolvedRatingBlock> blocks)
    {
        var window = RatingSchedule.EffectiveWindow(blocks, 0);
        return new RatingFilter(window.Min, window.Max, window.IncludeUnrated);
    }
}
