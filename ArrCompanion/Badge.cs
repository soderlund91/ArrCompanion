using SkiaSharp;
using System;
using System.IO;
using System.Linq;

namespace ArrCompanion
{
    /// <summary>
    /// The Wanted poster: the title's TMDb poster with a band across the bottom, the Wanted words in amber, or
    /// the Requested words in green once a user asked for it. Drawn with Emby's own SkiaSharp and the plugin's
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

        internal static byte[]? Draw(byte[]? poster, string title, bool requested, string label)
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
                            IsAntialias = true, Typeface = Font(), TextSize = band * 0.78f,
                            Color = requested ? SKColors.White : new SKColor(0x1B, 0x1B, 0x1B)
                        })
                        {
                            // A little letter spacing: Bebas Neue is narrow. Smaller when the words are wider than the band.
                            var fm = text.FontMetrics;
                            float y = rect.MidY - (fm.Ascent + fm.Descent) / 2f;
                            DrawLine(c, label, w / 2f, y, text, 0.12f, w * 0.92f);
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
        /// <summary>The placeholder clip's picture (1280×720 PNG): what Play shows for a Wanted title.</summary>
        internal static byte[]? Card(bool requested, string line1, string line2)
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
                    using (var big = new SKPaint { IsAntialias = true, Typeface = Font(), TextSize = 96, Color = SKColors.White })
                        DrawLine(c, line1, w / 2f, h * 0.50f, big, 0f, w * 0.9f);
                    using (var small = new SKPaint { IsAntialias = true, Typeface = Font(), TextSize = 52, Color = accent })
                        DrawLine(c, line2, w / 2f, h * 0.64f, small, 0f, w * 0.9f);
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

        /// <summary>
        /// One line centred on x, letter by letter: a letter the plugin's font lacks (an accent it has not,
        /// a non-Latin script) comes from a system font that has it. Made smaller to fit maxWidth.
        /// </summary>
        private static void DrawLine(SKCanvas c, string text, float centreX, float y, SKPaint paint, float spacing, float maxWidth)
        {
            if (string.IsNullOrEmpty(text)) return;
            var own = paint.Typeface ?? Font();
            var parts = new System.Collections.Generic.List<(string Text, SKTypeface Face)>();
            for (int i = 0; i < text.Length; i += char.IsSurrogatePair(text, i) ? 2 : 1)
            {
                int cp = char.ConvertToUtf32(text, i);
                var s = char.ConvertFromUtf32(cp);
                parts.Add((s, cp == ' ' || own.ContainsGlyph(cp) ? own : Fallback(cp) ?? own));
            }
            float size = paint.TextSize;
            float Width(float sz)
            {
                float total = 0;
                foreach (var p in parts) { paint.Typeface = p.Face; paint.TextSize = sz; total += paint.MeasureText(p.Text); }
                return total + sz * spacing * (parts.Count - 1);
            }
            var width = Width(size);
            if (width > maxWidth) { size *= maxWidth / width; width = Width(size); }
            paint.TextSize = size;
            paint.TextAlign = SKTextAlign.Left;
            float x = centreX - width / 2f;
            foreach (var p in parts)
            {
                paint.Typeface = p.Face;
                c.DrawText(p.Text, x, y, paint);
                x += paint.MeasureText(p.Text) + size * spacing;
            }
            paint.Typeface = own;
        }

        private static readonly System.Collections.Generic.Dictionary<int, SKTypeface?> Fallbacks = new System.Collections.Generic.Dictionary<int, SKTypeface?>();

        private static SKTypeface? Fallback(int codepoint)
        {
            lock (Fallbacks)
            {
                if (Fallbacks.TryGetValue(codepoint, out var f)) return f;
                try { f = SKFontManager.Default.MatchCharacter("Arial", SKFontStyleWeight.Bold, SKFontStyleWidth.Normal, SKFontStyleSlant.Upright, null, codepoint); }
                catch (Exception ex) { Log.Debug("Badge fallback font: " + ex.Message); f = null; }
                return Fallbacks[codepoint] = f;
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
                foreach (var l in lines) { DrawLine(c, l, w / 2f, y, p, 0f, w * 0.92f); y += lh; }
            }
        }
    }
}
