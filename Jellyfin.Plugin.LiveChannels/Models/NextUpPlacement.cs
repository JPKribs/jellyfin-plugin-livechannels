namespace Jellyfin.Plugin.LiveChannels.Models;

/// <summary>
/// Where the Next up card plays. It always names the next scheduled item, never a bumper, and plays once between
/// two items: where a bumper comes between them, before or after that bumper.
/// </summary>
public enum NextUpPlacement
{
    /// <summary>No Next up cards.</summary>
    Disabled = 0,

    /// <summary>After each scheduled item (and after a placeholder window), so before a bumper that follows it.</summary>
    BeforeBumpers = 1,

    /// <summary>Right before each scheduled item, so after a bumper that comes before it.</summary>
    AfterBumpers = 2
}

/// <summary>Helpers for <see cref="NextUpPlacement"/>.</summary>
public static class NextUpPlacements
{
    /// <summary>Whether a Next up card opens a slot.</summary>
    /// <param name="placement">The placement.</param>
    /// <param name="afterBumper">Whether the slot before is a bumper.</param>
    /// <param name="isBumper">Whether the slot itself is a bumper.</param>
    /// <returns><c>true</c> when the slot opens with a card.</returns>
    public static bool Opens(this NextUpPlacement placement, bool afterBumper, bool isBumper)
        => placement switch
        {
            NextUpPlacement.BeforeBumpers => !afterBumper,
            NextUpPlacement.AfterBumpers => !isBumper,
            _ => false
        };
}
