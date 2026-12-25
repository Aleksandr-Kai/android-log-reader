"""Разбор и фильтрация logcat, работа с adb. Без зависимости от GTK."""
import os
import re
import shutil
import subprocess
import threading
from collections import deque

LEVELS = "VDIWEF"
LEVEL_NAMES = ["Verbose", "Debug", "Info", "Warning", "Error", "Fatal"]

LINE_RE = re.compile(
    r"^((?:\d{4}-)?\d\d-\d\d) (\d\d:\d\d:\d\d\.\d+)\s+"
    r"(?:(\S+)\s+)?(\d+)\s+(\d+) ([VDIWEFA]) (.*?)\s*:(?: (.*))?$"
)
CONTROL_RE = re.compile(r"[\x00-\x1f\x7f]")
NAMED_UIDS = {"root": 0, "system": 1000, "radio": 1001, "shell": 2000}


class Entry:
    __slots__ = ("seq", "date", "time", "uid", "pid", "tid", "level", "tag", "msg")

    def __init__(self, date, time, uid, pid, tid, level, tag, msg):
        self.seq = 0
        self.date, self.time, self.uid = date, time, uid
        self.pid, self.tid, self.level = pid, tid, level
        self.tag, self.msg = tag, msg

    @property
    def stamp(self):
        return f"{self.date} {self.time}"

    def __str__(self):
        return (f"{self.stamp} {self.pid:5d} {self.tid:5d} "
                f"{LEVELS[self.level]} {self.tag}: {self.msg}")


def parse_uid(text):
    """Числовой uid; старые Android печатают имена вида u0_a136."""
    if not text:
        return None
    if text.isdigit():
        return int(text)
    m = re.fullmatch(r"u(\d+)_a(\d+)", text)
    if m:
        return int(m[1]) * 100000 + 10000 + int(m[2])
    return NAMED_UIDS.get(text)


def parse_line(line):
    """Строка `logcat -v threadtime [-v year] [-v uid]` -> Entry или None."""
    line = CONTROL_RE.sub("", line.rstrip("\r\n").replace("\t", "    "))
    m = LINE_RE.match(line)
    if not m:
        return None
    date, time, uid, pid, tid, level, tag, msg = m.groups()
    return Entry(date, time, parse_uid(uid), int(pid), int(tid),
                 LEVELS.index("F" if level == "A" else level), tag, msg or "")


def compile_query(text, is_regex):
    """Регулярка без учёта регистра или None. Бросает re.error."""
    if not text:
        return None
    return re.compile(text if is_regex else re.escape(text), re.IGNORECASE)


class Filter:
    """tags: через запятую; `-тег` исключает, `=тег` требует точного совпадения."""

    def __init__(self, level=0, uid=None, tags="", query=None):
        self.level, self.uid, self.query = level, uid, query
        self.include, self.exclude = [], []
        for term in tags.split(","):
            term = term.strip().lower()
            target = self.include
            if term.startswith("-"):
                target, term = self.exclude, term[1:].strip()
            exact = term.startswith("=")
            if exact:
                term = term[1:].strip()
            if term:
                target.append((exact, term))

    @staticmethod
    def _tag_matches(tag, terms):
        return any(tag == t if exact else t in tag for exact, t in terms)

    def match(self, e):
        if e.level < self.level:
            return False
        if self.uid is not None and e.uid != self.uid:
            return False
        if self.include or self.exclude:
            tag = e.tag.lower()
            if self.include and not self._tag_matches(tag, self.include):
                return False
            if self._tag_matches(tag, self.exclude):
                return False
        q = self.query
        return q is None or bool(q.search(e.msg) or q.search(e.tag))


# ---------------------------------------------------------------- adb

def find_adb():
    found = shutil.which("adb")
    if found:
        return found
    roots = [os.environ.get("ANDROID_HOME"), os.environ.get("ANDROID_SDK_ROOT"),
             os.path.expanduser("~/Android/Sdk")]
    for root in filter(None, roots):
        path = os.path.join(root, "platform-tools", "adb")
        if os.access(path, os.X_OK):
            return path
    return None


def run_adb(adb, *args, timeout=15):
    """stdout команды; при ошибке бросает OSError или SubprocessError."""
    return subprocess.run(
        [adb, *args], stdin=subprocess.DEVNULL, stdout=subprocess.PIPE,
        stderr=subprocess.DEVNULL, timeout=timeout, check=True,
    ).stdout.decode("utf-8", "replace")


def parse_devices(text):
    """`adb devices -l` -> [(serial, state, model)]."""
    result = []
    for line in text.splitlines():
        m = re.match(r"^(\S+)\s+(device|offline|unauthorized|authorizing|recovery|"
                     r"sideload|bootloader|connecting|no permissions)\b(.*)$", line)
        if m:
            model = re.search(r"\bmodel:(\S+)", m[3])
            result.append((m[1], m[2], model[1].replace("_", " ") if model else ""))
    return result


def parse_packages(text):
    """`pm list packages -U` -> {пакет: uid}."""
    return {m[1]: int(m[2])
            for m in re.finditer(r"^package:(\S+) uid:(\d+)", text, re.M)}


def parse_ps(text):
    """`ps -A -o PID,NAME` -> {pid: имя}."""
    return {int(m[1]): m[2].strip()
            for m in re.finditer(r"^\s*(\d+)\s+(\S.*)$", text, re.M)}


class LogReader:
    """Процесс `adb logcat`; разобранные записи складываются в `queue`."""

    def __init__(self, adb, serial, since=None, skip=(), tail=20000, limit=200000):
        self.queue = deque(maxlen=limit)
        self.skip = set(skip)  # уже показанные строки последней миллисекунды
        self.done = False
        self.error = ""
        self.proc = subprocess.Popen(
            [adb, "-s", serial, "logcat", "-v", "threadtime", "-v", "year",
             "-v", "uid", "-T", since or str(tail)],
            stdin=subprocess.DEVNULL, stdout=subprocess.PIPE,
            stderr=subprocess.STDOUT)
        threading.Thread(target=self._read, daemon=True).start()

    def _read(self):
        with self.proc.stdout as out:
            for raw in out:
                line = raw.decode("utf-8", "replace")
                entry = parse_line(line)
                if entry is None:
                    if line.strip() and not line.startswith("---------"):
                        self.error = line.strip()
                elif not self.skip or str(entry) not in self.skip:
                    self.queue.append(entry)
        self.proc.wait()
        self.done = True

    def stop(self):
        if self.proc.poll() is None:
            self.proc.terminate()
