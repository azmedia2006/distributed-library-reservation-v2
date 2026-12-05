@echo off
chcp 65001 >nul
setlocal EnableExtensions
pushd "%~dp0"
set "COMPOSE_BAKE=false"
title Khởi Chạy Hệ Thống Thư Viện Phân Tán (Docker - Đề tài 20)

echo ==============================================================================
echo       HỆ THỐNG THƯ VIỆN ^& ĐẶT MƯỢN SÁCH PHÂN TÁN (DISTRIBUTED SYSTEM)
echo                          Học phần: Ứng dụng phân tán - Đề tài 20
echo ==============================================================================
echo.

where docker >nul 2>nul
if errorlevel 1 (
    echo [LỖI] Không tìm thấy Docker trên máy tính của bạn!
    echo - Vui lòng cài đặt và khởi động Docker Desktop for Windows, HOẶC
    echo - Chạy file 'start-windows-local.bat' nếu máy đã cài .NET 10 SDK - chế độ SQLite nội bộ.
    echo.
    goto :fail
)

echo [1/4] Đang kiểm tra Docker Desktop và Docker Compose...
docker info >nul 2>nul
if errorlevel 1 (
    echo [LỖI] Docker Desktop chưa được khởi động!
    echo Hãy mở Docker Desktop và chờ biểu tượng cá voi chuyển sang trạng thái Running.
    echo.
    goto :fail
)

docker compose version >nul 2>nul
if errorlevel 1 (
    echo [LỖI] Không tìm thấy plugin 'docker compose' - Compose v2.
    echo Vui lòng cập nhật Docker Desktop lên phiên bản mới nhất.
    echo.
    goto :fail
)

echo [2/4] Đang kiểm tra xung đột cổng Host và tự động cấp phát cổng trống...
set "REMAPPED_PORTS=NONE"
set "PORT_TMP=%TEMP%\lib20-ports-%RANDOM%.tmp"
powershell -NoProfile -ExecutionPolicy Bypass -Command "$ErrorActionPreference='SilentlyContinue'; $used = New-Object 'System.Collections.Generic.HashSet[int]'; foreach ($ep in [System.Net.NetworkInformation.IPGlobalProperties]::GetIPGlobalProperties().GetActiveTcpListeners()) { [void]$used.Add($ep.Port) }; $envMap = @{}; if (Test-Path '.env') { foreach ($line in Get-Content '.env') { $t = $line.Trim(); if ($t -and -not $t.StartsWith('#') -and $t.Contains('=')) { $idx = $t.IndexOf('='); $envMap[$t.Substring(0,$idx).Trim()] = $t.Substring($idx+1).Trim() } } }; function Get-OwnPort($svc, $cport) { $out = & docker compose port $svc $cport 2>$null; if ($LASTEXITCODE -eq 0 -and $out) { $first = ($out | Select-Object -First 1).Trim(); $parts = $first -split ':'; $p = 0; if ([int]::TryParse($parts[-1].Trim(), [ref]$p)) { return $p } }; return $null }; $defs = @(@('WEB_PORT',8088,'web-client',8080), @('API_PORT',5005,'library-api',5000), @('POSTGRES_PORT',5432,'postgres-db',5432), @('RABBITMQ_AMQP_PORT',5672,'rabbitmq',5672), @('RABBITMQ_UI_PORT',15672,'rabbitmq',15672)); $claimed = New-Object 'System.Collections.Generic.HashSet[int]'; $remapped = New-Object 'System.Collections.Generic.List[string]'; foreach ($d in $defs) { $k=$d[0]; $defPort=$d[1]; $svc=$d[2]; $cp=$d[3]; $pref=$defPort; $ev=[Environment]::GetEnvironmentVariable($k); if ($ev -and [int]::TryParse($ev, [ref]$pref)) {} elseif ($envMap.ContainsKey($k) -and [int]::TryParse($envMap[$k], [ref]$pref)) {}; $own = Get-OwnPort $svc $cp; if ($own) { $chosen = $own } else { $chosen = $pref; while ($used.Contains($chosen) -or $claimed.Contains($chosen)) { $chosen++ }; if ($chosen -ne $pref) { $remapped.Add(($k + ': ' + $pref + ' sang ' + $chosen)) } }; [void]$claimed.Add($chosen); Write-Output ($k + '=' + $chosen) }; if ($remapped.Count -gt 0) { Write-Output ('REMAPPED_PORTS=' + ($remapped -join '; ')) } else { Write-Output 'REMAPPED_PORTS=NONE' }" > "%PORT_TMP%"

if exist "%PORT_TMP%" (
    for /f "usebackq tokens=1,* delims==" %%A in ("%PORT_TMP%") do set "%%A=%%B"
    del /q "%PORT_TMP%" >nul 2>nul
)

if not defined WEB_PORT set "WEB_PORT=8088"
if not defined API_PORT set "API_PORT=5005"
if not defined POSTGRES_PORT set "POSTGRES_PORT=5432"
if not defined RABBITMQ_AMQP_PORT set "RABBITMQ_AMQP_PORT=5672"
if not defined RABBITMQ_UI_PORT set "RABBITMQ_UI_PORT=15672"

if not "%REMAPPED_PORTS%"=="NONE" (
    echo [THÔNG BÁO] Phát hiện cổng mặc định đang bị ứng dụng khác chiếm dụng — tự động chuyển cổng:
    echo   %REMAPPED_PORTS%
    echo.
)

echo [3/4] Đang build tuần tự 3 dịch vụ .NET 10 (API, Worker, Web Client)...
echo   [3.1/4] Build library-api...
docker compose build library-api
if errorlevel 1 (
    echo.
    echo [LỖI] Build dịch vụ library-api thất bại! Vui lòng kiểm tra lại log ở trên.
    echo.
    goto :fail
)

echo   [3.2/4] Build reservation-worker...
docker compose build reservation-worker
if errorlevel 1 (
    echo.
    echo [LỖI] Build dịch vụ reservation-worker thất bại! Vui lòng kiểm tra lại log ở trên.
    echo.
    goto :fail
)

echo   [3.3/4] Build web-client...
docker compose build web-client
if errorlevel 1 (
    echo.
    echo [LỖI] Build dịch vụ web-client thất bại! Vui lòng kiểm tra lại log ở trên.
    echo.
    goto :fail
)

echo   [3.4/4] Đang khởi chạy 5 dịch vụ (PostgreSQL, RabbitMQ, API, Worker, Web Client)...
docker compose up -d
if errorlevel 1 (
    echo.
    echo [LỖI] Khởi chạy dịch vụ thất bại! Vui lòng kiểm tra lại log ở trên.
    echo.
    goto :fail
)

echo.
echo [4/4] Đang chờ Library API (:%API_PORT%) và Web Client (:%WEB_PORT%) sẵn sàng...
powershell -NoProfile -ExecutionPolicy Bypass -Command "$apiUrl='http://127.0.0.1:%API_PORT%/health'; $webUrl='http://127.0.0.1:%WEB_PORT%/health'; $ready=$false; for ($i=1; $i -le 30; $i++) { $apiOk=$false; $webOk=$false; try { $r = Invoke-WebRequest -UseBasicParsing -Uri $apiUrl -TimeoutSec 3; if ($r.StatusCode -eq 200) { $apiOk=$true } } catch { if ($_.Exception.Response -and [int]$_.Exception.Response.StatusCode -eq 503) { $apiOk=$true } }; try { $w = Invoke-WebRequest -UseBasicParsing -Uri $webUrl -TimeoutSec 3; if ($w.StatusCode -eq 200) { $webOk=$true } } catch {}; if ($apiOk -and $webOk) { $ready=$true; break }; Start-Sleep -Seconds 2 }; if (-not $ready) { exit 1 }"
if errorlevel 1 (
    echo [CẢNH BÁO] Các dịch vụ khởi động lâu hơn 60 giây. Kiểm tra trạng thái bằng:
    echo   docker compose ps
    echo   docker compose logs -f library-api web-client
    echo.
) else (
    echo [SẴN SÀNG] Toàn bộ dịch vụ đã phản hồi ổn định!
)

echo.
echo ==============================================================================
echo  KHỞI CHẠY HỆ THỐNG THÀNH CÔNG!
echo  - Giao diện Web Bạn đọc:      http://localhost:%WEB_PORT%
echo  - Đăng nhập Thủ thư:          http://localhost:%WEB_PORT%/login (thuthu / 123456)
echo  - Swagger API Documentation:  http://localhost:%API_PORT%/swagger
echo  - Health Check Endpoint:      http://localhost:%API_PORT%/health
echo  - RabbitMQ Management UI:     http://localhost:%RABBITMQ_UI_PORT% (guest / guest)
echo  - RabbitMQ AMQP Port:         localhost:%RABBITMQ_AMQP_PORT%
echo  - PostgreSQL 16 Port:         localhost:%POSTGRES_PORT% (library_db)
echo  - Tài khoản Thủ thư demo:     thuthu / 123456
echo ==============================================================================
echo.
echo Đang mở trình duyệt truy cập Web Client...
start "" "http://localhost:%WEB_PORT%"

echo.
echo - Mở ứng dụng dòng lệnh CLI: chạy 'run-console-windows.bat'
echo - Dừng toàn bộ hệ thống:     chạy 'stop-windows.bat'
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
