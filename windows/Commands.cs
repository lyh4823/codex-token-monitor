using System;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace CodexMeter {
    internal sealed class Commands : IDisposable {
        [DllImport("user32.dll")] private static extern bool DestroyIcon(IntPtr icon);
        internal readonly Preferences Options = Preferences.Load();
        internal readonly ContextMenuStrip Menu = new ContextMenuStrip();
        private readonly NotifyIcon tray;
        private readonly Icon icon;
        private readonly Action refresh;
        private readonly ToolStripMenuItem[] modes = new ToolStripMenuItem[3];
        private readonly ToolStripMenuItem visibility, history;
        internal bool Hidden { get; private set; }
        private Form dialogWindow;
        internal bool DialogOpen { get { return dialogWindow != null; } }
        internal void CloseDialog() {
            if (dialogWindow != null) dialogWindow.Close();
        }
        private Compaction[] events;
        private static Icon LoadIcon() {
            try {
                var path = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, @"..\..\..\assets\meter.png");
                using (var source = new Bitmap(path))
                using (var small = new Bitmap(source, 32, 32)) {
                    IntPtr h = small.GetHicon();
                    try { return (Icon)Icon.FromHandle(h).Clone(); }
                    finally { DestroyIcon(h); }
                }
            } catch { return (Icon)SystemIcons.Information.Clone(); }
        }
        internal Commands(Func<MeterView> latest, Action changed, Action exit) {
            refresh = changed;
            for (int i = 0; i < modes.Length; ++i) {
                int index = i;
                modes[i] = new ToolStripMenuItem(Preferences.Modes[i] + "模式");
                modes[i].Click += delegate { Options.Mode = index; Options.Save(); refresh(); };
                Menu.Items.Add(modes[i]);
            }
            Menu.Items.Add(new ToolStripSeparator());
            Menu.Items.Add("自定义指标与外观…", null, delegate {
                try {
                    using (var dialog = new SettingsDialog(Options)) {
                        dialogWindow = dialog;
                        if (dialog.ShowDialog() == DialogResult.OK) { Options.Save(); refresh(); }
                    }
                } finally { dialogWindow = null; }
            });
            history = new ToolStripMenuItem("压缩历史…");
            history.Click += delegate { ShowHistory(); };
            Menu.Items.Add(history);
            visibility = new ToolStripMenuItem();
            visibility.Click += delegate { Hidden = !Hidden; refresh(); };
            Menu.Items.Add(visibility);
            Menu.Items.Add(new ToolStripSeparator());
            Menu.Items.Add("退出监测器", null, delegate { exit(); }).ToolTipText = "仅退出本次监测，下次启动 Codex 时恢复";
            Menu.Opening += delegate {
                var current = latest();
                events = current == null || current.Usage.stats == null ||
                    Program.Clock.ElapsedMilliseconds - current.Time >= 3000 ? null : current.Usage.stats.history;
                history.Enabled = events != null && events.Length > 0;
                visibility.Text = Hidden ? "恢复常显条" : "临时隐藏（从托盘恢复）";
                for (int i = 0; i < modes.Length; ++i) modes[i].Checked = i == Options.Mode;
            };
            icon = LoadIcon();
            tray = new NotifyIcon { Icon = icon, Text = "Codex Token 监测 · 右键设置，双击恢复显示", ContextMenuStrip = Menu, Visible = true };
            tray.DoubleClick += delegate { Hidden = false; refresh(); };
        }
        private void ShowHistory() {
            if (events == null) return;
            try {
                using (var dialog = new Form { Text = "压缩历史 · 从新到旧", StartPosition = FormStartPosition.CenterScreen,
                    Size = new Size(760, 360), MinimizeBox = false }) {
                    dialogWindow = dialog;
                    var list = new ListBox { Dock = DockStyle.Fill, HorizontalScrollbar = true, IntegralHeight = false,
                        Font = new Font("Microsoft YaHei UI", 10f) };
                    for (int i = events.Length - 1; i >= 0; --i)
                        list.Items.Add("#" + (i + 1) + "    " + DetailCard.HistoryText(events[i]));
                    dialog.Controls.Add(list);
                    dialog.ShowDialog();
                }
            } finally { dialogWindow = null; }
        }
        public void Dispose() { tray.Visible = false; tray.Dispose(); Menu.Dispose(); icon.Dispose(); }
    }
}
