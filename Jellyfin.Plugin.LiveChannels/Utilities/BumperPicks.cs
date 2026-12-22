using System;
using System.Collections.Generic;
using System.Globalization;
using Jellyfin.Plugin.LiveChannels.Models;

namespace Jellyfin.Plugin.LiveChannels.Utilities;

/// <summary>
/// Where bumpers go and which video each one plays. Every choice is a pure function of the channel's seed and a
/// position, so the guide and the stream (and a resumed walk) always agree on the same bumpers.
/// </summary>
public static class BumperPicks
{
    /// <summary>One scheduled item in this many is followed by a bumper when bumpers are placed at random.</summary>
    public const int RandomEvery = 3;

    /// <summary>
    /// The loop with a bumper after each block (after <paramref name="blockSize"/> episodes of a series in a row, where
    /// the next item is from another series, or after an item that stands alone), after every item, or after about one in <see cref="RandomEvery"/>, for a channel that schedules from
    /// its loop. Never two bumpers in a row.
    /// </summary>
    /// <param name="items">The scheduled items.</param>
    /// <param name="pool">The bumper videos.</param>
    /// <param name="placement">Where bumpers go.</param>
    /// <param name="order">How the videos are picked.</param>
    /// <param name="seed">The channel's seed.</param>
    /// <param name="blockSize">The most episodes of one series in a block, the channel's episodes per block.</param>
    /// <returns>The loop, unchanged when no bumper goes in.</returns>
    public static IReadOnlyList<ProgramEntry> Interleave(IReadOnlyList<ProgramEntry> items, IReadOnlyList<ProgramEntry> pool, BumperPlacement placement, VideoOrder order, string seed, int blockSize = 1)
    {
        ArgumentNullException.ThrowIfNull(items);
        ArgumentNullException.ThrowIfNull(pool);
        if (pool.Count == 0 || items.Count == 0 || placement == BumperPlacement.Disabled)
        {
            return items;
        }

        var result = new List<ProgramEntry>(items.Count * 2);
        var placed = 0;
        var run = 0;
        for (var i = 0; i < items.Count; i++)
        {
            result.Add(items[i]);
            var next = items[(i + 1) % items.Count];
            run++;
            var follows = placement == BumperPlacement.BetweenBlocks ? run >= Math.Max(1, blockSize) || EndsBlock(items[i], next) : Follows(placement, seed, items[i], i);
            if (placement == BumperPlacement.BetweenBlocks && follows)
            {
                run = 0;
            }

            if (!items[i].IsBumper && !next.IsBumper && follows)
            {
                result.Add(Pick(pool, order, placed++, seed));
            }
        }

        return result;
    }

    /// <summary>Whether a block ends between two items: the next is from another series or another round of a shuffled loop, or either is not an episode of one.</summary>
    /// <param name="item">The item.</param>
    /// <param name="next">The item after it.</param>
    /// <returns><c>true</c> when the block ends after <paramref name="item"/>.</returns>
    public static bool EndsBlock(ProgramEntry item, ProgramEntry next)
    {
        ArgumentNullException.ThrowIfNull(item);
        ArgumentNullException.ThrowIfNull(next);
        return item.SeriesId is not { } series || next.SeriesId != series || next.Round != item.Round;
    }

    /// <summary>Whether a bumper follows a scheduled item under <see cref="BumperPlacement.AfterEveryItem"/> or <see cref="BumperPlacement.Random"/>.</summary>
    /// <param name="placement">Where bumpers go.</param>
    /// <param name="seed">The channel's seed.</param>
    /// <param name="item">The item.</param>
    /// <param name="salt">The item's position, so an item that repeats is not always picked alike.</param>
    /// <returns><c>true</c> when a bumper follows it.</returns>
    public static bool Follows(BumperPlacement placement, string seed, ProgramEntry item, long salt)
    {
        ArgumentNullException.ThrowIfNull(item);
        return placement switch
        {
            BumperPlacement.AfterEveryItem => true,
            BumperPlacement.Random => Hash(seed, item.ItemId.ToString("N", CultureInfo.InvariantCulture), salt) % RandomEvery == 0,
            _ => false
        };
    }

    /// <summary>
    /// The video the bumper at a position plays: in name order, starting over after the last, or at random as a
    /// shuffled pass through every video before any plays again, never the same video twice in a row.
    /// </summary>
    /// <param name="pool">The bumper videos, in name order.</param>
    /// <param name="order">How the videos are picked.</param>
    /// <param name="position">How many bumpers came before this one.</param>
    /// <param name="seed">The channel's seed.</param>
    /// <returns>The video.</returns>
    public static ProgramEntry Pick(IReadOnlyList<ProgramEntry> pool, VideoOrder order, int position, string seed)
    {
        ArgumentNullException.ThrowIfNull(pool);
        var at = (int)((uint)position % (uint)pool.Count);
        if (order == VideoOrder.InOrder || pool.Count == 1)
        {
            return pool[at];
        }

        // Two videos can only take turns.
        if (pool.Count == 2)
        {
            return pool[(int)((uint)(at + (int)(Hash(seed, "pair", 0) & 1)) % 2u)];
        }

        var pass = (int)((uint)position / (uint)pool.Count);
        return pool[Pass(pool.Count, pass, seed)[at]];
    }

    // One shuffled pass through the pool. A pass that would open with the video the one before it closed on swaps
    // its first two, which never touches a pass's last slot when the pool holds three or more videos.
    private static int[] Pass(int count, int pass, string seed)
    {
        var order = Shuffle(count, pass, seed);
        if (pass > 0 && order[0] == Shuffle(count, pass - 1, seed)[count - 1])
        {
            (order[0], order[1]) = (order[1], order[0]);
        }

        return order;
    }

    private static int[] Shuffle(int count, int pass, string seed)
    {
        var order = new int[count];
        for (var i = 0; i < count; i++)
        {
            order[i] = i;
        }

        for (var i = count - 1; i > 0; i--)
        {
            var j = (int)(Hash(seed, "pass", ((long)pass << 32) | (uint)i) % (uint)(i + 1));
            (order[i], order[j]) = (order[j], order[i]);
        }

        return order;
    }

    // FNV-1a of the seed, a tag and a number.
    private static uint Hash(string seed, string tag, long salt)
    {
        unchecked
        {
            var hash = 2166136261u;
            foreach (var c in seed)
            {
                hash = (hash ^ (byte)c) * 16777619u;
            }

            foreach (var c in tag)
            {
                hash = (hash ^ (byte)c) * 16777619u;
            }

            for (var i = 0; i < 8; i++)
            {
                hash = (hash ^ (byte)(salt >> (i * 8))) * 16777619u;
            }

            return hash;
        }
    }
}
