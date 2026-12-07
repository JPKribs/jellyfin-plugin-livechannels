using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using Jellyfin.Plugin.LiveChannels.Models;
using Jellyfin.Plugin.LiveChannels.Services;

namespace Jellyfin.Plugin.LiveChannels.Utilities;

/// <summary>
/// The ffmpeg command lines that render the Next up card, and the soft chord it shares with the tune-in card. A
/// bumper is rendered in two parts so a channel's many bumpers share the costly part: the channel layer (the
/// drifting backdrop, the flowing lines, the logo and "Up Next" header, and the chord) is rendered once per channel
/// and frame size; each item then composites its artwork, text, rating badge and countdown over that layer. Static
/// shapes (rounded masks, the shadow, the badge) are drawn once as images by a single-frame pass before either.
/// Everything is rendered to a plain intermediate video that the stream later encodes like any library item.
/// </summary>
internal static class BumperArguments
{
    /// <summary>The frame rate bumpers are rendered at, matching the channel output.</summary>
    public const int Fps = StreamArguments.OutputFps;

    /// <summary>How opaque the thin white border around the logo and the artwork is.</summary>
    public const double FrameOpacity = 0.35;

    /// <summary>The bumper's length in seconds.</summary>
    public const double Seconds = 10.0;

    // The scene fades up from black at the start and down to black at the end, into the item.
    private const double SceneFadeIn = 0.5;
    private const double SceneFadeOut = 0.6;

    // When the header and badge fade in, and how long they take.
    private const double HeaderAt = 0.2;
    private const double HeaderFade = 0.8;

    // When the artwork fades in, and how long it takes.
    private const double ArtAt = 0.7;
    private const double ArtFade = 0.9;

    // The soft chord: a D major chord (D3, A3, D4, F#4) on triangle waves, peaking near -26 dBFS so it sits well
    // under programme audio. Each note's gain is relative; the sum is scaled to the peak.
    private static readonly (double Frequency, double Gain)[] ChordNotes = [(146.83, 0.3), (220.0, 0.22), (293.66, 0.18), (369.99, 0.1)];
    private const double ChordPeak = 0.05;
    private const double ChordCutoff = 1400;

    /// <summary>
    /// The chord as an <c>aevalsrc</c> source of the given length, stereo at 48 kHz. It swells in over the first
    /// 15% of the clip (at least 1.2 seconds), holds for a tenth of it, then trails off to silence exactly at the
    /// end, its upper notes fading faster than its lower ones so it darkens as it goes. Exponential ramps, so the
    /// swell and the trail sound even rather than front-loaded.
    /// </summary>
    /// <param name="seconds">The clip length.</param>
    /// <returns>The lavfi source description.</returns>
    public static string ChordSource(double seconds)
    {
        var peakAt = Math.Max(1.2, seconds * 0.15);
        var holdUntil = Math.Min(seconds - 0.5, peakAt + (seconds * 0.1));
        var scale = ChordPeak / SumGains();
        var terms = new List<string>();
        for (var k = 0; k < ChordNotes.Length; k++)
        {
            var (frequency, gain) = ChordNotes[k];

            // ln(1e-4): the ramps start and end at -80 dB.
            var envelope = "if(lt(t," + F(peakAt) + "),exp(-9.2103*(1-t/" + F(peakAt) + ")),if(lt(t," + F(holdUntil) + "),1,exp(-9.2103*(1+" + F(0.4 * k) + ")*(t-" + F(holdUntil) + ")/" + F(seconds - holdUntil) + ")))";
            terms.Add(F(gain * scale) + "*" + envelope + "*asin(sin(2*PI*" + F(frequency) + "*t))*2/PI");
        }

        var expression = string.Join('+', terms);
        return "aevalsrc=exprs='" + expression + "|" + expression + "':s=48000:c=stereo:d=" + F(seconds);
    }

    /// <summary>The filter that softens the chord: a gentle low-pass.</summary>
    public static string ChordFilter => "lowpass=f=" + F(ChordCutoff);

    /// <summary>A card's tone as a lavfi source of the given length, stereo at 48 kHz, about as loud as the chord.</summary>
    /// <param name="tone">The tone.</param>
    /// <param name="seconds">The clip length.</param>
    /// <returns>The lavfi source description.</returns>
    public static string ToneSource(CardTone tone, double seconds)
    {
        string expression;
        switch (tone)
        {
            case CardTone.Chime:
                // Two bell notes (E5, then B5 a beat later), each a fundamental with two inharmonic partials,
                // ringing out on an exponential decay.
                string Bell(double onset, double frequency, double gain)
                    => "if(gte(t," + F(onset) + ")," + F(gain) + "*exp(-1.3*(t-" + F(onset) + "))*(sin(2*PI*" + F(frequency) + "*(t-" + F(onset) + "))+0.35*sin(2*PI*" + F(frequency * 2.76) + "*(t-" + F(onset) + "))+0.15*sin(2*PI*" + F(frequency * 5.4) + "*(t-" + F(onset) + "))),0)";
                expression = Bell(0.6, 659.25, 0.032) + "+" + Bell(1.2, 987.77, 0.026);
                break;
            case CardTone.Hum:
                // A low fifth (A2 and E3) breathing slowly, swelling in and out over the whole clip.
                expression = F(ChordPeak) + "*pow(sin(PI*t/" + F(seconds) + "),2)*(0.6*sin(2*PI*110*t)+0.4*sin(2*PI*164.81*t))*(0.85+0.15*sin(2*PI*0.5*t))";
                break;
            case CardTone.Silent:
                return "anullsrc=r=48000:cl=stereo:d=" + F(seconds);
            default:
                return ChordSource(seconds);
        }

        return "aevalsrc=exprs='" + expression + "|" + expression + "':s=48000:c=stereo:d=" + F(seconds);
    }

    /// <summary>The filter that shapes a card's tone: the chord's soft low-pass, a brighter one for the chime, a dark one for the hum.</summary>
    /// <param name="tone">The tone.</param>
    /// <returns>The audio filter.</returns>
    public static string ToneFilter(CardTone tone) => tone switch
    {
        CardTone.Chime => "lowpass=f=6000",
        CardTone.Hum => "lowpass=f=500",
        CardTone.Silent => "anull",
        _ => ChordFilter,
    };

    /// <summary>
    /// The single-frame pass that draws the channel layer's scrim: a soft dark ellipse behind the info column so
    /// text reads over the lines. Drawn small and scaled up, which is both cheap and as smooth as the falloff is.
    /// </summary>
    /// <param name="width">The frame width.</param>
    /// <param name="height">The frame height.</param>
    /// <param name="output">The PNG to write.</param>
    /// <returns>The arguments.</returns>
    public static List<string> BuildScrimArguments(int width, int height, string output)
    {
        // An ellipse 70% of the width and 80% of the height wide, centred left of middle, darkest (78%) at its
        // centre and clear at 70% of its radius.
        const string Distance = "hypot((X/W-0.28)/0.7,(Y/H-0.5)/0.8)";
        var alpha = "255*0.78*clip(1-" + Distance + "/0.7,0,1)";
        return
        [
            "-hide_banner", "-loglevel", "error", "-y",
            "-f", "lavfi", "-i", "color=c=black:s=320x180:r=1:d=1,format=rgba,geq=r='5':g='8':b='18':a='" + alpha + "',scale=" + width.ToString(CultureInfo.InvariantCulture) + ":" + height.ToString(CultureInfo.InvariantCulture) + ":flags=bicubic",
            "-frames:v", "1", output,
        ];
    }

    /// <summary>
    /// Renders a channel's layer: the backdrop and lines (the tune-in card's look, the lines dimmed so text reads
    /// over them), the scrim, the header (the logo in its frame with "Up Next" beside it, or "Up Next" alone where
    /// the channel has no logo) fading in, and the chord.
    /// </summary>
    /// <param name="strips">The line strips and draw-in mask, already rendered.</param>
    /// <param name="scrim">The scrim image, already rendered.</param>
    /// <param name="logoInput">The input arguments that read the channel logo (see <see cref="IntroService.LogoInput"/>), or <c>null</c> without one.</param>
    /// <param name="captionFont">The font "Up Next" is set in.</param>
    /// <param name="captionFile">A text file holding "Up Next".</param>
    /// <param name="scale">The scale from the 720-line design to this frame.</param>
    /// <param name="output">The video to write.</param>
    /// <returns>The arguments.</returns>
    /// <param name="tone">The tone the card plays.</param>
    public static List<string> BuildLayerArguments(LineStrips strips, string scrim, (List<string> Args, bool Still)? logoInput, string captionFont, string captionFile, double scale, string output, CardTone tone = CardTone.Chord)
    {
        ArgumentNullException.ThrowIfNull(strips);
        return Layer(strips, null, 0, strips.Width, scrim, logoInput, captionFont, captionFile, scale, output, tone, details: true);
    }

    /// <summary>
    /// Renders a channel's layer over a placeholder style's scene in place of the backdrop and lines: the scene, the
    /// scrim, the header fading in, and the chord.
    /// </summary>
    /// <param name="scene">The style's scene with nothing drawn on it, already rendered (see <see cref="PlaceholderArguments.BuildBackgroundArguments"/>).</param>
    /// <param name="dim">How much of a black wash covers the scene, from 0 to 1, so the card reads over a busy one.</param>
    /// <param name="width">The frame width.</param>
    /// <param name="scrim">The scrim image, already rendered.</param>
    /// <param name="logoInput">The input arguments that read the channel logo (see <see cref="IntroService.LogoInput"/>), or <c>null</c> without one.</param>
    /// <param name="captionFont">The font "Up Next" is set in.</param>
    /// <param name="captionFile">A text file holding "Up Next".</param>
    /// <param name="scale">The scale from the 720-line design to this frame.</param>
    /// <param name="output">The video to write.</param>
    /// <returns>The arguments.</returns>
    /// <param name="tone">The tone the card plays.</param>
    /// <param name="details">Whether the scrim and header are drawn; without them the layer is the scene alone.</param>
    public static List<string> BuildLayerArguments(string scene, double dim, int width, string scrim, (List<string> Args, bool Still)? logoInput, string captionFont, string captionFile, double scale, string output, CardTone tone = CardTone.Chord, bool details = true)
    {
        ArgumentException.ThrowIfNullOrEmpty(scene);
        return Layer(null, scene, Math.Clamp(dim, 0, 1), width, scrim, logoInput, captionFont, captionFile, scale, output, tone, details);
    }

    /// <summary>
    /// How much of a black wash a break card puts over a style: a lot over the busy ones (static, colour bars, and
    /// a custom picture, which could be anything) and a little over the rest, so the card always reads.
    /// </summary>
    /// <param name="style">The style.</param>
    /// <returns>The wash, from 0 to 1.</returns>
    public static double DimFor(PlaceholderStyle style)
        => style is PlaceholderStyle.Static or PlaceholderStyle.Error or PlaceholderStyle.Custom ? 0.6 : 0.15;

    private static List<string> Layer(LineStrips? strips, string? scene, double dim, int width, string scrim, (List<string> Args, bool Still)? logoInput, string captionFont, string captionFile, double scale, string output, CardTone tone, bool details)
    {
        var seconds = F(Seconds);

        // Every still image (the strips, the mask, the scrim, a still logo) is read once and held for the clip.
        var args = new List<string> { "-hide_banner", "-loglevel", "error", "-y" };
        var held = new StringBuilder();
        var next = 0;
        string Still(string path, string label)
        {
            args.AddRange(["-i", path]);
            held.Append(IntroService.Held(next++, label, Seconds));
            return "[" + label + "]";
        }

        string background;
        if (strips is not null)
        {
            args.AddRange(["-f", "lavfi", "-i", IntroService.BackdropSource(strips.Width, strips.Height, Seconds)]);
            var backdrop = "[" + I(next++) + ":v]";
            var stripInputs = new string[strips.Strips.Length];
            for (var i = 0; i < strips.Strips.Length; i++)
            {
                stripInputs[i] = Still(strips.Strips[i], "strip" + I(i));
            }

            var mask = Still(strips.Mask, "mask");
            background = IntroService.LinesFilter(strips, backdrop, stripInputs, mask, lineOpacity: 0.6, output: "lines");
        }
        else
        {
            // The scene is already the clip's length and frame size; it is read into RGB to composite on.
            args.AddRange(["-i", scene!]);
            background = "[" + I(next++) + ":v]" + FromBt709 + ",format=rgba,drawbox=x=0:y=0:w=iw:h=ih:t=fill:color=black@" + F(dim) + "[lines];";
        }

        var scrimPad = details ? Still(scrim, "scrimimg") : null;
        string? logoPad = null;
        if (details && logoInput is { } logoRead)
        {
            args.AddRange(logoRead.Args);
            if (logoRead.Still)
            {
                held.Append(IntroService.Held(next++, "logoimg", Seconds));
                logoPad = "[logoimg]";
            }
            else
            {
                logoPad = "[" + I(next++) + ":v]";
            }
        }

        args.AddRange(["-f", "lavfi", "-i", ToneSource(tone, Seconds)]);
        var audio = next++;

        var filter = new StringBuilder(held.ToString()).Append(background);
        if (scrimPad is null)
        {
            // No details: the scene alone, as it is.
            filter.Append("[lines]null[top];");
            return Finish(filter, args, audio, tone, seconds, output);
        }

        filter.Append(scrimPad).Append("format=rgba[scrim];[lines][scrim]overlay=format=auto[bg];");

        // The header (see BumperLayout.Header): the logo in its frame, then "Up Next" to its right, centred on it.
        var header = BumperLayout.Header(scale);
        var margin = header.Margin;
        var captionSize = header.CaptionSize;
        var caption = "drawtext=fontfile=" + StreamArguments.QuoteFilterValue(captionFont) + ":textfile=" + StreamArguments.QuoteFilterValue(captionFile)
            + ":expansion=none:fontcolor=0xFFFFFF@0.9:fontsize=" + I(captionSize);
        if (logoPad is not null)
        {
            var logoHeight = header.LogoHeight;
            var gutter = header.Gutter;
            var border = header.Border;
            var budget = width / 2;
            filter.Append(logoPad).Append("format=rgba,scale=-2:").Append(I(logoHeight)).Append(":flags=lanczos,")
                .Append("pad=iw+").Append(I(2 * gutter)).Append(":ih+").Append(I(2 * gutter)).Append(':').Append(I(gutter)).Append(':').Append(I(gutter)).Append(":color=#00000000,")
                .Append("pad=iw+").Append(I(2 * border)).Append(":ih+").Append(I(2 * border)).Append(':').Append(I(border)).Append(':').Append(I(border)).Append(":color=white@").Append(F(FrameOpacity)).Append(',')
                .Append("pad=iw+").Append(I(budget)).Append(":ih:0:0:color=#00000000,")
                .Append(caption).Append(":x=w-").Append(I(budget)).Append('+').Append(I(header.CaptionGap)).Append(":y=(h-th)/2,")
                .Append("fade=t=in:st=").Append(F(HeaderAt)).Append(":d=").Append(F(HeaderFade)).Append(":alpha=1[header];")
                .Append("[bg][header]overlay=x=").Append(I(margin)).Append(":y=").Append(I(margin)).Append(":format=auto[top];");
        }
        else
        {
            // No logo: "Up Next" alone, on the line it would share with the logo's frame.
            var frameHeight = header.FrameHeight;
            filter.Append("[bg]").Append(caption).Append(":x=").Append(I(margin)).Append(":y=").Append(I(margin)).Append("+(").Append(I(frameHeight)).Append("-th)/2")
                .Append(":alpha='clip((t-").Append(F(HeaderAt)).Append(")/").Append(F(HeaderFade)).Append(",0,1)'[top];");
        }

        return Finish(filter, args, audio, tone, seconds, output);
    }

    // The layer's last steps: grain, the output colours, the tone, and the file.
    private static List<string> Finish(StringBuilder filter, List<string> args, int audio, CardTone tone, string seconds, string output)
    {
        // A whisper of temporal noise keeps the encoder from banding the dark gradient, as on the card.
        filter.Append("[top]noise=alls=3:allf=t+u,").Append(ToBt709).Append("[v];");
        filter.Append('[').Append(I(audio)).Append(":a]").Append(ToneFilter(tone)).Append("[a]");

        args.AddRange(["-filter_complex", filter.ToString(), "-map", "[v]", "-map", "[a]", "-t", seconds]);
        args.AddRange(Intermediate(output));
        return args;
    }

    /// <summary>
    /// The single-frame pass that draws an item's static shapes: the artwork's rounded mask and its soft shadow,
    /// the season and episode tag's pill, and the rating badge's fill and border. Each is drawn antialiased by its
    /// own pixel equation, once, so the composite pass only overlays images.
    /// </summary>
    /// <param name="layout">The item's layout.</param>
    /// <param name="files">Where each shape is written.</param>
    /// <returns>The arguments, or <c>null</c> when the item needs no shapes (no artwork, tag or badge).</returns>
    public static List<string>? BuildShapeArguments(BumperLayout layout, BumperShapeFiles files)
    {
        ArgumentNullException.ThrowIfNull(layout);
        ArgumentNullException.ThrowIfNull(files);
        var outputs = new List<(string Source, string File)>();
        if (layout.Art is { } art)
        {
            outputs.Add((Rounded(art.Width, art.Height, layout.ArtRadius, "255", "255", "255", "255", gray: true), files.ArtMask));
            outputs.Add((Ring(art.Width, art.Height, layout.ArtRadius, layout.ArtBorder, FrameOpacity), files.ArtRing));
            var (shadowSource, _) = Shadow(art, layout);
            outputs.Add((shadowSource, files.Shadow));
        }

        if (layout.Rows.FirstOrDefaultPill() is { } pill)
        {
            outputs.Add((Rounded(pill.Width, pill.Height, layout.PillRadius, "79", "216", "255", F(255 * 0.16), gray: false), files.Pill));
        }

        if (layout.Badge is { } badge)
        {
            outputs.Add((Rounded(badge.Width, badge.Height, layout.BadgeRadius, "0", "0", "0", F(255 * 0.4), gray: false), files.BadgeFill));
            outputs.Add((Ring(badge.Width, badge.Height, layout.BadgeRadius, layout.BadgeBorder, 1), files.BadgeRing));
        }

        if (outputs.Count == 0)
        {
            return null;
        }

        var args = new List<string> { "-hide_banner", "-loglevel", "error", "-y" };
        foreach (var (source, _) in outputs)
        {
            args.AddRange(["-f", "lavfi", "-i", source]);
        }

        for (var i = 0; i < outputs.Count; i++)
        {
            args.AddRange(["-map", I(i), "-frames:v", "1", outputs[i].File]);
        }

        return args;
    }

    /// <summary>
    /// Composites an item's bumper over its channel's layer: the artwork (held still, with rounded corners
    /// and a soft shadow) fading in, each row of the info column sliding in from the left in turn, the rating
    /// badge fading in, the countdown and the progress bar along the bottom, and the whole scene fading up from
    /// black and back down at the end. The layer's chord is carried over as is.
    /// </summary>
    /// <param name="layout">The item's layout.</param>
    /// <param name="layer">The channel's layer video.</param>
    /// <param name="artInput">The input that reads the artwork image and whether it is still (see <see cref="IntroService.LogoInput"/>), or <c>null</c> when <paramref name="layout"/> has none.</param>
    /// <param name="files">The item's shape images (from <see cref="BuildShapeArguments"/>).</param>
    /// <param name="textFile">Writes a piece of text to a file and returns its path (drawtext reads text from files, so no title ever needs escaping).</param>
    /// <param name="output">The video to write.</param>
    /// <returns>The arguments.</returns>
    public static List<string> BuildItemArguments(BumperLayout layout, string layer, (List<string> Args, bool Still)? artInput, BumperShapeFiles files, Func<string, string> textFile, string output)
    {
        ArgumentNullException.ThrowIfNull(layout);
        ArgumentNullException.ThrowIfNull(files);
        ArgumentNullException.ThrowIfNull(textFile);
        var seconds = F(Seconds);
        // The shape images and a still artwork are read once and held for the clip.
        var args = new List<string> { "-hide_banner", "-loglevel", "error", "-y", "-i", layer };
        var next = 1;
        var filter = new StringBuilder();
        string Image(string path, string label)
        {
            args.AddRange(["-i", path]);
            filter.Append(IntroService.Held(next++, label, Seconds));
            return "[" + label + "]";
        }

        filter.Append("[0:v]").Append(FromBt709).Append("[s0];");
        var stage = 0;
        string Stage() => "[s" + I(stage) + "]";
        void Overlay(string layerLabel, string x, string y)
        {
            filter.Append(Stage()).Append(layerLabel).Append("overlay=x=").Append(x).Append(":y=").Append(y).Append(":format=rgb");
            stage++;
            filter.Append(Stage()).Append(';');
        }

        void Draw(PlacedText text, string x, string? alpha, bool expand = false)
        {
            filter.Append(Stage()).Append("drawtext=fontfile=").Append(StreamArguments.QuoteFilterValue(text.FontPath))
                .Append(":textfile=").Append(StreamArguments.QuoteFilterValue(textFile(text.Text)))
                .Append(":expansion=").Append(expand ? "normal" : "none")
                .Append(":fontsize=").Append(I(text.Size)).Append(":fontcolor=").Append(text.Color)
                .Append(":x=").Append(x).Append(":y=").Append(I(text.Baseline)).Append("-ascent");
            if (alpha is not null)
            {
                filter.Append(":alpha=").Append(alpha);
            }

            stage++;
            filter.Append(Stage()).Append(';');
        }

        if (layout.Art is { } art && artInput is not null)
        {
            var (_, shadowAt) = Shadow(art, layout);
            var shadow = Image(files.Shadow, "shadowimg");
            filter.Append(shadow).Append("format=rgba,").Append(FadeIn(ArtAt, ArtFade)).Append("[shadow];");
            Overlay("[shadow]", I(shadowAt.X), I(shadowAt.Y));

            // The artwork is read with its image format named (never one ffmpeg picks from the file's content); a still
            // one is held like the shapes, an animated one plays.
            args.AddRange(artInput.Value.Args);
            string picture;
            if (artInput.Value.Still)
            {
                filter.Append(IntroService.Held(next++, "artimg", Seconds));
                picture = "[artimg]";
            }
            else
            {
                picture = "[" + I(next++) + ":v]";
            }

            var mask = Image(files.ArtMask, "artmaskimg");
            // Cover-fit to the frame and held still.
            filter.Append(picture).Append("scale=").Append(I(art.Width)).Append(':').Append(I(art.Height)).Append(":force_original_aspect_ratio=increase:flags=lanczos,crop=").Append(I(art.Width)).Append(':').Append(I(art.Height))
                .Append(",format=rgba[art0];")
                .Append(mask).Append("format=gray[artmask];[art0][artmask]alphamerge,").Append(FadeIn(ArtAt, ArtFade)).Append("[art];");
            Overlay("[art]", I(art.X), I(art.Y));

            // The thin border the logo's frame has, around the artwork's rounded edge.
            filter.Append(Image(files.ArtRing, "artringimg")).Append("format=rgba,").Append(FadeIn(ArtAt, ArtFade)).Append("[artring];");
            Overlay("[artring]", I(art.X), I(art.Y));
        }

        var pillDone = false;
        // The Then line is not rendered into the card: it names what airs after the card's item, which a schedule
        // rebuild can change, so it is drawn on when the card plays (see ThenOverlay). The card keeps its room.
        foreach (var row in layout.Rows.Where(r => r.Slides))
        {
            var slide = SlideX(layout.Slide, row.Delay);
            var alpha = "'clip((t-" + F(row.Delay) + ")/" + F(HeaderFade) + ",0,1)'";

            if (row.Pill is { } pill && !pillDone)
            {
                var pillInput = Image(files.Pill, "pillimg");
                filter.Append(pillInput).Append("format=rgba,").Append(FadeIn(row.Delay, HeaderFade)).Append("[pill];");
                Overlay("[pill]", "'" + I(pill.X) + slide + "'", I(pill.Y));
                pillDone = true;
            }

            foreach (var text in row.Texts)
            {
                Draw(text, "'" + I(text.X) + slide + "'", alpha);
            }
        }

        if (layout.Badge is { } badge && layout.BadgeText is { } badgeText)
        {
            var fill = Image(files.BadgeFill, "badgefillimg");
            var ring = Image(files.BadgeRing, "badgeringimg");
            filter.Append(fill).Append("format=rgba,").Append(FadeIn(HeaderAt, HeaderFade)).Append("[badgefill];");
            filter.Append(ring).Append("format=rgba,").Append(FadeIn(HeaderAt, HeaderFade)).Append("[badgering];");
            Overlay("[badgefill]", I(badge.X), I(badge.Y));
            Overlay("[badgering]", I(badge.X), I(badge.Y));
            Draw(badgeText, I(badgeText.X), "'clip((t-" + F(HeaderAt) + ")/" + F(HeaderFade) + ",0,1)'");
        }

        // The countdown counts the whole seconds left to the item, never showing zero; the number is drawn
        // right-aligned so the label beside it stays put.
        Draw(layout.CountdownLabel, I(layout.CountdownLabel.X), null);
        Draw(CountdownNumber(layout.CountdownNumber, Seconds), I(layout.CountdownNumber.X) + "-tw", null, expand: true);

        // The progress bar slides across the bottom edge over the whole clip.
        filter.Append(BarSource(layout.Width, layout.BarHeight, Seconds)).Append("[bar];");
        Overlay("[bar]", BarX(Seconds), I(layout.Height - layout.BarHeight));

        filter.Append(Stage()).Append("fade=t=in:st=0:d=").Append(F(SceneFadeIn)).Append(",fade=t=out:st=").Append(F(Seconds - SceneFadeOut)).Append(":d=").Append(F(SceneFadeOut)).Append(',').Append(ToBt709).Append("[v]");

        args.AddRange(["-filter_complex", filter.ToString(), "-map", "[v]", "-map", "0:a", "-t", seconds]);
        args.AddRange(Intermediate(output, copyAudio: true));
        return args;
    }

    /// <summary>
    /// The card's Then line as filters drawn onto the card while it plays (ending in a comma, for
    /// <see cref="StreamArguments.Build"/>), from a layout computed with what airs after the card's item now: the
    /// hairline, when the line sits in the info column, appears as the line fades in, and the line fades in after
    /// the rest of the card and out with it.
    /// </summary>
    /// <param name="layout">The card's layout, with the Then line.</param>
    /// <param name="textFile">Writes a piece of text to a file and returns its path.</param>
    /// <returns>The filters, or <c>null</c> when the layout has no Then line.</returns>
    public static string? ThenOverlay(BumperLayout layout, Func<string, string> textFile)
    {
        ArgumentNullException.ThrowIfNull(layout);
        ArgumentNullException.ThrowIfNull(textFile);
        var row = layout.Rows.FirstOrDefault(r => !r.Slides);
        if (row is null)
        {
            return null;
        }

        var filter = new StringBuilder();
        var fadeIn = "clip((t-" + F(row.Delay) + ")/" + F(HeaderFade) + ",0,1)";
        var fadeOut = "clip((" + F(Seconds) + "-t)/" + F(SceneFadeOut) + ",0,1)";
        if (row.Divider is { } divider)
        {
            filter.Append("drawbox=x=").Append(I(divider.X)).Append(":y=").Append(I(divider.Y)).Append(":w=").Append(I(divider.Width)).Append(":h=").Append(I(divider.Height))
                .Append(":color=white@0.14:t=fill:enable='between(t,").Append(F(row.Delay)).Append(',').Append(F(Seconds - SceneFadeOut)).Append(")',");
        }

        foreach (var text in row.Texts)
        {
            filter.Append("drawtext=fontfile=").Append(StreamArguments.QuoteFilterValue(text.FontPath))
                .Append(":textfile=").Append(StreamArguments.QuoteFilterValue(textFile(text.Text)))
                .Append(":expansion=none:fontsize=").Append(I(text.Size)).Append(":fontcolor=").Append(text.Color)
                .Append(":x=").Append(I(text.X)).Append(":y=").Append(I(text.Baseline)).Append("-ascent")
                .Append(":alpha='").Append(fadeIn).Append('*').Append(fadeOut).Append("',");
        }

        return filter.ToString();
    }

    /// <summary>
    /// Renders the black filler: black picture and silence, played for whatever part of a bumper's slot has no
    /// bumper (a tune-in partway through it, or one that was not rendered in time), so the item still starts on
    /// time.
    /// </summary>
    /// <param name="width">The frame width.</param>
    /// <param name="height">The frame height.</param>
    /// <param name="seconds">The clip length (at least the bumper's).</param>
    /// <param name="output">The video to write.</param>
    /// <returns>The arguments.</returns>
    public static List<string> BuildBlackArguments(int width, int height, double seconds, string output)
    {
        var fps = Fps.ToString(CultureInfo.InvariantCulture);
        var args = new List<string>
        {
            "-hide_banner", "-loglevel", "error", "-y",
            "-f", "lavfi", "-i", "color=c=black:s=" + I(width) + "x" + I(height) + ":r=" + fps + ":d=" + F(seconds),
            "-f", "lavfi", "-i", "anullsrc=r=48000:cl=stereo",
            "-filter_complex", "[0:v]" + ToBt709 + "[v]",
            "-map", "[v]", "-map", "1:a", "-t", F(seconds),
        };
        args.AddRange(Intermediate(output));
        return args;
    }

    /// <summary>
    /// Turns a rendered card into the animated GIF its settings preview shows: lightly smoothed so the grain does not
    /// flicker, 10 frames a second, 480 pixels wide, with a palette made for the clip and looping.
    /// </summary>
    /// <param name="clip">The rendered card.</param>
    /// <param name="output">The GIF to write.</param>
    /// <returns>The arguments.</returns>
    public static List<string> BuildGifArguments(string clip, string output)
        =>
        [
            "-hide_banner", "-loglevel", "error", "-y", "-i", clip,
            "-filter_complex", "[0:v]hqdn3d=6:4:10:10,fps=10,scale=480:-2:flags=lanczos,split[a][b];[a]palettegen=max_colors=128:stats_mode=diff[p];[b][p]paletteuse=dither=none:diff_mode=rectangle",
            "-loop", "0", "-f", "gif", output,
        ];

    /// <summary>The progress bar along a card's bottom edge, as a filter source: the accent colour, as wide as the frame.</summary>
    /// <param name="width">The frame width.</param>
    /// <param name="barHeight">The bar's height (see <see cref="BumperLayout.BarHeightFor"/>).</param>
    /// <param name="seconds">How long the card runs.</param>
    /// <returns>The source, without an output pad.</returns>
    internal static string BarSource(int width, int barHeight, double seconds)
        => "color=c=0x" + BumperLayout.Accent + ":s=" + I(width) + "x" + I(barHeight) + ":r=" + I(Fps) + ":d=" + F(seconds) + ",format=rgba";

    /// <summary>The bar's x position over time: it slides in from the left and fills the edge as the card ends.</summary>
    /// <param name="seconds">How long the card runs.</param>
    /// <returns>The overlay's x expression.</returns>
    internal static string BarX(double seconds) => "'-W+W*clip(t/" + F(seconds) + ",0,1)'";

    /// <summary>The countdown number as a drawtext expansion: the whole seconds left of a clip, never zero.</summary>
    /// <param name="number">The number's placement.</param>
    /// <param name="seconds">The clip's length.</param>
    /// <returns>The number with its text replaced by the expansion.</returns>
    internal static PlacedText CountdownNumber(PlacedText number, double seconds)
        => number with { Text = "%{eif:max(1,ceil(" + F(seconds) + "-t)):d}" };

    // Converts the RGB composite to the channel's tagged bt709 limited-range 4:2:0 picture.
    private static string ToBt709 => "scale=out_color_matrix=bt709:out_range=tv,format=yuv420p";

    // Reads a bt709 limited-range picture into RGB for compositing.
    internal static string FromBt709 => "scale=in_color_matrix=bt709:in_range=tv,format=gbrp";

    // The intermediate's encode: near-lossless x264 the stream re-encodes later, keyframes every second, tagged bt709.
    private static List<string> Intermediate(string output, bool copyAudio = false)
    {
        var args = new List<string>
        {
            "-c:v", "libx264", "-preset", "veryfast", "-crf", "16", "-pix_fmt", "yuv420p", "-g", Fps.ToString(CultureInfo.InvariantCulture),
            "-colorspace", "bt709", "-color_primaries", "bt709", "-color_trc", "bt709", "-color_range", "tv",
        };
        args.AddRange(copyAudio ? ["-c:a", "copy"] : ["-c:a", "aac", "-b:a", "160k", "-ar", "48000", "-ac", "2"]);
        args.AddRange(["-movflags", "+faststart", output]);
        return args;
    }

    // An element's slide in from the left: an ease-out over one second starting at its delay, as an offset to add
    // to its resting x.
    private static string SlideX(int distance, double delay)
        => "-" + I(distance) + "*pow(1-clip((t-" + F(delay) + ")/" + F(BumperLayout.SlideSeconds) + ",0,1),3)";

    private static string FadeIn(double at, double duration)
        => "fade=t=in:st=" + F(at) + ":d=" + F(duration) + ":alpha=1";

    // A rounded rectangle filling its canvas, antialiased over one pixel, in one colour.
    private static string Rounded(int width, int height, int radius, string r, string g, string b, string alpha, bool gray)
    {
        var coverage = RoundedCoverage(radius, 0);
        var size = "s=" + I(width) + "x" + I(height);
        return gray
            ? "color=c=black:" + size + ":r=1:d=1,format=gray,geq=lum='255*" + coverage + "'"
            : "color=c=black:" + size + ":r=1:d=1,format=rgba,geq=r='" + r + "':g='" + g + "':b='" + b + "':a='" + alpha + "*" + coverage + "'";
    }

    // A rounded rectangle's border of the given width, white at the given opacity, antialiased.
    private static string Ring(int width, int height, int radius, int border, double opacity)
    {
        var outer = RoundedCoverage(radius, 0);
        var inner = RoundedCoverage(Math.Max(0, radius - border), border);
        return "color=c=black:s=" + I(width) + "x" + I(height) + ":r=1:d=1,format=rgba,geq=r='255':g='255':b='255':a='" + F(255 * opacity) + "*clip(" + outer + "-" + inner + ",0,1)'";
    }

    // Coverage (0..1) of a pixel by a rounded rectangle inset by the given amount from the canvas edges.
    private static string RoundedCoverage(int radius, int inset)
    {
        var r = I(Math.Max(0, radius));
        var dx = "max(abs(X+0.5-W/2)-(W/2-" + I(inset) + "-" + r + "),0)";
        var dy = "max(abs(Y+0.5-H/2)-(H/2-" + I(inset) + "-" + r + "),0)";
        var edgeX = "(W/2-" + I(inset) + "-abs(X+0.5-W/2)+0.5)";
        var edgeY = "(H/2-" + I(inset) + "-abs(Y+0.5-H/2)+0.5)";
        return "clip(min(" + r + "-hypot(" + dx + "," + dy + ")+0.5,min(" + edgeX + "," + edgeY + ")),0,1)";
    }

    // The artwork's soft shadow: a dark rounded box below the frame, blurred, on a canvas big enough to hold the
    // blur. Returns the source and where its canvas goes.
    private static (string Source, (int X, int Y) At) Shadow(PixelBox art, BumperLayout layout)
    {
        var sigma = Math.Max(2, (int)Math.Round(28 * layout.Scale));
        var margin = 3 * sigma;
        var drop = (int)Math.Round(24 * layout.Scale);
        var width = art.Width + (2 * margin);
        var height = art.Height + (2 * margin);
        var r = I(layout.ArtRadius);
        var dx = "max(abs(X+0.5-W/2)-(" + I(art.Width) + "/2-" + r + "),0)";
        var dy = "max(abs(Y+0.5-H/2)-(" + I(art.Height) + "/2-" + r + "),0)";
        var inside = "clip(" + r + "-hypot(" + dx + "," + dy + ")+0.5,0,1)";
        var source = "color=c=black:s=" + I(width) + "x" + I(height) + ":r=1:d=1,format=rgba,geq=r='0':g='0':b='0':a='255*0.6*" + inside + "',format=gbrap,gblur=sigma=" + I(sigma) + ",format=rgba";
        return (source, (art.X - margin, art.Y - margin + drop));
    }

    private static PixelBox? FirstOrDefaultPill(this IReadOnlyList<PlacedRow> rows)
    {
        foreach (var row in rows)
        {
            if (row.Pill is { } pill)
            {
                return pill;
            }
        }

        return null;
    }

    private static double SumGains()
    {
        double sum = 0;
        foreach (var (_, gain) in ChordNotes)
        {
            sum += gain;
        }

        return sum;
    }

    private static string I(int value) => value.ToString(CultureInfo.InvariantCulture);

    private static string F(double value) => value.ToString("0.####", CultureInfo.InvariantCulture);
}

/// <summary>Where an item's static shape images are written during a render.</summary>
/// <param name="ArtMask">The artwork's rounded mask.</param>
/// <param name="ArtRing">The artwork's border.</param>
/// <param name="Shadow">The artwork's shadow.</param>
/// <param name="Pill">The season and episode tag's pill.</param>
/// <param name="BadgeFill">The rating badge's fill.</param>
/// <param name="BadgeRing">The rating badge's border.</param>
internal sealed record BumperShapeFiles(string ArtMask, string ArtRing, string Shadow, string Pill, string BadgeFill, string BadgeRing)
{
    /// <summary>The shape files for a render, named under a per-render path prefix.</summary>
    /// <param name="prefix">The path prefix.</param>
    /// <returns>The files.</returns>
    public static BumperShapeFiles Under(string prefix)
        => new(prefix + ".artmask.png", prefix + ".artring.png", prefix + ".shadow.png", prefix + ".pill.png", prefix + ".badgefill.png", prefix + ".badgering.png");
}
