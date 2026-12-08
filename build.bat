@echo off
rem Builds VRMonitor.exe with the C# compiler that ships with Windows (.NET Framework 4.x).
cd /d "%~dp0"
"%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe" /nologo /target:winexe /optimize+ /r:System.Windows.Forms.dll /r:System.Drawing.dll /out:VRMonitor.exe VRMonitor.cs
if errorlevel 1 (echo Build failed.& exit /b 1)
echo Built VRMonitor.exe
