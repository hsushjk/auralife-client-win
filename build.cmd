@echo off
chcp 65001 >nul
setlocal EnableExtensions
set "ROOT=%~dp0"

rem 定位 dotnet：优先 %USERPROFILE%\tools\dotnet（_setup-toolchain.ps1 的安装位置），其次 PATH
set "DOTNET=%USERPROFILE%\tools\dotnet\dotnet.exe"
if not exist "%DOTNET%" for /f "delims=" %%i in ('where dotnet 2^>nul') do set "DOTNET=%%i"
if not exist "%DOTNET%" (
    echo [build] 没找到 .NET SDK，先运行 _setup-toolchain.ps1
    exit /b 1
)

call "%DOTNET%" --list-sdks 2>nul | findstr /r "^9\." >nul
if errorlevel 1 (
    echo [build] 需要 .NET 9 SDK，先运行 _setup-toolchain.ps1
    exit /b 1
)

rem AuraLife.exe 在运行时发布会因产物文件占用而失败（MSB3027），先检查进程再继续
tasklist /fi "imagename eq AuraLife.exe" 2>nul | findstr /i "AuraLife.exe" >nul
if not errorlevel 1 (
    echo [build] AuraLife 正在运行，先从托盘退出再编译
    exit /b 1
)

pushd "%ROOT%AuraLife.Windows"
call "%DOTNET%" publish -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -o "..\dist" %*
set "RC=%ERRORLEVEL%"
popd
if not "%RC%"=="0" (
    echo [build] 编译失败，退出码 %RC%
    exit /b %RC%
)

echo [build] 完成：dist\AuraLife.exe
exit /b 0
