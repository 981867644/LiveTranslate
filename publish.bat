@echo off
setlocal
pushd "%~dp0" || exit /b 1
set "out=dist\release"
set "result=1"

where.exe dotnet >nul 2>&1 || goto missingSdk
dotnet --list-sdks 2>nul | findstr.exe /B /R "10\.[0-9][0-9]*\." >nul
if not errorlevel 1 goto publish

:missingSdk
set "sdkUrl=https://dotnet.microsoft.com/zh-cn/download/dotnet/10.0"
echo [ERROR] .NET 10 SDK required. Download the Windows x64 SDK from:
echo %sdkUrl%
if defined CI goto end
set "publishScript=%~f0"
powershell.exe -NoProfile -NonInteractive -Command "Add-Type -AssemblyName System.Windows.Forms; $msg = (Get-Content -LiteralPath $env:publishScript -Encoding UTF8 | Where-Object { $_.StartsWith('rem SDK:') } | ForEach-Object { $_.Substring(8) }) -join [Environment]::NewLine; if ([System.Windows.Forms.MessageBox]::Show($msg + [Environment]::NewLine + $env:sdkUrl, 'LiveTranslate', 'OKCancel', 'Warning') -eq 'OK') { exit 0 }; exit 1"
if not errorlevel 1 start "" "%sdkUrl%"
popd
exit /b 1

:publish
if not exist "%out%\LiveTranslate.exe" goto bundle
powershell.exe -NoProfile -NonInteractive -Command "$path = [IO.Path]::GetFullPath('%out%\LiveTranslate.exe'); try { $file = [IO.File]::Open($path, 'Open', 'Write', 'None'); $file.Dispose(); exit 0 } catch { $err = $_.Exception.GetBaseException(); if (($err.HResult -band 65535) -in 32,33,1224 -or (Get-Process LiveTranslate -ErrorAction SilentlyContinue | Where-Object Path -eq $path)) { exit 10 }; Write-Error $err.Message; exit 1 }"
if "%errorlevel%"=="0" goto bundle
if not "%errorlevel%"=="10" goto end
echo [ERROR] %out%\LiveTranslate.exe is in use. Please exit LiveTranslate before retrying.
if defined CI goto end
choice /C RQ /M "Press R to retry or Q to quit"
if "%errorlevel%"=="1" goto publish
goto end

:bundle
echo Publishing self-contained Windows x64 EXE with embedded Chrome launcher...
dotnet publish src\LiveTranslate.App -c Release -r win-x64 --self-contained true ^
    -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true ^
    -p:EnableCompressionInSingleFile=true -p:DebugType=None -p:DebugSymbols=false ^
    -o "%out%" --nologo
if errorlevel 1 goto end
if not exist "%out%\LiveTranslate.exe" goto end
for %%F in ("%out%\LiveTranslate.exe") do echo [OK] "%%~fF" ^(%%~zF bytes^)
set "result=0"

:end
if not "%result%"=="0" echo [FAILED] Publish aborted.
popd
if not defined CI pause
exit /b %result%

rem SDK:未检测到 .NET 10 SDK。请下载并安装 Windows x64 版 SDK，安装后重新运行 publish.bat。
rem SDK:点击确定打开微软官方下载页面。
