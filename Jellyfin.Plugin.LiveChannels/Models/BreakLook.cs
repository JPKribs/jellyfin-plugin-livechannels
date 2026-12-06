namespace Jellyfin.Plugin.LiveChannels.Models;

/// <summary>
/// The look of one kind of break, the Up Next break before every item or the transition break where a time window
/// changes. A card shows the coming item's artwork, title, episode and rating over one of the placeholder styles. A
/// folder plays one of its videos instead. Every break lasts 10 seconds, so a longer video is cut there, and a
/// shorter one ends on black.
/// </summary>
public class BreakLook
{
    /// <summary>Gets or sets what the break plays.</summary>
    public BreakSource Source { get; set; } = BreakSource.Card;

    /// <summary>Gets or sets the style a card is drawn over. <see cref="PlaceholderStyle.Default"/> is the Up Next card's own look.</summary>
    public PlaceholderStyle Style { get; set; } = PlaceholderStyle.Default;

    /// <summary>Gets or sets the image, GIF or video on the server a <see cref="PlaceholderStyle.Custom"/> card is drawn over.</summary>
    public string MediaPath { get; set; } = string.Empty;

    /// <summary>Gets or sets the folder on the server a <see cref="BreakSource.Videos"/> break plays from.</summary>
    public string VideoFolder { get; set; } = string.Empty;

    /// <summary>Gets or sets how a <see cref="BreakSource.Videos"/> break picks its video.</summary>
    public VideoOrder VideoOrder { get; set; } = VideoOrder.Random;
}
