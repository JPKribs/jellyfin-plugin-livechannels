using System;
using System.Collections;
using System.Collections.Generic;

namespace Jellyfin.Plugin.LiveChannels.Models;

/// <summary>
/// A channel's ordered loop plus the instant its first item airs. A rebuilt loop is spliced onto the previous
/// one: it is rotated so the item airing at the rebuild comes first, and anchored at that item's original start,
/// so a rebuild never rewrites what is on now (the guide keeps the same program, the stream does not jump). A
/// loop with no anchor is the legacy, unspliced form: free-running from the fixed epoch, or for a daypart
/// channel the chain from the configuration-save anchor. A loop may also carry a lead: the Next up card that
/// opens a slot, so that slot on the schedule is the card plus the entry, and the entry itself starts the card's
/// length after its slot does. Which slots open with the card depends on <see cref="NextUp"/>, on whether the slot
/// is a bumper and on whether the entry before is one: there is one card between two items either way. A loop for a channel without time-of-day windows carries its bumpers as entries of
/// their own; a daypart channel's loop carries only content, and its chain places bumpers from <see cref="Bumpers"/>.
/// </summary>
public sealed class ProgramLoop : IReadOnlyList<ProgramEntry>
{
    private readonly IReadOnlyList<ProgramEntry> _items;
    private readonly Lazy<long[]?> _slotStarts;

    /// <summary>Initializes a new instance of the <see cref="ProgramLoop"/> class.</summary>
    /// <param name="items">The ordered items.</param>
    /// <param name="anchorUtc">When the first item airs, or <c>null</c> for the legacy unspliced schedule.</param>
    /// <param name="leadTicks">The length of the Next up card, in ticks (0 for none).</param>
    /// <param name="nextUp">Which slots open with the card.</param>
    /// <param name="bumpers">The bumper videos a daypart chain picks from, or <c>null</c> for none.</param>
    public ProgramLoop(IReadOnlyList<ProgramEntry> items, DateTime? anchorUtc, long leadTicks = 0, NextUpPlacement nextUp = NextUpPlacement.BeforeBumpers, IReadOnlyList<ProgramEntry>? bumpers = null)
    {
        ArgumentNullException.ThrowIfNull(items);
        _items = items;
        _slotStarts = new Lazy<long[]?>(MeasureSlots);
        AnchorUtc = anchorUtc;
        LeadTicks = nextUp == NextUpPlacement.Disabled ? 0 : Math.Max(0, leadTicks);
        NextUp = nextUp;
        Bumpers = bumpers ?? Array.Empty<ProgramEntry>();
        foreach (var item in items)
        {
            if (item.IsBumper)
            {
                HasBumperEntries = true;
                break;
            }
        }
    }

    /// <summary>Gets the UTC instant the first item airs, or <c>null</c> for the legacy unspliced schedule.</summary>
    public DateTime? AnchorUtc { get; }

    /// <summary>Gets the length of the Next up card, in ticks (0 when the channel shows none).</summary>
    public long LeadTicks { get; }

    /// <summary>Gets which slots open with the Next up card.</summary>
    public NextUpPlacement NextUp { get; }

    /// <summary>Gets the bumper videos a daypart chain picks from (empty for none).</summary>
    public IReadOnlyList<ProgramEntry> Bumpers { get; }

    /// <summary>Gets a value indicating whether the loop carries bumpers as entries of its own.</summary>
    public bool HasBumperEntries { get; }

    /// <inheritdoc />
    public int Count => _items.Count;

    /// <inheritdoc />
    public ProgramEntry this[int index] => _items[index];

    /// <summary>The splice anchor of a loop, or <c>null</c> when it is not a spliced <see cref="ProgramLoop"/>.</summary>
    /// <param name="programs">The loop.</param>
    /// <returns>The anchor, or <c>null</c>.</returns>
    public static DateTime? AnchorOf(IReadOnlyList<ProgramEntry> programs)
        => programs is ProgramLoop { AnchorUtc: { } anchor } ? anchor : null;

    /// <summary>The Next up card's length in ticks, or 0 when it is not a <see cref="ProgramLoop"/> or shows none.</summary>
    /// <param name="programs">The loop.</param>
    /// <returns>The card's length in ticks.</returns>
    public static long LeadOf(IReadOnlyList<ProgramEntry> programs)
        => programs is ProgramLoop loop ? loop.LeadTicks : 0;

    /// <summary>Which slots of a loop open with the Next up card.</summary>
    /// <param name="programs">The loop.</param>
    /// <returns>The placement.</returns>
    public static NextUpPlacement NextUpOf(IReadOnlyList<ProgramEntry> programs)
        => programs is ProgramLoop loop ? loop.NextUp : NextUpPlacement.BeforeBumpers;

    /// <summary>The bumper videos of a loop (empty when it is not a <see cref="ProgramLoop"/> or has none).</summary>
    /// <param name="programs">The loop.</param>
    /// <returns>The bumpers.</returns>
    public static IReadOnlyList<ProgramEntry> BumpersOf(IReadOnlyList<ProgramEntry> programs)
        => programs is ProgramLoop loop ? loop.Bumpers : Array.Empty<ProgramEntry>();

    /// <summary>The card lead that opens a slot, given its kind and the kind of entry before it.</summary>
    /// <param name="programs">The loop.</param>
    /// <param name="afterBumper">Whether the entry before the slot is a bumper.</param>
    /// <param name="isBumper">Whether the slot is a bumper.</param>
    /// <returns>The lead in ticks.</returns>
    public static long LeadAfter(IReadOnlyList<ProgramEntry> programs, bool afterBumper, bool isBumper)
    {
        var lead = LeadOf(programs);
        return lead > 0 && NextUpOf(programs).Opens(afterBumper, isBumper) ? lead : 0;
    }

    /// <summary>The card lead that opens one item's slot, by the entry before it in the loop.</summary>
    /// <param name="programs">The loop.</param>
    /// <param name="index">The item.</param>
    /// <returns>The lead in ticks.</returns>
    public static long LeadAt(IReadOnlyList<ProgramEntry> programs, int index)
        => LeadOf(programs) == 0 ? 0 : LeadAfter(programs, programs[(index - 1 + programs.Count) % programs.Count].IsBumper, programs[index].IsBumper);

    /// <summary>The length of one item's slot on the schedule: its card lead plus the item itself.</summary>
    /// <param name="programs">The loop.</param>
    /// <param name="index">The item.</param>
    /// <returns>The slot length in ticks.</returns>
    public static long SlotTicks(IReadOnlyList<ProgramEntry> programs, int index)
        => programs[index].DurationTicks + LeadAt(programs, index);

    /// <summary>
    /// Finds the slot at a position in the loop without walking it.
    /// </summary>
    /// <param name="elapsedTicks">The time since the loop's anchor, of any sign.</param>
    /// <param name="index">The slot's item.</param>
    /// <param name="offsetTicks">How far into the slot the position is.</param>
    /// <returns><c>false</c> when an item has no length, so the loop cannot be measured this way.</returns>
    internal bool TryFindSlot(long elapsedTicks, out int index, out long offsetTicks)
    {
        index = 0;
        offsetTicks = 0;
        if (_slotStarts.Value is not { } starts)
        {
            return false;
        }

        var cycle = starts[^1];
        var position = ((elapsedTicks % cycle) + cycle) % cycle;
        var found = Array.BinarySearch(starts, position);
        index = found >= 0 ? found : ~found - 1;
        offsetTicks = position - starts[index];
        return true;
    }

    // When each slot starts, with the length of the whole loop last, or null when an item has no length.
    private long[]? MeasureSlots()
    {
        var starts = new long[_items.Count + 1];
        for (var i = 0; i < _items.Count; i++)
        {
            if (_items[i].DurationTicks <= 0)
            {
                return null;
            }

            starts[i + 1] = starts[i] + SlotTicks(this, i);
        }

        return _items.Count == 0 ? null : starts;
    }

    /// <inheritdoc />
    public IEnumerator<ProgramEntry> GetEnumerator() => _items.GetEnumerator();

    /// <inheritdoc />
    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}
