@echo off
rem H3 Studio - single exe build (ASCII only: cmd.exe reads .cmd in GBK)
setlocal
set CSC=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe
if not exist "%CSC%" set CSC=%WINDIR%\Microsoft.NET\Framework\v4.0.30319\csc.exe
if not exist "%CSC%" (
  echo csc.exe not found - install .NET Framework 4.x
  exit /b 1
)

"%CSC%" /nologo /codepage:65001 /target:winexe /platform:anycpu /optimize+ /warn:4 ^
  /out:h3-ncnn-Studio.exe ^
  /win32icon:icon.ico ^
  /r:System.dll /r:System.Core.dll /r:System.Windows.Forms.dll /r:System.Drawing.dll /r:System.Web.Extensions.dll ^
  /r:System.IO.Compression.dll /r:System.IO.Compression.FileSystem.dll ^
  /resource:qr_group.png,qr_group.png ^
  /resource:qr_comfy.png,qr_comfy.png ^
  H3Studio.cs MainForm.cs ModelDownloader.cs SelfTest.cs

if errorlevel 1 (
  echo BUILD FAILED
  exit /b 1
)
echo BUILD OK: h3-ncnn-Studio.exe
endlocal
