namespace Jellyfin.Plugin.LiveChannels.Models;

/// <summary>
/// The look of a warm up or Next up card: its details over one of the placeholder styles, or over a custom image,
/// GIF or video, and the tone it plays. The card always lasts 10 seconds, so a longer video is cut there.
/// </summary>
public class BreakLook
{
    /// <summary>Gets or sets the style the card is drawn over. <see cref="PlaceholderStyle.Default"/> is the card's own look.</summary>
    public PlaceholderStyle Style { get; set; } = PlaceholderStyle.Default;

    /// <summary>Gets or sets the image, GIF or video on the server a <see cref="PlaceholderStyle.Custom"/> card is drawn over.</summary>
    public string MediaPath { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets a value indicating whether a <see cref="PlaceholderStyle.Custom"/> card draws its details over the
    /// file. Off, the card is the file alone with its tone. Every other style always draws them.
    /// </summary>
    public bool ShowDetails { get; set; } = true;

    /// <summary>Gets or sets the tone the card plays.</summary>
    public CardTone Tone { get; set; } = CardTone.Chord;
}
