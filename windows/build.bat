@echo off
rem Builds AndroidLogReader.exe with the C# compiler included in Windows 10/11.
setlocal
cd /d "%~dp0"
set CSC=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe
if not exist "%CSC%" set CSC=%WINDIR%\Microsoft.NET\Framework\v4.0.30319\csc.exe
"%CSC%" /nologo /codepage:65001 /optimize+ /target:winexe /win32icon:app.ico /out:AndroidLogReader.exe /r:System.Core.dll /r:System.Windows.Forms.dll /r:System.Drawing.dll Program.cs MainForm.cs AppPicker.cs InfoForm.cs LogView.cs Core.cs DeviceInfo.cs
if errorlevel 1 (pause & exit /b 1)
echo Done: %CD%\AndroidLogReader.exe
