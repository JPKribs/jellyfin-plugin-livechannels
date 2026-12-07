namespace Jellyfin.Plugin.LiveChannels.Models;

/// <summary>When the warm up card plays: the channel's logo, a countdown and a progress bar.</summary>
public enum WarmUpPlacement
{
    /// <summary>No warm up card. A tune-in opens straight on the channel's content.</summary>
    Disabled = 0,

    /// <summary>When the channel starts cold, covering the stream's start.</summary>
    OnChannelStart = 1,

    /// <summary>For everyone who tunes in, including a viewer joining a channel that is already playing.</summary>
    OnConnection = 2
}
