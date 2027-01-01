#!/usr/bin/env bash
# Сборка из Linux компилятором C# из Wine (wine-mono) и запуск проверок.
set -euo pipefail
cd "$(dirname "$0")"
export WINEDEBUG="${WINEDEBUG:--all}"
csc='C:\windows\mono\mono-2.0\lib\mono\4.5\csc.exe'
common=(/nologo /langversion:5 /codepage:65001 /optimize+ /r:System.Core.dll)
tests="$(mktemp -d)"
trap 'rm -rf "$tests"' EXIT
wine "$csc" "${common[@]}" /target:winexe /win32icon:app.ico /out:AndroidLogReader.exe \
    /r:System.Windows.Forms.dll /r:System.Drawing.dll \
    Program.cs MainForm.cs AppPicker.cs InfoForm.cs LogView.cs Core.cs DeviceInfo.cs &
app=$!
wine "$csc" "${common[@]}" /target:exe "/out:Z:$tests/Tests.exe" Tests.cs Core.cs DeviceInfo.cs
wait "$app"
wine "$tests/Tests.exe" "Z:$PWD/AndroidLogReader.exe"
echo "Готово: $PWD/AndroidLogReader.exe"
