@echo off
rem 大圣Ai · H3 本地生成器 —— 单 exe 构建脚本
rem 需要 .NET Framework 4.x 自带的 csc.exe（Win10/11 默认就有）
setlocal
set CSC=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe
if not exist "%CSC%" set CSC=%WINDIR%\Microsoft.NET\Framework\v4.0.30319\csc.exe
if not exist "%CSC%" (
  echo 找不到 csc.exe，请确认已安装 .NET Framework 4.x
  exit /b 1
)

"%CSC%" /nologo /codepage:65001 /target:winexe /platform:anycpu /optimize+ /warn:4 ^
  /out:H3Studio.exe ^
  /r:System.dll /r:System.Core.dll /r:System.Windows.Forms.dll /r:System.Drawing.dll /r:System.Web.Extensions.dll ^
  H3Studio.cs MainForm.cs SelfTest.cs

if errorlevel 1 (
  echo 编译失败
  exit /b 1
)
echo 编译完成：H3Studio.exe
endlocal
