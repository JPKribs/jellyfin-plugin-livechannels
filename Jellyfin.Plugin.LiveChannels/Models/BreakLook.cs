namespace Jellyfin.Plugin.LiveChannels.Models;

/// <summary>
/// The look of the Next up card: the coming item's artwork, title, episode and rating over one of the placeholder
/// styles, or over a custom image, GIF or video. The card always lasts 10 seconds, so a longer video is cut there.
/// </summary>
public class BreakLook
{
    /// <summary>Gets or sets the style the card is drawn over. <see cref="PlaceholderStyle.Default"/> is the card's own look.</summary>
    public PlaceholderStyle Style { get; set; } = PlaceholderStyle.Default;

    /// <summary>Gets or sets the image, GIF or video on the server a <see cref="PlaceholderStyle.Custom"/> card is drawn over.</summary>
    public string MediaPath { get; set; } = string.Empty;
}
