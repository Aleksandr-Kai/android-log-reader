// Главное окно.
using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

[assembly: AssemblyTitle("Android Log Reader")]
[assembly: AssemblyProduct("Android Log Reader")]
[assembly: AssemblyVersion("1.0.0.0")]
[assembly: TargetFramework(".NETFramework,Version=v4.5")]

namespace AndroidLogReader
{
    public sealed class MainForm : Form
    {
        const int MaxLines = 200000;
        const string AllApps = "Все приложения";
        const string NoDevices = "Нет устройств";

        internal readonly LogView View;
        internal readonly ComboBox DeviceBox = Combo(190), LevelBox = Combo(150);
        internal readonly ComboBox AppBox = new ComboBox { DropDownStyle = ComboBoxStyle.DropDown };
        internal readonly TextBox TagBox = new TextBox(), TextBox = new TextBox();
        internal readonly CheckBox PauseButton = Toggle("Пауза"), FollowButton = Toggle("Следить"),
            RegexButton = Toggle(".*"), OnlyButton = Toggle("Только совпадения");
        readonly TextBox details = new TextBox
        {
            Dock = DockStyle.Fill, Multiline = true, ReadOnly = true,
            ScrollBars = ScrollBars.Vertical, BorderStyle = BorderStyle.None
        };
        readonly SplitContainer split = new SplitContainer
        {
            Dock = DockStyle.Fill, Orientation = Orientation.Horizontal,
            FixedPanel = FixedPanel.Panel2, Panel2Collapsed = true
        };
        internal readonly Label Status = new Label { Dock = DockStyle.Bottom, AutoEllipsis = true };
        readonly ContextMenuStrip rowMenu = new ContextMenuStrip(), menu = new ContextMenuStrip();
        readonly ToolStripMenuItem darkItem = new ToolStripMenuItem("Тёмный фон лога");
        readonly ToolTip tips = new ToolTip();
        readonly System.Windows.Forms.Timer tick = new System.Windows.Forms.Timer { Interval = 100 };
        readonly System.Windows.Forms.Timer typing = new System.Windows.Forms.Timer { Interval = 200 };
        readonly Dictionary<string, string> settings = new Dictionary<string, string>();
        readonly float scale;

        internal Adb Adb;
        DeviceWatcher watcher;
        internal LogReader Reader;
        internal List<Device> Devices = new List<Device>();
        internal string Serial;
        string lastStamp;
        HashSet<string> lastLines = new HashSet<string>();
        internal List<Entry> Entries = new List<Entry>();
        long seq;
        readonly Dictionary<int, string> procs = new Dictionary<int, string>();
        internal Dictionary<string, int> Packages = new Dictionary<string, int>();
        readonly Dictionary<int, string> uidNames = new Dictionary<int, string>();
        List<string> appNames = new List<string>(); // свои приложения, затем системные
        internal string AppName;
        int appUid = -1;
        Regex query;
        LogFilter filter = new LogFilter(0, -1, "", null);
        bool updating;
        string message = "";
        internal Entry ContextEntry;

        static ComboBox Combo(int width)
        {
            return new ComboBox { Width = width, DropDownStyle = ComboBoxStyle.DropDownList };
        }

        static CheckBox Toggle(string text)
        {
            return new CheckBox
            {
                Text = text, Appearance = Appearance.Button, AutoSize = true,
                TextAlign = ContentAlignment.MiddleCenter
            };
        }

        int S(int px) { return (int)(px * scale); }

        public MainForm(string adbPath)
        {
            using (Graphics g = Graphics.FromHwnd(IntPtr.Zero)) scale = g.DpiX / 96f;
            Text = "Android Log Reader";
            Font = SystemFonts.MessageBoxFont;
            KeyPreview = true;
            try { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); }
            catch (Exception) { } // значок необязателен
            LoadSettings();
            View = new LogView(scale) { Dock = DockStyle.Fill };
            BuildUi();
            SetPalette(Setting("dark", SystemUsesDark() ? 1 : 0) == 1);

            tick.Tick += delegate { OnTick(); };
            typing.Tick += delegate { UpdateFilter(); };
            Load += delegate
            {
                string saved;
                settings.TryGetValue("adb", out saved);
                Connect(adbPath ?? Adb.Find(saved));
                UpdateFilter();
                tick.Start();
                View.Focus();
            };
        }

        // -------------------------------------------------------- интерфейс

        void BuildUi()
        {
            Size = new Size(Math.Max(S(920), Setting("width", S(1280))),
                            Math.Max(S(400), Setting("height", S(760))));
            MinimumSize = new Size(S(920), S(400));
            StartPosition = FormStartPosition.CenterScreen;
            if (Setting("maximized", 0) == 1) WindowState = FormWindowState.Maximized;

            foreach (Control c in new Control[] { DeviceBox, LevelBox })
                c.Width = S(c.Width);
            AppBox.DropDownHeight = S(420);
            AppBox.DropDownWidth = S(380);
            DeviceBox.Items.Add(NoDevices);
            DeviceBox.SelectedIndex = 0;
            DeviceBox.SelectedIndexChanged += delegate
            {
                var d = DeviceBox.SelectedItem as Device;
                if (!updating && d != null) SelectDevice(d.Serial);
            };
            for (int i = 0; i < 6; i++)
                LevelBox.Items.Add(LogParser.LevelNames[i] + (i < 5 ? " и выше" : ""));
            LevelBox.SelectedIndex = Math.Max(0, Math.Min(5, Setting("level", 0)));
            LevelBox.SelectedIndexChanged += delegate { UpdateFilter(); };

            AppBox.Items.Add(AllApps);
            AppBox.SelectedIndex = 0;
            AppBox.AutoCompleteMode = AutoCompleteMode.SuggestAppend;
            // Не ListItems: с ним Items.Clear() пересоздаёт элемент, и список,
            // который SortApps() обновляет при открытии, сразу сворачивается.
            AppBox.AutoCompleteSource = AutoCompleteSource.CustomSource;
            AppBox.SelectedIndexChanged += delegate { if (!updating) ApplyApp(); };
            AppBox.DropDown += delegate { SortApps(); };
            AppBox.Leave += delegate { ApplyApp(); };
            AppBox.KeyDown += delegate(object s, KeyEventArgs e)
            {
                if (e.KeyCode != Keys.Enter) return;
                e.SuppressKeyPress = true;
                ApplyApp();
            };

            TagBox.TextChanged += delegate { typing.Stop(); typing.Start(); };
            TextBox.TextChanged += delegate { typing.Stop(); typing.Start(); };
            TextBox.KeyDown += delegate(object s, KeyEventArgs e)
            {
                if (e.KeyCode != Keys.Enter) return;
                e.SuppressKeyPress = true;
                UpdateFilter();
                Find(e.Shift ? -1 : 1);
            };
            OnlyButton.Checked = true;
            RegexButton.CheckedChanged += delegate { UpdateFilter(); };
            OnlyButton.CheckedChanged += delegate { UpdateFilter(); };
            FollowButton.Checked = true;
            FollowButton.CheckedChanged += delegate { View.Follow = FollowButton.Checked; };
            View.FollowChanged += delegate { FollowButton.Checked = View.Follow; };

            var menuButton = Push("Меню ▾", null);
            menuButton.Click += delegate { menu.Show(menuButton, 0, menuButton.Height); };
            menu.Items.Add("Сбросить фильтры (Ctrl+R)", null, delegate { ResetFilters(); });
            darkItem.Click += delegate { SetPalette(!darkItem.Checked); };
            menu.Items.Add(darkItem);
            menu.Items.Add("Указать adb.exe…", null, delegate { ChooseAdb(); });
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("Очистить буфер на устройстве…", null, delegate { ClearDevice(); });

            Controls.Add(split);
            Controls.Add(Bar(-1, Caption("Уровень:"), LevelBox, Caption("Приложение:"), AppBox,
                             Caption("Теги:"), TagBox, Caption("Поиск:"), TextBox,
                             RegexButton, OnlyButton));
            Controls.Add(Bar(0, DeviceBox, PauseButton, Push("Очистить", delegate { ClearView(); }),
                             FollowButton, Push("Сведения", delegate { ShowInfo(); }),
                             Push("Сохранить", delegate { SaveLog(); }), menuButton));
            Status.Height = S(24);
            Status.TextAlign = ContentAlignment.MiddleLeft;
            Status.Padding = new Padding(S(6), 0, 0, 0);
            Controls.Add(Status);
            split.Panel1.Controls.Add(View);
            split.Panel2.Controls.Add(details);
            split.BringToFront();

            details.Font = LogView.LogFont();
            tips.SetToolTip(PauseButton, "Ctrl+P");
            tips.SetToolTip(FollowButton, "Прокручивать к новым строкам (Ctrl+End)");
            tips.SetToolTip(TagBox, "Через запятую. -Тег скрывает, =Тег ищет точное совпадение");
            tips.SetToolTip(TextBox, "Ctrl+F. Следующее совпадение: F3, предыдущее: Shift+F3");
            tips.SetToolTip(RegexButton, "Регулярное выражение");
            tips.SetToolTip(OnlyButton, "Если выключено, совпадения лишь подсвечиваются");

            rowMenu.Items.Add("Копировать", null, delegate { View.CopySelection(); });
            rowMenu.Items.Add("Только этот тег", null, delegate { ContextTag(""); });
            rowMenu.Items.Add("Скрыть этот тег", null, delegate { ContextTag("-"); });
            rowMenu.Items.Add("Только это приложение", null, delegate { ContextApp(); });
            View.ProcessName = ProcessName;
            View.RowContext += delegate(Entry e, Point p) { ContextEntry = e; rowMenu.Show(View, p); };
            View.SelectionChanged += OnSelection;
        }

        Button Push(string text, EventHandler click)
        {
            var b = new Button { Text = text, AutoSize = true };
            if (click != null) b.Click += click;
            return b;
        }

        static Label Caption(string text) { return new Label { Text = text, AutoSize = true }; }

        /// <summary>Панель в одну строку; поля фильтров делят свободную ширину.</summary>
        TableLayoutPanel Bar(int bottom, params Control[] items)
        {
            var bar = new TableLayoutPanel
            {
                Dock = DockStyle.Top, AutoSize = true, RowCount = 1,
                ColumnCount = items.Length + 1, Padding = new Padding(S(4), S(4), S(4), bottom < 0 ? S(4) : 0)
            };
            for (int i = 0; i < items.Length; i++)
            {
                int share = items[i] == TextBox ? 45 : items[i] == AppBox ? 32
                          : items[i] == TagBox ? 23 : 0;
                bool fill = share > 0;
                bar.ColumnStyles.Add(fill ? new ColumnStyle(SizeType.Percent, share)
                                          : new ColumnStyle(SizeType.AutoSize));
                items[i].Anchor = fill ? AnchorStyles.Left | AnchorStyles.Right : AnchorStyles.Left;
                items[i].Margin = new Padding(S(3), S(2), S(3), S(2));
                bar.Controls.Add(items[i], i, 0);
            }
            bar.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            return bar;
        }

        static bool SystemUsesDark()
        {
            try
            {
                object v = Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\" +
                    @"CurrentVersion\Themes\Personalize", "AppsUseLightTheme", 1);
                return v is int && (int)v == 0;
            }
            catch (Exception) { return false; }
        }

        internal void SetPalette(bool dark)
        {
            darkItem.Checked = dark;
            View.Colors = dark ? Palette.Dark : Palette.Light;
            details.BackColor = View.Colors.Back;
            details.ForeColor = View.Colors.Fore;
        }

        protected override bool ProcessCmdKey(ref Message msg, Keys keys)
        {
            switch (keys)
            {
                case Keys.Control | Keys.F: TextBox.Focus(); TextBox.SelectAll(); return true;
                case Keys.Control | Keys.P: PauseButton.Checked = !PauseButton.Checked; return true;
                case Keys.Control | Keys.L: ClearView(); return true;
                case Keys.Control | Keys.S: SaveLog(); return true;
                case Keys.Control | Keys.R: ResetFilters(); return true;
                case Keys.Control | Keys.I: ShowInfo(); return true;
                case Keys.F3: Find(1); return true;
                case Keys.Shift | Keys.F3: Find(-1); return true;
                case Keys.Control | Keys.End:
                    if (ActiveControl is TextBoxBase) break;
                    View.Follow = true;
                    return true;
            }
            return base.ProcessCmdKey(ref msg, keys);
        }

        // -------------------------------------------------------- устройства

        void Connect(string path)
        {
            if (watcher != null) watcher.Stop();
            StopReader();
            watcher = null;
            Devices.Clear();
            if (path == null)
            {
                Adb = null;
                message = "adb.exe не найден. Меню → «Указать adb.exe…» или положите " +
                          "папку platform-tools рядом с программой";
                return;
            }
            Adb = new Adb(path);
            message = "Запуск adb…";
            var w = new DeviceWatcher(Adb);
            w.OnDevices = (list, error) => Post(w, delegate { OnDevices(list, error); });
            w.OnInfo = (s, p, all, users) => Post(w, delegate { OnInfo(s, p, all, users); });
            watcher = w;
            w.Watch(Serial);
            w.Start();
        }

        void Post(DeviceWatcher from, Action action)
        {
            try { BeginInvoke((Action)delegate { if (watcher == from) action(); }); }
            catch (InvalidOperationException) { } // окно закрывается
        }

        void ChooseAdb()
        {
            using (var dialog = new OpenFileDialog
                { Title = "Где находится adb.exe", Filter = "adb.exe|adb.exe" })
            {
                if (dialog.ShowDialog(this) != DialogResult.OK) return;
                settings["adb"] = dialog.FileName;
                Connect(dialog.FileName);
            }
        }

        void OnDevices(List<Device> list, string error)
        {
            message = error;
            if (string.Join("|", list) != string.Join("|", Devices) ||
                list.Count != Devices.Count || !list.TrueForAll(d => State(Devices, d.Serial) == d.State))
            {
                Devices = list;
                int index = list.FindIndex(d => d.Serial == Serial);
                bool lost = index < 0 && list.Count > 0;
                // Пропавшее устройство остаётся текущим, пока нет другого.
                if (lost) index = Math.Max(0, list.FindIndex(d => d.State == "device"));
                updating = true;
                DeviceBox.Items.Clear();
                if (list.Count == 0) DeviceBox.Items.Add(NoDevices);
                else DeviceBox.Items.AddRange(list.ToArray());
                DeviceBox.SelectedIndex = Math.Max(0, index);
                updating = false;
                if (lost) SelectDevice(list[index].Serial);
            }
            EnsureReader();
        }

        static string State(List<Device> list, string serial)
        {
            Device d = list.Find(x => x.Serial == serial);
            return d == null ? null : d.State;
        }

        void SelectDevice(string serial)
        {
            if (serial == Serial) return;
            StopReader();
            Serial = serial;
            lastStamp = null;
            lastLines.Clear();
            procs.Clear();
            ClearView();
            if (watcher != null) watcher.Watch(serial);
            EnsureReader();
        }

        /// <summary>Запускает чтение, в том числе повторно после обрыва связи.</summary>
        void EnsureReader()
        {
            if (Reader != null || Adb == null || State(Devices, Serial) != "device") return;
            try { Reader = new LogReader(Adb, Serial, lastStamp, lastLines, MaxLines); }
            catch (Exception e) { message = "Не удалось запустить adb: " + e.Message; }
        }

        void StopReader()
        {
            if (Reader != null) Reader.Stop();
            Reader = null;
        }

        void OnInfo(string serial, Dictionary<int, string> newProcs,
                    Dictionary<string, int> packages, HashSet<string> users)
        {
            if (serial != Serial) return;
            foreach (var p in newProcs) procs[p.Key] = p.Value; // завершённые сохраняем
            bool same = packages.Count == Packages.Count;
            foreach (var p in packages)
            {
                int uid;
                if (!same) break;
                same = Packages.TryGetValue(p.Key, out uid) && uid == p.Value;
            }
            if (!same && !AppBox.DroppedDown && !AppBox.Focused) SetPackages(packages, users);
            View.Invalidate();
        }

        void SetPackages(Dictionary<string, int> packages, HashSet<string> users)
        {
            Packages = packages;
            uidNames.Clear();
            var shared = new HashSet<int>();
            foreach (var p in packages)
            {
                if (uidNames.ContainsKey(p.Value)) shared.Add(p.Value);
                uidNames[p.Value] = p.Key;
            }
            foreach (int uid in shared) uidNames.Remove(uid);
            var names = new List<string>(packages.Keys);
            names.Sort((a, b) => users.Contains(a) != users.Contains(b)
                ? (users.Contains(a) ? -1 : 1) : string.CompareOrdinal(a, b));
            appNames = names;
            updating = true;
            AppBox.BeginUpdate();
            AppBox.Items.Clear();
            AppBox.Items.Add(AllApps);
            AppBox.Items.AddRange(names.ToArray());
            int index = AppName == null ? -1 : names.IndexOf(AppName);
            if (index < 0) AppName = null;
            AppBox.SelectedIndex = index + 1;
            AppBox.EndUpdate();
            var hints = new AutoCompleteStringCollection();
            hints.AddRange(names.ToArray());
            AppBox.AutoCompleteCustomSource = hints;
            updating = false;
            if (Uid(AppName) != appUid) UpdateFilter(); // после переустановки uid новый
        }

        /// <summary>Поднимает в начало списка приложения, чьи строки есть в логе.</summary>
        internal void SortApps()
        {
            var seen = new Dictionary<int, int>(); // pid -> uid
            foreach (Entry e in Entries) seen[e.Pid] = e.Uid;
            var present = new HashSet<string>();
            foreach (var p in seen)
            {
                string name;
                // У общих UID пакет определяется по имени процесса.
                if (uidNames.TryGetValue(p.Value, out name)) present.Add(name);
                if (procs.TryGetValue(p.Key, out name)) present.Add(name.Split(new[] { ':' })[0]);
            }
            var items = new List<object> { AllApps };
            items.AddRange(appNames.FindAll(present.Contains).ToArray());
            items.AddRange(appNames.FindAll(n => !present.Contains(n)).ToArray());
            string text = AppBox.Text;
            updating = true;
            AppBox.BeginUpdate();
            AppBox.Items.Clear();
            AppBox.Items.AddRange(items.ToArray());
            AppBox.SelectedItem = AppName ?? AllApps;
            if (AppBox.Text != text) AppBox.Text = text; // недописанное имя не теряем
            AppBox.EndUpdate();
            updating = false;
        }

        int Uid(string package)
        {
            int uid;
            return package != null && Packages.TryGetValue(package, out uid) ? uid : -1;
        }

        internal string ProcessName(Entry e)
        {
            string name;
            if (procs.TryGetValue(e.Pid, out name) || uidNames.TryGetValue(e.Uid, out name))
                return name;
            return e.Uid < 0 ? "" : "uid " + e.Uid;
        }

        // -------------------------------------------------------- поток строк

        void OnTick()
        {
            LogReader reader = Reader;
            if (reader != null)
            {
                bool finished = reader.Done; // читаем до выборки, чтобы не потерять хвост
                if (!PauseButton.Checked)
                {
                    var batch = new List<Entry>();
                    Entry e;
                    while (batch.Count < MaxLines && reader.Queue.TryDequeue(out e)) batch.Add(e);
                    if (batch.Count > 0) AddEntries(batch);
                }
                if (finished && reader.Queue.IsEmpty)
                {
                    Reader = null;
                    if (reader.Error.Length > 0) message = reader.Error;
                }
            }
            UpdateStatus();
        }

        internal void AddEntries(List<Entry> batch)
        {
            var shown = new List<Entry>();
            bool unknown = false;
            foreach (Entry e in batch)
            {
                e.Seq = ++seq;
                unknown |= !procs.ContainsKey(e.Pid);
                if (filter.Match(e)) shown.Add(e);
            }
            if (unknown && watcher != null) watcher.NeedInfo = true;
            string stamp = batch[batch.Count - 1].Stamp;
            if (stamp != lastStamp)
            {
                lastStamp = stamp;
                lastLines = new HashSet<string>();
            }
            for (int i = batch.Count - 1; i >= 0 && batch[i].Stamp == stamp; i--)
                lastLines.Add(batch[i].ToString());
            Entries.AddRange(batch);
            if (Entries.Count > MaxLines)
                Entries.RemoveRange(0, Entries.Count - MaxLines / 10 * 9);
            View.Append(shown, Entries[0].Seq);
        }

        void UpdateStatus()
        {
            string state = State(Devices, Serial), text;
            if (message.Length > 0) text = message;
            else if (state == null)
                text = Serial != null ? "Устройство отключено, жду подключения"
                                      : "Подключите устройство с включённой отладкой по USB";
            else if (state == "unauthorized")
                text = "Подтвердите отладку по USB на экране устройства";
            else if (state != "device") text = "Состояние устройства: " + state;
            else if (PauseButton.Checked)
                text = "Пауза, накоплено строк: " + (Reader == null ? 0 : Reader.Queue.Count);
            else text = "Чтение";
            text += "   |   Показано " + View.Rows.Count + " из " + Entries.Count;
            if (View.SelectedCount > 0) text += "   |   Выделено " + View.SelectedCount;
            if (Status.Text != text) Status.Text = text;
        }

        // -------------------------------------------------------- фильтры

        internal void UpdateFilter()
        {
            typing.Stop();
            try
            {
                query = LogFilter.CompileQuery(TextBox.Text, RegexButton.Checked);
                TextBox.BackColor = SystemColors.Window;
            }
            catch (ArgumentException)
            {
                TextBox.BackColor = Color.FromArgb(255, 200, 200);
                return;
            }
            appUid = Uid(AppName);
            filter = new LogFilter(LevelBox.SelectedIndex, appUid, TagBox.Text,
                                   OnlyButton.Checked ? query : null);
            View.Query = query;
            View.SetRows(Entries.FindAll(filter.Match));
        }

        /// <summary>Выбор из списка или часть имени, введённая с клавиатуры.</summary>
        internal void ApplyApp()
        {
            string text = AppBox.Text.Trim(), found = null;
            if (text.Length > 0 && text != AllApps)
                foreach (object item in AppBox.Items)
                {
                    string name = (string)item;
                    if (name == AllApps) continue;
                    if (name.Equals(text, StringComparison.OrdinalIgnoreCase)) { found = name; break; }
                    if (found == null && name.IndexOf(text, StringComparison.OrdinalIgnoreCase) >= 0)
                        found = name;
                }
            updating = true;
            AppBox.SelectedItem = found ?? AllApps;
            updating = false;
            if (found == AppName) return;
            AppName = found;
            UpdateFilter();
        }

        internal void ResetFilters()
        {
            LevelBox.SelectedIndex = 0;
            AppBox.SelectedIndex = 0;
            ApplyApp();
            TagBox.Text = "";
            TextBox.Text = "";
            UpdateFilter();
        }

        internal void Find(int step)
        {
            List<Entry> rows = View.Rows;
            if (query == null || rows.Count == 0) return;
            int start = View.FocusIndex;
            if (start < 0) start = step > 0 ? -1 : 0;
            for (int i = 1; i <= rows.Count; i++)
            {
                int pos = ((start + i * step) % rows.Count + rows.Count) % rows.Count;
                if (!LogFilter.Found(query, rows[pos])) continue;
                View.Select(pos, false, false);
                return;
            }
        }

        internal void ContextTag(string prefix)
        {
            if (ContextEntry == null) return;
            string term = prefix + "=" + ContextEntry.Tag, old = TagBox.Text.Trim().TrimEnd(new[] { ',' });
            TagBox.Text = prefix.Length > 0 && old.Length > 0 ? old + ", " + term : term;
        }

        internal void ContextApp()
        {
            if (ContextEntry == null) return;
            string process = ProcessName(ContextEntry).Split(new[] { ':' })[0], name;
            if (Uid(process) != ContextEntry.Uid || ContextEntry.Uid < 0)
            {
                if (!uidNames.TryGetValue(ContextEntry.Uid, out name))
                {
                    message = "Эта строка не от установленного приложения";
                    return;
                }
                process = name;
            }
            AppBox.SelectedItem = process;
        }

        // -------------------------------------------------------- команды

        void OnSelection()
        {
            List<Entry> chosen = View.SelectedEntries(500);
            details.Text = string.Join(Environment.NewLine, chosen);
            if (split.Panel2Collapsed != (chosen.Count == 0))
            {
                split.Panel2Collapsed = chosen.Count == 0;
                if (chosen.Count > 0 && split.Height > S(260))
                    split.SplitterDistance = split.Height - S(130);
            }
        }

        internal void ClearView()
        {
            Entries = new List<Entry>();
            View.SetRows(new List<Entry>());
        }

        void ClearDevice()
        {
            if (Adb == null || State(Devices, Serial) != "device") return;
            if (MessageBox.Show(this, "Накопленные логи будут удалены с устройства без " +
                    "возможности восстановления. Продолжить?", "Очистить буфер логов",
                    MessageBoxButtons.YesNo, MessageBoxIcon.Warning,
                    MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
            Adb adb = Adb;
            string serial = Serial;
            DeviceWatcher from = watcher;
            ThreadPool.QueueUserWorkItem(delegate
            {
                try
                {
                    adb.Run("-s " + serial + " logcat -c", 15000);
                    Post(from, ClearView);
                }
                catch (Exception e)
                {
                    Post(from, delegate { ShowError("Не удалось очистить буфер: " + e.Message); });
                }
            });
        }

        void ShowError(string text)
        {
            MessageBox.Show(this, text, Text, MessageBoxButtons.OK, MessageBoxIcon.Error);
        }

        internal InfoForm ShowInfo()
        {
            if (Adb == null || State(Devices, Serial) != "device")
            {
                ShowError("Подключите устройство и разрешите отладку по USB.");
                return null;
            }
            var form = new InfoForm(Adb, Serial, scale);
            form.Show(this);
            return form;
        }

        void SaveLog()
        {
            var rows = new List<Entry>(View.Rows);
            using (var dialog = new SaveFileDialog
            {
                Title = "Сохранить лог", Filter = "Лог (*.log)|*.log|Все файлы|*.*",
                FileName = "logcat_" + DateTime.Now.ToString("yyyy-MM-dd_HH-mm-ss") + ".log"
            })
            {
                if (dialog.ShowDialog(this) != DialogResult.OK) return;
                try { WriteLog(dialog.FileName, rows); }
                catch (Exception e) { ShowError("Не удалось сохранить файл: " + e.Message); }
            }
        }

        internal static void WriteLog(string path, List<Entry> rows)
        {
            using (var file = new StreamWriter(path, false, new UTF8Encoding(false)))
                foreach (Entry e in rows) file.WriteLine(e.ToString());
        }

        // -------------------------------------------------------- настройки

        static string SettingsFile
        {
            get
            {
                return Path.Combine(Environment.GetFolderPath(
                    Environment.SpecialFolder.ApplicationData), "AndroidLogReader", "settings.ini");
            }
        }

        int Setting(string key, int fallback)
        {
            string text;
            int value;
            return settings.TryGetValue(key, out text) && int.TryParse(text, out value)
                ? value : fallback;
        }

        void LoadSettings()
        {
            try
            {
                foreach (string line in File.ReadAllLines(SettingsFile))
                {
                    int i = line.IndexOf('=');
                    if (i > 0) settings[line.Substring(0, i)] = line.Substring(i + 1);
                }
            }
            catch (Exception) { } // первого запуска ещё не было
        }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            tick.Stop();
            typing.Stop();
            if (watcher != null) watcher.Stop();
            watcher = null;
            StopReader();
            Rectangle area = WindowState == FormWindowState.Normal ? Bounds : RestoreBounds;
            settings["width"] = area.Width.ToString();
            settings["height"] = area.Height.ToString();
            settings["maximized"] = WindowState == FormWindowState.Maximized ? "1" : "0";
            settings["level"] = LevelBox.SelectedIndex.ToString();
            settings["dark"] = darkItem.Checked ? "1" : "0";
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(SettingsFile));
                var lines = new List<string>();
                foreach (var p in settings) lines.Add(p.Key + "=" + p.Value);
                File.WriteAllLines(SettingsFile, lines);
            }
            catch (Exception) { } // без настроек программа работает
            base.OnFormClosed(e);
        }
    }
}
