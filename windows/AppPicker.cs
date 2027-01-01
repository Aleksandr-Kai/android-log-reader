using System;
using System.Collections.Generic;
using System.Drawing;
using System.Windows.Forms;

namespace AndroidLogReader
{
    /// <summary>
    /// Кнопка с окном выбора приложения: поиск по любой части имени и список.
    /// Стандартный ComboBox не подходит: его подсказки ищут только с начала имени.
    /// </summary>
    sealed class AppPicker : Button
    {
        public const string AllApps = "Все приложения";

        internal readonly SearchBox Search = new SearchBox { Dock = DockStyle.Top };
        internal readonly ListBox List = new ListBox
        {
            Dock = DockStyle.Fill, IntegralHeight = false, ScrollAlwaysVisible = true
        };
        internal readonly Label Summary = new Label { Dock = DockStyle.Bottom, AutoSize = false };
        internal readonly ToolStripDropDown Popup = new ToolStripDropDown();
        readonly Panel panel = new Panel();

        /// <summary>Имена приложений: сначала те, что есть в логе.</summary>
        public Func<List<string>> Names;
        /// <summary>Сколько первых имён из Names есть в логе.</summary>
        public int InLog;
        public event Action<string> Picked;

        string selected;
        List<string> names = new List<string>();
        int closedAt = Environment.TickCount - 1000;
        bool skipClick;

        public AppPicker()
        {
            Text = AllApps;
            TextAlign = ContentAlignment.MiddleLeft;
            AutoEllipsis = true;
            UseMnemonic = false;

            panel.Controls.Add(List);
            panel.Controls.Add(Summary);
            panel.Controls.Add(Search);
            Popup.Padding = Padding.Empty;
            Popup.Items.Add(new ToolStripControlHost(panel)
            {
                AutoSize = false, Margin = Padding.Empty, Padding = Padding.Empty
            });
            Popup.Closed += delegate(object o, ToolStripDropDownClosedEventArgs e)
            {
                if (e.CloseReason != ToolStripDropDownCloseReason.CloseCalled)
                    closedAt = Environment.TickCount;
            };

            Search.TextChanged += delegate { Refill(); };
            Search.Command = OnSearchKey;
            List.MouseClick += delegate(object s, MouseEventArgs e)
            {
                if (e.Button == MouseButtons.Left) Pick(List.IndexFromPoint(e.Location));
            };
        }

        /// <summary>Выбранное приложение; null означает все.</summary>
        public string Selected
        {
            get { return selected; }
            set { selected = value; Text = value ?? AllApps; }
        }

        public void SetPopupSize(int width, int height)
        {
            Padding = new Padding(0, 0, Font.Height, 0); // место для стрелки
            panel.Padding = new Padding(height / 70);
            Summary.Height = Summary.Font.Height + height / 70;
            Summary.TextAlign = ContentAlignment.BottomLeft;
            panel.Size = Popup.Items[0].Size = new Size(width, height);
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            // Нажатие на кнопку уже закрыло окно; щелчок не должен открыть его снова.
            skipClick = unchecked(Environment.TickCount - closedAt) < 150;
            base.OnMouseDown(e);
        }

        protected override void OnClick(EventArgs e)
        {
            base.OnClick(e);
            if (!skipClick) Open();
            skipClick = false;
        }

        protected override bool IsInputKey(Keys keys)
        {
            return keys == Keys.Down || base.IsInputKey(keys);
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            if (e.KeyCode == Keys.Down) { e.Handled = true; Open(); }
            base.OnKeyDown(e);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            int size = Font.Height / 4, x = Width - Font.Height, y = (Height - size) / 2;
            using (var brush = new SolidBrush(ForeColor))
                e.Graphics.FillPolygon(brush, new[]
                    { new Point(x - size, y), new Point(x + size, y), new Point(x, y + size) });
        }

        internal void Open()
        {
            names = Names();
            Search.Text = "";
            Refill();
            Popup.Show(this, 0, Height);
            Search.Focus();
        }

        void Refill()
        {
            string text = Search.Text.Trim();
            var rows = new List<object>();
            int inLog = 0;
            if (text.Length == 0) rows.Add(AllApps);
            int fixedRows = rows.Count;
            for (int i = 0; i < names.Count; i++)
            {
                if (names[i].IndexOf(text, StringComparison.OrdinalIgnoreCase) < 0) continue;
                rows.Add(names[i]);
                if (i < InLog) inLog++;
            }
            List.BeginUpdate();
            List.Items.Clear();
            List.Items.AddRange(rows.ToArray());
            int current = rows.IndexOf(selected ?? AllApps);
            // При поиске Enter выбирает первую найденную строку.
            List.SelectedIndex = current >= 0 && text.Length == 0 ? current : rows.Count > 0 ? 0 : -1;
            List.EndUpdate();
            int found = rows.Count - fixedRows;
            Summary.Text = found == 0 ? "Ничего не найдено"
                                      : "Есть в логе: " + inLog + ", всего: " + found;
        }

        bool OnSearchKey(Keys keys)
        {
            int page = Math.Max(1, List.ClientSize.Height / List.ItemHeight - 1);
            switch (keys)
            {
                case Keys.Down: Move(1); return true;
                case Keys.Up: Move(-1); return true;
                case Keys.PageDown: Move(page); return true;
                case Keys.PageUp: Move(-page); return true;
                case Keys.Enter: Pick(List.SelectedIndex); return true;
                case Keys.Escape: Popup.Close(); Focus(); return true;
            }
            return false;
        }

        new void Move(int step)
        {
            if (List.Items.Count == 0) return;
            List.SelectedIndex = Math.Max(0, Math.Min(List.Items.Count - 1, List.SelectedIndex + step));
        }

        void Pick(int index)
        {
            if (index < 0 || index >= List.Items.Count) return;
            string name = (string)List.Items[index];
            Popup.Close();
            Focus();
            Selected = name == AllApps ? null : name;
            if (Picked != null) Picked(selected);
        }

        /// <summary>Поле, которое отдаёт служебные клавиши списку раньше, чем меню.</summary>
        internal sealed class SearchBox : TextBox
        {
            public Func<Keys, bool> Command;

            protected override bool ProcessCmdKey(ref Message msg, Keys keys)
            {
                return Command(keys) || base.ProcessCmdKey(ref msg, keys);
            }
        }
    }
}
