@echo off
rem Rebuilds ..\CordCap.exe (needs only the .NET Framework that ships with Windows).
cd /d "%~dp0"
powershell -NoProfile -ExecutionPolicy Bypass -File make-logo.ps1
"%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe" -nologo -target:winexe -optimize+ -platform:x64 ^
  -r:System.Windows.Forms.dll -r:System.Drawing.dll ^
  -win32icon:logo.ico -resource:logo.ico,logo.ico -resource:logo.png,logo.png ^
  -out:..\CordCap.exe CordCap.cs
