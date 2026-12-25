#!/usr/bin/env bash
# Добавляет Android Log Reader в меню приложений текущего пользователя.
set -euo pipefail
dir="$(cd "$(dirname "$0")" && pwd)"
apps="${XDG_DATA_HOME:-$HOME/.local/share}/applications"
mkdir -p "$apps"
cat > "$apps/local.AndroidLogReader.desktop" <<EOF
[Desktop Entry]
Type=Application
Name=Android Log Reader
Comment=Просмотр логов Android через adb
Exec=python3 "$dir/android_log_reader.py"
Icon=utilities-system-monitor
Terminal=false
Categories=Development;
EOF
echo "Готово: $apps/local.AndroidLogReader.desktop"
