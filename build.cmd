@echo off
"%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe" /nologo /target:winexe /platform:x64 /optimize+ /warn:4 /r:System.dll,System.Drawing.dll,System.Windows.Forms.dll /out:"%~dp0FanLights.exe" "%~dp0FanLights.cs" "%~dp0OpenRgb.cs"
