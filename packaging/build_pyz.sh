#!/usr/bin/env bash
# Собирает dist/AndroidLogReader.pyz: вся программа для Linux одним файлом.
set -euo pipefail
cd "$(dirname "$0")/.."
stage="$(mktemp -d)"
trap 'rm -rf "$stage"' EXIT
cp android_log_reader.py device_info.py logcat_core.py "$stage/"
cp packaging/pyz_main.py "$stage/__main__.py"
mkdir -p dist
python3 -m zipapp "$stage" -c -p "/usr/bin/env python3" -o dist/AndroidLogReader.pyz
echo "Готово: $PWD/dist/AndroidLogReader.pyz"
