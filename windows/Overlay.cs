using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

[assembly: System.Reflection.AssemblyTitle("Codex Token Monitor")]
[assembly: System.Reflection.AssemblyFileVersion("0.6.1.0")]
[assembly: System.Reflection.AssemblyInformationalVersion("0.6.1")]

namespace CodexMeter {
    internal static class Native {
        [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] private static extern IntPtr GetAncestor(IntPtr h, uint flags);
        [DllImport("user32.dll")] internal static extern bool IsIconic(IntPtr window);
        [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr window);
        [DllImport("user32.dll", EntryPoint = "GetWindowLongW")] private static extern int GetWindowStyle(IntPtr window, int index);
        private delegate bool WindowVisitor(IntPtr window, IntPtr data);
        [DllImport("user32.dll")] private static extern bool EnumWindows(WindowVisitor visitor, IntPtr data);
        [DllImport("kernel32.dll")] private static extern bool ProcessIdToSessionId(uint pid, out uint session);
        [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr h, out uint processId);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(IntPtr h, StringBuilder text, int capacity);
        [DllImport("kernel32.dll")] private static extern IntPtr OpenProcess(uint access, bool inherit, uint id);
        [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr h);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern int GetPackageFamilyName(IntPtr process, ref uint length, StringBuilder name);
        [DllImport("user32.dll")] private static extern uint GetDpiForWindow(IntPtr h);
        [DllImport("user32.dll")] private static extern bool SetProcessDpiAwarenessContext(IntPtr context);
        [DllImport("user32.dll")] private static extern bool SetProcessDPIAware();
        [DllImport("user32.dll")] internal static extern bool ShowWindow(IntPtr h, int cmd);
        [DllImport("user32.dll")] internal static extern bool SetLayeredWindowAttributes(IntPtr h, uint key, byte alpha, uint flags);
        [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")] private static extern IntPtr SetOwner64(IntPtr h, int index, IntPtr owner);
        [DllImport("user32.dll", EntryPoint = "SetWindowLongW")] private static extern int SetOwner32(IntPtr h, int index, int owner);
        [DllImport("user32.dll")] internal static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int cx, int cy, uint flags);
        [StructLayout(LayoutKind.Sequential)] private struct Box { public int L, T, R, B; }
        [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr h, out Box rect);
        [DllImport("user32.dll")] private static extern IntPtr GetDC(IntPtr h);
        [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr h, IntPtr dc);
        [DllImport("gdi32.dll")] private static extern uint GetPixel(IntPtr dc, int x, int y);

        internal static IntPtr Foreground() { return GetAncestor(GetForegroundWindow(), 2); }
        internal static void DpiAware() {
            try { if (SetProcessDpiAwarenessContext(new IntPtr(-4))) return; } catch (EntryPointNotFoundException) { }
            SetProcessDPIAware();
        }
        internal static int Dpi(IntPtr h) { try { int dpi = (int)GetDpiForWindow(h); return dpi > 0 ? dpi : 96; } catch (EntryPointNotFoundException) { return 96; } }
        internal static Rectangle Bounds(IntPtr h) { Box r; return GetWindowRect(h, out r) ? Rectangle.FromLTRB(r.L, r.T, r.R, r.B) : Rectangle.Empty; }
        internal static bool IsCodex(IntPtr h) {
            if (h == IntPtr.Zero) return false;
            var cls = new StringBuilder(96); GetClassName(h, cls, cls.Capacity);
            if (cls.ToString() != "Chrome_WidgetWin_1") return false;
            uint pid; GetWindowThreadProcessId(h, out pid);
            return IsCodexProcess(pid);
        }
        internal static bool IsCodexProcess(uint pid) {
            var handle = OpenProcess(0x1000, false, pid);
            if (handle == IntPtr.Zero) return false;
            try {
                uint n = 128; var family = new StringBuilder((int)n);
                return GetPackageFamilyName(handle, ref n, family) == 0 &&
                    string.Equals(family.ToString(), "OpenAI.Codex_2p2nqsd0c76g0", StringComparison.OrdinalIgnoreCase);
            } finally { CloseHandle(handle); }
        }
        internal static bool LocalLaunch(uint pid) {
            uint session;
            using (var current = Process.GetCurrentProcess()) {
                return ProcessIdToSessionId(pid, out session) && session == current.SessionId && IsCodexProcess(pid);
            }
        }
        private static bool HostWindow(IntPtr window) {
            // Minimized top-level windows retain WS_VISIBLE. Exclude tool windows and hidden tray hosts.
            return window != IntPtr.Zero && IsWindowVisible(window) &&
                (GetWindowStyle(window, -20) & 0x80) == 0 && IsCodex(window);
        }
        internal static IntPtr FindHost(IntPtr previous) {
            if (HostWindow(previous)) return previous;
            IntPtr found = IntPtr.Zero;
            EnumWindows(delegate(IntPtr window, IntPtr data) {
                if (!HostWindow(window)) return true;
                found = window;
                return false;
            }, IntPtr.Zero);
            return found;
        }
        internal static void Owner(IntPtr h, IntPtr owner) {
            if (IntPtr.Size == 8) SetOwner64(h, -8, owner); else SetOwner32(h, -8, owner.ToInt32());
        }
        internal static Color Under(Rectangle icon) {
            var dc = GetDC(IntPtr.Zero);
            if (dc == IntPtr.Zero) return Color.FromArgb(48, 48, 48);
            uint bgr;
            // The text now extends left of the gauge. Sample the unused margin on its right.
            try { bgr = GetPixel(dc, icon.Right + 1, icon.Top + icon.Height / 2); }
            finally { ReleaseDC(IntPtr.Zero, dc); }
            return bgr == uint.MaxValue ? Color.FromArgb(48, 48, 48) :
                Color.FromArgb((int)(bgr & 255), (int)((bgr >> 8) & 255), (int)((bgr >> 16) & 255));
        }
    }

    internal sealed class Surface : Form {
        private readonly bool popup;
        private bool dark;
        private IntPtr owner;
        private MeterView model;
        private ToolbarSummary summary;
        private Color toolbar = Color.FromArgb(48, 48, 48);
        private readonly Preferences options;
        private string layoutKey;
        internal Surface(bool isPopup, Commands commands = null) {
            if (commands != null) {
                options = commands.Options;
                MouseUp += delegate(object sender, MouseEventArgs e) {
                    if (e.Button == MouseButtons.Right) commands.Menu.Show(Cursor.Position);
                };
            }
            popup = isPopup;
            FormBorderStyle = FormBorderStyle.None; ShowInTaskbar = false; StartPosition = FormStartPosition.Manual;
            AutoScaleMode = AutoScaleMode.None; DoubleBuffered = true;
            Text = popup ? "Codex Token 指标" : "Codex Token 监测";
            AccessibleName = Text;
        }
        protected override bool ShowWithoutActivation { get { return true; } }
        protected override CreateParams CreateParams {
            get {
                var p = base.CreateParams;
                p.ExStyle |= 0x08000000 | 0x80; // WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW
                // With pass-through enabled, the tray provides the same context menu.
                if (!popup && options != null && options.PassThrough) p.ExStyle |= 0x80000 | 0x20; // WS_EX_LAYERED | WS_EX_TRANSPARENT
                return p;
            }
        }
        protected override void OnHandleCreated(EventArgs e) {
            base.OnHandleCreated(e);
            if (!popup && options != null && options.PassThrough) Native.SetLayeredWindowAttributes(Handle, 0, 255, 2); // LWA_ALPHA
        }
        protected override void WndProc(ref Message m) {
            if (m.Msg == 0x21) { m.Result = new IntPtr(3); return; } // MA_NOACTIVATE
            base.WndProc(ref m);
        }
        internal void SetView(MeterView view, Color color) {
            model = view; toolbar = color; dark = color.GetBrightness() < .53f; Invalidate();
        }
        internal void ShowSummary(MeterView view, Color color) {
            string key = ToolbarSummary.Key(view, options);
            if (layoutKey == key && toolbar == color && Visible && owner == view.Frame.Window) return;
            layoutKey = key;
            using (var graphics = CreateGraphics()) summary = new ToolbarSummary(view, graphics, options);
            string description = summary.Description;
            AccessibleName = description.Length == 0 ? Text : Text + "，" + description;
            SetView(view, color);
            Place(summary.Bounds, view.Frame.Window);
        }
        internal void Place(Rectangle bounds, IntPtr host) {
            if (owner != host || !IsHandleCreated) { Native.Owner(Handle, host); owner = host; }
            if (Bounds != bounds) Bounds = bounds;
            if (!Visible) {
                Show();
                Native.ShowWindow(Handle, 4); // also works when a background launcher set SW_HIDE on startup
                Native.SetWindowPos(Handle, IntPtr.Zero, 0, 0, 0, 0, 0x0013); // top of the normal band, no activation
            }
        }
        internal void Dismiss() { if (!IsDisposed && Visible) Hide(); }
        internal void Detach() {
            Dismiss();
            if (!IsDisposed && IsHandleCreated && owner != IntPtr.Zero) {
                Native.Owner(Handle, IntPtr.Zero); owner = IntPtr.Zero;
            }
        }
        protected override void OnHandleDestroyed(EventArgs e) {
            owner = IntPtr.Zero; base.OnHandleDestroyed(e);
        }
        private static GraphicsPath Round(RectangleF r, float radius) {
            var g = new GraphicsPath(); float d = radius * 2;
            g.AddArc(r.Left, r.Top, d, d, 180, 90); g.AddArc(r.Right - d, r.Top, d, d, 270, 90);
            g.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90); g.AddArc(r.Left, r.Bottom - d, d, d, 90, 90);
            g.CloseFigure(); return g;
        }
        protected override void OnSizeChanged(EventArgs e) {
            base.OnSizeChanged(e);
            if (popup && Width > 2 && Height > 2) {
                using (var path = Round(new RectangleF(0, 0, Width, Height), Width * .042f)) {
                    var old = Region; Region = new Region(path); if (old != null) old.Dispose();
                }
            }
        }
        protected override void OnPaint(PaintEventArgs e) {
            if (model == null) return;
            var g = e.Graphics; g.SmoothingMode = SmoothingMode.AntiAlias;
            if (!popup) {
                g.Clear(toolbar);
                summary.Draw(g, dark);
                g.TranslateTransform(Width - Height, 0);
                g.ScaleTransform(Height / 20f, Height / 20f);
                Color ink = summary.Alert ? ToolbarSummary.WarningColor(dark) : summary.Streaming ? (dark ? Color.FromArgb(120, 219, 195) : Color.FromArgb(13, 109, 90)) :
                    (dark ? Color.FromArgb(191, 191, 191) : Color.FromArgb(89, 89, 89));
                using (var p = new Pen(ink, 1.55f) { StartCap = LineCap.Round, EndCap = LineCap.Round }) {
                    g.DrawArc(p, 3.1f, 4.4f, 13.8f, 13.3f, 145, 250);
                    g.DrawLine(p, 10, 11.4f, 13.4f, 7.8f);
                }
                using (var b = new SolidBrush(ink)) g.FillEllipse(b, 8.7f, 10.1f, 2.6f, 2.6f);
                return;
            }
            DetailCard.Draw(g, model, dark, Width, Height);
        }
    }

    internal sealed class MeterContext : ApplicationContext {
        private Surface strip, tip = new Surface(true);
        private readonly Commands commands;
        private readonly System.Windows.Forms.Timer timer = new System.Windows.Forms.Timer { Interval = 140 };
        private readonly EventWaitHandle stop;
        private readonly Composer composer = new Composer();
        private readonly UsageReader reader;
        private readonly VisibleRate rate = new VisibleRate();
        private volatile MeterView latest;
        private Task<MeterView> pending;
        private IntPtr foreground, target;
        private IntPtr hostWindow;
        private long nextHostCheck;
        private bool hostMissing, exiting;
        private Rectangle lastBounds, sampledBounds;
        private long next, idleSince, hoverSince = -1, generation, pendingGeneration;
        private bool readerOpen;
        private Color toolbar;
        internal MeterContext(string node, EventWaitHandle stopEvent, IntPtr host) {
            reader = new UsageReader(node); stop = stopEvent;
            hostWindow = host;
            commands = new Commands(() => latest, RefreshOptions, () => exiting = true);
            strip = new Surface(false, commands);
            new SnapshotPipe(() => latest).Start();
            timer.Tick += Tick; timer.Start();
        }
        private void RefreshOptions() {
            tip.Detach(); hoverSince = -1;
            strip.Dispose(); strip = new Surface(false, commands);
            next = 0;
        }
        private void ClearView() {
            latest = null; tip.Detach(); strip.Detach(); hoverSince = -1;
        }
        private MeterView Sample(IntPtr h, bool needText, bool resetRate) {
            try {
                if (resetRate) rate.Clear();
                var frame = composer.Read(h, Native.Dpi(h), needText);
                if (frame == null) { rate.Clear(); return null; }
                var m = new MeterView { Frame = frame, Usage = reader.Lookup(frame) };
                if (!composer.StillCurrent(frame)) { rate.Clear(); return null; }
                m.Time = Program.Clock.ElapsedMilliseconds;
                if (m.Usage.sampledAt.HasValue) {
                    long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                    m.Time -= Math.Max(0L, now - m.Usage.sampledAt.Value);
                }
                rate.Update(m, m.Time);
                frame.Text = null;
                return m;
            } catch (Exception) { rate.Clear(); return null; }
        }
        private void Tick(object sender, EventArgs args) {
            long now = Program.Clock.ElapsedMilliseconds;
            if (stop.WaitOne(0)) exiting = true;
            if (!exiting && now >= nextHostCheck) {
                nextHostCheck = now + 600;
                hostWindow = Native.FindHost(hostWindow);
                // Allow a window to be replaced during reload or a multi-window transition.
                if (hostWindow == IntPtr.Zero && hostMissing) exiting = true;
                hostMissing = hostWindow == IntPtr.Zero;
            }
            if (exiting) {
                if (commands.DialogOpen) { commands.CloseDialog(); return; }
                timer.Stop(); ClearView(); ExitThread(); return;
            }
            // Windows can destroy owned handles when the last Codex window closes.
            if (commands.Menu.Visible || commands.DialogOpen) {
                tip.Dismiss(); hoverSince = -1;
                if (commands.DialogOpen || (latest != null && Program.Clock.ElapsedMilliseconds - latest.Time >= 3000))
                    ClearView();
                return;
            }
            if (strip.IsDisposed) strip = new Surface(false, commands);
            if (tip.IsDisposed) tip = new Surface(true);
            var fg = Native.Foreground();
            if (fg != foreground) {
                foreground = fg; target = Native.IsCodex(fg) ? fg : IntPtr.Zero;
                generation++; next = 0; idleSince = now; lastBounds = Rectangle.Empty; ClearView();
            }
            Rectangle bounds = target == IntPtr.Zero ? Rectangle.Empty : Native.Bounds(target);
            if (bounds != lastBounds) { lastBounds = bounds; generation++; next = 0; ClearView(); }
            if (pending != null && pending.IsCompleted) {
                var value = pending.Result; pending = null;
                if (target != IntPtr.Zero && pendingGeneration == generation && bounds == sampledBounds) {
                    if (value == null || now - value.Time >= 3000) ClearView();
                    else {
                        bool moved = latest == null || latest.Frame.Icon != value.Frame.Icon;
                        bool changed = latest != null && (latest.Usage.id != value.Usage.id || latest.Frame.Title != value.Frame.Title);
                        if (changed || moved) { tip.Dismiss(); hoverSince = -1; }
                        latest = value;
                        if (commands.Hidden || value.Frame.Slot.IsEmpty) {
                            tip.Dismiss(); strip.Dismiss(); hoverSince = -1;
                        } else {
                            if (moved || !tip.Visible) toolbar = Native.Under(value.Frame.Icon);
                            strip.ShowSummary(value, toolbar);
                            tip.SetView(value, toolbar);
                        }
                    }
                }
            }
            if (target == IntPtr.Zero || Native.IsIconic(target)) {
                if (latest != null) ClearView();
                if (readerOpen && pending == null && now - idleSince > 30000) { reader.Dispose(); rate.Clear(); readerOpen = false; }
                return;
            }
            if (latest != null && now - latest.Time >= 3000) ClearView();
            if (pending == null && now >= next) {
                var hwnd = target; var m = latest;
                bool needText = m != null && (m.Usage.duplicate || (m.Usage.active == true && !m.Usage.waitingForTool));
                pendingGeneration = generation; sampledBounds = bounds; readerOpen = true;
                pending = Task.Run(() => Sample(hwnd, needText, m == null));
                next = now + (m == null ? 320 : m.Usage.active == false ? 1200 : m.Usage.waitingForTool ? 840 : 480);
            }
            if (latest == null || !strip.Visible) return;
            var icon = commands.Options.HoverAll ? strip.Bounds : latest.Frame.Icon;
            var point = Cursor.Position;
            var gap = tip.Visible ? Rectangle.FromLTRB(icon.Left, Math.Min(icon.Bottom, tip.Bottom), icon.Right, Math.Max(icon.Top, tip.Top)) : Rectangle.Empty;
            bool over = icon.Contains(point) || (tip.Visible && (tip.Bounds.Contains(point) || gap.Contains(point)));
            if (!over) { hoverSince = -1; tip.Dismiss(); return; }
            if (hoverSince < 0) hoverSince = now;
            if (now - hoverSince < 220) return;
            double s = latest.Frame.Dpi / 96.0;
            var work = Screen.FromRectangle(icon).WorkingArea;
            s = Math.Min(s, Math.Min(work.Width / (double)DetailCard.Width,
                (Math.Max(work.Bottom - icon.Bottom, icon.Top - work.Top) - 6) / (double)DetailCard.Height));
            if (s <= 0) return;
            int width = (int)Math.Round(DetailCard.Width * s), height = (int)Math.Round(DetailCard.Height * s);
            int x = Math.Max(work.Left, Math.Min(work.Right - width, icon.Left + (icon.Width - width) / 2));
            int y = icon.Top - height - (int)(3 * s);
            if (y < work.Top) y = icon.Bottom + (int)(3 * s);
            tip.Place(new Rectangle(x, y, width, height), strip.Handle);
        }
        protected override void ExitThreadCore() {
            timer.Dispose(); tip.Dispose(); strip.Dispose(); commands.Dispose();
            reader.Shutdown();
            base.ExitThreadCore();
        }
    }

    internal static class Program {
        internal static readonly Stopwatch Clock = Stopwatch.StartNew();
        [STAThread] private static void Main(string[] args) {
            if (args.Length < 1 || args.Length > 2 || !System.IO.Path.IsPathRooted(args[0]) || !System.IO.File.Exists(args[0])) return;
            uint launched = 0;
            if (args.Length == 2 && (!args[1].StartsWith("--launch=", StringComparison.Ordinal) ||
                !uint.TryParse(args[1].Substring(9), out launched) || !Native.LocalLaunch(launched))) return;
            Native.DpiAware();
            using (var stop = new EventWaitHandle(false, EventResetMode.ManualReset, @"Local\CodexTokenMonitor.Stop.v2." + SnapshotPipe.Sid)) {
                // A Store activation precedes the first window. Never create a tray icon for a background-only launch.
                IntPtr host;
                while ((host = Native.FindHost(IntPtr.Zero)) == IntPtr.Zero) {
                    if (launched == 0 || Clock.ElapsedMilliseconds >= 45000 || !Native.IsCodexProcess(launched) || stop.WaitOne(300)) return;
                }
                using (var mutex = new Mutex(false, @"Local\CodexTokenMonitor.v2." + SnapshotPipe.Sid)) {
                    try { if (!mutex.WaitOne(1200)) return; } catch (AbandonedMutexException) { }
                    try {
                        if (stop.WaitOne(0)) return;
                        Application.EnableVisualStyles();
                        Application.Run(new MeterContext(args[0], stop, host));
                    } finally { mutex.ReleaseMutex(); }
                }
            }
        }
    }
}
