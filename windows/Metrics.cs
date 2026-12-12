using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Web.Script.Serialization;

namespace CodexMeter {
    internal sealed class ReasoningSample {
        public long tokens { get; set; }
        public long durationMs { get; set; }
        public double rate { get; set; }
        public string scope { get; set; }
    }
    internal class Scope {
        public long? input { get; set; }
        public long? output { get; set; }
        public long? reasoning { get; set; }
        public double? percent { get; set; }
        public long? steps { get; set; }
        public long? tokens { get; set; }
    }
    internal sealed class CacheTrend {
        public double? five { get; set; }
        public double? ten { get; set; }
        public double? drop { get; set; }
        public double?[] points { get; set; }
    }
    internal sealed class ContextUsage {
        public long? used { get; set; }
        public long? capacity { get; set; }
        public double? remaining { get; set; }
        public bool nearLimit { get; set; }
    }
    internal sealed class Compaction {
        public long? at { get; set; }
        public long? tokens { get; set; }
        public long? before { get; set; }
        public long? after { get; set; }
        public double? cacheBefore { get; set; }
        public double? cacheAfter { get; set; }
    }
    internal sealed class SessionStats : Scope {
        public long? turns { get; set; }
        public Scope last { get; set; }
        public Scope current { get; set; }
        public CacheTrend trend { get; set; }
        public ContextUsage context { get; set; }
        public Compaction[] history { get; set; }
        public long compactions { get; set; }
        public bool partial { get; set; }
    }
    internal sealed class Usage {
        public string id { get; set; }
        public string turn { get; set; }
        public string log { get; set; }
        public bool duplicate { get; set; }
        public long? sampledAt { get; set; }
        public long? lastAt { get; set; }
        public bool? active { get; set; }
        public double? response { get; set; }
        public double? session { get; set; }
        public long? waitSeconds { get; set; }
        public bool waitingForTool { get; set; }
        public ReasoningSample reasoning { get; set; }
        public SessionStats stats { get; set; }
    }
    internal sealed class MeterView {
        internal Frame Frame;
        internal Usage Usage = new Usage();
        internal string Status = "waiting";
        internal double? Rate;
        internal long Time;
    }

    internal sealed class UsageReader : IDisposable {
        private readonly string node;
        private readonly JavaScriptSerializer json = new JavaScriptSerializer();
        private Process child;
        private readonly object childLock = new object();
        private bool shuttingDown;
        private string duplicateTitle;
        internal UsageReader(string nodePath) { node = nodePath; }
        private void Start() {
            var directory = new DirectoryInfo(AppDomain.CurrentDomain.BaseDirectory);
            string root = null;
            for (int depth = 0; directory != null && depth < 5; ++depth, directory = directory.Parent) {
                if (File.Exists(Path.Combine(directory.FullName, "plugin.json")) &&
                    File.Exists(Path.Combine(directory.FullName, "lib", "desktop-usage.mjs"))) {
                    root = directory.FullName; break;
                }
            }
            if (root == null) throw new IOException("找不到监测插件目录。");
            var source = Path.Combine(root, "lib", "desktop-usage.mjs");
            var start = new ProcessStartInfo(node, "--no-warnings \"" + source + "\"") {
                WorkingDirectory = root, UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardInput = true, RedirectStandardOutput = true,
                StandardOutputEncoding = new UTF8Encoding(false)
            };
            child = Process.Start(start);
        }
        internal Usage Lookup(Frame frame) {
            try {
                Process service;
                lock (childLock) {
                    if (shuttingDown) throw new ObjectDisposedException("UsageReader");
                    if (child == null || child.HasExited) { Dispose(); Start(); }
                    service = child;
                }
                // ASCII JSON avoids the Windows console code page for thread names.
                string hint = null;
                if (duplicateTitle != null && duplicateTitle == frame.Title && frame.Route == null && frame.Text != null)
                    hint = frame.Text.Substring(Math.Max(0, frame.Text.Length - 320));
                string input = json.Serialize(new { title = frame.Title, route = frame.Route, hint });
                var bytes = Encoding.ASCII.GetBytes(Regex.Replace(input, @"[^\u0000-\u007f]", m =>
                    "\\u" + ((int)m.Value[0]).ToString("x4", CultureInfo.InvariantCulture)) + "\n");
                var pipe = service.StandardInput.BaseStream;
                pipe.Write(bytes, 0, bytes.Length); pipe.Flush();
                var read = service.StandardOutput.ReadLineAsync();
                if (!read.Wait(2400) || string.IsNullOrEmpty(read.Result)) throw new IOException();
                var usage = json.Deserialize<Usage>(read.Result) ?? new Usage();
                duplicateTitle = usage.duplicate ? frame.Title : null;
                return usage;
            } catch { Dispose(); return new Usage { log = "unreadable" }; }
        }
        internal void Shutdown() {
            lock (childLock) { shuttingDown = true; }
            Dispose();
        }
        public void Dispose() {
            Process old;
            lock (childLock) { old = child; child = null; }
            if (old == null) return;
            try { old.StandardInput.Close(); } catch (IOException) { }
            try { if (!old.HasExited && !old.WaitForExit(180)) old.Kill(); } catch (InvalidOperationException) { }
            catch (System.ComponentModel.Win32Exception) { }
            old.Dispose();
        }
    }

    internal sealed class VisibleRate {
        private sealed class Interval { internal long Start, End; internal double Tokens; }
        private readonly List<Interval> spans = new List<Interval>();
        private string key, previous;
        private long start, last;
        internal void Clear() { key = null; previous = null; spans.Clear(); }
        private static double Estimate(string value, int offset) {
            double n = 0;
            for (int i = offset; i < value.Length; ++i) {
                int c = value[i];
                if (char.IsHighSurrogate(value[i]) && i + 1 < value.Length && char.IsLowSurrogate(value[i + 1])) {
                    c = char.ConvertToUtf32(value[i], value[i + 1]); ++i;
                }
                if (c <= 127) n += .25;
                else if ((c >= 0x2e80 && c <= 0x9fff) || (c >= 0xac00 && c <= 0xd7af) ||
                    (c >= 0xf900 && c <= 0xfaff) || (c >= 0x20000 && c <= 0x323af)) n += .8;
                else n += 1;
            }
            return n;
        }
        internal void Update(MeterView m, long now) {
            var f = m.Frame; var u = m.Usage;
            if (u.id == null || u.log != "ready" || u.active != true || f.Speaker == null || f.Text == null) {
                Clear(); m.Status = u.id == null ? (u.log == "ambiguous" ? "ambiguous" : u.log == "unreadable" ? "unavailable" : "unbound") :
                    u.log != "ready" ? (u.log == "loading" ? "loading" : "unavailable") : u.active == false ? "complete" : "waiting";
                return;
            }
            string current = f.Window + "/" + u.id + "/" + u.turn + "/" + f.Speaker;
            if (key != current || now - last > 3000 || !f.Text.StartsWith(previous ?? "", StringComparison.Ordinal)) {
                Clear(); key = current; previous = f.Text; start = last = now; m.Status = "warming"; return;
            }
            if (now > last) spans.Add(new Interval { Start = last, End = now, Tokens = Estimate(f.Text, previous.Length) });
            previous = f.Text; last = now;
            long from = Math.Max(start, now - 3000);
            spans.RemoveAll(x => x.End <= from);
            if (now - from < 650) { m.Status = "warming"; return; }
            double total = 0;
            foreach (var x in spans) total += x.Tokens * (x.End - Math.Max(x.Start, from)) / (x.End - x.Start);
            if (total > 0) { m.Status = "streaming"; m.Rate = total * 1000 / (now - from); }
            else m.Status = "waiting";
        }
    }

    // The optional MCP side panel reads exactly one numeric snapshot. There are no commands.
    internal sealed class SnapshotPipe {
        internal static readonly string Sid = WindowsIdentity.GetCurrent().User.Value;
        private static string Safe(string value) { return Regex.Replace(value ?? "", @"[^a-zA-Z0-9_-]", "_").ToLowerInvariant(); }
        private readonly string name = "CodexTokenMonitor.v2." + Safe(Environment.GetEnvironmentVariable("USERDOMAIN")) + "." + Safe(Environment.UserName);
        private readonly Func<MeterView> latest;
        private readonly JavaScriptSerializer json = new JavaScriptSerializer();
        internal SnapshotPipe(Func<MeterView> latestView) { latest = latestView; }
        internal void Start() {
            var thread = new Thread(Serve) { IsBackground = true, Name = "Codex meter snapshot" }; thread.Start();
        }
        private void Serve() {
            var user = new SecurityIdentifier(Sid);
            var acl = new PipeSecurity();
            acl.SetAccessRuleProtection(true, false);
            acl.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid, null),
                PipeAccessRights.ReadWrite, AccessControlType.Deny));
            acl.AddAccessRule(new PipeAccessRule(user, PipeAccessRights.FullControl, AccessControlType.Allow));
            while (true) {
                try {
                    // Node opens named pipes duplex even for a read-only consumer.
                    using (var pipe = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous, 1024, 2048, acl)) {
                        pipe.WaitForConnection();
                        var m = latest();
                        bool isFresh = m != null && m.Usage.log == "ready" && Program.Clock.ElapsedMilliseconds - m.Time < 3000 &&
                            Native.Foreground() == m.Frame.Window;
                        var msg = isFresh ? json.Serialize(new { threadId = m.Usage.id, turn = m.Usage.turn, status = m.Status, rate = m.Rate }) : "{}";
                        var bytes = Encoding.ASCII.GetBytes(msg + "\n");
                        pipe.Write(bytes, 0, bytes.Length); pipe.Flush();
                        // Keep the instance alive until this reader has consumed the snapshot and closed its end.
                        pipe.ReadAsync(new byte[1], 0, 1).Wait(650);
                    }
                } catch (AggregateException) { /* client disconnected */ }
                catch (IOException) { Thread.Sleep(80); } catch (UnauthorizedAccessException) { Thread.Sleep(1500); }
            }
        }
    }
}
