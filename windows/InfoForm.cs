// Окно «Сведения об устройстве». Команды идут параллельно, meminfo самая долгая.
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Threading;
using System.Windows.Forms;

namespace AndroidLogReader
{
    public sealed class InfoForm : Form
    {
        readonly Adb adb;
        readonly string serial;
        readonly float scale;
        readonly TableLayoutPanel[] grids = new TableLayoutPanel[DeviceInfo.Sections.Length];
        readonly Button refresh = new Button { Text = "Обновить (F5)", AutoSize = true };
        readonly Font heading;
        internal int Loading;

        public InfoForm(Adb adb, string serial, float scale)
        {
            this.adb = adb;
            this.serial = serial;
            this.scale = scale;
            Text = "Сведения об устройстве";
            Font = SystemFonts.MessageBoxFont;
            heading = new Font(Font.FontFamily, Font.Size + 2, FontStyle.Bold);
            BackColor = SystemColors.Window;
            ForeColor = SystemColors.WindowText;
            StartPosition = FormStartPosition.CenterParent;
            ShowInTaskbar = false;
            MinimizeBox = MaximizeBox = false;
            KeyPreview = true;
            ClientSize = new Size(S(500), S(660));
            var box = new TableLayoutPanel
            {
                Dock = DockStyle.Fill, AutoScroll = true, ColumnCount = 1, Padding = new Padding(S(12))
            };
            box.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            for (int i = 0; i < grids.Length; i++)
            {
                box.Controls.Add(new Label
                {
                    Text = DeviceInfo.Sections[i].Title, Font = heading, AutoSize = true,
                    Margin = new Padding(0, S(8), 0, S(2))
                });
                grids[i] = new TableLayoutPanel
                {
                    AutoSize = true, ColumnCount = 2, Dock = DockStyle.Top, Margin = new Padding(0)
                };
                grids[i].ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, S(150)));
                grids[i].ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
                Fill(grids[i], Message("Загрузка…"));
                box.Controls.Add(grids[i]);
            }
            refresh.Margin = new Padding(0, S(14), 0, 0);
            refresh.Click += delegate { Reload(); };
            box.Controls.Add(refresh);
            Controls.Add(box);
            Shown += delegate { Reload(); };
        }

        int S(int px) { return (int)(px * scale); }

        static List<InfoRow> Message(string text)
        {
            return new List<InfoRow> { new InfoRow(text, "") };
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            base.OnKeyDown(e);
            if (e.KeyCode == Keys.Escape) Close();
            else if (e.KeyCode == Keys.F5) Reload();
        }

        internal void Reload()
        {
            if (Loading > 0) return;
            Loading = grids.Length;
            refresh.Enabled = false;
            for (int i = 0; i < grids.Length; i++)
            {
                int index = i;
                new Thread(delegate() { Load(index); }) { IsBackground = true }.Start();
            }
        }

        new void Load(int index)
        {
            List<InfoRow> rows;
            try
            {
                InfoSection section = DeviceInfo.Sections[index];
                rows = section.Parse(adb.Shell(serial, section.Command, 30000));
                if (rows.Count == 0) rows = Message("Нет данных");
            }
            catch (Exception) { rows = Message("Не удалось получить данные"); }
            try
            {
                BeginInvoke((Action)delegate
                {
                    Fill(grids[index], rows);
                    Loading--;
                    refresh.Enabled = Loading == 0;
                });
            }
            catch (InvalidOperationException) { } // окно уже закрыто
        }

        void Fill(TableLayoutPanel grid, List<InfoRow> rows)
        {
            grid.SuspendLayout();
            while (grid.Controls.Count > 0) grid.Controls[0].Dispose();
            int line = 0;
            foreach (InfoRow row in rows)
            {
                var title = new Label
                {
                    Text = row.Title, AutoSize = true, ForeColor = SystemColors.GrayText,
                    Margin = new Padding(0, S(3), 0, S(3))
                };
                grid.Controls.Add(title, 0, line);
                if (row.Value.Length == 0) grid.SetColumnSpan(title, 2);
                else grid.Controls.Add(new Label
                {
                    Text = row.Value, AutoSize = true, Margin = new Padding(0, S(3), 0, S(3))
                }, 1, line);
                line++;
                if (row.Share < 0) continue;
                double share = Math.Min(1, row.Share);
                var bar = new Panel
                {
                    Height = S(6), Dock = DockStyle.Top, BackColor = Color.FromArgb(218, 221, 226),
                    Margin = new Padding(0, 0, 0, S(5))
                };
                bar.Paint += delegate(object s, PaintEventArgs e)
                {
                    using (var brush = new SolidBrush(Color.FromArgb(47, 125, 209)))
                        e.Graphics.FillRectangle(brush, 0, 0, (int)(bar.Width * share), bar.Height);
                };
                bar.Resize += delegate { bar.Invalidate(); };
                grid.Controls.Add(bar, 1, line++);
            }
            grid.ResumeLayout();
        }

        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            if (disposing) heading.Dispose();
        }
    }
}
