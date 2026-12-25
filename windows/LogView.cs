// Список строк лога: рисует только видимую часть, поэтому не зависит от размера лога.
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows.Forms;

namespace AndroidLogReader
{
    public sealed class Palette
    {
        public Color Back, Fore, Dim, Selection, Header, Hit;
        public Color[] Levels, Tags, Syntax, Tints;

        static Color[] Parse(string list)
        {
            return Array.ConvertAll(list.Split(new[] { ' ' }), ColorTranslator.FromHtml);
        }

        static Color Blend(Color a, Color b, double k)
        {
            return Color.FromArgb((int)(a.R + (b.R - a.R) * k), (int)(a.G + (b.G - a.G) * k),
                                  (int)(a.B + (b.B - a.B) * k));
        }

        Palette(string basic, string levels, string tags, string syntax)
        {
            Color[] c = Parse(basic);
            Back = c[0]; Fore = c[1]; Dim = c[2]; Selection = c[3]; Header = c[4]; Hit = c[5];
            Levels = Parse(levels);
            Tags = Parse(tags);
            Syntax = Parse(syntax);
            Tints = Array.ConvertAll(Levels, x => Back);
            for (int i = 3; i < 6; i++) Tints[i] = Blend(Back, Levels[i], i == 3 ? 0.08 : 0.15);
        }

        public static readonly Palette Dark = new Palette(
            "#1b1d21 #d5d8de #8a909b #34507a #2a2d33 #ffe066",
            "#8f96a3 #6cb2f7 #7ccf83 #f0c04c #ff7b72 #ff9ae0",
            "#7fc8f8 #f6a97a #9ddb8a #d6a4f5 #f2d06b #6fdcc8 " +
            "#f59ab5 #a9b8ff #c8d46a #e8b39a #7ee0a8 #d9b8d4",
            "#7aa8ff #6fc3df #ff8f86 #c3d98b #e0a878");

        public static readonly Palette Light = new Palette(
            "#ffffff #24292f #666d76 #bcd7fb #eceef1 #ffd633",
            "#666d76 #0b62c4 #1a7534 #8a5a00 #c4232c #a3128a",
            "#0b62a4 #a34a08 #2d7a1f #7d3ab0 #7d6200 #0a7566 " +
            "#b02a5b #4350c0 #5c6a00 #94502f #15774a #84467c",
            "#1f55c8 #0a6c86 #b3202a #4b6b12 #9a4d10");
    }

    public sealed class LogView : Control
    {
        const TextFormatFlags Flags = TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix |
            TextFormatFlags.SingleLine | TextFormatFlags.VerticalCenter |
            TextFormatFlags.PreserveGraphicsClipping;
        const int MessageColumn = 5, HitClass = 6;

        // Порядок групп совпадает с порядком Palette.Syntax.
        static readonly Regex SyntaxRegex = new Regex(
            @"(\b(?:https?|wss?|content|file)://[^\s""'<>)]+)" +
            @"|(\([\w$.<>-]+\.(?:java|kt|cpp|cc|c|dart|js):[0-9]+\))" +
            @"|(\b(?:[a-zA-Z_][\w$]*\.)*[A-Z][\w$]*(?:Exception|Error)\b" +
            @"|FATAL EXCEPTION|\bCaused by\b)" +
            @"|(""[^""]*"")" +
            @"|((?<![\w.])-?(?:0x[0-9a-fA-F]+|[0-9]+(?:\.[0-9]+)?)(?![\w.]))",
            RegexOptions.Compiled | RegexOptions.CultureInvariant);

        static readonly string[] Titles = { "Время", "PID", "Приложение", "", "Тег", "Сообщение" };
        readonly int[] widths = new int[MessageColumn];
        readonly VScrollBar bar = new VScrollBar { Dock = DockStyle.Right };
        readonly HashSet<long> selected = new HashSet<long>();
        readonly int pad;
        Font font, bold;
        int rowHeight, charWidth, top, resizing = -1, resizeFrom, resizeWidth;
        bool monospace, follow = true;
        long anchor = -1, focus = -1;
        int wheelRest;

        public List<Entry> Rows = new List<Entry>();
        public Regex Query;
        public Func<Entry, string> ProcessName = e => "";
        public event Action SelectionChanged = delegate { }, FollowChanged = delegate { };
        public event Action<Entry, Point> RowContext = delegate { };
        Palette palette = Palette.Dark;

        public LogView(float scale)
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint |
                     ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw |
                     ControlStyles.Selectable, true);
            TabStop = true;
            pad = (int)(5 * scale);
            font = LogFont();
            bold = new Font(font, FontStyle.Bold);
            string wide = new string('W', 100), thin = new string('i', 100);
            Size size = Measure(wide);
            monospace = size.Width == Measure(thin).Width;
            charWidth = Math.Max(1, size.Width / 100);
            rowHeight = size.Height + Math.Max(2, (int)(3 * scale));
            int[] chars = { 12, 6, 22, 1, 23 };
            for (int i = 0; i < chars.Length; i++) widths[i] = chars[i] * charWidth + 2 * pad;
            bar.Scroll += delegate(object s, ScrollEventArgs e)
            {
                if (e.Type != ScrollEventType.EndScroll) Follow = false;
                top = e.NewValue;
                Invalidate();
            };
            Controls.Add(bar);
        }

        public static Font LogFont()
        {
            var f = new Font("Consolas", 9.75f);
            return f.Name == "Consolas" ? f : new Font(FontFamily.GenericMonospace, 9.75f);
        }

        static readonly Size NoLimit = new Size(int.MaxValue, int.MaxValue);
        Size Measure(string s) { return TextRenderer.MeasureText(s, font, NoLimit, Flags); }

        public Palette Colors
        {
            get { return palette; }
            set { palette = value; Invalidate(); }
        }

        public bool Follow
        {
            get { return follow; }
            set
            {
                if (follow == value) return;
                follow = value;
                if (follow) ScrollTo(Rows.Count);
                FollowChanged();
            }
        }

        public int SelectedCount { get { return selected.Count; } }
        public int TopRow { get { return top; } }
        int Page { get { return Math.Max(1, Height / rowHeight - 1); } }

        public static int IndexOf(List<Entry> rows, long seq)
        {
            int lo = 0, hi = rows.Count;
            while (lo < hi)
            {
                int mid = (lo + hi) / 2;
                if (rows[mid].Seq < seq) lo = mid + 1; else hi = mid;
            }
            return lo;
        }

        // -------------------------------------------------------- данные

        /// <summary>Новый набор строк; место просмотра и выделение сохраняются.</summary>
        public void SetRows(List<Entry> rows)
        {
            long seq = top < Rows.Count ? Rows[top].Seq : 0;
            Rows = rows;
            int before = selected.Count;
            if (before > 0)
            {
                var alive = new HashSet<long>();
                foreach (Entry e in rows) if (selected.Contains(e.Seq)) alive.Add(e.Seq);
                selected.IntersectWith(alive);
            }
            ScrollTo(follow ? rows.Count : IndexOf(rows, seq));
            if (selected.Count != before) SelectionChanged();
        }

        public void Append(List<Entry> rows, long firstSeq)
        {
            Rows.AddRange(rows);
            int dropped = IndexOf(Rows, firstSeq);
            if (dropped > 0)
            {
                Rows.RemoveRange(0, dropped);
                if (selected.RemoveWhere(s => s < firstSeq) > 0) SelectionChanged();
            }
            if (rows.Count > 0 || dropped > 0) ScrollTo(follow ? Rows.Count : top - dropped);
        }

        void ScrollTo(int row)
        {
            top = Math.Max(0, Math.Min(row, Rows.Count - Page));
            bar.Enabled = Rows.Count > Page;
            bar.Maximum = Math.Max(0, Rows.Count - 1);
            bar.LargeChange = Page;
            bar.Value = Math.Min(top, bar.Maximum);
            Invalidate();
        }

        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);
            if (rowHeight > 0) ScrollTo(follow ? Rows.Count : top);
        }

        // -------------------------------------------------------- выделение

        public List<Entry> SelectedEntries(int limit)
        {
            var result = new List<Entry>();
            if (selected.Count == 0) return result;
            foreach (Entry e in Rows)
            {
                if (result.Count >= limit) break;
                if (selected.Contains(e.Seq)) result.Add(e);
            }
            return result;
        }

        public int FocusIndex
        {
            get
            {
                if (selected.Count == 0) return -1;
                int i = IndexOf(Rows, focus);
                return i < Rows.Count && Rows[i].Seq == focus ? i : -1;
            }
        }

        public void Select(int index, bool extend, bool toggle)
        {
            if (index < 0 || index >= Rows.Count) return;
            long seq = Rows[index].Seq;
            if (extend && anchor >= 0)
            {
                int from = Math.Min(IndexOf(Rows, anchor), Rows.Count - 1);
                if (!toggle) selected.Clear();
                for (int i = Math.Min(from, index); i <= Math.Max(from, index); i++)
                    selected.Add(Rows[i].Seq);
            }
            else
            {
                if (!toggle) selected.Clear();
                if (!toggle || !selected.Remove(seq)) selected.Add(seq);
                anchor = seq;
            }
            focus = seq;
            Follow = false;
            if (index < top) ScrollTo(index);
            else if (index >= top + Page) ScrollTo(index - Page + 1);
            Invalidate();
            SelectionChanged();
        }

        public void CopySelection()
        {
            var sb = new StringBuilder();
            foreach (Entry e in SelectedEntries(int.MaxValue)) sb.AppendLine(e.ToString());
            if (sb.Length == 0) return;
            try { Clipboard.SetText(sb.ToString()); }
            catch (System.Runtime.InteropServices.ExternalException) { } // буфер занят
        }

        // -------------------------------------------------------- ввод

        int RowAt(int y) { return y < rowHeight ? -1 : top + y / rowHeight - 1; }

        int EdgeAt(int x)
        {
            int edge = 0;
            for (int i = 0; i < widths.Length; i++)
            {
                edge += widths[i];
                if (i != 3 && Math.Abs(x - edge) <= pad) return i;
            }
            return -1;
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            Focus();
            if (e.Y < rowHeight)
            {
                resizing = e.Button == MouseButtons.Left ? EdgeAt(e.X) : -1;
                if (resizing >= 0) { resizeFrom = e.X; resizeWidth = widths[resizing]; }
                return;
            }
            int row = RowAt(e.Y);
            if (row >= Rows.Count) return;
            if (e.Button == MouseButtons.Left)
                Select(row, (ModifierKeys & Keys.Shift) != 0, (ModifierKeys & Keys.Control) != 0);
            else if (e.Button == MouseButtons.Right)
            {
                if (!selected.Contains(Rows[row].Seq)) Select(row, false, false);
                RowContext(Rows[row], e.Location);
            }
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (resizing >= 0)
            {
                widths[resizing] = Math.Max(3 * pad, resizeWidth + e.X - resizeFrom);
                Invalidate();
                return;
            }
            Cursor = e.Y < rowHeight && EdgeAt(e.X) >= 0 ? Cursors.VSplit : Cursors.Default;
            if (e.Button != MouseButtons.Left || !Capture || selected.Count == 0) return;
            int row = Math.Max(0, Math.Min(e.Y < rowHeight ? top - 1 : RowAt(e.Y), Rows.Count - 1));
            if (row < Rows.Count && Rows[row].Seq != focus) Select(row, true, false);
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            resizing = -1;
        }

        protected override void OnMouseWheel(MouseEventArgs e)
        {
            base.OnMouseWheel(e);
            if (e.Delta > 0) Follow = false;
            int lines = SystemInformation.MouseWheelScrollLines;
            if (lines <= 0) lines = Page; // «прокручивать на экран»
            wheelRest += e.Delta * lines;
            int rows = wheelRest / 120;
            wheelRest -= rows * 120;
            if (rows != 0) ScrollTo(top - rows);
        }

        protected override bool IsInputKey(Keys keyData)
        {
            switch (keyData & Keys.KeyCode)
            {
                case Keys.Up: case Keys.Down: case Keys.PageUp:
                case Keys.PageDown: case Keys.Home: case Keys.End:
                    return true;
            }
            return base.IsInputKey(keyData);
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            base.OnKeyDown(e);
            if (e.Control && e.KeyCode == Keys.C) { CopySelection(); e.Handled = true; return; }
            if (e.Control && e.KeyCode == Keys.A)
            {
                foreach (Entry row in Rows) selected.Add(row.Seq);
                if (Rows.Count > 0) { Follow = false; focus = Rows[Rows.Count - 1].Seq; }
                Invalidate();
                SelectionChanged();
                e.Handled = true;
                return;
            }
            if (Rows.Count == 0) return;
            int current = FocusIndex, target;
            if (current < 0) current = Math.Min(top, Rows.Count - 1);
            switch (e.KeyCode)
            {
                case Keys.Up: target = current - 1; break;
                case Keys.Down: target = current + 1; break;
                case Keys.PageUp: target = current - Page; break;
                case Keys.PageDown: target = current + Page; break;
                case Keys.Home: target = 0; break;
                case Keys.End: target = Rows.Count - 1; break;
                default: return;
            }
            Select(Math.Max(0, Math.Min(target, Rows.Count - 1)), e.Shift, false);
            e.Handled = true;
        }

        // -------------------------------------------------------- отрисовка

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.Clear(palette.Back);
            int right = Width - bar.Width;
            for (int i = 0; i <= Height / rowHeight; i++)
            {
                int row = top + i;
                if (row >= Rows.Count) break;
                PaintRow(g, Rows[row], (i + 1) * rowHeight, right);
            }
            FillRect(g, palette.Header, new Rectangle(0, 0, right, rowHeight));
            int x = 0;
            using (var line = new Pen(palette.Dim))
                for (int i = 0; i < Titles.Length; i++)
                {
                    int w = i < MessageColumn ? widths[i] : right - x;
                    DrawText(g, Titles[i], font, palette.Fore, x, 0, w);
                    x += w;
                    if (i < MessageColumn) g.DrawLine(line, x - 1, 3, x - 1, rowHeight - 4);
                }
        }

        static void FillRect(Graphics g, Color color, Rectangle r)
        {
            using (var brush = new SolidBrush(color)) g.FillRectangle(brush, r);
        }

        void DrawText(Graphics g, string text, Font f, Color color, int x, int y, int width)
        {
            if (text.Length == 0 || width <= 2 * pad) return;
            if (text.Length > 1000) text = text.Substring(0, 1000);
            TextRenderer.DrawText(g, text, f, new Rectangle(x + pad, y, width - 2 * pad, rowHeight),
                color, Flags | TextFormatFlags.EndEllipsis);
        }

        static int TagColor(string tag)
        {
            uint hash = 2166136261; // FNV-1a: одинаковый цвет тега при каждом запуске
            foreach (char c in tag) hash = unchecked((hash ^ c) * 16777619);
            return (int)(hash % 12);
        }

        void PaintRow(Graphics g, Entry e, int y, int right)
        {
            bool isSelected = selected.Contains(e.Seq);
            Color level = palette.Levels[e.Level];
            Color back = isSelected ? palette.Selection : palette.Tints[e.Level];
            if (back != palette.Back) FillRect(g, back, new Rectangle(0, y, right, rowHeight));
            int x = 0;
            DrawText(g, e.Time, font, palette.Dim, x, y, widths[0]);
            x += widths[0];
            DrawText(g, e.Pid.ToString(), font, palette.Dim, x, y, widths[1]);
            x += widths[1];
            DrawText(g, ProcessName(e), font, palette.Dim, x, y, widths[2]);
            x += widths[2];
            FillRect(g, level, new Rectangle(x, y, widths[3], rowHeight));
            DrawText(g, LogParser.Levels[e.Level].ToString(), bold, palette.Back, x, y, widths[3]);
            x += widths[3];
            DrawRuns(g, e.Tag, false, font, palette.Tags[TagColor(e.Tag)], x, y, widths[4]);
            x += widths[4];
            Color text = e.Level == 0 ? palette.Dim : e.Level < 3 ? palette.Fore : level;
            DrawRuns(g, e.Msg, true, e.Level == 5 ? bold : font, text, x, y, right - x);
        }

        /// <summary>Текст с подсветкой: 0 обычный, 1..5 синтаксис, 6 найденное.</summary>
        void DrawRuns(Graphics g, string text, bool syntax, Font f, Color color,
                      int x, int y, int width)
        {
            // Невидимый хвост не разбираем: полный текст есть в нижней панели.
            int limit = Math.Max(0, width) / charWidth + 2;
            if (!monospace) limit *= 3;
            string head = text.Length > limit + 200 ? text.Substring(0, limit + 200) : text;
            var classes = new byte[head.Length];
            bool plain = true;
            if (syntax)
                foreach (Match m in SyntaxRegex.Matches(head))
                    for (byte k = 1; k <= 5; k++)
                        if (m.Groups[k].Success)
                        {
                            for (int i = m.Index; i < m.Index + m.Length; i++) classes[i] = k;
                            plain = false;
                            break;
                        }
            if (Query != null)
                try
                {
                    foreach (Match m in Query.Matches(head))
                        for (int i = m.Index; i < m.Index + m.Length; i++)
                        {
                            classes[i] = HitClass;
                            plain = false;
                        }
                }
                catch (RegexMatchTimeoutException) { }
            if (plain) { DrawText(g, text, f, color, x, y, width); return; }

            int left = x + pad, end = x + width - pad;
            for (int start = 0; start < head.Length && left < end; )
            {
                int stop = start + 1;
                while (stop < head.Length && classes[stop] == classes[start]) stop++;
                string part = head.Substring(start, stop - start);
                int w = RunWidth(part);
                byte kind = classes[start];
                var area = new Rectangle(left, y, Math.Min(w, end - left), rowHeight);
                if (kind == HitClass) FillRect(g, palette.Hit, area);
                Color c = kind == 0 ? color
                        : kind == HitClass ? Palette.Dark.Back : palette.Syntax[kind - 1];
                TextRenderer.DrawText(g, part, kind == 3 ? bold : f, area, c, Flags);
                left += w;
                start = stop;
            }
        }

        int RunWidth(string s)
        {
            if (monospace)
            {
                bool simple = true;
                foreach (char c in s) if (c > '\u04ff') { simple = false; break; }
                if (simple) return s.Length * charWidth;
            }
            return Measure(s).Width;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) { font.Dispose(); bold.Dispose(); }
            base.Dispose(disposing);
        }
    }
}
