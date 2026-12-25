// Проверки разбора и фильтров: консольная программа, код возврата 0 при успехе.
using System;
using System.Collections.Generic;
using System.Reflection;
using AndroidLogReader;

static class Tests
{
    static int failed, passed;

    static void Equal(object actual, object expected, string name)
    {
        if (Equals(actual, expected)) { passed++; return; }
        failed++;
        Console.WriteLine("FAIL " + name + ": <" + actual + "> != <" + expected + ">");
    }

    static string Join(List<InfoRow> rows)
    {
        return string.Join("; ", rows.ConvertAll(r => r.Title + "=" + r.Value +
            (r.Share < 0 ? "" : "@" + (int)Math.Round(r.Share * 100))));
    }

    static string Show(Entry e)
    {
        return string.Join("|", e.Stamp, e.Uid, e.Pid, e.Tid, e.Level, e.Tag, e.Msg);
    }

    static void Check(bool expected, int level, int uid, string tags, string query, bool regex)
    {
        Entry e = LogParser.Parse("12-24 01:20:23.162 10136 1 2 W OkHttp: GET /x failed");
        var f = new LogFilter(level, uid, tags, LogFilter.CompileQuery(query, regex));
        Equal(f.Match(e), expected, "filter " + level + " " + uid + " " + tags + " " + query);
    }

    /// <summary>В Mono у string есть методы с одиночным char, которых нет в .NET Framework:
    /// с ними exe собирается и работает в Wine, но падает на Windows.</summary>
    static void CheckApi(string exe)
    {
        Module module = Assembly.LoadFrom(exe).ManifestModule;
        int found = 0;
        for (int token = 0x0A000001; ; token++)
        {
            MethodBase method;
            try { method = module.ResolveMethod(token); }
            catch (ArgumentOutOfRangeException) { break; }
            catch (Exception) { continue; } // поле или обобщённый тип
            found++;
            if (method.DeclaringType != typeof(string) || method.IsConstructor) continue;
            ParameterInfo[] p = method.GetParameters();
            bool single = p.Length > 0 && p[0].ParameterType == typeof(char);
            bool allowed = method.Name == "IndexOf" || method.Name == "LastIndexOf" ||
                           method.Name == "Replace" || method.Name.StartsWith("Pad");
            if (single && !allowed) Equal(method.ToString(), "", "нет в .NET Framework");
        }
        Equal(found > 100, true, "ссылки exe прочитаны");
    }

    static int Main(string[] args)
    {
        if (args.Length > 0) CheckApi(args[0]);
        Equal(Show(LogParser.Parse("2026-12-24 01:20:23.162 10136  1305  1306 E My Tag : a: b\r")),
              "2026-12-24 01:20:23.162|10136|1305|1306|4|My Tag|a: b", "uid");
        Equal(Show(LogParser.Parse("12-24 01:20:23.162  1305  1306 I Tag:")),
              "12-24 01:20:23.162|-1|1305|1306|2|Tag|", "no uid");
        Equal(Show(LogParser.Parse("12-24 01:20:23.162 u0_a136 1 2 D a:b: \x1b[1m\tx")),
              "12-24 01:20:23.162|10136|1|2|1|a:b|[1m    x", "named uid");
        Equal(LogParser.Parse("--------- beginning of main"), null, "service");
        Equal(LogParser.Parse("2026-12-24 01:20:23.162 1000 12 3456 W T: m").ToString(),
              "2026-12-24 01:20:23.162    12  3456 W T: m", "format");

        Check(true, 3, -1, "", "", false);
        Check(false, 4, -1, "", "", false);
        Check(true, 0, 10136, "", "", false);
        Check(false, 0, 1, "", "", false);
        Check(true, 0, -1, "foo, http", "", false);
        Check(false, 0, -1, "=http", "", false);
        Check(true, 0, -1, "=okhttp", "", false);
        Check(false, 0, -1, "-http", "", false);
        Check(true, 0, -1, "-foo,", "", false);
        Check(true, 0, -1, "", "get /X", false);
        Check(true, 0, -1, "", @"/\w fail", true);
        Check(false, 0, -1, "", @"/\w fail", false);

        List<Device> d = Adb.ParseDevices("List of devices attached\r\n" +
            "abc device usb:1 model:Pi_7 x:y\r\n10.0.0.2:5555 unauthorized transport_id:2\r\n");
        Equal(string.Join("; ", d), "Pi 7; 10.0.0.2:5555 (unauthorized)", "devices");
        Equal(Adb.ParsePackages("package:a.b uid:10001,1010001\r\n")["a.b"], 10001, "packages");
        Equal(Adb.ParsePs("  PID NAME\r\n    1 init\r\n")[1], "init", "ps");

        Equal(Join(DeviceInfo.ParseBattery("Current Battery Service state:\r\n  AC powered: false\r\n" +
            "  USB powered: true\r\n  Charge counter: 3750000\r\n  status: 2\r\n  health: 2\r\n" +
            "  level: 77\r\n  scale: 100\r\n  voltage: 4263\r\n  temperature: 273\r\n")),
            "Заряд=77 %@77; Состояние=заряжается (USB); Температура=27,3 °C; " +
            "Исправность=хорошее; Напряжение=4,26 В; Осталось заряда=3750 мА·ч", "battery");
        Equal(Join(DeviceInfo.ParseMemory("Total RAM: 4,194,304K (status normal)\n" +
            " Free RAM: 2,097,152K (1K cached)\n Used RAM: 1,048,576K (1K used pss)\n" +
            "     ZRAM:   542,368K physical used for 1,048,576K in swap (2,097,152K total swap)\n")),
            "Всего=4,0 ГБ; Занято=1,0 ГБ@25; Свободно с кэшем=2,0 ГБ; " +
            "Подкачка=1,0 ГБ из 2,0 ГБ@50", "memory");
        Equal(Join(DeviceInfo.ParseStorage("Filesystem 1K-blocks Used Available Use% Mounted on\n" +
            "tmpfs 100 0 100 0% /dev\n/dev/block/dm-63 100000000 70000000 25000000 74% /data\n" +
            "/dev/fuse 100000000 70000000 25000000 74% /storage/emulated\n" +
            "/dev/fuse 1000000 0 1000000 0% /storage/12AB-34CD\n")),
            "Внутренний=занято 76,8 из 102,4 ГБ, свободно 25,6 ГБ@75; " +
            "Карта 12AB-34CD=занято 0,0 из 1,0 ГБ, свободно 1,0 ГБ@0", "storage");
        Equal(Join(DeviceInfo.ParseProps("[ro.product.model]: [X1]\r\n[ro.product.marketname]: []\r\n" +
            "[ro.build.version.release]: [15]\r\n[ro.build.version.sdk]: [35]\r\n")),
            "Модель=X1; Android=15 (API 35)", "props");
        foreach (InfoSection s in DeviceInfo.Sections)
            Equal(s.Parse("error: closed").Count, 0, "garbage " + s.Title);

        Console.WriteLine("passed " + passed + ", failed " + failed);
        return failed == 0 ? 0 : 1;
    }
}
