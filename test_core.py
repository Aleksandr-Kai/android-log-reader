import unittest

import device_info as info
import logcat_core as core


class ParseTest(unittest.TestCase):
    def test_uid_format(self):
        e = core.parse_line("2026-12-24 01:20:23.162 10136  1305  1306 E My Tag : a: b\r\n")
        self.assertEqual((e.stamp, e.uid, e.pid, e.tid, e.level, e.tag, e.msg),
                         ("2026-12-24 01:20:23.162", 10136, 1305, 1306, 4, "My Tag", "a: b"))

    def test_without_uid_and_empty_message(self):
        e = core.parse_line("12-24 01:20:23.162  1305  1306 I Tag:")
        self.assertEqual((e.uid, e.pid, e.tag, e.msg), (None, 1305, "Tag", ""))

    def test_named_uid_and_control_chars(self):
        e = core.parse_line("12-24 01:20:23.162 u0_a136 1 2 D a:b: \x1b[1m\tx")
        self.assertEqual((e.uid, e.tag, e.msg), (10136, "a:b", "[1m    x"))

    def test_service_lines(self):
        self.assertIsNone(core.parse_line("--------- beginning of main"))


class FilterTest(unittest.TestCase):
    def setUp(self):
        self.e = core.parse_line("12-24 01:20:23.162 10136 1 2 W OkHttp: GET /x failed")

    def check(self, expected, **kw):
        self.assertEqual(core.Filter(**kw).match(self.e), expected, kw)

    def test_filters(self):
        self.check(True, level=3)
        self.check(False, level=4)
        self.check(True, uid=10136)
        self.check(False, uid=1)
        self.check(True, tags="foo, http")
        self.check(False, tags="=http")
        self.check(True, tags="=okhttp")
        self.check(False, tags="-http")
        self.check(True, tags="-foo,")
        self.check(True, query=core.compile_query("get /X", False))
        self.check(True, query=core.compile_query(r"/\w fail", True))
        self.check(False, query=core.compile_query(r"/\w fail", False))


class AdbOutputTest(unittest.TestCase):
    def test_outputs(self):
        self.assertEqual(
            core.parse_devices("List of devices attached\nabc device usb:1 model:Pi_7 x:y\n"
                               "10.0.0.2:5555 unauthorized transport_id:2\n"),
            [("abc", "device", "Pi 7"), ("10.0.0.2:5555", "unauthorized", "")])
        self.assertEqual(core.parse_packages("package:a.b uid:10001,1010001\n"), {"a.b": 10001})
        self.assertEqual(core.parse_ps("  PID NAME\n    1 init\n"), {1: "init"})


class DeviceInfoTest(unittest.TestCase):
    def test_battery(self):
        rows = info.parse_battery(
            "Current Battery Service state:\n  AC powered: false\n  USB powered: true\n"
            "  Charge counter: 3750000\n  status: 2\n  health: 2\n  level: 77\n"
            "  scale: 100\n  voltage: 4263\n  temperature: 273\n")
        self.assertEqual(rows, [
            ("Заряд", "77 %", 0.77), ("Состояние", "заряжается (USB)", None),
            ("Температура", "27,3 °C", None), ("Исправность", "хорошее", None),
            ("Напряжение", "4,26 В", None), ("Осталось заряда", "3750 мА·ч", None)])

    def test_memory(self):
        rows = info.parse_memory(
            "Total RAM: 4,194,304K (status normal)\n Free RAM: 2,097,152K (1K cached)\n"
            " Used RAM: 1,048,576K (1K used pss)\n"
            "     ZRAM:   542,368K physical used for 1,048,576K in swap (2,097,152K total swap)\n")
        self.assertEqual(rows, [
            ("Всего", "4,0 ГБ", None), ("Занято", "1,0 ГБ", 0.25),
            ("Свободно с кэшем", "2,0 ГБ", None), ("Подкачка", "1,0 ГБ из 2,0 ГБ", 0.5)])

    def test_storage(self):
        rows = info.parse_storage(
            "Filesystem 1K-blocks Used Available Use% Mounted on\n"
            "tmpfs 100 0 100 0% /dev\n/dev/block/dm-63 1000000 700000 250000 74% /data\n"
            "/dev/fuse 1000000 700000 250000 74% /storage/emulated\n"
            "/dev/fuse 1000000 0 1000000 0% /storage/12AB-34CD\n")
        self.assertEqual([(r[0], r[2]) for r in rows],
                         [("Внутренний", 0.75), ("Карта 12AB-34CD", 0.0)])

    def test_props_and_garbage(self):
        rows = info.parse_props("[ro.product.model]: [X1]\n[ro.product.marketname]: []\n"
                                "[ro.build.version.release]: [15]\n[ro.build.version.sdk]: [35]\n")
        self.assertEqual(rows, [("Модель", "X1", None), ("Android", "15 (API 35)", None)])
        for _title, _command, parse in info.SECTIONS:
            self.assertEqual(parse("error: closed"), [])


if __name__ == "__main__":
    unittest.main()
