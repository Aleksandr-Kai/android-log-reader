// Сведения об устройстве: разбор dumpsys, df и getprop.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.RegularExpressions;

namespace AndroidLogReader
{
    public sealed class InfoRow
    {
        public string Title, Value;
        public double Share; // 0..1 для полосы, -1 без полосы

        public InfoRow(string title, string value, double share = -1)
        {
            Title = title;
            Value = value;
            Share = share;
        }
    }

    public sealed class InfoSection
    {
        public string Title, Command;
        public Func<string, List<InfoRow>> Parse;
    }

    public static class DeviceInfo
    {
        public static readonly InfoSection[] Sections =
        {
            new InfoSection { Title = "Устройство", Command = "getprop", Parse = ParseProps },
            new InfoSection { Title = "Батарея", Command = "dumpsys battery", Parse = ParseBattery },
            new InfoSection { Title = "Память", Command = "dumpsys meminfo", Parse = ParseMemory },
            new InfoSection { Title = "Накопитель", Command = "df -k", Parse = ParseStorage }
        };

        static string Number(double value, int digits)
        {
            return value.ToString("F" + digits, CultureInfo.InvariantCulture).Replace('.', ',');
        }

        static string Pick(string[] names, int index)
        {
            return index >= 0 && index < names.Length ? names[index] : "неизвестно";
        }

        public static List<InfoRow> ParseBattery(string text)
        {
            var data = new Dictionary<string, string>();
            foreach (Match m in Regex.Matches(text, @"^[ \t]*([\w ]+): (\S+)[ \t\r]*$",
                                              RegexOptions.Multiline))
                if (!data.ContainsKey(m.Groups[1].Value))
                    data[m.Groups[1].Value] = m.Groups[2].Value;
            Func<string, int?> get = delegate(string key)
            {
                string s;
                int v;
                return data.TryGetValue(key, out s) && int.TryParse(s, NumberStyles.Integer,
                    CultureInfo.InvariantCulture, out v) ? v : (int?)null;
            };
            var rows = new List<InfoRow>();
            int? level = get("level"), scale = get("scale"), status = get("status"),
                 health = get("health"), heat = get("temperature"), volts = get("voltage"),
                 charge = get("Charge counter");
            if (level != null)
            {
                double share = (double)level.Value / (scale > 0 ? scale.Value : 100);
                rows.Add(new InfoRow("Заряд", (int)Math.Floor(share * 100 + 1e-9) + " %", share));
            }
            if (status != null)
            {
                var sources = new List<string>();
                string[,] power = { { "AC powered", "сеть" }, { "USB powered", "USB" },
                    { "Wireless powered", "беспроводная зарядка" }, { "Dock powered", "док-станция" } };
                for (int i = 0; i < power.GetLength(0); i++)
                    if (data.ContainsKey(power[i, 0]) && data[power[i, 0]] == "true")
                        sources.Add(power[i, 1]);
                string name = Pick(new[] { "неизвестно", "неизвестно", "заряжается", "разряжается",
                    "не заряжается", "заряжена полностью" }, status.Value);
                rows.Add(new InfoRow("Состояние", sources.Count == 0 ? name
                    : name + " (" + string.Join(", ", sources) + ")"));
            }
            if (heat != null)
                rows.Add(new InfoRow("Температура", Number(heat.Value / 10.0, 1) + " °C"));
            if (health != null)
                rows.Add(new InfoRow("Исправность", Pick(new[] { "неизвестно", "неизвестно",
                    "хорошее", "перегрев", "неисправна", "перенапряжение", "ошибка",
                    "переохлаждение" }, health.Value)));
            if (volts > 0)
                rows.Add(new InfoRow("Напряжение", Number(volts.Value / 1000.0, 2) + " В"));
            if (charge > 0)
                rows.Add(new InfoRow("Осталось заряда", charge.Value / 1000 + " мА·ч"));
            return rows;
        }

        static double Kib(string digits)
        {
            return double.Parse(digits.Replace(",", ""), CultureInfo.InvariantCulture);
        }

        static string Gib(double kib) { return Number(kib / 1024 / 1024, 1) + " ГБ"; }

        /// <summary>Свободная включает кэш, который система освободит при нужде.</summary>
        public static List<InfoRow> ParseMemory(string text)
        {
            Func<string, double> total = delegate(string name)
            {
                Match m = Regex.Match(text, @"^[ \t]*" + name + @":\s*([0-9,]+)K",
                                      RegexOptions.Multiline);
                return m.Success ? Kib(m.Groups[1].Value) : -1;
            };
            var rows = new List<InfoRow>();
            double whole = total("Total RAM"), used = total("Used RAM"), free = total("Free RAM");
            if (whole > 0)
            {
                rows.Add(new InfoRow("Всего", Gib(whole)));
                if (used >= 0)
                    rows.Add(new InfoRow("Занято", Gib(used), Math.Min(used / whole, 1)));
            }
            if (free >= 0) rows.Add(new InfoRow("Свободно с кэшем", Gib(free)));
            Match swap = Regex.Match(text,
                @"ZRAM:.*? for\s+([0-9,]+)K in swap \(\s*([0-9,]+)K total");
            if (swap.Success && Kib(swap.Groups[2].Value) > 0)
            {
                used = Kib(swap.Groups[1].Value);
                whole = Kib(swap.Groups[2].Value);
                rows.Add(new InfoRow("Подкачка", Gib(used) + " из " + Gib(whole), used / whole));
            }
            return rows;
        }

        /// <summary>df -k: внутренний накопитель и карты памяти.</summary>
        public static List<InfoRow> ParseStorage(string text)
        {
            var rows = new List<InfoRow>();
            var seen = new HashSet<string>();
            foreach (Match m in Regex.Matches(text,
                @"^\S+[ \t]+([0-9]+)[ \t]+[0-9]+[ \t]+([0-9]+)[ \t]+\S+[ \t]+(/[^\r\n]*)",
                RegexOptions.Multiline))
            {
                string mount = m.Groups[3].Value.Trim();
                Match card = Regex.Match(mount, "^/storage/([0-9A-Fa-f]{4}-[0-9A-Fa-f]{4})$");
                double whole = Kib(m.Groups[1].Value) * 1024, free = Kib(m.Groups[2].Value) * 1024;
                if ((mount != "/data" && !card.Success) || whole <= 0 || !seen.Add(mount)) continue;
                double taken = whole - free; // вместе с системным резервом
                rows.Add(new InfoRow(card.Success ? "Карта " + card.Groups[1].Value : "Внутренний",
                    "занято " + Number(taken / 1e9, 1) + " из " + Number(whole / 1e9, 1) +
                    " ГБ, свободно " + Number(free / 1e9, 1) + " ГБ", taken / whole));
            }
            return rows;
        }

        public static List<InfoRow> ParseProps(string text)
        {
            var props = new Dictionary<string, string>();
            foreach (Match m in Regex.Matches(text, @"^\[([^\]]+)\]: \[(.*)\]\r?$",
                                              RegexOptions.Multiline))
                props[m.Groups[1].Value] = m.Groups[2].Value;
            Func<string, string> get = delegate(string key)
            {
                string v;
                return props.TryGetValue(key, out v) ? v : "";
            };
            string name = get("ro.product.marketname");
            if (name == "") name = get("ro.config.marketing_name");
            string android = get("ro.build.version.release"), sdk = get("ro.build.version.sdk");
            if (android != "" && sdk != "") android += " (API " + sdk + ")";
            string chip = (get("ro.soc.manufacturer") + " " + get("ro.soc.model")).Trim();
            string abi = get("ro.product.cpu.abi");
            if (abi != "") chip = chip == "" ? abi : chip + ", " + abi;
            var rows = new List<InfoRow>
            {
                new InfoRow("Название", name),
                new InfoRow("Модель", (get("ro.product.manufacturer") + " " +
                                       get("ro.product.model")).Trim()),
                new InfoRow("Android", android),
                new InfoRow("Патч безопасности", get("ro.build.version.security_patch")),
                new InfoRow("Прошивка", get("ro.build.version.incremental")),
                new InfoRow("Процессор", chip)
            };
            rows.RemoveAll(r => r.Value == "");
            return rows;
        }
    }
}
