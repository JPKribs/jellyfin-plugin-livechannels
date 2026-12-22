using System;
using System.Collections.Generic;
using Jellyfin.Plugin.LiveChannels.Models;

namespace Jellyfin.Plugin.LiveChannels.Utilities;

/// <summary>
/// Turns a channel's looped item list into a wall-clock schedule. The schedule is a pure function of the
/// item list and the clock, anchored to a fixed epoch (or a spliced loop's own anchor), so the guide and the
/// live stream independently compute the same "what is on now" without sharing state.
/// </summary>
public static class ScheduleCalculator
{
    /// <summary>The fixed anchor every channel's loop is measured from, so schedules are stable across restarts.</summary>
    public static readonly DateTime Epoch = DateTime.UnixEpoch;

    /// <summary>
    /// The instant a loop is measured from: its splice anchor when it was spliced onto a previous build (see
    /// <see cref="ProgramLoop"/>), otherwise the fixed <see cref="Epoch"/>.
    /// </summary>
    /// <param name="programs">The loop.</param>
    /// <returns>The loop's anchor.</returns>
    public static DateTime AnchorFor(IReadOnlyList<ProgramEntry> programs) => ProgramLoop.AnchorOf(programs) ?? Epoch;

    /// <summary>A hard cap on projected programmes so a channel of very short items can't produce an unbounded guide.</summary>
    private const int MaxProgrammes = 10000;

    /// <summary>
    /// Finds which item's slot is airing at <paramref name="nowUtc"/> and how far into the slot the clock is. A
    /// slot is its Next up card (see <see cref="ProgramLoop.LeadAt"/>) followed by the item, so an offset below the
    /// lead falls in the card.
    /// </summary>
    /// <param name="programs">The looped item list. Every entry must have a positive duration.</param>
    /// <param name="nowUtc">The current UTC time.</param>
    /// <param name="epochUtc">The loop anchor.</param>
    /// <returns>The index of the airing item and the offset into its slot, or <c>(0, zero)</c> when the list is empty.</returns>
    public static (int Index, TimeSpan Offset) CurrentProgram(IReadOnlyList<ProgramEntry> programs, DateTime nowUtc, DateTime epochUtc)
    {
        ArgumentNullException.ThrowIfNull(programs);
        if (programs.Count == 0)
        {
            return (0, TimeSpan.Zero);
        }

        if (programs is ProgramLoop loop && loop.TryFindSlot((nowUtc - epochUtc).Ticks, out var slot, out var into))
        {
            return (slot, TimeSpan.FromTicks(into));
        }

        long cycle = 0;
        for (var i = 0; i < programs.Count; i++)
        {
            cycle += ProgramLoop.SlotTicks(programs, i);
        }

        if (cycle <= 0)
        {
            return (0, TimeSpan.Zero);
        }

        var elapsed = (nowUtc - epochUtc).Ticks;
        var position = ((elapsed % cycle) + cycle) % cycle;

        long accumulated = 0;
        for (var i = 0; i < programs.Count; i++)
        {
            var dur = ProgramLoop.SlotTicks(programs, i);
            if (position < accumulated + dur)
            {
                return (i, TimeSpan.FromTicks(position - accumulated));
            }

            accumulated += dur;
        }

        // Unreachable for a well-formed loop (integer ticks, position < cycle); a defensive fallback for entries
        // with a non-positive duration, which break the running sum. Treat as the start of item 0.
        return (0, TimeSpan.Zero);
    }

    /// <summary>
    /// Projects the schedule from the currently airing item forward until <paramref name="endUtc"/>.
    /// The first entry starts in the past (the airing item's true start) so the guide always has a "now".
    /// </summary>
    /// <param name="programs">The looped item list. Every entry must have a positive duration.</param>
    /// <param name="nowUtc">The current UTC time.</param>
    /// <param name="endUtc">The exclusive UTC end of the projection window.</param>
    /// <param name="epochUtc">The loop anchor.</param>
    /// <returns>The ordered, contiguous programmes covering <c>[nowStart, endUtc)</c>.</returns>
    public static IReadOnlyList<ScheduledProgram> BuildSchedule(
        IReadOnlyList<ProgramEntry> programs,
        DateTime nowUtc,
        DateTime endUtc,
        DateTime epochUtc)
    {
        ArgumentNullException.ThrowIfNull(programs);

        var schedule = new List<ScheduledProgram>();
        if (programs.Count == 0 || endUtc <= nowUtc)
        {
            return schedule;
        }

        var (index, offset) = CurrentProgram(programs, nowUtc, epochUtc);
        var start = nowUtc - offset;

        while (start < endUtc && schedule.Count < MaxProgrammes)
        {
            var program = programs[index];
            if (program.DurationTicks <= 0)
            {
                break;
            }

            var lead = ProgramLoop.LeadAt(programs, index);
            var stop = start + TimeSpan.FromTicks(program.DurationTicks + lead);
            schedule.Add(new ScheduledProgram(program, start, stop) { Lead = TimeSpan.FromTicks(lead) });
            start = stop;
            index = (index + 1) % programs.Count;
        }

        return schedule;
    }
}
