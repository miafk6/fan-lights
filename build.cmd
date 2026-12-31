@echo off
pushd "%~dp0"
"%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe" /nologo /target:winexe /platform:x64 /optimize+ /warn:4 /win32icon:app.ico /win32manifest:app.manifest /resource:app.ico,app.ico /r:System.dll,System.Drawing.dll,System.Windows.Forms.dll /out:FanLights.exe FanLights.cs
popd
