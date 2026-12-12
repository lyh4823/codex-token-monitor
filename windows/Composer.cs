using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows.Automation;
using AE = System.Windows.Automation.AutomationElement;
using Rect = System.Windows.Rect;

namespace CodexMeter {
    internal sealed class Frame {
        internal IntPtr Window;
        // An empty slot suppresses drawing, not sampling.
        internal Rectangle Slot;
        internal Rectangle Icon {
            get { return new Rectangle(Slot.Right - Slot.Height, Slot.Top, Slot.Height, Slot.Height); }
        }
        internal int Dpi;
        internal string Title, Route, Speaker, Text;
    }

    internal sealed class Composer {
        private static readonly TreeWalker Raw = TreeWalker.RawViewWalker;
        private const string Uuid = @"([0-9a-f]{8}(?:-[0-9a-f]{4}){3}-[0-9a-f]{12})";
        private static readonly Regex LocalRoute = new Regex(@"(?:/(?:local|threads?)/|[?&](?:thread_id|threadId)=)" + Uuid + @"(?=[/?&#]|$)", RegexOptions.IgnoreCase);
        private static readonly Regex ThreadElement = new Regex(@"^(?:thread|conversation|composer)[-_:]" + Uuid + "$", RegexOptions.IgnoreCase);
        private static readonly Regex Markdown = new Regex(@"(?:^|\s)(?:Paragraph|List|ListItem|Heading(?:[1-6])?|CodeBlock|CodeBlockRoot|FencedCode|Blockquote|BlockQuote|Table|TableWrapper|Preformatted|DisplayMath|MathBlock|HorizontalRule)[-_]", RegexOptions.IgnoreCase);
        private readonly CacheRequest geometry = Cache(AE.NameProperty, AE.ControlTypeProperty, AE.ClassNameProperty, AE.BoundingRectangleProperty, AE.IsOffscreenProperty, AE.HasKeyboardFocusProperty);
        private readonly CacheRequest transcript;
        private AE cachedScroll, document, cachedEditor, toolbar;
        private IntPtr cachedWindow;
        private string cachedTitle, cachedUrl;
        private long refreshAt;
        private static readonly Condition Controls = new OrCondition(TypeIs(ControlType.Edit), TypeIs(ControlType.Image),
            TypeIs(ControlType.Button), TypeIs(ControlType.ComboBox), TypeIs(ControlType.CheckBox), TypeIs(ControlType.SplitButton));

        internal Composer() {
            transcript = Cache(AE.NameProperty, AE.ClassNameProperty, AE.ControlTypeProperty, AE.RuntimeIdProperty);
            transcript.TreeScope = TreeScope.Subtree;
            transcript.TreeFilter = Automation.RawViewCondition;
        }
        private static CacheRequest Cache(params AutomationProperty[] properties) {
            var request = new CacheRequest();
            foreach (var p in properties) request.Add(p);
            return request;
        }
        private static Condition TypeIs(ControlType type) { return new PropertyCondition(AE.ControlTypeProperty, type); }
        private static bool Has(string s, string part) { return s != null && s.IndexOf(part, StringComparison.OrdinalIgnoreCase) >= 0; }
        private static Rectangle Pixels(Rect r) {
            if (r.IsEmpty) return Rectangle.Empty;
            return Rectangle.FromLTRB((int)Math.Floor(r.Left), (int)Math.Floor(r.Top), (int)Math.Ceiling(r.Right), (int)Math.Ceiling(r.Bottom));
        }
        private static bool WithinDocument(AE editor, AE doc) {
            for (AE p = editor; p != null; p = Raw.GetParent(p)) {
                if (p.Current.ControlType == ControlType.Document) return Automation.Compare(p, doc);
            }
            return false;
        }
        private static bool IsRing(AE e) {
            var c = e.Cached;
            return c.ControlType == ControlType.Image &&
                (Has(c.Name, "Context usage") || Has(c.Name, "Context window") || Has(c.Name, "上下文用量") || Has(c.Name, "上下文使用") ||
                 Has(c.Name, "背景信息用量") || Has(c.Name, "背景信息使用") || Has(c.ClassName, "text-codex-description") && Has(c.ClassName, "icon-xs"));
        }
        private static Rectangle Position(AE editor, List<AE> controls, int dpi) {
            var edit = Pixels(editor.Cached.BoundingRectangle);
            double scale = dpi / 96.0;
            int size = (int)Math.Round(20 * scale), gap = (int)Math.Ceiling(7 * scale);
            var row = controls.Where(e => {
                var r = Pixels(e.Cached.BoundingRectangle);
                return !e.Cached.IsOffscreen && !r.IsEmpty && r.Left >= edit.Left - 10 * scale &&
                    r.Right <= edit.Right + 12 * scale && r.Top >= edit.Bottom - 10 * scale && r.Top < edit.Bottom + 55 * scale;
            }).ToList();
            var ring = row.Where(IsRing).OrderBy(e => Math.Abs(Pixels(e.Cached.BoundingRectangle).Top - edit.Bottom)).FirstOrDefault();
            var model = row.FirstOrDefault(e => (e.Cached.ControlType == ControlType.Button || e.Cached.ControlType == ControlType.ComboBox) &&
                (Has(e.Cached.Name, "GPT-") || Has(e.Cached.Name, "选择模型") || Has(e.Cached.Name, "Select model") || Has(e.Cached.Name, "Switch model")));
            if (ring == null && model == null) return Rectangle.Empty;
            var anchor = Pixels((ring ?? model).Cached.BoundingRectangle);
            var align = Pixels((model ?? ring).Cached.BoundingRectangle);
            if (align.Bottom <= anchor.Top || align.Top >= anchor.Bottom) align = anchor;
            int top = align.Top + (align.Height - size) / 2;
            if (top < edit.Bottom) return Rectangle.Empty;

            // Keep one contiguous gap on the toolbar. Merge overlapping button/icon
            // bounds as we go. The rightmost gap wins a tie, next to the context ring.
            int right = Math.Min(edit.Right, anchor.Left);
            var occupied = row.Select(e => Pixels(e.Cached.BoundingRectangle))
                .Where(r => r.Top < top + size && r.Bottom > top && r.Right > edit.Left && r.Left < right)
                .OrderBy(r => r.Left);
            int left = edit.Left;
            var best = Rectangle.Empty;
            // Include the final gap up to the anchor, even if no other buttons were found.
            foreach (var r in occupied.Concat(new[] { new Rectangle(right, top, 0, size) })) {
                int width = r.Left - left - 2 * gap;
                if (width >= size && width >= best.Width)
                    best = new Rectangle(left + gap, top, width, size);
                left = Math.Max(left, r.Right);
            }
            return best;
        }

        private void Reset() {
            document = cachedEditor = toolbar = cachedScroll = null;
            refreshAt = 0;
        }
        private static string Url(AE doc) {
            return doc.GetCurrentPropertyValue(ValuePattern.ValueProperty, true) as string;
        }
        internal bool StillCurrent(Frame frame) {
            return document != null && document.Current.Name == frame.Title && Url(document) == cachedUrl;
        }
        internal Frame Read(IntPtr hwnd, int dpi, bool readText) {
            if (cachedWindow != hwnd || Program.Clock.ElapsedMilliseconds >= refreshAt) Reset();
            cachedWindow = hwnd;
            try { return ReadCore(hwnd, dpi, readText); }
            catch (ElementNotAvailableException) { Reset(); return ReadCore(hwnd, dpi, readText); }
            catch (InvalidOperationException) { Reset(); return null; }
        }
        private Frame ReadCore(IntPtr hwnd, int dpi, bool readText) {
            if (document == null) {
                document = AE.FromHandle(hwnd).FindFirst(TreeScope.Descendants, TypeIs(ControlType.Document));
                refreshAt = Program.Clock.ElapsedMilliseconds + 12000;
            }
            var doc = document;
            if (doc == null) return null;
            string title = doc.Current.Name, url = Url(doc);
            if (!string.IsNullOrEmpty(url) && !url.StartsWith("app://", StringComparison.OrdinalIgnoreCase) &&
                !url.StartsWith("codex://threads/", StringComparison.OrdinalIgnoreCase)) return null;
            if (title != cachedTitle || url != cachedUrl) {
                cachedEditor = toolbar = cachedScroll = null;
                cachedTitle = title; cachedUrl = url;
            }
            AE editor = null;
            List<AE> controls = null;
            if (cachedEditor != null && toolbar != null) {
                var candidate = cachedEditor.GetUpdatedCache(geometry);
                if (!candidate.Cached.IsOffscreen && candidate.Cached.BoundingRectangle.Width > 60 &&
                    Has(candidate.Cached.ClassName, "ProseMirror")) {
                    using (geometry.Activate()) controls = toolbar.FindAll(TreeScope.Descendants, Controls).Cast<AE>().ToList();
                    if (controls.Any(e => e.Cached.ControlType == ControlType.Edit && Automation.Compare(e, candidate)) &&
                        controls.Any(e => e.Cached.ControlType == ControlType.Button)) editor = candidate;
                }
            }
            if (editor == null) {
                cachedScroll = null;
                using (geometry.Activate()) controls = doc.FindAll(TreeScope.Descendants, Controls).Cast<AE>().ToList();
                var editors = controls.Where(e => e.Cached.ControlType == ControlType.Edit && !e.Cached.IsOffscreen &&
                    Has(e.Cached.ClassName, "ProseMirror") && e.Cached.BoundingRectangle.Width > 60 && WithinDocument(e, doc)).ToList();
                editor = editors.Count == 1 ? editors[0] : editors.FirstOrDefault(e => e.Cached.HasKeyboardFocus);
                if (editor == null) { Reset(); return null; }
                cachedEditor = editors.Count == 1 ? editor : null;
                toolbar = TreeWalker.ControlViewWalker.GetParent(editor);
                if (toolbar != null && (toolbar.Current.ControlType == ControlType.Document ||
                    toolbar.Current.BoundingRectangle.Height > editor.Cached.BoundingRectangle.Height + 240 * dpi / 96.0)) toolbar = null;
            }
            var slot = Position(editor, controls, dpi);
            var match = LocalRoute.Match(url ?? "");
            if (!match.Success) match = ThreadElement.Match(editor.Current.AutomationId ?? "");
            if (!match.Success) match = ThreadElement.Match(doc.Current.AutomationId ?? "");
            var frame = new Frame { Window = hwnd, Slot = slot, Dpi = dpi, Title = title,
                Route = match.Success ? match.Groups[1].Value : null };
            if (readText) {
                try {
                    if (cachedScroll == null) cachedScroll = FindScroll(editor);
                    if (cachedScroll != null) ReadReply(cachedScroll.GetUpdatedCache(transcript), frame);
                } catch (ElementNotAvailableException) { cachedScroll = null; }
            }
            return frame;
        }

        private static AE FindScroll(AE editor) {
            // The composer and transcript are siblings in some layouts, cousins in others.
            AE layout = editor;
            for (int n = 0; n < 36 && layout != null; ++n, layout = Raw.GetParent(layout)) {
                if (Has(layout.Current.ClassName, "group/thread-scroll-layout")) break;
                if (Has(layout.Current.ClassName, "thread-scroll-container")) return layout;
                if (layout.Current.ControlType == ControlType.Document) break;
            }
            if (layout == null) return null;
            var queue = new Queue<AE>(); queue.Enqueue(layout);
            for (int visit = 0; queue.Count > 0 && visit < 350; ++visit) {
                var node = queue.Dequeue();
                var c = node.Current;
                if (Has(c.ClassName, "thread-scroll-container")) return node;
                if ((c.ControlType == ControlType.Document && node != layout) || c.ControlType == ControlType.Edit ||
                    c.ControlType == ControlType.Button || c.ControlType == ControlType.Text || Has(c.ClassName, "sidebar-item")) continue;
                for (var ch = Raw.GetFirstChild(node); ch != null; ch = Raw.GetNextSibling(ch)) queue.Enqueue(ch);
            }
            return null;
        }

        private static bool FindLastSpeaker(AE node, out AE group, out int index) {
            group = null; index = -1;
            if (node.Cached.ControlType == ControlType.Document) return false;
            var children = node.CachedChildren;
            if (children == null) return false;
            for (int i = children.Count - 1; i >= 0; --i) {
                var child = children[i];
                if (SpeakerHeading(child)) { group = node; index = i; return true; }
                if (!Ignore(child) && FindLastSpeaker(child, out group, out index)) return true;
            }
            return false;
        }
        private static bool SpeakerHeading(AE e) {
            var c = e.Cached;
            return Has(c.ClassName, "sr-only") && Has(c.ClassName, "print:font-bold") && !string.IsNullOrWhiteSpace(c.Name);
        }
        private static bool IsAssistant(string name) {
            return Has(name, "ChatGPT") || Has(name, "Codex") || Has(name, "Assistant") || Has(name, "助手");
        }
        private static bool Ignore(AE e) {
            var c = e.Cached;
            return c.ControlType == ControlType.Document || c.ControlType == ControlType.Button || c.ControlType == ControlType.Edit ||
                c.ControlType == ControlType.StatusBar || c.ControlType == ControlType.Image || c.ControlType == ControlType.Menu ||
                Has(c.ClassName, "sr-only") || Has(c.ClassName, "activity-") || Has(c.ClassName, "group/activity") ||
                Has(c.ClassName, "bg-user-message") || Has(c.ClassName, "text-xs text-tertiary");
        }
        private static void AppendMarkdown(AE node, StringBuilder text, bool inBlock) {
            if (Ignore(node) || text.Length > 262144) return;
            var c = node.Cached;
            inBlock = inBlock || Markdown.IsMatch(c.ClassName ?? "");
            var children = node.CachedChildren;
            if (children == null || children.Count == 0) {
                if (inBlock && (c.ControlType == ControlType.Text || c.ControlType == ControlType.Hyperlink)) text.Append(c.Name);
                return;
            }
            if (!inBlock && Has(c.ClassName, "outline-none")) return; // tool cards may contain formatted text.
            foreach (AE ch in children) AppendMarkdown(ch, text, inBlock);
        }
        private static void ReadReply(AE scroll, Frame f) {
            AE owner; int index;
            // The raw tree can flatten several turns into one group. Work back from the last actual speaker.
            if (!FindLastSpeaker(scroll, out owner, out index)) return;
            var heading = owner.CachedChildren[index];
            if (!IsAssistant(heading.Cached.Name)) return;
            var id = heading.GetCachedPropertyValue(AE.RuntimeIdProperty) as int[];
            if (id == null || id.Length == 0) return;
            var buffer = new StringBuilder();
            var siblings = owner.CachedChildren;
            for (int i = index + 1; i < siblings.Count && buffer.Length <= 262144; ++i) {
                if (SpeakerHeading(siblings[i]) || Has(siblings[i].Cached.ClassName, "bg-user-message")) break;
                AppendMarkdown(siblings[i], buffer, false);
            }
            if (buffer.Length == 0 || buffer.Length > 262144) return;
            f.Speaker = string.Join(".", id); f.Text = buffer.ToString();
        }
    }
}
