"""Сведения об устройстве: разбор dumpsys, df и getprop. Без зависимости от GTK.

Каждый parse_* возвращает строки (название, значение, доля 0..1 или None).
"""
import re

BATTERY_STATUS = {2: "заряжается", 3: "разряжается", 4: "не заряжается",
                  5: "заряжена полностью"}
BATTERY_HEALTH = {2: "хорошее", 3: "перегрев", 4: "неисправна", 5: "перенапряжение",
                  6: "ошибка", 7: "переохлаждение"}
POWER = (("AC powered", "сеть"), ("USB powered", "USB"),
         ("Wireless powered", "беспроводная зарядка"), ("Dock powered", "док-станция"))


def number(value, digits=1):
    return f"{value:.{digits}f}".replace(".", ",")


def parse_battery(text):
    data = {}
    for m in re.finditer(r"^\s*([\w ]+): (\S+)\s*$", text, re.M):
        data.setdefault(m[1], m[2])

    def value(key):
        try:
            return int(data[key])
        except (KeyError, ValueError):
            return None

    rows = []
    level, scale = value("level"), value("scale") or 100
    if level is not None:
        rows.append(("Заряд", f"{level * 100 // scale} %", level / scale))
    if value("status") is not None:
        status = BATTERY_STATUS.get(value("status"), "неизвестно")
        sources = [name for key, name in POWER if data.get(key) == "true"]
        rows.append(("Состояние", status + (f" ({', '.join(sources)})" if sources else ""),
                     None))
    if value("temperature") is not None:
        rows.append(("Температура", f"{number(value('temperature') / 10)} °C", None))
    if value("health") is not None:
        rows.append(("Исправность",
                     BATTERY_HEALTH.get(value("health"), "неизвестно"), None))
    if value("voltage"):
        rows.append(("Напряжение", f"{number(value('voltage') / 1000, 2)} В", None))
    if (value("Charge counter") or 0) > 0:
        rows.append(("Осталось заряда", f"{value('Charge counter') // 1000} мА·ч", None))
    return rows


def parse_memory(text):
    """Итоги `dumpsys meminfo`. Свободная включает кэш, который система освободит."""
    def total(name):
        m = re.search(rf"^\s*{name}:\s*([\d,]+)K", text, re.M)
        return int(m[1].replace(",", "")) if m else None

    def gib(kib):
        return f"{number(kib / 1024 ** 2)} ГБ"

    whole, used, free = total("Total RAM"), total("Used RAM"), total("Free RAM")
    rows = []
    if whole:
        rows.append(("Всего", gib(whole), None))
        if used is not None:
            rows.append(("Занято", gib(used), min(used / whole, 1)))
    if free is not None:
        rows.append(("Свободно с кэшем", gib(free), None))
    swap = re.search(r"ZRAM:.*? for\s+([\d,]+)K in swap \(\s*([\d,]+)K total", text)
    if swap:
        used, whole = (int(v.replace(",", "")) for v in swap.groups())
        if whole:
            rows.append(("Подкачка", f"{gib(used)} из {gib(whole)}", used / whole))
    return rows


def parse_storage(text):
    """`df -k`: внутренний накопитель и карты памяти."""
    rows, seen = [], set()
    for line in text.splitlines():
        m = re.match(r"^\S+\s+(\d+)\s+(\d+)\s+(\d+)\s+\S+\s+(/.*)$", line)
        if not m:
            continue
        whole, _used, free = (int(m[i]) * 1024 for i in (1, 2, 3))
        mount = m[4].strip()
        card = re.fullmatch(r"/storage/([0-9A-Fa-f]{4}-[0-9A-Fa-f]{4})", mount)
        if (mount != "/data" and not card) or not whole or mount in seen:
            continue
        seen.add(mount)
        # Занятым считаем всё недоступное, включая системный резерв.
        taken = whole - free
        rows.append((f"Карта {card[1]}" if card else "Внутренний",
                     f"занято {number(taken / 1e9)} из {number(whole / 1e9)} ГБ, "
                     f"свободно {number(free / 1e9)} ГБ", taken / whole))
    return rows


def parse_props(text):
    props = dict(re.findall(r"^\[([^\]]+)\]: \[(.*)\]$", text, re.M))

    def get(*names):
        return next((props[n] for n in names if props.get(n)), "")

    maker, model = get("ro.product.manufacturer"), get("ro.product.model")
    name = get("ro.product.marketname", "ro.config.marketing_name")
    sdk, abi = get("ro.build.version.sdk"), get("ro.product.cpu.abi")
    android = get("ro.build.version.release")
    chip = " ".join(filter(None, (get("ro.soc.manufacturer"), get("ro.soc.model"))))
    rows = (
        ("Название", name),
        ("Модель", f"{maker} {model}".strip()),
        ("Android", f"{android} (API {sdk})" if android and sdk else android),
        ("Патч безопасности", get("ro.build.version.security_patch")),
        ("Прошивка", get("ro.build.version.incremental")),
        ("Процессор", ", ".join(filter(None, (chip, abi)))),
    )
    return [(title, value, None) for title, value in rows if value]


# (раздел, команда на устройстве, разбор)
SECTIONS = (
    ("Устройство", ("getprop",), parse_props),
    ("Батарея", ("dumpsys", "battery"), parse_battery),
    ("Память", ("dumpsys", "meminfo"), parse_memory),
    ("Накопитель", ("df", "-k"), parse_storage),
)
