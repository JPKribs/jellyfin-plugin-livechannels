using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Jellyfin.Plugin.LiveChannels.Configuration;
using Jellyfin.Plugin.LiveChannels.Models;
using Jellyfin.Plugin.LiveChannels.Utilities;
using Siphonophore.Stolon;

namespace Jellyfin.Plugin.LiveChannels.Services;

/// <summary>
/// Validates incoming plugin configuration before it is persisted. The dashboard enforces these rules in
/// the browser, but configuration can arrive from any API client, so they are enforced server side as well.
/// </summary>
public static class ConfigurationValidator
{
    /// <summary>The largest decoded logo size accepted (headroom over the dashboard's 2 MB cap).</summary>
    public const int MaxLogoBytes = 4 * 1024 * 1024;

    /// <summary>
    /// Validates a configuration, throwing when it must not be persisted.
    /// </summary>
    /// <param name="config">The incoming configuration.</param>
    /// <exception cref="ArgumentException">When an enabled channel is missing a number or sources, a number is duplicated, or a logo is invalid.</exception>
    public static void Validate(PluginConfiguration config) => Validate(config, null, null);

    /// <summary>
    /// Validates a configuration about to replace <paramref name="stored"/> (see the overload without it). A logo
    /// that is unchanged from the stored one is not re-checked for its image type, so a logo saved by an earlier
    /// version (when other image types were accepted) never blocks an unrelated save.
    /// </summary>
    /// <param name="config">The configuration to validate (normalized in place).</param>
    /// <param name="stored">The configuration currently in effect, or <c>null</c>.</param>
    /// <param name="language">The language of the refusal, or <c>null</c> for US English.</param>
    /// <exception cref="ArgumentException">As for <see cref="Validate(PluginConfiguration)"/>.</exception>
    public static void Validate(PluginConfiguration config, PluginConfiguration? stored, string? language = null)
    {
        ArgumentNullException.ThrowIfNull(config);

        Normalize(config);
        ValidatePlayback(config, language);
        var storedLogos = new HashSet<string>(StringComparer.Ordinal);
        if (stored is not null)
        {
            foreach (var logo in stored.Channels.Select(c => c.LogoData).Append(stored.PopularChannel?.LogoData))
            {
                if (!string.IsNullOrEmpty(logo))
                {
                    storedLogos.Add(logo);
                }
            }
        }

        void ValidateLogo(Channel channel) => ConfigurationValidator.ValidateLogo(channel, storedLogos.Contains(channel.LogoData ?? string.Empty), language);

        // The Popular channel takes the same per-channel checks as every configured channel (its number and
        // sources are fixed by the plugin, so only its editable surface is validated).
        if (config.PopularChannel is { } popular)
        {
            ValidateLogo(popular);
            ValidateRatingBlocks(popular, language);
            ValidateChannelLimits(popular, language);
        }

        var numbers = new HashSet<int>();
        foreach (var channel in config.Channels)
        {
            ValidateLogo(channel);
            ValidateRatingBlocks(channel, language);
            ValidateChannelLimits(channel, language);

            // Serving rules apply only to enabled channels; a disabled channel can be an incomplete draft.
            if (!channel.Enabled)
            {
                continue;
            }

            if (channel.Number <= 0)
            {
                throw Reject(language, TranslationKeys.ErrorChannelNeedsNumber, Describe(channel, language));
            }

            if (channel.Sources.Count == 0)
            {
                throw Reject(language, TranslationKeys.ErrorChannelNoSources, Describe(channel, language));
            }

            // Two enabled channels with the same number collide in the Live TV guide, so reject duplicates.
            if (!numbers.Add(channel.Number))
            {
                throw Reject(language, TranslationKeys.ErrorDuplicateChannelNumber, channel.Number);
            }
        }
    }

    /// <summary>The largest scheduling buffer accepted, in minutes (one day).</summary>
    public const int MaxTransitionWindowMinutes = 1440;

    // An API client can send explicit nulls the dashboard never does, and the JSON save stores them as-is. Every
    // reader assumes the model's non-null defaults, so a null collection or string would pass the checks below and
    // then throw at guide refresh or tune-in. Replace them with the defaults here; the save persists this object.
    private static void Normalize(PluginConfiguration config)
    {
        config.Channels ??= new List<Channel>();
        config.Channels.RemoveAll(channel => channel is null);
        config.PopularChannel ??= new PluginConfiguration().PopularChannel;
        config.DefaultSubtitleLanguage ??= string.Empty;
        config.SubtitleFont ??= string.Empty;
        config.SubtitleTextColor ??= string.Empty;
        config.SubtitleOutlineColor ??= string.Empty;
        config.StreamDirectory ??= string.Empty;

        NormalizeChannel(config.PopularChannel);
        foreach (var channel in config.Channels)
        {
            NormalizeChannel(channel);
        }
    }

    private static void NormalizeChannel(Channel channel)
    {
        channel.Id ??= string.Empty;
        channel.Name ??= string.Empty;
        channel.LogoData ??= string.Empty;
        channel.LogoContentType ??= string.Empty;
        channel.LogoSymbol ??= string.Empty;
        channel.AudioLanguage ??= string.Empty;
        channel.MinOfficialRating ??= string.Empty;
        channel.MaxOfficialRating ??= string.Empty;

        channel.Years ??= new List<int>();
        channel.Studios ??= new List<string>();
        channel.Studios.RemoveAll(studio => studio is null);
        channel.People ??= new List<PersonRef>();
        channel.People.RemoveAll(person => person is null);
        foreach (var person in channel.People)
        {
            person.Name ??= string.Empty;
        }

        channel.WarmUpLook ??= new BreakLook();
        channel.WarmUpLook.MediaPath = (channel.WarmUpLook.MediaPath ?? string.Empty).Trim();
        channel.NextUpLook ??= new BreakLook();
        channel.NextUpLook.MediaPath = (channel.NextUpLook.MediaPath ?? string.Empty).Trim();
        channel.BumperPath = (channel.BumperPath ?? string.Empty).Trim();
        channel.BumperName = string.IsNullOrWhiteSpace(channel.BumperName) ? Channel.DefaultBumperName : channel.BumperName.Trim();

        channel.RatingBlocks ??= new List<RatingBlock>();
        channel.RatingBlocks.RemoveAll(block => block is null);
        foreach (var block in channel.RatingBlocks)
        {
            block.MinOfficialRating ??= string.Empty;
            block.MaxOfficialRating ??= string.Empty;
            block.PlaceholderName = string.IsNullOrWhiteSpace(block.PlaceholderName) ? RatingBlock.DefaultPlaceholderName : block.PlaceholderName.Trim();
            block.PlaceholderTitle = (block.PlaceholderTitle ?? string.Empty).Trim();
            block.PlaceholderBody = (block.PlaceholderBody ?? string.Empty).Trim();
            block.PlaceholderMediaPath = (block.PlaceholderMediaPath ?? string.Empty).Trim();
        }

        channel.Sources ??= new List<LibrarySource>();
        channel.Sources.RemoveAll(source => source is null);
        foreach (var source in channel.Sources)
        {
            source.LibraryId ??= string.Empty;
            source.LibraryName ??= string.Empty;
            source.CollectionId ??= string.Empty;
            source.CollectionName ??= string.Empty;
            source.Genres ??= new List<string>();
            source.Genres.RemoveAll(genre => genre is null);
            source.ExcludeGenres ??= new List<string>();
            source.ExcludeGenres.RemoveAll(genre => genre is null);
            source.ItemIds ??= new List<Guid>();
        }
    }

    // Playback settings that apply to every channel. A value out of range would either be silently clamped or
    // silently ignored at stream time, so it is rejected here instead: a saved setting that does nothing is worse
    // than a save that says why.
    private static void ValidatePlayback(PluginConfiguration config, string? language)
    {
        // The output shape. The dashboard only offers sane values, but an API client can send anything, and a
        // zero or negative width reaches the ffmpeg scale filter and fails every subsequent stream at encode
        // time with nothing in the save to explain why.
        if (config.TranscodeWidth is < 320 or > 3840)
        {
            throw Reject(language, TranslationKeys.ErrorResolutionWidth);
        }

        if (config.TranscodeVideoBitrateKbps is < 100 or > 200000)
        {
            throw Reject(language, TranslationKeys.ErrorVideoBitrate);
        }

        if (config.MaxConcurrentSessions < 0)
        {
            throw Reject(language, TranslationKeys.ErrorMaxStreamsNegative);
        }

        if (config.SessionTimeoutMinutes < 0)
        {
            throw Reject(language, TranslationKeys.ErrorStreamTimeLimitNegative);
        }

        ValidateStreamDirectory(config.StreamDirectory, language);

        // Zero means "never set" (a configuration saved before subtitle styling existed), which renders at the
        // subtitle's own size.
        if (config.SubtitleFontScalePercent != 0
            && config.SubtitleFontScalePercent is < SubtitleStyle.MinScalePercent or > SubtitleStyle.MaxScalePercent)
        {
            throw Reject(language, TranslationKeys.ErrorSubtitleSize, SubtitleStyle.MinScalePercent, SubtitleStyle.MaxScalePercent);
        }

        ValidateColor(config.SubtitleTextColor, TranslationKeys.ErrorSubtitleTextColor, language);
        ValidateColor(config.SubtitleOutlineColor, TranslationKeys.ErrorSubtitleOutlineColor, language);
    }

    private static void ValidateColor(string? value, string key, string? language)
    {
        if (!string.IsNullOrWhiteSpace(value) && !SubtitleStyle.TryConvertColor(value, out _))
        {
            throw Reject(language, key);
        }
    }

    // The stream directory is destructively managed: the plugin marks it as its own and sweeps its session
    // directories out of it. A configured path must therefore never point into existing data, so only a new,
    // empty, or already-plugin-owned directory is accepted, and the refusal happens here at save time, where
    // the admin can still pick a different folder.
    private static void ValidateStreamDirectory(string? configured, string? language)
    {
        if (string.IsNullOrWhiteSpace(configured))
        {
            return;
        }

        var path = configured.Trim();
        if (!Path.IsPathRooted(path))
        {
            throw Reject(language, TranslationKeys.ErrorStreamLocationNotAbsolute);
        }

        bool foreign;
        try
        {
            var full = Path.GetFullPath(path);
            if (!Directory.Exists(full) || File.Exists(Path.Combine(full, ChannelService.StreamRootMarkerName)))
            {
                // A missing directory is created (and marked) on first use; a marked one is already ours.
                return;
            }

            foreign = Directory.EnumerateFileSystemEntries(full).Any(entry => !IsPluginStreamEntry(entry));
        }
        catch (Exception)
        {
            // Unreadable or malformed paths are left to stream time, which reports its own clear failure.
            return;
        }

        if (foreign)
        {
            throw Reject(language, TranslationKeys.ErrorStreamLocationNotEmpty, path);
        }
    }

    // Whether an entry inside a candidate stream root is plugin-shaped, which identifies a stream root written
    // by a version before the marker file existed: session directories, the schedule cache (kept there before
    // 12.4.1), the assets and working folders, or the legacy single-file schedule.
    private static bool IsPluginStreamEntry(string entry)
    {
        var name = Path.GetFileName(Path.TrimEndingDirectorySeparator(entry));
        if (Directory.Exists(entry))
        {
            return string.Equals(name, ChannelService.ScheduleDirName, StringComparison.Ordinal)
                || string.Equals(name, PluginPaths.AssetsDirName, StringComparison.Ordinal)
                || string.Equals(name, PluginPaths.WorkDirName, StringComparison.Ordinal)
                || LiveChannelsTvService.IsSessionDir(entry);
        }

        return string.Equals(name, "schedule.json", StringComparison.Ordinal);
    }

    // Per-channel numeric limits the dashboard clamps in the browser; enforced here for every other client so
    // an out-of-range value is rejected with a reason instead of silently misbehaving at schedule time.
    private static void ValidateChannelLimits(Channel channel, string? language)
    {
        if (channel.TransitionWindowMinutes is < 0 or > MaxTransitionWindowMinutes)
        {
            throw Reject(language, TranslationKeys.ErrorSchedulingBuffer, Describe(channel, language));
        }

        if (channel.EpisodesPerBlock < 1)
        {
            throw Reject(language, TranslationKeys.ErrorEpisodesPerBlock, Describe(channel, language));
        }

        if (channel.MinCommunityRating is < 0 or > 10)
        {
            throw Reject(language, TranslationKeys.ErrorMinCommunityRating, Describe(channel, language));
        }

        if (channel.MinCriticRating is < 0 or > 100)
        {
            throw Reject(language, TranslationKeys.ErrorMinCriticRating, Describe(channel, language));
        }
    }

    // A break look an API client left out gets the default, and its paths lose stray spaces.
    // The Next up card and the bumpers name known placements, a known style and order, a custom card names its file
    // and bumpers name their video or folder. Only that they are named: a file or folder that is missing (a share
    // offline) shows black or airs no bumpers, and must not block saving anything else.
    private static void ValidateBreaks(Channel channel, string? language)
    {
        if (!Enum.IsDefined(channel.WarmUpPlacement) || !Enum.IsDefined(channel.WarmUpLook.Style) || !Enum.IsDefined(channel.WarmUpLook.Tone)
            || !Enum.IsDefined(channel.NextUpPlacement) || !Enum.IsDefined(channel.NextUpLook.Style) || !Enum.IsDefined(channel.NextUpLook.Tone)
            || !Enum.IsDefined(channel.BumperPlacement) || !Enum.IsDefined(channel.BumperOrder))
        {
            throw Reject(language, TranslationKeys.ErrorBreakLook, Describe(channel, language));
        }

        if (channel.WarmUpPlacement != WarmUpPlacement.Disabled && channel.WarmUpLook.Style == PlaceholderStyle.Custom && string.IsNullOrWhiteSpace(channel.WarmUpLook.MediaPath))
        {
            throw Reject(language, TranslationKeys.ErrorBreakNeedsPath, Describe(channel, language));
        }

        if (channel.NextUpPlacement != NextUpPlacement.Disabled && channel.NextUpLook.Style == PlaceholderStyle.Custom && string.IsNullOrWhiteSpace(channel.NextUpLook.MediaPath))
        {
            throw Reject(language, TranslationKeys.ErrorBreakNeedsPath, Describe(channel, language));
        }

        if (channel.BumperPlacement != BumperPlacement.Disabled && string.IsNullOrWhiteSpace(channel.BumperPath))
        {
            throw Reject(language, TranslationKeys.ErrorBumperNeedsPath, Describe(channel, language));
        }

        if (channel.BumperName.Length > MaxPlaceholderText)
        {
            throw Reject(language, TranslationKeys.ErrorPlaceholderTextTooLong, MaxPlaceholderText, Describe(channel, language));
        }
    }

    // A custom rating-block window must sit within the day and cover a real span; an all-day block ignores its
    // times. A zero-length custom window would silently never apply, so it is rejected as a mistake.
    private static void ValidateRatingBlocks(Channel channel, string? language)
    {
        foreach (var block in channel.RatingBlocks)
        {
            if (block.Period != RatingBlockPeriod.Custom)
            {
                continue;
            }

            if (block.StartMinutes is < 0 or > 1439 || block.EndMinutes is < 0 or > 1439)
            {
                throw Reject(language, TranslationKeys.ErrorRatingBlockTime, Describe(channel, language));
            }

            if (block.StartMinutes == block.EndMinutes)
            {
                throw Reject(language, TranslationKeys.ErrorRatingBlockSameTimes, Describe(channel, language));
            }
        }

        ValidatePlaceholders(channel, language);
        ValidateBreaks(channel, language);
    }

    /// <summary>The longest placeholder name, title or body accepted, in characters.</summary>
    internal const int MaxPlaceholderText = 200;

    // A placeholder block takes the channel off air for its window, so it needs a window (all day would take the
    // channel off air for good), its windows must not overlap one another, its texts stay short enough to fit the
    // card, and a custom one names its picture or video.
    private static void ValidatePlaceholders(Channel channel, string? language)
    {
        var placeholders = channel.RatingBlocks.Where(b => b.IsPlaceholder).ToList();
        foreach (var block in placeholders)
        {
            if (block.Period != RatingBlockPeriod.Custom)
            {
                throw Reject(language, TranslationKeys.ErrorPlaceholderNeedsTimes, Describe(channel, language));
            }

            if (block.PlaceholderName.Length > MaxPlaceholderText || block.PlaceholderTitle.Length > MaxPlaceholderText || block.PlaceholderBody.Length > MaxPlaceholderText)
            {
                throw Reject(language, TranslationKeys.ErrorPlaceholderTextTooLong, MaxPlaceholderText, Describe(channel, language));
            }

            if (!Enum.IsDefined(block.PlaceholderStyle))
            {
                throw Reject(language, TranslationKeys.ErrorPlaceholderStyle, Describe(channel, language));
            }

            // Only that a file is named: one that is missing (a share offline) falls back to the default look when
            // the cards render, and must not block saving anything else.
            if (block.PlaceholderStyle == PlaceholderStyle.Custom && string.IsNullOrWhiteSpace(block.PlaceholderMediaPath))
            {
                throw Reject(language, TranslationKeys.ErrorPlaceholderNeedsPath, Describe(channel, language));
            }
        }

        for (var i = 0; i < placeholders.Count; i++)
        {
            for (var j = i + 1; j < placeholders.Count; j++)
            {
                if (Overlap(placeholders[i], placeholders[j]))
                {
                    throw Reject(language, TranslationKeys.ErrorPlaceholdersOverlap, Describe(channel, language));
                }
            }
        }
    }

    // Whether two custom windows share any minute of the day, each wrapping past midnight when its end is before
    // its start.
    internal static bool Overlap(RatingBlock a, RatingBlock b)
        => RatingSchedule.Spans(a.StartMinutes, a.EndMinutes)
            .Any(x => RatingSchedule.Spans(b.StartMinutes, b.EndMinutes).Any(y => x.From < y.To && y.From < x.To));

    private static string Describe(Channel channel, string? language)
        => string.IsNullOrWhiteSpace(channel.Name) ? StolonTranslations.Format(TranslationKeys.ValueChannelNumber, language, channel.Number) : channel.Name;

    // The refusal a save shows, in the language it is shown in.
    private static ArgumentException Reject(string? language, string key, params object?[] args)
        => new(StolonTranslations.Format(key, language, args));

    private static void ValidateLogo(Channel channel, bool unchanged, string? language)
    {
        if (string.IsNullOrEmpty(channel.LogoData))
        {
            return;
        }

        // Reject oversized input before decoding so a huge string can't force a large transient allocation.
        // Base64 expands by ~4/3, so the encoded form of the limit is that many characters.
        if (channel.LogoData.Length > (((MaxLogoBytes / 3) + 1) * 4))
        {
            throw Reject(language, TranslationKeys.ErrorLogoTooLarge, channel.Name);
        }

        byte[] bytes;
        try
        {
            bytes = Convert.FromBase64String(channel.LogoData);
        }
        catch (FormatException)
        {
            throw Reject(language, TranslationKeys.ErrorLogoNotBase64, channel.Name);
        }

        if (bytes.Length > MaxLogoBytes)
        {
            throw Reject(language, TranslationKeys.ErrorLogoTooLarge, channel.Name);
        }

        // The logo is handed to ffmpeg (the tune-in card) and served to clients, so it must be an image in fact,
        // not just in name: its type is taken from its own bytes, which also keeps the stored content type (and so
        // the file extension and the type it is served as) honest.
        var type = ImageContentType(bytes);
        if (type is not null)
        {
            channel.LogoContentType = type;
        }
        else if (!unchanged)
        {
            throw Reject(language, TranslationKeys.ErrorLogoNotImage, channel.Name);
        }
    }

    /// <summary>The image type a file's leading bytes identify (PNG, JPEG, WebP or GIF), or <c>null</c> for anything else.</summary>
    /// <param name="bytes">The file's bytes.</param>
    /// <returns>The content type, or <c>null</c>.</returns>
    internal static string? ImageContentType(ReadOnlySpan<byte> bytes)
    {
        if (bytes.StartsWith((ReadOnlySpan<byte>)[0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A]))
        {
            return "image/png";
        }

        if (bytes.StartsWith((ReadOnlySpan<byte>)[0xFF, 0xD8, 0xFF]))
        {
            return "image/jpeg";
        }

        if (bytes.Length >= 12 && bytes[..4].SequenceEqual("RIFF"u8) && bytes[8..12].SequenceEqual("WEBP"u8))
        {
            return "image/webp";
        }

        if (bytes.StartsWith("GIF87a"u8) || bytes.StartsWith("GIF89a"u8))
        {
            return "image/gif";
        }

        return null;
    }
}
