namespace Jellyfin.Plugin.LiveChannels.Models;

/// <summary>Where bumpers air. A bumper is a video of its own in the schedule, between two other entries.</summary>
public enum BumperPlacement
{
    /// <summary>No bumpers.</summary>
    Disabled = 0,

    /// <summary>When an age rating window starts or ends, and when a placeholder block ends. Only a channel with custom windows has these.</summary>
    BetweenBlocks = 1,

    /// <summary>After every scheduled item.</summary>
    AfterEveryItem = 2,

    /// <summary>After about one scheduled item in three, picked at random.</summary>
    Random = 3
}
