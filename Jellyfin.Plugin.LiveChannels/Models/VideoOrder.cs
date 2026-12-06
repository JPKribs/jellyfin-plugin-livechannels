namespace Jellyfin.Plugin.LiveChannels.Models;

/// <summary>How a break picks its video from a folder.</summary>
public enum VideoOrder
{
    /// <summary>Any video in the folder, picked at random each break.</summary>
    Random = 0,

    /// <summary>The videos in name order, starting over after the last.</summary>
    InOrder = 1
}
