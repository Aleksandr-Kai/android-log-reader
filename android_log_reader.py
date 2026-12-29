#!/usr/bin/env python3
"""Android Log Reader: просмотр logcat с цветовой подсветкой (GTK 4)."""
import json
import re
import subprocess
import threading
import time
import zlib
from bisect import bisect_left
from pathlib import Path

import gi

gi.require_version("Gdk", "4.0")
gi.require_version("Graphene", "1.0")
gi.require_version("Gtk", "4.0")
from gi.repository import Gdk, Gio, GLib, GObject, Graphene, Gtk, Pango  # noqa: E402

import device_info  # noqa: E402
import logcat_core as core  # noqa: E402

APP_ID = "local.AndroidLogReader"
MAX_LINES = 200_000
SETTINGS = Path(GLib.get_user_config_dir()) / "android-log-reader" / "settings.json"
ALL_APPS = "Все приложения"
# Заголовки групп в списке приложений; в именах пакетов пробелов не бывает.
IN_LOG, NOT_IN_LOG = "Есть записи в логе", "Нет записей в логе"

DARK = {
    "bg": "#1b1d21", "fg": "#d5d8de", "dim": "#8a909b", "sel": "#34507a",
    "levels": ["#8f96a3", "#6cb2f7", "#7ccf83", "#f0c04c", "#ff7b72", "#ff9ae0"],
    "tags": ["#7fc8f8", "#f6a97a", "#9ddb8a", "#d6a4f5", "#f2d06b", "#6fdcc8",
             "#f59ab5", "#a9b8ff", "#c8d46a", "#e8b39a", "#7ee0a8", "#d9b8d4"],
    "syntax": {"exc": "#ff8f86", "src": "#6fc3df", "url": "#7aa8ff",
               "str": "#c3d98b", "num": "#e0a878"},
    "hit": "#ffe066",
}
LIGHT = {
    "bg": "#ffffff", "fg": "#24292f", "dim": "#666d76", "sel": "#bcd7fb",
    "levels": ["#666d76", "#0b62c4", "#1a7534", "#8a5a00", "#c4232c", "#a3128a"],
    "tags": ["#0b62a4", "#a34a08", "#2d7a1f", "#7d3ab0", "#7d6200", "#0a7566",
             "#b02a5b", "#4350c0", "#5c6a00", "#94502f", "#15774a", "#84467c"],
    "syntax": {"exc": "#b3202a", "src": "#0a6c86", "url": "#1f55c8",
               "str": "#4b6b12", "num": "#9a4d10"},
    "hit": "#ffd633",
}

SYNTAX_RE = re.compile(
    r"(?P<url>\b(?:https?|wss?|content|file)://[^\s\"'<>)]+)"
    r"|(?P<src>\([\w$.<>-]+\.(?:java|kt|cpp|cc|c|dart|js):\d+\))"
    r"|(?P<exc>\b(?:[a-zA-Z_][\w$]*\.)*[A-Z][\w$]*(?:Exception|Error)\b"
    r"|FATAL EXCEPTION|\bCaused by\b)"
    r"|(?P<str>\"[^\"]*\")"
    r"|(?P<num>(?<![\w.])-?(?:0x[0-9a-fA-F]+|\d+(?:\.\d+)?)(?![\w.]))"
)


def build_css(p):
    css = [f"""
    .log {{ background: {p['bg']}; color: {p['fg']}; }}
    .log listview, .log row {{ background: {p['bg']}; color: {p['fg']}; }}
    /* Без плавных переходов: иначе при прокрутке подсветка под курсором двоится. */
    .log row, .log row > cell, .app-list > row {{ transition: none; }}
    .log row:hover {{ background: alpha({p['fg']}, 0.07); }}
    .log row:selected {{ background: {p['sel']}; }}
    .log row > cell {{ padding: 0; border: none; }}
    .log label.cell {{ padding: 1px 6px; font-family: monospace; font-size: 10pt; }}
    .log label.dim {{ color: {p['dim']}; }}
    .log label.level {{ font-weight: bold; }}
    .details, .details text {{ background: {p['bg']}; color: {p['fg']};
                               font-family: monospace; font-size: 10pt; }}
    entry.bad {{ outline: 2px solid #d9363e; }}
    .app-group {{ font-weight: bold; font-size: 9pt; padding: 5px 8px;
                  margin-top: 6px; border-radius: 4px; }}
    .app-group.present {{ color: {p['bg']}; background: {p['levels'][2]}; }}
    .app-group.absent {{ background: alpha(currentColor, 0.12); }}
    .app-name {{ padding-left: 10px; }}
    .status {{ padding: 4px 10px; }}
    """]
    for i, color in enumerate(p["levels"]):
        css.append(f".log label.level.l{i} {{ color: {p['bg']}; background: {color}; }}")
        # Подробные уровни приглушены или нейтральны, W/E/F окрашивают строку.
        text = {0: p["dim"], 1: p["fg"], 2: p["fg"]}.get(i, color)
        css.append(f".log label.msg.l{i} {{ color: {text}; }}")
        if i >= 3:
            css.append(f".log label.tint.l{i} {{ background: "
                       f"alpha({color}, {0.08 if i == 3 else 0.15}); }}")
    css.append(".log label.msg.l5 { font-weight: bold; }")
    for i, color in enumerate(p["tags"]):
        css.append(f".log label.t{i} {{ color: {color}; }}")
    return "\n".join(css)


def rgb16(color):
    c = Gdk.RGBA()
    c.parse(color)
    return [int(v * 65535) for v in (c.red, c.green, c.blue)]


class Row(GObject.Object):
    def __init__(self, entry):
        super().__init__()
        self.entry = entry


class LogModel(GObject.Object, Gio.ListModel):
    """Обёртки строк создаются по запросу, только для видимой части списка."""

    def __init__(self):
        super().__init__()
        self.rows = []

    def do_get_item_type(self):
        return Row.__gtype__

    def do_get_n_items(self):
        return len(self.rows)

    def do_get_item(self, pos):
        return Row(self.rows[pos]) if pos < len(self.rows) else None

    def replace(self, rows):
        old, self.rows = len(self.rows), rows
        self.items_changed(0, old, len(rows))

    def append(self, rows):
        if rows:
            old = len(self.rows)
            self.rows.extend(rows)
            self.items_changed(old, 0, len(rows))

    def drop_before(self, seq):
        n = bisect_left(self.rows, seq, key=lambda e: e.seq)
        if n:
            del self.rows[:n]
            self.items_changed(0, n, 0)


class DeviceWatcher(threading.Thread):
    """Фоновый опрос adb: устройства, процессы, установленные пакеты."""

    def __init__(self, adb, on_devices, on_info):
        super().__init__(daemon=True)
        self.adb, self.on_devices, self.on_info = adb, on_devices, on_info
        self.serial = None
        # Каждый запрос оставляет строку adbd в логе, поэтому список процессов
        # перечитывается, только когда встретился незнакомый PID.
        self.need_info = False
        self.wake, self.stopping = threading.Event(), False

    def watch(self, serial):
        self.serial = serial
        self.wake.set()

    def stop(self):
        self.stopping = True
        self.wake.set()

    def run(self):
        last_serial, packages_at, users, packages = None, 0, set(), {}
        while not self.stopping:
            self.wake.clear()
            try:
                devices = core.parse_devices(core.run_adb(self.adb, "devices", "-l"))
                GLib.idle_add(self.on_devices, devices, "")
            except (OSError, subprocess.SubprocessError) as e:
                devices = []
                GLib.idle_add(self.on_devices, devices, f"Ошибка adb: {e}")
            serial = self.serial
            ready = any(d[0] == serial and d[1] == "device" for d in devices)
            if ready and (self.need_info or serial != last_serial):
                self.need_info = False
                try:
                    shell = (self.adb, "-s", serial, "shell")
                    if serial != last_serial or time.monotonic() - packages_at > 30:
                        packages_at = time.monotonic()
                        packages = core.parse_packages(
                            core.run_adb(*shell, "pm", "list", "packages", "-U"))
                        users = set(core.parse_packages(core.run_adb(
                            *shell, "pm", "list", "packages", "-3", "-U")))
                    procs = core.parse_ps(
                        core.run_adb(*shell, "ps", "-A", "-o", "PID,NAME"))
                    last_serial = serial
                    GLib.idle_add(self.on_info, serial, procs, packages, users)
                except (OSError, subprocess.SubprocessError):
                    last_serial = None  # устройство отвалилось, повторим
            self.wake.wait(3)


class AppPicker(Gtk.MenuButton):
    """Выбор приложения. Ширина списка постоянна: стандартный Gtk.DropDown меняет её
    под видимые имена, и ползунок прокрутки уходит из-под курсора."""

    def __init__(self, on_picked, names_in_log):
        super().__init__(tooltip_text="Приложение", width_request=240)
        self.on_picked, self.names_in_log = on_picked, names_in_log
        self.names, self.selected, self.present = [], None, set()
        self.caption = Gtk.Label(label=ALL_APPS, xalign=0, hexpand=True, width_chars=24,
                                 max_width_chars=24, ellipsize=Pango.EllipsizeMode.MIDDLE)
        face = Gtk.Box(spacing=6)
        face.append(self.caption)
        face.append(Gtk.Image(icon_name="pan-down-symbolic"))
        self.set_child(face)

        self.search = Gtk.SearchEntry(placeholder_text="Часть имени", hexpand=True)
        self.search.connect("search-changed", lambda *_: self.refill())
        self.search.connect("activate", self.pick_first)
        self.search.connect("stop-search", lambda *_: self.popdown())
        self.model = Gtk.StringList()
        factory = Gtk.SignalListItemFactory()
        factory.connect("setup", lambda _f, item: item.set_child(
            Gtk.Label(xalign=0, ellipsize=Pango.EllipsizeMode.MIDDLE)))
        factory.connect("bind", self.bind)
        self.selection = Gtk.SingleSelection(model=self.model, autoselect=False,
                                             can_unselect=True)
        self.list = Gtk.ListView(model=self.selection, factory=factory,
                                 single_click_activate=True, css_classes=["app-list"])
        self.list.connect("activate", lambda _l, pos: self.pick(pos))
        scroller = Gtk.ScrolledWindow(
            child=self.list, overlay_scrolling=False, vexpand=True,
            hscrollbar_policy=Gtk.PolicyType.NEVER,
            vscrollbar_policy=Gtk.PolicyType.ALWAYS)
        scroller.set_size_request(460, 420)
        self.scroller = scroller
        self.summary = Gtk.Label(css_classes=["dim-label"], xalign=0)
        box = Gtk.Box(orientation=Gtk.Orientation.VERTICAL, spacing=6)
        for w in (self.search, scroller, self.summary):
            box.append(w)
        self.set_popover(Gtk.Popover(child=box))
        self.get_popover().connect("map", self.on_open)

    def bind(self, _factory, item):
        name, label = item.get_item().get_string(), item.get_child()
        label.set_text(name)
        header = name in (IN_LOG, NOT_IN_LOG)
        item.set_selectable(not header)
        item.set_activatable(not header)
        item.set_focusable(not header)
        label.set_tooltip_text(None if header else name)
        if header:
            classes = ["app-group", "present" if name == IN_LOG else "absent"]
        elif name == ALL_APPS:
            classes = []
        else:
            classes = ["app-name"] + ([] if name in self.present else ["dim-label"])
        label.set_css_classes(classes)

    def on_open(self, *_):
        self.present = self.names_in_log()
        self.search.set_text("")
        self.refill()
        self.search.grab_focus()

    def refill(self):
        text = self.search.get_text().strip().lower()
        found = [n for n in self.names if text in n.lower()]
        in_log = [n for n in found if n in self.present]
        rest = [n for n in found if n not in self.present]
        rows = [] if text else [ALL_APPS]
        for header, names in ((IN_LOG, in_log), (NOT_IN_LOG, rest)):
            if names:
                rows += [header, *names]
        self.model.splice(0, self.model.get_n_items(), rows)
        current = self.selected or ALL_APPS
        if current in rows:
            self.selection.set_selected(rows.index(current))
            self.list.scroll_to(rows.index(current), Gtk.ListScrollFlags.NONE, None)
        self.summary.set_text(f"Есть в логе: {len(in_log)}, всего: {len(found)}")

    def pick_first(self, *_):
        for pos in range(self.model.get_n_items()):
            if self.pick(pos):
                break

    def pick(self, pos):
        name = self.model.get_string(pos)
        if name in (IN_LOG, NOT_IN_LOG):
            return False
        self.popdown()
        self.select(None if name == ALL_APPS else name)
        return True

    def select(self, name, notify=True):
        self.selected = name
        self.caption.set_text(name or ALL_APPS)
        self.caption.set_tooltip_text(name)
        if notify:
            self.on_picked(name)


class InfoWindow(Gtk.Window):
    """Сведения об устройстве. Команды идут параллельно, meminfo самая долгая."""

    def __init__(self, parent, adb, serial):
        super().__init__(title="Сведения об устройстве", transient_for=parent,
                         destroy_with_parent=True, default_width=480,
                         default_height=690)
        self.adb, self.serial = adb, serial
        self.loading = 0
        header = Gtk.HeaderBar()
        self.refresh_btn = Gtk.Button(icon_name="view-refresh-symbolic",
                                      tooltip_text="Обновить (F5)")
        self.refresh_btn.connect("clicked", lambda *_: self.refresh())
        header.pack_start(self.refresh_btn)
        self.set_titlebar(header)

        box = Gtk.Box(orientation=Gtk.Orientation.VERTICAL, spacing=6, margin_top=12,
                      margin_bottom=16, margin_start=16, margin_end=16)
        self.grids = []
        for title, _command, _parse in device_info.SECTIONS:
            box.append(Gtk.Label(label=title, xalign=0, margin_top=8,
                                 css_classes=["heading"]))
            grid = Gtk.Grid(column_spacing=16, row_spacing=4)
            box.append(grid)
            self.grids.append(grid)
            self.fill(grid, [("Загрузка…", "", None)])
        self.set_child(Gtk.ScrolledWindow(
            child=box, hscrollbar_policy=Gtk.PolicyType.NEVER))

        keys = Gtk.ShortcutController()
        for key, callback in (("F5", self.refresh), ("Escape", self.close)):
            keys.add_shortcut(Gtk.Shortcut.new(
                Gtk.ShortcutTrigger.parse_string(key),
                Gtk.CallbackAction.new(lambda *_, cb=callback: (cb(), True)[1])))
        self.add_controller(keys)
        self.refresh()

    def refresh(self):
        if self.loading:
            return
        self.loading = len(self.grids)
        self.refresh_btn.set_sensitive(False)
        for grid, (_title, command, parse) in zip(self.grids, device_info.SECTIONS):
            threading.Thread(target=self.load, args=(grid, command, parse),
                             daemon=True).start()

    def load(self, grid, command, parse):
        try:
            rows = parse(core.run_adb(self.adb, "-s", self.serial, "shell", *command,
                                      timeout=30))
            rows = rows or [("Нет данных", "", None)]
        except (OSError, subprocess.SubprocessError):
            rows = [("Не удалось получить данные", "", None)]
        GLib.idle_add(self.loaded, grid, rows)

    def loaded(self, grid, rows):
        self.fill(grid, rows)
        self.loading -= 1
        self.refresh_btn.set_sensitive(not self.loading)
        return False

    @staticmethod
    def fill(grid, rows):
        while child := grid.get_first_child():
            grid.remove(child)
        line = 0
        for title, value, share in rows:
            grid.attach(Gtk.Label(label=title, xalign=0, yalign=0, width_chars=18,
                                  css_classes=["dim-label"]), 0, line, 1, 1)
            grid.attach(Gtk.Label(label=value, xalign=0, hexpand=True, wrap=True,
                                  selectable=True, focusable=False), 1, line, 1, 1)
            line += 1
            if share is not None:
                grid.attach(Gtk.ProgressBar(fraction=share, margin_bottom=4),
                            1, line, 1, 1)
                line += 1


class Window(Gtk.ApplicationWindow):
    def __init__(self, app):
        super().__init__(application=app, title="Android Log Reader")
        try:
            self.settings = json.loads(SETTINGS.read_text())
        except (OSError, ValueError):
            self.settings = {}
        self.set_default_size(self.settings.get("width", 1280),
                              self.settings.get("height", 760))
        if self.settings.get("maximized"):
            self.maximize()

        self.adb = core.find_adb()
        self.devices, self.serial = [], None
        self.reader = None
        self.last_stamp, self.last_lines = None, set()
        self.entries, self.seq = [], 0
        self.procs, self.packages, self.uid_names = {}, {}, {}
        self.app_name, self.app_uid = None, None
        self.query, self.filter = None, core.Filter()
        self.paused, self.updating, self.filter_timer = False, False, 0
        self.message = ""
        self.context_entry = None

        self.css = Gtk.CssProvider()
        Gtk.StyleContext.add_provider_for_display(
            self.get_display(), self.css, Gtk.STYLE_PROVIDER_PRIORITY_APPLICATION)
        self.palette = DARK
        self.build_actions()
        self.build_ui()
        self.apply_palette()
        self.connect("map", lambda *_: self.apply_palette())
        Gtk.Settings.get_default().connect(
            "notify::gtk-theme-name", lambda *_: GLib.idle_add(self.apply_palette))
        self.connect("close-request", self.on_close)

        self.watcher = None
        if self.adb:
            self.watcher = DeviceWatcher(self.adb, self.on_devices, self.on_info)
            self.watcher.start()
        else:
            self.message = "adb не найден: sudo apt install adb"
        self.timer = GLib.timeout_add(100, self.on_tick)
        self.update_filter()

    # ------------------------------------------------------------ интерфейс

    def build_actions(self):
        for name, callback, accels in (
            ("clear", self.clear_view, ["<Control>l"]),
            ("clear-device", self.confirm_clear_device, []),
            ("save", self.save, ["<Control>s"]),
            ("find", lambda: self.text_entry.grab_focus(), ["<Control>f"]),
            ("find-next", lambda: self.find(1), ["F3"]),
            ("find-prev", lambda: self.find(-1), ["<Shift>F3"]),
            ("pause", lambda: self.pause_btn.set_active(not self.paused),
             ["<Control>p"]),
            ("follow", lambda: self.follow_btn.set_active(True), ["<Control>End"]),
            ("info", self.show_info, ["<Control>i"]),
            ("reset", self.reset_filters, ["<Control>r"]),
            ("copy", self.copy_selection, []),
            ("tag-only", lambda: self.context_tag(""), []),
            ("tag-hide", lambda: self.context_tag("-"), []),
            ("app-only", self.context_app, []),
        ):
            action = Gio.SimpleAction.new(name, None)
            action.connect("activate", lambda _a, _p, cb=callback: cb())
            self.add_action(action)
            self.get_application().set_accels_for_action("win." + name, accels)

    def build_ui(self):
        def icon_button(cls, icon, tip, action=None):
            b = cls(icon_name=icon, tooltip_text=tip)
            if action:
                b.set_action_name(action)
            return b

        header = Gtk.HeaderBar()
        self.set_titlebar(header)
        self.device_drop = Gtk.DropDown.new_from_strings(["Нет устройств"])
        self.device_drop.set_tooltip_text("Устройство")
        self.device_drop.connect("notify::selected", self.on_device_selected)
        header.pack_start(self.device_drop)
        self.pause_btn = icon_button(Gtk.ToggleButton, "media-playback-pause-symbolic",
                                     "Пауза (Ctrl+P)")
        self.pause_btn.connect("toggled", self.on_pause)
        header.pack_start(self.pause_btn)
        header.pack_start(icon_button(Gtk.Button, "edit-clear-all-symbolic",
                                      "Очистить экран (Ctrl+L)", "win.clear"))
        self.follow_btn = icon_button(Gtk.ToggleButton, "go-bottom-symbolic",
                                      "Следить за новыми строками (Ctrl+End)")
        self.follow_btn.set_active(True)
        self.follow_btn.connect("toggled", lambda *_: self.scroll_to_end())
        header.pack_start(self.follow_btn)

        header.pack_start(icon_button(Gtk.Button, "dialog-information-symbolic",
                                      "Сведения об устройстве (Ctrl+I)", "win.info"))

        menu = Gio.Menu()
        menu.append("Сбросить фильтры", "win.reset")
        menu.append("Очистить буфер на устройстве…", "win.clear-device")
        header.pack_end(Gtk.MenuButton(icon_name="open-menu-symbolic", menu_model=menu,
                                       tooltip_text="Меню"))
        header.pack_end(icon_button(Gtk.Button, "document-save-symbolic",
                                    "Сохранить показанное в файл (Ctrl+S)", "win.save"))

        bar = Gtk.Box(spacing=6, margin_top=6, margin_bottom=6,
                      margin_start=8, margin_end=8)
        self.level_drop = Gtk.DropDown.new_from_strings(
            [f"{n} и выше" if i < 5 else n for i, n in enumerate(core.LEVEL_NAMES)])
        self.level_drop.set_tooltip_text("Минимальный уровень")
        level = self.settings.get("level", 0)
        self.level_drop.set_selected(level if level in range(6) else 0)
        self.level_drop.connect("notify::selected", lambda *_: self.update_filter())
        bar.append(self.level_drop)

        self.app_drop = AppPicker(self.on_app_picked, self.names_in_log)
        bar.append(self.app_drop)

        self.tag_entry = Gtk.Entry(
            placeholder_text="Теги: Foo, -Bar", width_chars=22,
            tooltip_text="Через запятую. -Тег скрывает, =Тег ищет точное совпадение")
        self.tag_entry.connect("changed", self.queue_filter)
        bar.append(self.tag_entry)

        self.text_entry = Gtk.SearchEntry(placeholder_text="Поиск по тексту (Ctrl+F)",
                                          hexpand=True)
        self.text_entry.connect("changed", self.queue_filter)
        self.text_entry.connect("activate", lambda *_: self.find(1))
        bar.append(self.text_entry)
        self.regex_btn = Gtk.ToggleButton(label=".*", tooltip_text="Регулярное выражение")
        self.regex_btn.connect("toggled", lambda *_: self.update_filter())
        bar.append(self.regex_btn)
        self.only_btn = Gtk.ToggleButton(
            label="Только совпадения", active=True,
            tooltip_text="Если выключено, совпадения лишь подсвечиваются. "
                         "Переход: F3 и Shift+F3")
        self.only_btn.connect("toggled", lambda *_: self.update_filter())
        bar.append(self.only_btn)

        self.model = LogModel()
        self.selection = Gtk.MultiSelection(model=self.model)
        self.selection.connect("selection-changed", self.on_selection)
        self.view = Gtk.ColumnView(model=self.selection, css_classes=["log"])
        for title, kind, width in (("Время", "time", 115), ("PID", "pid", 60),
                                   ("Приложение", "app", 190), ("", "level", 26),
                                   ("Тег", "tag", 190), ("Сообщение", "msg", -1)):
            factory = Gtk.SignalListItemFactory()
            factory.connect("setup", self.setup_cell, kind)
            factory.connect("bind", self.bind_cell, kind)
            column = Gtk.ColumnViewColumn(title=title, factory=factory,
                                          resizable=kind not in ("msg", "level"))
            if width > 0:
                column.set_fixed_width(width)
            else:
                column.set_expand(True)
            self.view.append_column(column)

        wheel = Gtk.EventControllerScroll(
            flags=Gtk.EventControllerScrollFlags.VERTICAL,
            propagation_phase=Gtk.PropagationPhase.CAPTURE)
        wheel.connect("scroll", self.on_wheel)
        self.view.add_controller(wheel)
        shortcuts = Gtk.ShortcutController()
        shortcuts.add_shortcut(Gtk.Shortcut.new(
            Gtk.ShortcutTrigger.parse_string("<Control>c"),
            Gtk.NamedAction.new("win.copy")))
        self.view.add_controller(shortcuts)

        scroller = Gtk.ScrolledWindow(child=self.view, vexpand=True)
        drag = Gtk.GestureClick(propagation_phase=Gtk.PropagationPhase.CAPTURE)
        drag.connect("pressed", lambda *_: self.follow_btn.set_active(False))
        scroller.get_vscrollbar().add_controller(drag)

        context = Gio.Menu()
        context.append("Копировать", "win.copy")
        context.append("Только этот тег", "win.tag-only")
        context.append("Скрыть этот тег", "win.tag-hide")
        context.append("Только это приложение", "win.app-only")
        self.popover = Gtk.PopoverMenu(menu_model=context, has_arrow=False,
                                       halign=Gtk.Align.START)

        self.details = Gtk.TextView(
            editable=False, css_classes=["details"], left_margin=8, top_margin=6,
            wrap_mode=Gtk.WrapMode.WORD_CHAR)
        self.details_box = Gtk.ScrolledWindow(child=self.details, visible=False)
        paned = Gtk.Paned(orientation=Gtk.Orientation.VERTICAL,
                          start_child=scroller, end_child=self.details_box,
                          resize_end_child=False, shrink_end_child=False)
        self.details_box.set_size_request(-1, 130)

        self.status = Gtk.Label(xalign=0, css_classes=["status"],
                                ellipsize=Pango.EllipsizeMode.END)
        root = Gtk.Box(orientation=Gtk.Orientation.VERTICAL)
        for w in (bar, paned, self.status):
            root.append(w)
        self.popover.set_parent(root)
        self.root_box = root
        self.set_child(root)
        self.view.grab_focus()

    def apply_palette(self):
        """Палитра лога следует за темой: светлый текст окна значит тёмная тема."""
        c = self.get_color()
        dark = 0.3 * c.red + 0.59 * c.green + 0.11 * c.blue > 0.5
        self.palette = DARK if dark else LIGHT
        self.css.load_from_string(build_css(self.palette))
        self.syntax = {k: rgb16(v) for k, v in self.palette["syntax"].items()}
        self.hit_bg, self.hit_fg = rgb16(self.palette["hit"]), rgb16("#1b1d21")
        self.refresh_rows()

    # ------------------------------------------------------------ ячейки

    def setup_cell(self, _factory, item, kind):
        label = Gtk.Label(xalign=0.5 if kind == "level" else 0, single_line_mode=True,
                          ellipsize=Pango.EllipsizeMode.NONE if kind == "level"
                          else Pango.EllipsizeMode.END)
        click = Gtk.GestureClick(button=Gdk.BUTTON_SECONDARY)
        click.connect("pressed", self.on_context, item)
        label.add_controller(click)
        item.set_child(label)

    def bind_cell(self, _factory, item, kind):
        e, label = item.get_item().entry, item.get_child()
        level = f"l{e.level}"
        if kind == "time":
            text, classes = e.time, ["dim", "tint"]
        elif kind == "pid":
            text, classes = str(e.pid), ["dim", "tint"]
        elif kind == "app":
            text, classes = self.process_name(e), ["dim", "tint"]
        elif kind == "level":
            text, classes = core.LEVELS[e.level], ["level"]
        elif kind == "tag":
            color = zlib.crc32(e.tag.encode()) % len(self.palette["tags"])
            text, classes = e.tag, ["tint", f"t{color}"]
        else:
            text, classes = e.msg, ["msg", "tint"]
        label.set_css_classes(["cell", level, *classes])
        label.set_text(text)
        if kind in ("tag", "msg"):
            label.set_attributes(self.highlight(text, kind == "msg"))

    def highlight(self, text, syntax):
        # Хвост длинных строк на экран не попадает, полный текст внизу окна.
        text = text[:2000]
        attrs = Pango.AttrList()

        def add(attr, start, end):
            attr.start_index = len(text[:start].encode())
            attr.end_index = len(text[:end].encode())
            attrs.insert(attr)

        if syntax:
            for m in SYNTAX_RE.finditer(text):
                add(Pango.attr_foreground_new(*self.syntax[m.lastgroup]), *m.span())
                if m.lastgroup == "exc":
                    add(Pango.attr_weight_new(Pango.Weight.BOLD), *m.span())
        if self.query:
            for m in self.query.finditer(text):
                if m.end() > m.start():
                    add(Pango.attr_background_new(*self.hit_bg), *m.span())
                    add(Pango.attr_foreground_new(*self.hit_fg), *m.span())
        return attrs

    def process_name(self, e):
        return (self.procs.get(e.pid) or self.uid_names.get(e.uid)
                or ("" if e.uid is None else f"uid {e.uid}"))

    # ------------------------------------------------------------ устройства

    def on_devices(self, devices, error):
        if self.watcher is None:
            return False
        self.message = error
        if devices != self.devices:
            self.devices = devices
            serials = [d[0] for d in devices]
            self.updating = True
            names = [f"{model or serial}" + ("" if state == "device" else f" ({state})")
                     for serial, state, model in devices]
            self.device_drop.set_model(Gtk.StringList.new(names or ["Нет устройств"]))
            if self.serial in serials:
                self.device_drop.set_selected(serials.index(self.serial))
            self.updating = False
            # Пропавшее устройство остаётся выбранным, пока нет другого.
            if devices and self.serial not in serials:
                ready = [i for i, d in enumerate(devices) if d[1] == "device"]
                index = ready[0] if ready else 0
                self.device_drop.set_selected(index)
                self.select_device(serials[index])
        self.ensure_reader()
        return False

    def on_device_selected(self, *_):
        i = self.device_drop.get_selected()
        if not self.updating and i < len(self.devices):
            self.select_device(self.devices[i][0])

    def select_device(self, serial):
        if serial == self.serial:
            return
        self.stop_reader()
        self.serial = serial
        self.last_stamp, self.last_lines = None, set()
        self.procs = {}
        self.clear_view()
        self.watcher.watch(serial)
        self.ensure_reader()

    def device_state(self):
        return next((d[1] for d in self.devices if d[0] == self.serial), None)

    def ensure_reader(self):
        """Запускает чтение, в том числе повторно после обрыва связи."""
        if self.reader or self.device_state() != "device":
            return
        try:
            self.reader = core.LogReader(self.adb, self.serial, self.last_stamp,
                                         self.last_lines, limit=MAX_LINES)
        except OSError as e:
            self.message = f"Не удалось запустить adb: {e}"

    def stop_reader(self):
        if self.reader:
            self.reader.stop()
            self.reader = None

    def on_info(self, serial, procs, packages, users):
        if serial != self.serial:
            return False
        new_names = any(self.procs.get(pid) != name for pid, name in procs.items())
        self.procs.update(procs)  # имена завершённых процессов сохраняем
        if packages != self.packages:
            self.packages = packages
            by_uid = {}
            for name, uid in packages.items():
                by_uid.setdefault(uid, []).append(name)
            self.uid_names = {u: n[0] for u, n in by_uid.items() if len(n) == 1}
            names = sorted(packages, key=lambda n: (n not in users, n))
            self.app_drop.names = names
            if self.app_name not in packages:
                self.app_name = None
                self.app_drop.select(None, notify=False)
            # После переустановки у приложения новый uid.
            if packages.get(self.app_name) != self.app_uid:
                self.update_filter()
            new_names = True
        if new_names and not self.selection.get_selection().get_size():
            self.refresh_rows()
        return False

    # ------------------------------------------------------------ поток строк

    def on_tick(self):
        reader = self.reader
        if reader:
            finished = reader.done  # читаем до выборки, чтобы не потерять хвост
            if not self.paused:
                batch = []
                while reader.queue:
                    batch.append(reader.queue.popleft())
                if batch:
                    self.add_entries(batch)
            if finished and not reader.queue:
                self.reader = None
                if reader.error:
                    self.message = reader.error
        self.update_status()
        return True

    def add_entries(self, batch):
        for e in batch:
            self.seq += 1
            e.seq = self.seq
        stamp = batch[-1].stamp
        if stamp != self.last_stamp:
            self.last_stamp, self.last_lines = stamp, set()
        for e in reversed(batch):
            if e.stamp != stamp:
                break
            self.last_lines.add(str(e))
        if self.watcher and any(e.pid not in self.procs for e in batch):
            self.watcher.need_info = True
        self.entries.extend(batch)
        self.updating = True
        self.model.append([e for e in batch if self.filter.match(e)])
        if len(self.entries) > MAX_LINES:
            del self.entries[:len(self.entries) - MAX_LINES * 9 // 10]
            self.model.drop_before(self.entries[0].seq)
        self.updating = False
        self.scroll_to_end()

    def scroll_to_end(self):
        n = len(self.model.rows)
        if n and self.follow_btn.get_active():
            self.view.scroll_to(n - 1, None, Gtk.ListScrollFlags.NONE, None)

    def on_wheel(self, _controller, _dx, dy):
        if dy < 0:
            self.follow_btn.set_active(False)
        return False

    def on_pause(self, button):
        self.paused = button.get_active()

    def update_status(self):
        state = self.device_state()
        if not self.adb or self.message:
            text = self.message
        elif state is None:
            text = ("Устройство отключено, жду подключения" if self.serial else
                    "Подключите устройство с включённой отладкой по USB")
        elif state == "unauthorized":
            text = "Подтвердите отладку по USB на экране устройства"
        elif state != "device":
            text = f"Состояние устройства: {state}"
        elif self.paused:
            waiting = len(self.reader.queue) if self.reader else 0
            text = f"Пауза, накоплено строк: {waiting}"
        else:
            text = "Чтение"
        text += f"   |   Показано {len(self.model.rows)} из {len(self.entries)}"
        selected = self.selection.get_selection().get_size()
        if selected:
            text += f"   |   Выделено {selected}"
        if text != self.status.get_text():
            self.status.set_text(text)

    # ------------------------------------------------------------ фильтры

    def queue_filter(self, *_):
        if self.filter_timer:
            GLib.source_remove(self.filter_timer)
        self.filter_timer = GLib.timeout_add(200, self.update_filter)

    def update_filter(self):
        if self.filter_timer:
            GLib.source_remove(self.filter_timer)
            self.filter_timer = 0
        try:
            self.query = core.compile_query(self.text_entry.get_text(),
                                            self.regex_btn.get_active())
            self.text_entry.remove_css_class("bad")
            self.text_entry.set_tooltip_text(None)
        except re.error as e:
            self.text_entry.add_css_class("bad")
            self.text_entry.set_tooltip_text(f"Ошибка в выражении: {e}")
            return False
        self.app_uid = self.packages.get(self.app_name)
        self.filter = core.Filter(
            self.level_drop.get_selected(), self.app_uid, self.tag_entry.get_text(),
            self.query if self.only_btn.get_active() else None)
        self.refresh_rows([e for e in self.entries if self.filter.match(e)])
        return False

    def refresh_rows(self, rows=None):
        """Перерисовывает список, сохраняя место просмотра."""
        old = self.model.rows
        rows = old if rows is None else rows
        anchor = None
        adj = self.view.get_vadjustment()
        if old and not self.follow_btn.get_active() and adj.get_upper() > 0:
            index = int(adj.get_value() / adj.get_upper() * len(old))
            anchor = old[min(index, len(old) - 1)].seq
        self.updating = True
        self.model.replace(rows)
        self.updating = False
        self.on_selection()
        if anchor is not None and rows:
            pos = bisect_left(rows, anchor, key=lambda e: e.seq)
            self.view.scroll_to(min(pos, len(rows) - 1), None,
                                Gtk.ListScrollFlags.NONE, None)
        self.scroll_to_end()

    def on_app_picked(self, name):
        self.app_name = name
        self.update_filter()

    def names_in_log(self):
        """Пакеты, чьи строки есть в логе. У общих UID пакет определяется по процессу."""
        names = set()
        for pid, uid in {(e.pid, e.uid) for e in self.entries}:
            names.add(self.uid_names.get(uid))
            names.add(self.procs.get(pid, "").split(":")[0])
        return names

    def reset_filters(self):
        self.level_drop.set_selected(0)
        self.app_drop.select(None)
        self.tag_entry.set_text("")
        self.text_entry.set_text("")
        self.update_filter()

    def find(self, step):
        rows = self.model.rows
        if not self.query or not rows:
            return
        selected = self.selection.get_selection()
        if selected.get_size():
            start = selected.get_nth(0)
        else:
            start = -1 if step > 0 else 0
        for i in range(1, len(rows) + 1):
            pos = (start + i * step) % len(rows)
            e = rows[pos]
            if self.query.search(e.msg) or self.query.search(e.tag):
                self.follow_btn.set_active(False)
                self.view.scroll_to(
                    pos, None, Gtk.ListScrollFlags.SELECT | Gtk.ListScrollFlags.FOCUS,
                    None)
                return

    # ------------------------------------------------------------ выделение

    def selected_entries(self, limit=None):
        chosen = self.selection.get_selection()
        count = chosen.get_size()
        return [self.model.rows[chosen.get_nth(i)]
                for i in range(count if limit is None else min(count, limit))]

    def on_selection(self, *_):
        if self.updating:
            return
        chosen = self.selected_entries(500)
        if chosen:
            self.follow_btn.set_active(False)
            self.details.get_buffer().set_text("\n".join(map(str, chosen)))
        self.details_box.set_visible(bool(chosen))

    def copy_selection(self):
        chosen = self.selected_entries()
        if chosen:
            self.get_clipboard().set("\n".join(map(str, chosen)))

    def on_context(self, gesture, _n, x, y, item):
        self.context_entry = item.get_item().entry
        if not item.get_selected():
            self.selection.select_item(item.get_position(), True)
        point = Graphene.Point()
        point.x, point.y = x, y
        _ok, point = gesture.get_widget().compute_point(self.root_box, point)
        rect = Gdk.Rectangle()
        rect.x, rect.y, rect.width, rect.height = int(point.x), int(point.y), 1, 1
        self.popover.set_pointing_to(rect)
        self.popover.popup()

    def context_tag(self, prefix):
        if self.context_entry:
            term = f"{prefix}={self.context_entry.tag}"
            old = self.tag_entry.get_text().strip().rstrip(",")
            self.tag_entry.set_text(f"{old}, {term}" if prefix and old else term)

    def context_app(self):
        if not self.context_entry:
            return
        uid = self.context_entry.uid
        process = self.process_name(self.context_entry).split(":")[0]
        for name in (process, self.uid_names.get(uid)):
            if name in self.packages and self.packages[name] == uid:
                self.app_drop.select(name)
                return
        self.message = "Эта строка не от установленного приложения"

    # ------------------------------------------------------------ команды

    def clear_view(self):
        self.entries = []
        self.refresh_rows([])

    def confirm_clear_device(self):
        if self.device_state() != "device":
            return
        dialog = Gtk.AlertDialog(
            message="Очистить буфер логов на устройстве?",
            detail="Накопленные логи будут удалены с устройства без возможности "
                   "восстановления.",
            buttons=["Отмена", "Очистить"], cancel_button=0, default_button=0)
        serial = self.serial

        def answered(d, result):
            try:
                if d.choose_finish(result) != 1:
                    return
            except GLib.Error:
                return
            threading.Thread(target=self.clear_device, args=(serial,),
                             daemon=True).start()

        dialog.choose(self, None, answered)

    def clear_device(self, serial):
        try:
            core.run_adb(self.adb, "-s", serial, "logcat", "-c")
            GLib.idle_add(self.clear_view)
        except (OSError, subprocess.SubprocessError) as e:
            GLib.idle_add(self.show_error, "Не удалось очистить буфер", str(e))

    def show_info(self):
        if self.device_state() == "device":
            InfoWindow(self, self.adb, self.serial).present()
        else:
            self.show_error("Нет подключённого устройства",
                            "Подключите устройство и разрешите отладку по USB.")

    def show_error(self, message, detail):
        Gtk.AlertDialog(message=message, detail=detail).show(self)

    def save(self):
        rows = list(self.model.rows)
        now = GLib.DateTime.new_now_local().format("%Y-%m-%d_%H-%M-%S")
        dialog = Gtk.FileDialog(title="Сохранить лог", initial_name=f"logcat_{now}.log")

        def chosen(d, result):
            try:
                path = d.save_finish(result).get_path()
            except GLib.Error:
                return
            try:
                with open(path, "w", encoding="utf-8") as f:
                    f.writelines(f"{e}\n" for e in rows)
            except (OSError, TypeError) as e:
                self.show_error("Не удалось сохранить файл", str(e))

        dialog.save(self, None, chosen)

    def on_close(self, *_):
        GLib.source_remove(self.timer)
        self.stop_reader()
        if self.watcher:
            self.watcher.stop()
            self.watcher = None
        width, height = self.get_default_size()
        try:
            SETTINGS.parent.mkdir(parents=True, exist_ok=True)
            SETTINGS.write_text(json.dumps({
                "width": width, "height": height, "maximized": self.is_maximized(),
                "level": self.level_drop.get_selected()}))
        except OSError:
            pass
        self.popover.unparent()
        return False


class App(Gtk.Application):
    def __init__(self):
        super().__init__(application_id=APP_ID)

    def do_activate(self):
        (self.get_active_window() or Window(self)).present()


def main():
    GLib.set_application_name("Android Log Reader")
    App().run()


if __name__ == "__main__":
    main()
