using System;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Web.Script.Serialization;
using System.Windows.Forms;

namespace CodexMeter {
    internal sealed class Preferences {
        internal static readonly string[] Modes = { "精简", "标准", "详细" };
        internal static readonly string[] Names = { "累计缓存命中率", "累计用量", "轮数和步数", "可见输出速度",
            "本轮用量", "本轮缓存率", "最近响应缓存率", "近 5 步缓存率", "近 10 步缓存率", "上下文剩余", "压缩次数", "本轮步数" };
        internal static readonly int[][] Defaults = { new[] { 0, 1, 2 }, new[] { 0, 1, 2 }, new[] { 0, 1, 2, 3 } };
        private static readonly string FileName = Path.GetFullPath(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, @"..\..\preferences.json"));
        public int Mode { get; set; }
        public int FontSize { get; set; }
        public int Spacing { get; set; }
        public int? Ink { get; set; }
        public bool HoverAll { get; set; }
        public bool PassThrough { get; set; }
        public int[][] Orders { get; set; }
        internal int[] Fields { get { return Orders[Mode] ?? Defaults[Mode]; } }
        public Preferences() {
            Mode = 1; FontSize = 13; Spacing = 16; HoverAll = true; Orders = new int[3][];
        }
        internal static Preferences Load() {
            try {
                if (!File.Exists(FileName) || new FileInfo(FileName).Length > 8192) return new Preferences();
                var p = new JavaScriptSerializer().Deserialize<Preferences>(File.ReadAllText(FileName));
                if (p != null && p.Mode >= 0 && p.Mode < 3 && p.FontSize >= 10 && p.FontSize <= 16 &&
                    p.Spacing >= 8 && p.Spacing <= 32 && p.Orders != null && p.Orders.Length == 3 &&
                    p.Orders.All(a => a == null || (a.Length > 0 && a.Distinct().Count() == a.Length &&
                    a.All(i => i >= 0 && i < Names.Length)))) return p;
            } catch (Exception) { /* Ignore damaged or inaccessible local preferences. */ }
            return new Preferences();
        }
        internal void Save() {
            try {
                string temporary = FileName + ".new";
                File.WriteAllText(temporary, new JavaScriptSerializer().Serialize(this));
                if (File.Exists(FileName)) File.Replace(temporary, FileName, null);
                else File.Move(temporary, FileName);
            } catch (Exception) {
                MessageBox.Show("设置已应用，但无法保存到项目的 windows 目录。", "Token 监测");
            }
        }
    }

    internal sealed class SettingsDialog : Form {
        private readonly CheckedListBox list = new CheckedListBox { CheckOnClick = true, IntegralHeight = false };
        private readonly NumericUpDown size = new NumericUpDown { Minimum = 10, Maximum = 16 };
        private readonly NumericUpDown spacing = new NumericUpDown { Minimum = 8, Maximum = 32 };
        private readonly CheckBox hover = new CheckBox { Text = "悬停整条显示详情（关闭后仅小仪表）" };
        private readonly CheckBox pass = new CheckBox { Text = "鼠标穿透（右键菜单改用托盘图标）" };
        private readonly Button color = new Button();
        private int? ink;
        private readonly Preferences settings;
        private void Put(Control control, int x, int y, int width, int height) {
            control.SetBounds(x, y, width, height); Controls.Add(control);
        }
        private Button ActionButton(string caption, int x, int y, int width, EventHandler action) {
            var button = new Button { Text = caption };
            button.Click += action; Put(button, x, y, width, 30); return button;
        }
        private void MoveItem(int delta) {
            int from = list.SelectedIndex, to = from + delta;
            if (from < 0 || to < 0 || to >= list.Items.Count) return;
            object item = list.Items[from]; bool active = list.GetItemChecked(from);
            list.Items.RemoveAt(from); list.Items.Insert(to, item);
            list.SetItemChecked(to, active); list.SelectedIndex = to;
        }
        private void Populate(int[] order) {
            list.Items.Clear();
            foreach (int index in order.Concat(Enumerable.Range(0, Preferences.Names.Length).Except(order)))
                list.Items.Add(Preferences.Names[index], order.Contains(index));
        }
        private void ColorLabel() {
            color.Text = ink.HasValue ? "文字颜色" : "自动配色";
            color.BackColor = ink.HasValue ? Color.FromArgb(ink.Value) : SystemColors.Control;
            color.ForeColor = color.BackColor.GetBrightness() < .5f ? Color.White : Color.Black;
        }
        internal SettingsDialog(Preferences p) {
            settings = p;
            Text = "Token 监测 · " + Preferences.Modes[p.Mode] + "模式";
            FormBorderStyle = FormBorderStyle.FixedDialog;
            AutoScroll = true;
            MinimizeBox = MaximizeBox = false; StartPosition = FormStartPosition.CenterScreen;
            AutoScaleDimensions = new SizeF(96, 96); AutoScaleMode = AutoScaleMode.Dpi;
            Font = new Font("Microsoft YaHei UI", 9f);
            ClientSize = new Size(410, 544);
            Put(new Label { Text = "勾选指标并调整顺序，空间不足时优先保留上方项目。" }, 18, 14, 382, 24);
            Put(list, 18, 44, 262, 265); Populate(p.Fields);
            ActionButton("上移", 294, 46, 96, delegate { MoveItem(-1); });
            ActionButton("下移", 294, 82, 96, delegate { MoveItem(1); });
            ActionButton("默认指标", 294, 127, 96, delegate { Populate(Preferences.Defaults[p.Mode]); });
            Put(new Label { Text = "字号" }, 18, 326, 42, 24); size.Value = p.FontSize; Put(size, 63, 322, 62, 28);
            Put(new Label { Text = "间距" }, 154, 326, 42, 24); spacing.Value = p.Spacing; Put(spacing, 198, 322, 65, 28);
            ink = p.Ink; ColorLabel(); Put(color, 18, 360, 107, 30);
            color.Click += delegate {
                using (var picker = new ColorDialog { FullOpen = true, Color = color.BackColor }) {
                    if (picker.ShowDialog(this) == DialogResult.OK) { ink = picker.Color.ToArgb(); ColorLabel(); }
                }
            };
            ActionButton("恢复自动配色", 139, 360, 124, delegate { ink = null; ColorLabel(); });
            hover.Checked = p.HoverAll; Put(hover, 18, 402, 372, 26);
            pass.Checked = p.PassThrough; Put(pass, 18, 432, 372, 26);
            Put(new Label { Text = "字号、颜色、间距与鼠标选项适用于全部模式。", ForeColor = SystemColors.GrayText }, 18, 465, 380, 22);
            AcceptButton = ActionButton("保存", 212, 498, 84, ApplySettings);
            CancelButton = ActionButton("取消", 306, 498, 84, delegate { DialogResult = DialogResult.Cancel; });
        }
        private void ApplySettings(object sender, EventArgs e) {
            if (list.CheckedItems.Count == 0) { MessageBox.Show(this, "请至少保留一个指标。"); return; }
            settings.Orders[settings.Mode] = list.CheckedItems.Cast<string>().Select(s => Array.IndexOf(Preferences.Names, s)).ToArray();
            settings.FontSize = (int)size.Value; settings.Spacing = (int)spacing.Value;
            settings.Ink = ink; settings.HoverAll = hover.Checked; settings.PassThrough = pass.Checked;
            DialogResult = DialogResult.OK;
        }
    }
}
