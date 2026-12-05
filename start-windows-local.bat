@echo off
chcp 65001 >nul
setlocal EnableExtensions
pushd "%~dp0"
title Khởi Chạy Nội Bộ (.NET 10 + SQLite - Không cần Docker)

echo ==============================================================================
echo   HỆ THỐNG THƯ VIỆN PHÂN TÁN — CHẾ ĐỘ NATIVE WINDOWS (.NET 10 + SQLITE)
echo                    (Không cần cài đặt Docker Desktop)
echo ==============================================================================
echo.

where dotnet >nul 2>nul
if errorlevel 1 if exist "%LOCALAPPDATA%\Microsoft\dotnet\dotnet.exe" (
    set "DOTNET_ROOT=%LOCALAPPDATA%\Microsoft\dotnet"
    set "PATH=%LOCALAPPDATA%\Microsoft\dotnet;%PATH%"
)

where dotnet >nul 2>nul
if errorlevel 1 (
    echo [LỖI] Không tìm thấy .NET SDK trên máy tính!
    echo - Vui lòng cài đặt .NET 10 SDK tại: https://dotnet.microsoft.com/download/dotnet/10.0
    echo - Hoặc sử dụng 'start-windows.bat' nếu máy đã có Docker Desktop.
    echo.
    goto :fail
)

dotnet --list-sdks 2>nul | findstr /R "^10\." >nul 2>nul
if errorlevel 1 (
    echo [LỖI] Không tìm thấy .NET 10 SDK - phiên bản hiện tại không hỗ trợ net10.0.
    echo Danh sách SDK hiện có trên máy:
    dotnet --list-sdks
    echo.
    echo Vui lòng cài đặt .NET 10 SDK hoặc dùng 'start-windows.bat' với Docker Desktop.
    echo.
    goto :fail
)

echo [1/4] Đang kiểm tra cổng trống cho Library.API và Library.WebClient...
set "LOCAL_PORT_TMP=%TEMP%\lib20-localports-%RANDOM%.tmp"
powershell -NoProfile -ExecutionPolicy Bypass -Command "$used = New-Object 'System.Collections.Generic.HashSet[int]'; foreach ($ep in [System.Net.NetworkInformation.IPGlobalProperties]::GetIPGlobalProperties().GetActiveTcpListeners()) { [void]$used.Add($ep.Port) }; $api=5005; while ($used.Contains($api)) { $api++ }; [void]$used.Add($api); $web=8088; while ($used.Contains($web)) { $web++ }; Write-Output ('API_PORT=' + $api); Write-Output ('WEB_PORT=' + $web)" > "%LOCAL_PORT_TMP%"
if exist "%LOCAL_PORT_TMP%" (
    for /f "usebackq tokens=1,* delims==" %%A in ("%LOCAL_PORT_TMP%") do set "%%A=%%B"
    del /q "%LOCAL_PORT_TMP%" >nul 2>nul
)
if not defined API_PORT set "API_PORT=5005"
if not defined WEB_PORT set "WEB_PORT=8088"

echo [2/4] Đang biên dịch toàn bộ Solution (.NET 10)...
dotnet build "LibraryDistributedSystem.slnx"
if errorlevel 1 (
    echo.
    echo [LỖI] Biên dịch dự án thất bại! Vui lòng kiểm tra thông báo lỗi ở trên.
    echo.
    goto :fail
)

if not exist ".localdata" mkdir ".localdata"
set "SQLITE_DB_PATH=%CD%\.localdata\library.db"
set "Database__Provider=Sqlite"
set "ConnectionStrings__LibraryDb=Data Source=%SQLITE_DB_PATH%"
set "ASPNETCORE_ENVIRONMENT=Development"

echo.
echo [3/4] Đang mở 3 tiến trình độc lập (API :%API_PORT%, Worker, Web Client :%WEB_PORT%)...
echo       Cơ sở dữ liệu SQLite dùng chung: %SQLITE_DB_PATH%
echo.

start "Library.API (:%API_PORT%)" /D "%CD%" cmd /k "chcp 65001 >nul && set ASPNETCORE_URLS=http://127.0.0.1:%API_PORT% && dotnet run --no-build --no-launch-profile --project src\Library.API"
start "Library.Worker (SQLite)" /D "%CD%" cmd /k "chcp 65001 >nul && dotnet run --no-build --no-launch-profile --project src\Library.Worker"
start "Library.WebClient (:%WEB_PORT%)" /D "%CD%" cmd /k "chcp 65001 >nul && set ApiUrl=http://127.0.0.1:%API_PORT% && set ASPNETCORE_URLS=http://127.0.0.1:%WEB_PORT% && dotnet run --no-build --no-launch-profile --project src\Library.WebClient"

echo [4/4] Đang chờ Library.API và Library.WebClient khởi động xong...
powershell -NoProfile -ExecutionPolicy Bypass -Command "$apiUrl='http://127.0.0.1:%API_PORT%/health'; $webUrl='http://127.0.0.1:%WEB_PORT%/health'; $ready=$false; for ($i=1; $i -le 25; $i++) { $apiOk=$false; $webOk=$false; try { $r = Invoke-WebRequest -UseBasicParsing -Uri $apiUrl -TimeoutSec 2; if ($r.StatusCode -eq 200) { $apiOk=$true } } catch { if ($_.Exception.Response -and [int]$_.Exception.Response.StatusCode -eq 503) { $apiOk=$true } }; try { $w = Invoke-WebRequest -UseBasicParsing -Uri $webUrl -TimeoutSec 2; if ($w.StatusCode -eq 200) { $webOk=$true } } catch {}; if ($apiOk -and $webOk) { $ready=$true; break }; Start-Sleep -Seconds 2 }; if (-not $ready) { exit 1 }"
if errorlevel 1 (
    echo [CẢNH BÁO] Quá thời gian chờ 50 giây. Hãy kiểm tra log trên 3 cửa sổ dịch vụ vừa mở.
) else (
    echo [SẴN SÀNG] Các dịch vụ nội bộ đã hoạt động!
)

echo.
echo ==============================================================================
echo  CHẾ ĐỘ NATIVE WINDOWS (.NET 10 + SQLITE) ĐÃ SẴN SÀNG!
echo  - Giao diện Web Client:       http://localhost:%WEB_PORT%
echo  - Swagger API Documentation:  http://localhost:%API_PORT%/swagger
echo  - Health Check Endpoint:      http://localhost:%API_PORT%/health
echo  - Tệp dữ liệu SQLite:         %SQLITE_DB_PATH%
echo  - Tài khoản Thủ thư demo:     thuthu / 123456
echo  - Lưu ý: Khi không bật RabbitMQ cục bộ, Worker tự động duyệt phiếu Pending
echo    qua cơ chế Fallback Sweep (mỗi ~3 giây).
echo ==============================================================================
echo.
echo Đang mở trình duyệt truy cập Web Client...
start "" "http://localhost:%WEB_PORT%"

echo.
echo - Chạy thêm Console Client:  run-console-windows.bat --url http://localhost:%API_PORT%
echo - Để dừng hệ thống:          đóng 3 cửa sổ Terminal (API, Worker, WebClient).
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
