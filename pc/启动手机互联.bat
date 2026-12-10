@echo off
chcp 65001 >nul
set "EXE=%~dp0publish\PhoneBridgePc.exe"
if not exist "%EXE%" set "EXE=%~dp0bin\Release\net8.0-windows10.0.19041.0\PhoneBridgePc.exe"
if not exist "%EXE%" set "EXE=%~dp0bin\Debug\net8.0-windows10.0.19041.0\PhoneBridgePc.exe"
if not exist "%EXE%" (
  echo 未找到已编译的 PhoneBridgePc.exe，正在编译...
  dotnet publish "%~dp0PhoneBridgePc.csproj" -c Release -o "%~dp0publish"
  set "EXE=%~dp0publish\PhoneBridgePc.exe"
)
start "" "%EXE%"
