namespace Jellyfin.Plugin.LiveChannels.Models;

/// <summary>When the warm up card plays: the channel's logo and a countdown, shown while a stream starts.</summary>
public enum WarmUpPlacement
{
    /// <summary>No warm up card. A tune-in opens straight on the channel's content.</summary>
    Disabled = 0,

    /// <summary>Each time someone tunes in.</summary>
    OnTuneIn = 1
}
