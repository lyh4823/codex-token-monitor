using System;
using System.Collections.Generic;
using System.Drawing;
using System.Windows.Forms;

namespace CodexMeter {
    // The toolbar and hover card format exactly the same session snapshot.
    internal static class MetricText {
        internal static string Count(long? value) { return value.HasValue ? value.Value.ToString("N0") : "—"; }
        internal static string Tokens(long value) {
            if (value >= 1000000000) return (value / 1000000000.0).ToString("0.##") + "B";
            if (value >= 1000000) return (value / 1000000.0).ToString("0.##") + "M";
            if (value >= 1000) return (value / 1000.0).ToString("0.##") + "K";
            return value.ToString("N0");
        }
        internal static string Percent(double? value) {
            if (!value.HasValue) return "—";
            if (value.Value < 100 && value.Value >= 99.995) return "<100%";
            if (value.Value > 0 && value.Value < .005) return "<0.01%";
            return value.Value.ToString("0.##") + "%";
        }
    }

    internal sealed class ToolbarSummary {
        private const TextFormatFlags Flags = TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding |
            TextFormatFlags.SingleLine | TextFormatFlags.VerticalCenter;
        private readonly int spacing;
        private readonly float pixels, scale;
        private readonly List<Run> runs = new List<Run>();
        private readonly int? custom;
        internal readonly bool Alert, Streaming;
        internal readonly Rectangle Bounds;
        internal readonly string Description;
        internal static string Key(MeterView view, Preferences p) {
            var u = view.Usage;
            var s = u.stats;
            string key = view.Frame.Slot.ToString() + "/" + view.Frame.Dpi + "/" + u.id + "/" + u.log + "/" + view.Rate.HasValue;
            if (s == null) return key;
            return key + "/" + s.partial + "/" + (s.trend != null && s.trend.drop.HasValue) + "/" +
                (s.context != null && s.context.nearLimit) + "/" +
                string.Join("|", Array.ConvertAll(p.Fields, field => Value(u, view.Rate, field, 0)));
        }
        private sealed class Run {
            internal int X, Width, Index;
            internal string Text;
            internal bool Number, Dot, Warning;
        }

        private static string Value(Usage u, double? speed, int key, int style) {
            var s = u.stats;
            bool full = style == 0, tiny = style == 2;
            string turns = MetricText.Count(s.turns), steps = MetricText.Count(s.steps);
            string total = s.tokens.HasValue ? MetricText.Tokens(s.tokens.Value) : "—";
            switch (key) {
                case 0: return (full ? "总缓存命中率 " : tiny ? "" : "缓存 ") + MetricText.Percent(u.session)
                    + (s.trend != null && s.trend.drop.HasValue ? "↓" : "");
                case 1: return (full ? "累计 " : "") + total + (tiny ? "" : " tok");
                case 2: return full ? turns + " 轮 " + steps + " 步" : turns + "轮 " + steps + "步";
                case 3: return (speed.HasValue ? speed.Value.ToString("0.0") : "—") + (tiny ? " t/s" : " tok/s");
                case 4: return "本轮 " + (s.current != null && s.current.tokens.HasValue ? MetricText.Tokens(s.current.tokens.Value) : "—") + (tiny ? "" : " tok");
                case 5: return "本轮缓存 " + MetricText.Percent(s.current == null ? null : s.current.percent);
                case 6: return "最近 " + MetricText.Percent(u.response);
                case 7: return "近5步 " + MetricText.Percent(s.trend == null ? null : s.trend.five);
                case 8: return "近10步 " + MetricText.Percent(s.trend == null ? null : s.trend.ten);
                case 9: return "余 " + MetricText.Percent(s.context == null ? null : s.context.remaining);
                case 10: return "压缩 " + MetricText.Count(s.compactions) + "次";
                default: return "本轮 " + MetricText.Count(s.current == null ? null : s.current.steps) + "步";
            }
        }

        private static IEnumerable<KeyValuePair<int, string>[]> Variants(MeterView view, Preferences p) {
            var u = view.Usage;
            if (u.log != "ready" || u.stats == null) {
                string note = u.log == "loading" ? "正在读取用量…" :
                    u.log == "ambiguous" ? "同名聊天待识别" : u.log == "ready" ? "等待用量" :
                    u.log == "unreadable" || u.id != null ? "用量暂不可用" : "等待识别聊天";
                yield return new[] { new KeyValuePair<int, string>(-1, note) };
                yield break;
            }
            int[] order = p.Fields;
            for (int count = order.Length; count > 0; --count) {
                for (int style = p.Mode == 1 ? 0 : 1; style <= 2; ++style) {
                    var items = new KeyValuePair<int, string>[count];
                    for (int i = 0; i < count; ++i) {
                        int key = order[i];
                        string prefix = i == 0 && u.stats.partial ? "≈ " : "";
                        string label = Value(u, view.Rate, key, style);
                        if (p.Mode == 0 && key == 1) label = label.Replace(" tok", "");
                        items[i] = new KeyValuePair<int, string>(key, prefix + label);
                    }
                    yield return items;
                }
            }
        }

        private Font LabelFont() { return new Font("Microsoft YaHei UI", pixels, FontStyle.Regular, GraphicsUnit.Pixel); }
        private Font NumericFont() { return new Font("Consolas", pixels * 1.06f, FontStyle.Regular, GraphicsUnit.Pixel); }
        private static bool Numeric(char c) { return (c >= '0' && c <= '9') || c == '.' || c == ',' || c == '%'; }

        internal ToolbarSummary(MeterView view, Graphics graphics, Preferences p) {
            var frame = view.Frame;
            var icon = frame.Icon;
            var stats = view.Usage.stats;
            bool drop = stats != null && stats.trend != null && stats.trend.drop.HasValue;
            bool near = stats != null && stats.context != null && stats.context.nearLimit;
            Alert = drop || near; Streaming = view.Rate.HasValue;
            scale = frame.Dpi / 96f; pixels = p.FontSize * scale; custom = p.Ink;
            spacing = (int)Math.Round(p.Spacing * scale);
            int padding = (int)Math.Ceiling(2 * scale), gap = (int)Math.Ceiling(5 * scale);
            Description = ""; Bounds = icon;
            var sizes = new Dictionary<string, int>();
            using (var label = LabelFont())
            using (var number = NumericFont()) {
                foreach (var variant in Variants(view, p)) {
                    int x = padding;
                    runs.Clear();
                    foreach (var field in variant) {
                        if (runs.Count > 0) {
                            runs.Add(new Run { Dot = true, X = x });
                            x += spacing;
                        }
                        string value = field.Value;
                        for (int i = 0; i < value.Length;) {
                            int start = i++;
                            bool numeric = Numeric(value[start]);
                            while (i < value.Length && Numeric(value[i]) == numeric) ++i;
                            string part = value.Substring(start, i - start);
                            int width;
                            if (!sizes.TryGetValue(part, out width)) {
                                width = TextRenderer.MeasureText(graphics, part, numeric ? number : label,
                                    new Size(int.MaxValue, int.MaxValue), Flags).Width;
                                sizes[part] = width;
                            }
                            int k = field.Key;
                            runs.Add(new Run { Text = part, Number = numeric, X = x, Width = width, Index = k,
                                Warning = (drop && (k == 0 || k == 6)) || (near && k == 9) });
                            x += width;
                        }
                        if (x + gap > icon.Left - frame.Slot.Left) break;
                    }
                    if (x + gap > icon.Left - frame.Slot.Left) { runs.Clear(); continue; }
                    Description = string.Join("，", Array.ConvertAll(variant, item => item.Value));
                    Bounds = new Rectangle(icon.Left - x - gap, icon.Top, x + gap + icon.Width, icon.Height);
                    break;
                }
            }
        }

        internal static Color WarningColor(bool dark) {
            return dark ? Color.FromArgb(255, 184, 107) : Color.FromArgb(165, 65, 9);
        }
        internal void Draw(Graphics g, bool dark) {
            if (runs.Count == 0) return;
            Color ink = custom.HasValue ? Color.FromArgb(custom.Value) : dark ? Color.FromArgb(217, 217, 217) : Color.FromArgb(67, 67, 67);
            Color accent = custom.HasValue ? ink : dark ? Color.FromArgb(132, 222, 201) : Color.FromArgb(11, 108, 89);
            using (var label = LabelFont())
            using (var number = NumericFont())
            using (var dot = new SolidBrush(Color.FromArgb(135, ink))) {
                foreach (var run in runs) {
                    if (run.Dot) {
                        g.FillEllipse(dot, run.X + spacing / 2f - scale, Bounds.Height / 2f - scale, 2 * scale, 2 * scale);
                        continue;
                    }
                    var box = new Rectangle(run.X, 0, run.Width + 1, Bounds.Height);
                    var color = run.Warning ? WarningColor(dark) : run.Index == 0 ? accent : ink;
                    TextRenderer.DrawText(g, run.Text, run.Number ? number : label, box, color, Flags);
                }
            }
        }
    }
}
