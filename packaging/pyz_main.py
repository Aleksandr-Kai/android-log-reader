"""Точка входа .pyz: проверяет зависимости и запускает программу."""
import shutil
import subprocess
import sys


def fail():
    text = ("Нужен GTK 4.12 или новее для Python.\n"
            "Установите: sudo apt install python3-gi gir1.2-gtk-4.0")
    print(text, file=sys.stderr)
    # При запуске двойным щелчком терминала нет, и сообщение никто не увидит.
    if not sys.stderr.isatty() and shutil.which("notify-send"):
        subprocess.run(["notify-send", "Android Log Reader", text], check=False)
    sys.exit(1)


try:
    import gi
    gi.require_version("Gtk", "4.0")
    from gi.repository import Gtk
except (ImportError, ValueError):
    fail()
if Gtk.check_version(4, 12, 0) is not None:
    fail()

import android_log_reader  # noqa: E402

android_log_reader.main()
