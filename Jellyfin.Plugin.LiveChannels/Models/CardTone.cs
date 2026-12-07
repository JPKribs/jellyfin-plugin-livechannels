namespace Jellyfin.Plugin.LiveChannels.Models;

/// <summary>The sound a warm up or Next up card plays, quietly under its 10 seconds.</summary>
public enum CardTone
{
    /// <summary>A soft chord that swells in and trails off.</summary>
    Chord = 0,

    /// <summary>Two bright bell notes, one after the other, ringing out.</summary>
    Chime = 1,

    /// <summary>A low, warm hum that fades in and out.</summary>
    Hum = 2,

    /// <summary>No sound.</summary>
    Silent = 3
}
