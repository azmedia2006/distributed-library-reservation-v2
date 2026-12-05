@echo off
chcp 65001 >nul
setlocal EnableExtensions
pushd "%~dp0"
title Console Client - Hệ Thống Thư Viện Phân Tán

echo ==============================================================================
echo             KHỞI ĐỘNG CONSOLE CLIENT (ỨNG DỤNG DÒNG LỆNH CLI)
echo ==============================================================================
echo.

where dotnet >nul 2>nul
if errorlevel 1 if exist "%LOCALAPPDATA%\Microsoft\dotnet\dotnet.exe" (
    set "DOTNET_ROOT=%LOCALAPPDATA%\Microsoft\dotnet"
    set "PATH=%LOCALAPPDATA%\Microsoft\dotnet;%PATH%"
)

set "HAS_DOTNET10=0"
where dotnet >nul 2>nul
if not errorlevel 1 (
    dotnet --list-sdks 2>nul | findstr /R "^10\." >nul 2>nul
    if not errorlevel 1 set "HAS_DOTNET10=1"
)

if "%HAS_DOTNET10%"=="1" goto :run_native

where docker >nul 2>nul
if errorlevel 1 (
    echo [LỖI] Không tìm thấy .NET 10 SDK hoặc Docker Desktop trên máy tính!
    echo Vui lòng cài đặt .NET 10 SDK hoặc khởi động Docker Desktop.
    echo.
    goto :fail
)

docker info >nul 2>nul
if errorlevel 1 (
    echo [LỖI] Máy chưa cài .NET 10 SDK và Docker Desktop hiện chưa khởi động!
    echo Hãy khởi động Docker Desktop rồi chạy lại file này.
    echo.
    goto :fail
)

echo [THÔNG BÁO] Máy chưa cài .NET 10 SDK — tự động khởi chạy Console Client qua Docker Container...
echo.
powershell -NoProfile -ExecutionPolicy Bypass -Command "$svcs = @(& docker compose ps --status running --services 2>$null | ForEach-Object { $_.Trim() }); if ($svcs -contains 'library-api') { exit 0 } else { exit 1 }"
if errorlevel 1 (
    echo [LỖI] Dịch vụ 'library-api' chưa chạy!
    echo Hãy chạy 'start-windows.bat' trước để khởi chạy hệ thống rồi mở lại Console Client.
    echo.
    goto :fail
)

echo Đang kiểm tra / build image console-client...
docker compose --profile cli build console-client
if errorlevel 1 (
    echo.
    echo [LỖI] Build image console-client thất bại! Vui lòng kiểm tra log ở trên.
    echo.
    goto :fail
)

echo.
docker compose --profile cli run --rm --no-deps console-client %*
if errorlevel 1 (
    echo.
    echo [LỖI] Không thể chạy Console Client qua Docker. Hãy đảm bảo bạn đã chạy 'start-windows.bat' trước.
    echo.
    goto :fail
)

echo.
popd
endlocal
pause
exit /b 0

:run_native
if not defined API_BASE_URL (
    set "API_PORT_TMP=%TEMP%\lib20-apiport-%RANDOM%.tmp"
)
if defined API_PORT_TMP (
    powershell -NoProfile -ExecutionPolicy Bypass -Command "$out = & docker compose port library-api 5000 2>$null; if ($LASTEXITCODE -eq 0 -and $out) { $first = ($out | Select-Object -First 1).Trim(); $parts = $first -split ':'; $p = 0; if ([int]::TryParse($parts[-1].Trim(), [ref]$p)) { Write-Output $p } }" > "%API_PORT_TMP%"
    if exist "%API_PORT_TMP%" (
        for /f "usebackq delims=" %%P in ("%API_PORT_TMP%") do set "API_BASE_URL=http://localhost:%%P"
        del /q "%API_PORT_TMP%" >nul 2>nul
    )
)
if not defined API_BASE_URL set "API_BASE_URL=http://localhost:5005"

echo [CHẾ ĐỘ NATIVE .NET 10] Đang chạy Console Client kết nối tới %API_BASE_URL%...
echo.
dotnet run --project "src\Library.ConsoleClient" -- %*
if errorlevel 1 goto :fail
echo.
popd
endlocal
pause
exit /b 0

:fail
popd
endlocal
pause
exit /b 1
