# Android Log Reader для Windows

Один файл `AndroidLogReader.exe`, установка не нужна. Работает на .NET Framework 4.5+,
который уже встроен в Windows 10 и 11. Возможности те же, что у версии для Linux
(см. [README](../README.md)).

## Запуск

1. Скачайте [platform-tools](https://developer.android.com/tools/releases/platform-tools)
   и положите папку `platform-tools` рядом с `AndroidLogReader.exe`. Если adb уже есть
   в PATH или установлен с Android Studio, программа найдёт его сама. Другое место
   можно указать через «Меню → Указать adb.exe…».
2. Включите на устройстве отладку по USB и подтвердите запрос на его экране.
   Некоторым устройствам нужен USB-драйвер производителя.

Файл не подписан, поэтому SmartScreen может показать предупреждение при первом запуске.

## Сборка

- Windows: `build.bat`, нужен только встроенный в систему компилятор C#.
- Linux: `./build.sh`, нужен Wine с wine-mono. Скрипт также запускает проверки.

Настройки хранятся в `%APPDATA%\AndroidLogReader\settings.ini`.
