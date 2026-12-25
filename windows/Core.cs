// Разбор и фильтрация logcat, работа с adb. Без зависимости от интерфейса.
// Весь код укладывается в C# 5: его собирает csc.exe, встроенный в Windows.
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace AndroidLogReader
{
    public sealed class Entry
    {
        public long Seq;
        public string Date, Time, Tag, Msg;
        public int Uid = -1, Pid, Tid, Level;

        public string Stamp { get { return Date + " " + Time; } }

        public override string ToString()
        {
            return string.Format(CultureInfo.InvariantCulture, "{0} {1,5} {2,5} {3} {4}: {5}",
                Stamp, Pid, Tid, LogParser.Levels[Level], Tag, Msg);
        }
    }

    public static class LogParser
    {
        public const string Levels = "VDIWEF";
        public static readonly string[] LevelNames =
            { "Verbose", "Debug", "Info", "Warning", "Error", "Fatal" };

        static readonly Regex Line = new Regex(
            @"^((?:[0-9]{4}-)?[0-9]{2}-[0-9]{2}) ([0-9]{2}:[0-9]{2}:[0-9]{2}\.[0-9]+)\s+" +
            @"(?:(\S+)\s+)?([0-9]+)\s+([0-9]+) ([VDIWEFA]) (.*?)\s*:(?: (.*))?$",
            RegexOptions.Compiled | RegexOptions.CultureInvariant);

        static string Clean(string line)
        {
            bool dirty = false;
            foreach (char c in line)
                if (c < ' ' || c == '\x7f') { dirty = true; break; }
            if (!dirty) return line;
            var sb = new StringBuilder(line.Length + 8);
            foreach (char c in line)
            {
                if (c == '\t') sb.Append("    ");
                else if (c >= ' ' && c != '\x7f') sb.Append(c);
            }
            return sb.ToString();
        }

        /// <summary>Числовой uid; старые Android печатают имена вида u0_a136.</summary>
        public static int ParseUid(string text)
        {
            int uid;
            if (int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out uid))
                return uid;
            Match m = Regex.Match(text, "^u([0-9]{1,3})_a([0-9]{1,5})$");
            if (m.Success)
                return int.Parse(m.Groups[1].Value) * 100000 + 10000 + int.Parse(m.Groups[2].Value);
            switch (text)
            {
                case "root": return 0;
                case "system": return 1000;
                case "radio": return 1001;
                case "shell": return 2000;
                default: return -1;
            }
        }

        /// <summary>Строка logcat -v threadtime [-v year] [-v uid] или null.</summary>
        public static Entry Parse(string line)
        {
            Match m = Line.Match(Clean(line));
            if (!m.Success) return null;
            var e = new Entry();
            if (!int.TryParse(m.Groups[4].Value, out e.Pid) ||
                !int.TryParse(m.Groups[5].Value, out e.Tid)) return null;
            e.Date = m.Groups[1].Value;
            e.Time = m.Groups[2].Value;
            e.Uid = ParseUid(m.Groups[3].Value);
            char level = m.Groups[6].Value[0];
            e.Level = Levels.IndexOf(level == 'A' ? 'F' : level);
            e.Tag = m.Groups[7].Value;
            e.Msg = m.Groups[8].Value;
            return e;
        }
    }

    public sealed class LogFilter
    {
        struct Term { public bool Exact; public string Text; }

        public int Level;
        public int Uid = -1;
        public Regex Query;
        readonly List<Term> include = new List<Term>(), exclude = new List<Term>();

        /// <summary>Теги через запятую: -тег исключает, =тег ищет точное совпадение.</summary>
        public LogFilter(int level, int uid, string tags, Regex query)
        {
            Level = level;
            Uid = uid;
            Query = query;
            foreach (string part in tags.Split(new[] { ',' }))
            {
                string text = part.Trim();
                List<Term> target = include;
                if (text.StartsWith("-", StringComparison.Ordinal))
                {
                    target = exclude;
                    text = text.Substring(1).Trim();
                }
                bool exact = text.StartsWith("=", StringComparison.Ordinal);
                if (exact) text = text.Substring(1).Trim();
                if (text.Length > 0) target.Add(new Term { Exact = exact, Text = text });
            }
        }

        /// <summary>null для пустой строки; ArgumentException при ошибке в выражении.</summary>
        public static Regex CompileQuery(string text, bool isRegex)
        {
            if (text.Length == 0) return null;
            return new Regex(isRegex ? text : Regex.Escape(text),
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
                TimeSpan.FromMilliseconds(50));
        }

        public static bool Found(Regex query, Entry e)
        {
            try { return query.IsMatch(e.Msg) || query.IsMatch(e.Tag); }
            catch (RegexMatchTimeoutException) { return false; }
        }

        static bool TagMatches(string tag, List<Term> terms)
        {
            foreach (Term t in terms)
                if (t.Exact ? string.Equals(tag, t.Text, StringComparison.OrdinalIgnoreCase)
                            : tag.IndexOf(t.Text, StringComparison.OrdinalIgnoreCase) >= 0)
                    return true;
            return false;
        }

        public bool Match(Entry e)
        {
            if (e.Level < Level || (Uid >= 0 && e.Uid != Uid)) return false;
            if (include.Count > 0 && !TagMatches(e.Tag, include)) return false;
            if (exclude.Count > 0 && TagMatches(e.Tag, exclude)) return false;
            return Query == null || Found(Query, e);
        }
    }

    public sealed class Device
    {
        public string Serial, State, Model;

        public override string ToString()
        {
            string name = Model.Length > 0 ? Model : Serial;
            return State == "device" ? name : name + " (" + State + ")";
        }
    }

    public sealed class AdbException : Exception
    {
        public AdbException(string message) : base(message) { }
    }

    public sealed class Adb
    {
        public readonly string Path;

        public Adb(string path) { Path = path; }

        public static string Find(string saved)
        {
            string here = AppDomain.CurrentDomain.BaseDirectory;
            var folders = new List<string> { here, System.IO.Path.Combine(here, "platform-tools") };
            foreach (string name in new[] { "ANDROID_HOME", "ANDROID_SDK_ROOT" })
            {
                string root = Environment.GetEnvironmentVariable(name);
                if (!string.IsNullOrEmpty(root)) folders.Add(root + @"\platform-tools");
            }
            folders.Add(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)
                + @"\Android\Sdk\platform-tools");
            folders.Add(@"C:\platform-tools");
            folders.AddRange((Environment.GetEnvironmentVariable("PATH") ?? "").Split(new[] { ';' }));
            if (!string.IsNullOrEmpty(saved) && File.Exists(saved)) return saved;
            foreach (string folder in folders)
            {
                try
                {
                    if (folder.Trim().Length == 0) continue;
                    string file = System.IO.Path.Combine(folder.Trim().Trim(new[] { '"' }), "adb.exe");
                    if (File.Exists(file)) return file;
                }
                catch (ArgumentException) { } // мусор в PATH
            }
            return null;
        }

        public ProcessStartInfo StartInfo(string arguments, bool redirect)
        {
            var info = new ProcessStartInfo(Path, arguments)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = redirect,
                RedirectStandardError = redirect
            };
            if (redirect)
            {
                info.StandardOutputEncoding = Encoding.UTF8;
                info.StandardErrorEncoding = Encoding.UTF8;
            }
            return info;
        }

        /// <summary>Фоновый сервер adb наследует каналы вывода, и чтение до конца
        /// зависло бы, поэтому сервер запускается отдельно и без перенаправления.</summary>
        public void StartServer()
        {
            using (Process p = Process.Start(StartInfo("start-server", false)))
                p.WaitForExit(20000);
        }

        public string Run(string arguments, int timeout)
        {
            var output = new StringBuilder();
            var error = new StringBuilder();
            using (var closed = new ManualResetEvent(false))
            using (var p = new Process { StartInfo = StartInfo(arguments, true) })
            {
                p.OutputDataReceived += delegate(object s, DataReceivedEventArgs e)
                {
                    if (e.Data != null) lock (output) output.Append(e.Data).Append('\n');
                    else try { closed.Set(); } catch (ObjectDisposedException) { }
                };
                p.ErrorDataReceived += delegate(object s, DataReceivedEventArgs e)
                {
                    if (e.Data != null) lock (error) error.Append(e.Data).Append('\n');
                };
                p.Start();
                p.BeginOutputReadLine();
                p.BeginErrorReadLine();
                if (!p.WaitForExit(timeout))
                {
                    try { p.Kill(); } catch (Exception) { }
                    throw new AdbException("adb не ответил вовремя");
                }
                closed.WaitOne(2000);
                if (p.ExitCode != 0)
                    lock (error)
                        throw new AdbException(error.Length > 0 ? error.ToString().Trim()
                                                               : "adb: код " + p.ExitCode);
                lock (output) return output.ToString();
            }
        }

        public string Shell(string serial, string command, int timeout)
        {
            return Run("-s " + serial + " shell " + command, timeout);
        }

        public static List<Device> ParseDevices(string text)
        {
            var result = new List<Device>();
            foreach (Match m in Regex.Matches(text,
                @"^(\S+)[ \t]+(device|offline|unauthorized|authorizing|recovery|sideload|" +
                @"bootloader|connecting|no permissions)\b([^\r\n]*)", RegexOptions.Multiline))
            {
                Match model = Regex.Match(m.Groups[3].Value, @"\bmodel:(\S+)");
                result.Add(new Device
                {
                    Serial = m.Groups[1].Value,
                    State = m.Groups[2].Value,
                    Model = model.Groups[1].Value.Replace('_', ' ')
                });
            }
            return result;
        }

        public static Dictionary<string, int> ParsePackages(string text)
        {
            var result = new Dictionary<string, int>();
            foreach (Match m in Regex.Matches(text, @"^package:(\S+) uid:([0-9]+)",
                                              RegexOptions.Multiline))
                result[m.Groups[1].Value] = int.Parse(m.Groups[2].Value);
            return result;
        }

        public static Dictionary<int, string> ParsePs(string text)
        {
            var result = new Dictionary<int, string>();
            foreach (Match m in Regex.Matches(text, @"^[ \t]*([0-9]+)[ \t]+(\S[^\r\n]*)",
                                              RegexOptions.Multiline))
                result[int.Parse(m.Groups[1].Value)] = m.Groups[2].Value.Trim();
            return result;
        }
    }

    /// <summary>Процесс adb logcat; разобранные записи складываются в Queue.</summary>
    public sealed class LogReader
    {
        public readonly ConcurrentQueue<Entry> Queue = new ConcurrentQueue<Entry>();
        public volatile bool Done;
        public volatile string Error = "";
        readonly Process process;
        readonly HashSet<string> skip; // уже показанные строки последней миллисекунды
        readonly int limit;

        public LogReader(Adb adb, string serial, string since, IEnumerable<string> shown, int limit)
        {
            this.limit = limit;
            skip = new HashSet<string>(shown);
            string from = since == null ? "20000" : "\"" + since + "\"";
            process = new Process
            {
                StartInfo = adb.StartInfo(
                    "-s " + serial + " logcat -v threadtime -v year -v uid -T " + from, true)
            };
            process.ErrorDataReceived += delegate(object s, DataReceivedEventArgs e)
            {
                if (!string.IsNullOrWhiteSpace(e.Data)) Error = e.Data.Trim();
            };
            process.Start();
            process.BeginErrorReadLine();
            new Thread(Read) { IsBackground = true }.Start();
        }

        void Read()
        {
            try
            {
                string line;
                while ((line = process.StandardOutput.ReadLine()) != null)
                {
                    Entry e = LogParser.Parse(line);
                    if (e == null)
                    {
                        if (line.Trim().Length > 0 && !line.StartsWith("---------"))
                            Error = line.Trim();
                        continue;
                    }
                    if (skip.Count > 0 && skip.Contains(e.ToString())) continue;
                    Queue.Enqueue(e);
                    Entry old;
                    if (Queue.Count > limit) Queue.TryDequeue(out old); // долгая пауза
                }
            }
            catch (IOException) { }
            catch (InvalidOperationException) { }
            Done = true;
        }

        public void Stop()
        {
            try { if (!process.HasExited) process.Kill(); }
            catch (InvalidOperationException) { }
            catch (System.ComponentModel.Win32Exception) { }
        }
    }

    /// <summary>Фоновый опрос adb: устройства, процессы, установленные пакеты.</summary>
    public sealed class DeviceWatcher
    {
        public Action<List<Device>, string> OnDevices;
        public Action<string, Dictionary<int, string>, Dictionary<string, int>, HashSet<string>> OnInfo;
        // Каждый запрос оставляет строку adbd в логе, поэтому список процессов
        // перечитывается, только когда встретился незнакомый PID.
        public volatile bool NeedInfo;
        volatile string serial;
        volatile bool stopping;
        readonly AutoResetEvent wake = new AutoResetEvent(false);
        readonly Adb adb;

        public DeviceWatcher(Adb adb) { this.adb = adb; }

        public void Start() { new Thread(Loop) { IsBackground = true }.Start(); }
        public void Watch(string value) { serial = value; wake.Set(); }
        public void Stop() { stopping = true; wake.Set(); }

        void Loop()
        {
            string last = null;
            bool serverReady = false;
            var packages = new Dictionary<string, int>();
            var users = new HashSet<string>();
            var age = Stopwatch.StartNew();
            while (!stopping)
            {
                var devices = new List<Device>();
                string error = "";
                try
                {
                    if (!serverReady) adb.StartServer();
                    devices = Adb.ParseDevices(adb.Run("devices -l", 15000));
                    serverReady = true;
                }
                catch (Exception e)
                {
                    serverReady = false;
                    error = "Ошибка adb: " + e.Message;
                }
                if (stopping) return;
                OnDevices(devices, error);
                string current = serial;
                bool ready = devices.Exists(d => d.Serial == current && d.State == "device");
                if (ready && (NeedInfo || current != last))
                {
                    NeedInfo = false;
                    try
                    {
                        if (current != last || age.ElapsedMilliseconds > 30000)
                        {
                            packages = Adb.ParsePackages(
                                adb.Shell(current, "pm list packages -U", 15000));
                            users = new HashSet<string>(Adb.ParsePackages(
                                adb.Shell(current, "pm list packages -3 -U", 15000)).Keys);
                            age.Restart();
                        }
                        Dictionary<int, string> procs = Adb.ParsePs(
                            adb.Shell(current, "ps -A -o PID,NAME", 15000));
                        last = current;
                        if (!stopping) OnInfo(current, procs, packages, users);
                    }
                    catch (Exception) { last = null; } // устройство отвалилось, повторим
                }
                wake.WaitOne(3000);
            }
        }
    }
}
