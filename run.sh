#!/usr/bin/env bash
# Запускает Android Log Reader, предварительно проверив зависимости.
set -euo pipefail
dir="$(dirname "$(readlink -f "$0")")"

if ! command -v python3 >/dev/null; then
    echo "Не найден python3. Установите: sudo apt install python3" >&2
    exit 1
fi
if ! python3 - 2>/dev/null <<'EOF'
import gi
gi.require_version("Gtk", "4.0")
from gi.repository import Gtk
raise SystemExit(Gtk.check_version(4, 12, 0) is not None)
EOF
then
    echo "Нужен GTK 4.12 или новее для Python." >&2
    echo "Установите: sudo apt install python3-gi gir1.2-gtk-4.0" >&2
    exit 1
fi
if ! command -v adb >/dev/null; then
    # Не ошибка: программа ищет adb ещё и в Android SDK.
    echo "adb не найден в PATH. Если его нет и в Android SDK: sudo apt install adb" >&2
fi

exec python3 "$dir/android_log_reader.py" "$@"
