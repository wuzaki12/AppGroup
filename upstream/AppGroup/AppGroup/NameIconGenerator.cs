using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Globalization;
using System.IO;
using System.Text;

namespace AppGroup {
    // Default group icon: the group name, centered on a solid-color rounded tile.
    // Pure System.Drawing so it can also be used by CLI creation and standalone tests.
    public static class NameIconGenerator {
        public const string FileSuffix = "_name";

        private const int IconSize = 256;
        private const float TileRadius = 44f;
        private const float MaxTextWidth = 204f;
        private const float MaxTextHeight = 196f;
        private const int MaxDisplayElements = 24;
        private const float MaxSingleLineFont = 140f;
        private const float SingleLinePreferredMin = 56f;
        private const float MaxMultiLineFont = 78f;
        private const float MinMultiLineFont = 24f;

        // Solid, saturated backgrounds; white bold text stays readable on each.
        private static readonly Color[] Palette = {
            Color.FromArgb(37, 99, 235),    // blue
            Color.FromArgb(4, 120, 87),     // emerald
            Color.FromArgb(124, 58, 237),   // violet
            Color.FromArgb(219, 39, 119),   // pink
            Color.FromArgb(180, 83, 9),     // amber
            Color.FromArgb(79, 70, 229),    // indigo
            Color.FromArgb(3, 105, 161),    // sky
            Color.FromArgb(220, 38, 38),    // red
            Color.FromArgb(192, 38, 211),   // fuchsia
            Color.FromArgb(71, 85, 105),    // slate
            Color.FromArgb(194, 65, 12),    // orange
            Color.FromArgb(15, 118, 110),   // teal
        };

        public static byte[]? GeneratePng(string? groupName) {
            string name = NormalizeName(groupName);
            if (name.Length == 0) return null;

            try {
                using var bitmap = new Bitmap(IconSize, IconSize, PixelFormat.Format32bppArgb);
                using (var graphics = Graphics.FromImage(bitmap)) {
                    graphics.Clear(Color.Transparent);
                    graphics.SmoothingMode = SmoothingMode.AntiAlias;
                    graphics.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    graphics.PixelOffsetMode = PixelOffsetMode.HighQuality;
                    graphics.CompositingQuality = CompositingQuality.HighQuality;
                    graphics.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;

                    using var tile = RoundedRect(new RectangleF(0, 0, IconSize, IconSize), TileRadius);
                    using var background = new SolidBrush(GetBackgroundColor(name));
                    graphics.FillPath(background, tile);

                    using var family = CreateFontFamily();
                    var (lines, fontSize) = LayoutText(graphics, name, family);
                    if (lines.Count > 0) {
                        using var font = new Font(family, fontSize, FontStyle.Bold, GraphicsUnit.Pixel);
                        using var textBrush = new SolidBrush(Color.White);
                        using var format = new StringFormat(StringFormat.GenericTypographic) {
                            Alignment = StringAlignment.Center,
                            LineAlignment = StringAlignment.Center,
                            Trimming = StringTrimming.None,
                            FormatFlags = StringFormatFlags.NoWrap | StringFormatFlags.NoClip
                        };

                        float gap = fontSize * 0.04f;
                        float lineHeight = font.GetHeight(graphics);
                        float totalHeight = lines.Count * lineHeight + (lines.Count - 1) * gap;
                        float y = (IconSize - totalHeight) / 2f;
                        foreach (string line in lines) {
                            graphics.DrawString(line, font, textBrush,
                                new RectangleF(8f, y, IconSize - 16f, lineHeight), format);
                            y += lineHeight + gap;
                        }
                    }
                }

                using var stream = new MemoryStream();
                bitmap.Save(stream, ImageFormat.Png);
                return stream.ToArray();
            }
            catch (Exception ex) {
                Debug.WriteLine($"Name icon generation failed: {ex.Message}");
                return null;
            }
        }

        private static Color GetBackgroundColor(string name) {
            // FNV-1a: stable across processes (string.GetHashCode is randomized per run).
            uint hash = 2166136261;
            foreach (char c in name.ToLowerInvariant()) {
                hash ^= c;
                hash *= 16777619;
            }
            return Palette[hash % (uint)Palette.Length];
        }

        private static string NormalizeName(string? groupName) {
            if (string.IsNullOrWhiteSpace(groupName)) return string.Empty;

            var builder = new StringBuilder();
            foreach (char c in groupName.Trim()) {
                if (char.IsControl(c)) {
                    if (c == '\r' || c == '\n' || c == '\t') builder.Append(' ');
                    continue;
                }
                if (char.IsWhiteSpace(c)) {
                    if (builder.Length > 0 && builder[^1] != ' ') builder.Append(' ');
                }
                else {
                    builder.Append(c);
                }
            }
            string name = builder.ToString().Trim();
            if (name.Length == 0) return string.Empty;

            // Keep a pathologically long name inside the tile with an ellipsis.
            var elements = new List<string>();
            var enumerator = StringInfo.GetTextElementEnumerator(name);
            while (enumerator.MoveNext()) elements.Add(enumerator.GetTextElement());
            if (elements.Count > MaxDisplayElements) {
                elements.RemoveRange(MaxDisplayElements - 1, elements.Count - (MaxDisplayElements - 1));
                elements[^1] = "…";
                name = string.Concat(elements);
            }
            return name;
        }

        private static (List<string> lines, float fontSize) LayoutText(Graphics graphics, string name, FontFamily family) {
            using var probe = new Font(family, 100f, FontStyle.Bold, GraphicsUnit.Pixel);
            float singleWidth = MeasureWidth(graphics, name, probe);
            float singleHeight = probe.GetHeight(graphics);
            float singleSize = Math.Min(MaxSingleLineFont,
                Math.Min(MaxTextWidth / Math.Max(singleWidth, 1f), MaxTextHeight / Math.Max(singleHeight, 1f)) * 100f);
            singleSize = MathF.Floor(singleSize);

            if (singleSize >= SingleLinePreferredMin) {
                return (new List<string> { name }, Math.Max(singleSize, 8f));
            }

            for (float size = MaxMultiLineFont; size >= MinMultiLineFont; size -= 2f) {
                using var candidateFont = new Font(family, size, FontStyle.Bold, GraphicsUnit.Pixel);
                List<string> lines = WrapText(graphics, name, candidateFont, MaxTextWidth);
                if (lines.Count < 2 || lines.Count > 3) continue;
                float gap = size * 0.04f;
                float lineHeight = candidateFont.GetHeight(graphics);
                float totalHeight = lines.Count * lineHeight + (lines.Count - 1) * gap;
                if (totalHeight > MaxTextHeight) continue;

                bool fits = true;
                foreach (string line in lines) {
                    if (MeasureWidth(graphics, line, candidateFont) > MaxTextWidth + 0.5f) { fits = false; break; }
                }
                if (fits) return (lines, size);
            }

            // Even the smallest multi-line layout did not fit: fall back to one scaled line.
            return (new List<string> { name }, Math.Max(singleSize, 8f));
        }

        private readonly struct WrapToken {
            public WrapToken(string text, bool spaceBefore) {
                Text = text;
                SpaceBefore = spaceBefore;
            }
            public string Text { get; }
            public bool SpaceBefore { get; }
        }

        private static List<string> WrapText(Graphics graphics, string text, Font font, float maxWidth) {
            var lines = new List<string>();
            var current = new StringBuilder();
            foreach (WrapToken token in Tokenize(text)) {
                string candidate = current.Length == 0
                    ? token.Text
                    : current + (token.SpaceBefore ? " " : string.Empty) + token.Text;

                if (MeasureWidth(graphics, candidate, font) <= maxWidth) {
                    current.Clear();
                    current.Append(candidate);
                    continue;
                }

                if (current.Length > 0) {
                    lines.Add(current.ToString());
                    current.Clear();
                }

                if (MeasureWidth(graphics, token.Text, font) <= maxWidth) {
                    current.Append(token.Text);
                    continue;
                }

                // A single token is wider than the line (very long word): split by text element.
                var enumerator = StringInfo.GetTextElementEnumerator(token.Text);
                bool first = true;
                while (enumerator.MoveNext()) {
                    string element = enumerator.GetTextElement();
                    string addition = current.Length == 0 ? element
                        : (first && token.SpaceBefore ? " " : string.Empty) + element;
                    if (current.Length > 0 && MeasureWidth(graphics, current + addition, font) > maxWidth) {
                        lines.Add(current.ToString());
                        current.Clear();
                        addition = element;
                    }
                    current.Append(addition);
                    first = false;
                }
            }
            if (current.Length > 0) lines.Add(current.ToString());
            return lines;
        }

        private static List<WrapToken> Tokenize(string text) {
            var tokens = new List<WrapToken>();
            var word = new StringBuilder();
            bool pendingSpace = false;
            bool wordSpace = false;

            void FlushWord() {
                if (word.Length == 0) return;
                tokens.Add(new WrapToken(word.ToString(), wordSpace && tokens.Count > 0));
                word.Clear();
            }

            var enumerator = StringInfo.GetTextElementEnumerator(text);
            while (enumerator.MoveNext()) {
                string element = enumerator.GetTextElement();
                char first = element[0];
                if (char.IsWhiteSpace(first)) {
                    FlushWord();
                    pendingSpace = true;
                    continue;
                }
                if (IsCjk(first)) {
                    FlushWord();
                    tokens.Add(new WrapToken(element, pendingSpace && tokens.Count > 0));
                    pendingSpace = false;
                    continue;
                }
                if (word.Length == 0) {
                    wordSpace = pendingSpace;
                    pendingSpace = false;
                }
                word.Append(element);
            }
            FlushWord();
            return tokens;
        }

        private static bool IsCjk(char c) =>
            (c >= 0x2E80 && c <= 0x9FFF) ||   // CJK radicals, kana, unified ideographs
            (c >= 0xAC00 && c <= 0xD7AF) ||   // Hangul
            (c >= 0xF900 && c <= 0xFAFF) ||   // compatibility ideographs
            (c >= 0xFF00 && c <= 0xFF60);     // fullwidth forms

        private static float MeasureWidth(Graphics graphics, string text, Font font) {
            using var format = new StringFormat(StringFormat.GenericTypographic) {
                FormatFlags = StringFormatFlags.NoWrap | StringFormatFlags.MeasureTrailingSpaces
            };
            return graphics.MeasureString(text, font, int.MaxValue, format).Width;
        }

        private static FontFamily CreateFontFamily() {
            foreach (string candidate in new[] { "Microsoft YaHei UI", "Microsoft YaHei", "Segoe UI", "Arial" }) {
                try {
                    var family = new FontFamily(candidate);
                    if (family.IsStyleAvailable(FontStyle.Bold)) return family;
                    family.Dispose();
                }
                catch {
                    // Try the next installed family.
                }
            }
            return new FontFamily(SystemFonts.DefaultFont.FontFamily.Name);
        }

        private static GraphicsPath RoundedRect(RectangleF rect, float radius) {
            var path = new GraphicsPath();
            float diameter = radius * 2f;
            path.AddArc(rect.X, rect.Y, diameter, diameter, 180f, 90f);
            path.AddArc(rect.Right - diameter, rect.Y, diameter, diameter, 270f, 90f);
            path.AddArc(rect.Right - diameter, rect.Bottom - diameter, diameter, diameter, 0f, 90f);
            path.AddArc(rect.X, rect.Bottom - diameter, diameter, diameter, 90f, 90f);
            path.CloseFigure();
            return path;
        }
    }
}
