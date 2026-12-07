namespace Jellyfin.Plugin.LiveChannels.Models;

/// <summary>Where bumpers air. A bumper is a video of its own in the schedule, between two other entries.</summary>
public enum BumperPlacement
{
    /// <summary>No bumpers.</summary>
    Disabled = 0,

    /// <summary>After each block of content (a series' episodes per block, or a single item), and where a time window changes.</summary>
    BetweenBlocks = 1,

    /// <summary>After every scheduled item.</summary>
    AfterEveryItem = 2,

    /// <summary>After about one scheduled item in three, picked at random.</summary>
    Random = 3
}
