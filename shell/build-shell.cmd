@echo off
setlocal
set "ROOT=%~dp0"
pushd "%ROOT%"
set "VSWHERE=%ProgramFiles(x86)%\Microsoft Visual Studio\Installer\vswhere.exe"
if exist "%VSWHERE%" for /f "usebackq tokens=*" %%i in (`"%VSWHERE%" -latest -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath`) do set "VSDIR=%%i"
if not defined VSDIR set "VSDIR=D:\Studio\Microsoft Visual Studio\Visual Studio 2026"
set "SDKBIN=%ProgramFiles(x86)%\Windows Kits\10\bin\10.0.26100.0\x64"
if not exist "%SDKBIN%\rc.exe" set "SDKBIN=D:\Windows Kits\10\bin\10.0.26100.0\x64"
if not exist "%ROOT%build" mkdir "%ROOT%build"
call "%VSDIR%\VC\Auxiliary\Build\vcvars64.bat" >nul
if errorlevel 1 exit /b 1
set "PATH=%SDKBIN%;%PATH%"
rc /nologo /fo "%ROOT%build\HuaweiShareShell.res" "%ROOT%HuaweiShareShell.rc"
if errorlevel 1 exit /b 1
cl /nologo /LD /O2 /W4 /EHsc /utf-8 /DUNICODE /D_UNICODE /std:c++20 "%ROOT%HuaweiShareShell.cpp" "%ROOT%build\HuaweiShareShell.res" /link /OUT:"%ROOT%build\HuaweiShareShell.dll" /DEF:"%ROOT%HuaweiShareShell.def" ole32.lib oleaut32.lib shell32.lib shlwapi.lib
if errorlevel 1 exit /b 1
echo Built %ROOT%build\HuaweiShareShell.dll
