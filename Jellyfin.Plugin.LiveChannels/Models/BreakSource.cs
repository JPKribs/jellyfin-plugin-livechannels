namespace Jellyfin.Plugin.LiveChannels.Models;

/// <summary>What a break before an item plays: a card the plugin renders, or a video from a folder.</summary>
public enum BreakSource
{
    /// <summary>A rendered card showing the coming item over a placeholder style.</summary>
    Card = 0,

    /// <summary>One video from a folder on the server.</summary>
    Videos = 1
}
