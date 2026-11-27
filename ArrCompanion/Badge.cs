using SkiaSharp;
using System;
using System.IO;
using System.Linq;

namespace ArrCompanion
{
    /// <summary>
    /// The Wanted poster: the title's TMDb poster with a band across the bottom, "WANTED" in amber, or
    /// "REQUESTED" in green once a user asked for it. Drawn with Emby's own SkiaSharp and the plugin's
    /// font (Bebas Neue, OFL), so it looks the same on every server. A title without a poster gets a
    /// plain dark one with its name.
    /// </summary>
    internal static class Badge
    {
        private static SKTypeface? _font;

        private static SKTypeface Font()
        {
            if (_font != null) return _font;
            try
            {
                var asm = typeof(Badge).Assembly;
                var name = asm.GetManifestResourceNames().FirstOrDefault(r => r.EndsWith("BebasNeue.ttf"));
                using (var s = name != null ? asm.GetManifestResourceStream(name) : null)
                    if (s != null)
                    {
                        using (var ms = new MemoryStream()) { s.CopyTo(ms); _font = SKTypeface.FromData(SKData.CreateCopy(ms.ToArray())); }
                    }
            }
            catch (Exception ex) { Log.Debug("Badge font: " + ex.Message); }
            return _font ??= SKTypeface.FromFamilyName("Arial", SKFontStyle.Bold) ?? SKTypeface.Default;
        }

        internal static byte[]? Draw(byte[]? poster, string title, bool requested)
        {
            try
            {
                using (var src = poster != null ? SKBitmap.Decode(poster) : null)
                {
                    int w = src?.Width ?? 500, h = src?.Height ?? 750;
                    using (var surface = SKSurface.Create(new SKImageInfo(w, h, SKColorType.Rgba8888, SKAlphaType.Premul)))
                    {
                        var c = surface.Canvas;
                        if (src != null) c.DrawBitmap(src, new SKRect(0, 0, w, h));
                        else Plain(c, w, h, title);

                        float band = h * 0.095f;
                        var rect = new SKRect(0, h - band, w, h);
                        using (var shade = new SKPaint { IsAntialias = true })
                        {
                            // A soft shadow above the band, so it reads on a light poster.
                            shade.Shader = SKShader.CreateLinearGradient(new SKPoint(0, h - band * 1.8f), new SKPoint(0, h - band),
                                new[] { SKColors.Transparent, new SKColor(0, 0, 0, 120) }, null, SKShaderTileMode.Clamp);
                            c.DrawRect(new SKRect(0, h - band * 1.8f, w, h - band), shade);
                        }
                        using (var fill = new SKPaint { IsAntialias = true, Color = requested ? new SKColor(0x2E, 0x7D, 0x32) : new SKColor(0xF2, 0xA9, 0x00) })
                            c.DrawRect(rect, fill);
                        using (var text = new SKPaint
                        {
                            IsAntialias = true, Typeface = Font(), TextSize = band * 0.78f, TextAlign = SKTextAlign.Center,
                            Color = requested ? SKColors.White : new SKColor(0x1B, 0x1B, 0x1B)
                        })
                        {
                            var label = requested ? "REQUESTED" : "WANTED";
                            text.TextScaleX = 1f;
                            // A little letter spacing: Bebas Neue is narrow. Drawn letter by letter from the left.
                            float gap = text.TextSize * 0.12f;
                            var widths = label.Select(ch => text.MeasureText(ch.ToString())).ToList();
                            float x = (w - (widths.Sum() + gap * (label.Length - 1))) / 2f;
                            var fm = text.FontMetrics;
                            float y = rect.MidY - (fm.Ascent + fm.Descent) / 2f;
                            text.TextAlign = SKTextAlign.Left;
                            for (int n = 0; n < label.Length; n++) { c.DrawText(label[n].ToString(), x, y, text); x += widths[n] + gap; }
                        }
                        using (var img = surface.Snapshot())
                        using (var data = img.Encode(SKEncodedImageFormat.Jpeg, 90))
                            return data.ToArray();
                    }
                }
            }
            catch (Exception ex)
            {
                Log.Warn("The Wanted badge could not be drawn: " + ex.Message);
                return null;
            }
        }

        /// <summary>The placeholder clip's picture (1280×720 PNG): what Play shows for a Wanted title.</summary>
        internal static byte[]? Card(bool requested)
        {
            try
            {
                const int w = 1280, h = 720;
                using (var surface = SKSurface.Create(new SKImageInfo(w, h, SKColorType.Rgba8888, SKAlphaType.Premul)))
                {
                    var c = surface.Canvas;
                    using (var bg = new SKPaint())
                    {
                        bg.Shader = SKShader.CreateLinearGradient(new SKPoint(0, 0), new SKPoint(0, h),
                            new[] { new SKColor(0x22, 0x26, 0x2E), new SKColor(0x0E, 0x10, 0x14) }, null, SKShaderTileMode.Clamp);
                        c.DrawRect(new SKRect(0, 0, w, h), bg);
                    }
                    var accent = requested ? new SKColor(0x4C, 0xAF, 0x50) : new SKColor(0xF2, 0xA9, 0x00);
                    using (var bar = new SKPaint { Color = accent }) c.DrawRect(new SKRect(w * 0.42f, h * 0.30f, w * 0.58f, h * 0.30f + 8), bar);
                    using (var big = new SKPaint { IsAntialias = true, Typeface = Font(), TextSize = 96, Color = SKColors.White, TextAlign = SKTextAlign.Center })
                        c.DrawText(requested ? "REQUESTED" : "NOT IN THE LIBRARY YET", w / 2f, h * 0.50f, big);
                    using (var small = new SKPaint { IsAntialias = true, Typeface = Font(), TextSize = 52, Color = accent, TextAlign = SKTextAlign.Center })
                        c.DrawText(requested ? "IT WILL BE HERE WHEN IT HAS BEEN DOWNLOADED" : "ADD IT TO YOUR FAVOURITES TO REQUEST IT", w / 2f, h * 0.64f, small);
                    using (var img = surface.Snapshot())
                    using (var data = img.Encode(SKEncodedImageFormat.Png, 100))
                        return data.ToArray();
                }
            }
            catch (Exception ex)
            {
                Log.Warn("The Wanted clip picture could not be drawn: " + ex.Message);
                return null;
            }
        }

        private static void Plain(SKCanvas c, int w, int h, string title)
        {
            using (var bg = new SKPaint())
            {
                bg.Shader = SKShader.CreateLinearGradient(new SKPoint(0, 0), new SKPoint(0, h),
                    new[] { new SKColor(0x2B, 0x30, 0x3A), new SKColor(0x12, 0x14, 0x18) }, null, SKShaderTileMode.Clamp);
                c.DrawRect(new SKRect(0, 0, w, h), bg);
            }
            using (var p = new SKPaint { IsAntialias = true, Typeface = Font(), TextSize = w * 0.12f, Color = SKColors.White, TextAlign = SKTextAlign.Center })
            {
                // Words wrapped to the width, centred a little above the middle.
                var lines = new System.Collections.Generic.List<string>();
                var line = "";
                foreach (var word in (title ?? "").ToUpperInvariant().Split(' '))
                {
                    var next = line.Length == 0 ? word : line + " " + word;
                    if (p.MeasureText(next) > w * 0.84f && line.Length > 0) { lines.Add(line); line = word; }
                    else line = next;
                }
                if (line.Length > 0) lines.Add(line);
                float lh = p.TextSize * 1.05f, y = h * 0.42f - (lines.Count - 1) * lh / 2f;
                foreach (var l in lines) { c.DrawText(l, w / 2f, y, p); y += lh; }
            }
        }
    }
}
