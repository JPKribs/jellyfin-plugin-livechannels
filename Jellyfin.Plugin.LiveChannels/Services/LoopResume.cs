using System;
using System.Collections.Generic;
using System.Linq;
using Jellyfin.Plugin.LiveChannels.Models;

namespace Jellyfin.Plugin.LiveChannels.Services;

/// <summary>
/// Where a channel's previous loop had reached, so a rebuilt shuffled loop carries every series on from its next
/// episode instead of starting over.
/// </summary>
/// <param name="Upcoming">One pass of the previous loop's content, from the start of the block on air.</param>
/// <param name="Round">The round the item on air belongs to.</param>
public sealed record LoopResume(IReadOnlyList<ProgramEntry> Upcoming, int Round)
{
    /// <summary>
    /// Reads the position out of the previous loop.
    /// </summary>
    /// <param name="previous">The previous loop.</param>
    /// <param name="onAir">The previous loop's own entry that is on air, or due next when a bumper or placeholder is.</param>
    /// <param name="blockSize">The channel's episodes per block.</param>
    /// <returns>The position, or <c>null</c> when the entry is not part of the loop.</returns>
    public static LoopResume? From(IReadOnlyList<ProgramEntry> previous, ProgramEntry onAir, int blockSize)
    {
        ArgumentNullException.ThrowIfNull(previous);
        ArgumentNullException.ThrowIfNull(onAir);

        var content = previous.Where(p => !p.IsBumper).ToList();
        var start = content.FindIndex(p => ReferenceEquals(p, onAir));
        if (start < 0)
        {
            return null;
        }

        // A loop with a single round cannot tell one block of a series from the next, so the walk back to the head
        // of the block is held to the block size.
        var limit = content.Exists(p => p.Round != onAir.Round) ? content.Count - 1 : Math.Min(content.Count, Math.Max(1, blockSize)) - 1;
        for (var walked = 0; walked < limit && onAir.SeriesId is not null; walked++)
        {
            var before = content[(start - 1 + content.Count) % content.Count];
            if (before.SeriesId != onAir.SeriesId || before.Round != onAir.Round)
            {
                break;
            }

            start = (start - 1 + content.Count) % content.Count;
        }

        return new LoopResume(content.Skip(start).Concat(content.Take(start)).ToList(), onAir.Round);
    }
}
