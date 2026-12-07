namespace Jellyfin.Plugin.LiveChannels.Models;

/// <summary>Where the Next up card plays. It always names the next scheduled item, never a bumper.</summary>
public enum NextUpPlacement
{
    /// <summary>No Next up cards.</summary>
    Disabled = 0,

    /// <summary>After each scheduled item (and after a placeholder window), before whatever follows it.</summary>
    AfterScheduled = 1,

    /// <summary>After each bumper, right before the item it leads into.</summary>
    AfterBumpers = 2,

    /// <summary>After scheduled items and after bumpers.</summary>
    AfterAll = 3
}

/// <summary>Helpers for <see cref="NextUpPlacement"/>.</summary>
public static class NextUpPlacements
{
    /// <summary>Whether a Next up card opens the slot that follows a slot of the given kind.</summary>
    /// <param name="placement">The placement.</param>
    /// <param name="afterBumper">Whether the slot before is a bumper.</param>
    /// <returns><c>true</c> when the slot opens with a card.</returns>
    public static bool OpensAfter(this NextUpPlacement placement, bool afterBumper)
        => afterBumper
            ? placement is NextUpPlacement.AfterBumpers or NextUpPlacement.AfterAll
            : placement is NextUpPlacement.AfterScheduled or NextUpPlacement.AfterAll;
}
