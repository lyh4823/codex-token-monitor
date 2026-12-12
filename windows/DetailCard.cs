using System;
using System.Drawing;
using System.Windows.Forms;

namespace CodexMeter {
    internal static class DetailCard {
        internal const int Width = 362, Height = 422;

        private static string Tokens(long? n) { return n.HasValue ? MetricText.Tokens(n.Value) : "—"; }
        private static string Number(Scope scope, int i, double? sessionRate) {
            if (scope == null) return "—";
            switch (i) {
                case 0: return Tokens(scope.tokens);
                case 1: return MetricText.Percent(sessionRate ?? scope.percent);
                case 2: return Tokens(scope.input);
                case 3: return Tokens(scope.output);
                case 4: return Tokens(scope.reasoning);
                default: return MetricText.Count(scope.steps);
            }
        }
        private static string Time(long? at, string format) {
            if (!at.HasValue || at < 0 || at > 253402300799999L) return "—";
            return new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddMilliseconds(at.Value).ToLocalTime().ToString(format);
        }
        private static string State(MeterView model) {
            var u = model.Usage;
            if (model.Rate.HasValue) return "近 3 秒可见正文估算";
            if (u.active == true && u.waitingForTool) return "正在等待工具返回";
            if (u.active == true && u.waitSeconds.HasValue) return "模型等待 " + MetricText.Count(u.waitSeconds) + " 秒";
            switch (model.Status) {
                case "warming": return "正在采集新输出…";
                case "complete": return "本轮已结束";
                case "ambiguous": return "同名聊天无法唯一识别";
                case "unbound": return "等待识别当前本地聊天";
                case "unavailable": return "暂时读不到当前聊天的用量";
                case "loading": return "正在读取聊天用量…";
                default: return "等待新的正文";
            }
        }
        internal static string HistoryText(Compaction item) {
            return Time(item.at, "MM-dd HH:mm") + "   " + Tokens(item.tokens) + " tok    上下文 " +
                Tokens(item.before) + " → " + Tokens(item.after) + "    缓存 " +
                MetricText.Percent(item.cacheBefore) + " → " + MetricText.Percent(item.cacheAfter);
        }
        internal static void Draw(Graphics g, MeterView model, bool dark, int width, int height) {
            var u = model.Usage; var s = u.stats;
            var t = s == null ? null : s.trend;
            var c = s == null ? null : s.context;
            bool drop = t != null && t.drop.HasValue, near = c != null && c.nearLimit;
            var ink = dark ? Color.FromArgb(239, 241, 240) : Color.FromArgb(37, 42, 40);
            var muted = dark ? Color.FromArgb(187, 194, 191) : Color.FromArgb(81, 96, 89);
            var line = dark ? Color.FromArgb(74, 81, 78) : Color.FromArgb(217, 223, 220);
            var accent = dark ? Color.FromArgb(132, 222, 201) : Color.FromArgb(9, 111, 85);
            var warn = ToolbarSummary.WarningColor(dark);
            g.Clear(dark ? Color.FromArgb(39, 42, 41) : Color.FromArgb(252, 253, 252));
            g.ScaleTransform(width / (float)Width, height / (float)Height);
            using (var normal = new Font("Microsoft YaHei UI", 12, FontStyle.Regular, GraphicsUnit.Pixel))
            using (var bold = new Font("Microsoft YaHei UI", 12, FontStyle.Bold, GraphicsUnit.Pixel))
            using (var small = new Font("Microsoft YaHei UI", 10.8f, FontStyle.Regular, GraphicsUnit.Pixel))
            using (var pen = new Pen(line))
            using (var fmt = new StringFormat { LineAlignment = StringAlignment.Center, FormatFlags = StringFormatFlags.NoWrap,
                Trimming = StringTrimming.EllipsisCharacter }) {
                Action<string, float, float, float, Color, Font, bool> print = (str, x, y, w, color, font, right) => {
                    fmt.Alignment = right ? StringAlignment.Far : StringAlignment.Near;
                    using (var brush = new SolidBrush(color)) g.DrawString(str, font, brush, new RectangleF(x, y, w, 19), fmt);
                };
                string title = s == null ? "Token 监测" : (s.partial ? "≈ " : "") +
                    MetricText.Count(s.turns) + " 轮   " + MetricText.Count(s.steps) + " 步";
                print(title, 12, 8, 188, ink, bold, false);
                string id = u.id == null ? "" : u.id.Substring(Math.Max(0, u.id.Length - 8));
                print(id + "   " + Time(u.lastAt, "HH:mm:ss"), 177, 8, 172, muted, small, true);
                g.DrawLine(pen, 14, 33, 348, 33);
                string[] labels = { "用量 / tok", "缓存命中率", "输入", "输出", "其中推理", "步数" };
                string[] heads = { "最近响应", "本轮", "整个会话" };
                Scope[] scopes = { s == null ? null : s.last, s == null ? null : s.current, s };
                for (int row = 0; row < labels.Length; ++row)
                    print(labels[row], 12, 59 + row * 19, 81, muted, normal, false);
                for (int col = 0; col < heads.Length; ++col) {
                    int x = 94 + 86 * col;
                    print(heads[col], x, 37, 83, muted, small, true);
                    for (int row = 0; row < labels.Length; ++row) {
                        var color = row == 1 && col == 0 && drop ? warn : row == 1 ? accent : ink;
                        print(Number(scopes[col], row, col == 2 ? u.session : null), x, 59 + row * 19, 83,
                            color, row == 0 ? bold : normal, true);
                    }
                }
                g.DrawLine(pen, 14, 178, 348, 178);
                print("缓存趋势", 12, 183, 84, ink, bold, false);
                print("近 5 步 " + MetricText.Percent(t == null ? null : t.five) + "     近 10 步 " +
                    MetricText.Percent(t == null ? null : t.ten), 99, 183, 250, muted, normal, true);
                var points = t == null || t.points == null ? new double?[0] : t.points;
                for (int i = 0; i < points.Length; i++) {
                    float size = Math.Max(2, (float)(points[i] ?? 0) * .23f);
                    using (var brush = new SolidBrush(!points[i].HasValue ? line : drop && i == points.Length - 1 ? warn : accent))
                        g.FillRectangle(brush, 15 + i * 16, 231 - size, 12, size);
                }
                print(drop ? "↓ " + t.drop.Value.ToString("0.#") + " 个百分点" : "最近 " + points.Length + " 步 · 由旧到新",
                    180, 208, 169, drop ? warn : muted, small, true);
                g.DrawLine(pen, 14, 241, 348, 241);
                print("上下文  " + (c == null ? "—" : Tokens(c.used) + " / " + Tokens(c.capacity)), 12, 247, 210, ink, bold, false);
                print((near ? "接近上限 · " : "") + "剩余 " + MetricText.Percent(c == null ? null : c.remaining),
                    211, 247, 138, near ? warn : muted, small, true);
                using (var track = new SolidBrush(line)) g.FillRectangle(track, 15, 271, 332, 4);
                if (c != null && c.remaining.HasValue)
                    using (var fill = new SolidBrush(near ? warn : accent)) g.FillRectangle(fill, 15, 271, 332 * (1 - (float)c.remaining.Value / 100), 4);
                var h = s == null || s.history == null || s.history.Length == 0 ? null : s.history[s.history.Length - 1];
                print("压缩 " + (s == null ? "—" : MetricText.Count(s.compactions)) + " 次" +
                    (h == null ? "" : "    最近 " + Time(h.at, "MM-dd HH:mm") + "    " + Tokens(h.tokens) + " tok"), 12, 280, 337, ink, normal, false);
                print(h == null ? "压缩用量计入总量，压缩不计普通步数" :
                    "上下文 " + Tokens(h.before) + " → " + Tokens(h.after) + "    缓存 " + MetricText.Percent(h.cacheBefore) + " → " +
                    MetricText.Percent(h.cacheAfter), 12, 299, 337, muted, small, false);
                g.DrawLine(pen, 14, 324, 348, 324);
                print("实时输出  " + (model.Rate.HasValue ? "≈ " + model.Rate.Value.ToString("0.0") + " tok/s" : "—"), 12, 330, 174, ink, normal, false);
                print(State(model), 165, 330, 184, muted, small, true);
                var r = u.reasoning;
                print(r == null ? "推理均速  —" : (r.scope == "response" ? "本次" : "上次") +
                    "推理  ≈ " + r.rate.ToString("0.0") + " tok/s", 12, 351, 196, ink, normal, false);
                if (r != null) print(MetricText.Count(r.tokens) + " tok / " + (r.durationMs / 1000.0).ToString("0.00") + " 秒", 190, 351, 159, muted, small, true);
                print(s != null && s.partial ? "≈ 部分记录不完整，统计供参考" : "每步为一次已上报用量的普通模型响应", 12, 374, 337, muted, small, false);
                print("右键常显条或托盘图标可调整显示和查看压缩历史", 12, 393, 337, muted, small, false);
            }
        }
    }
}
