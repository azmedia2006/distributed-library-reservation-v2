@echo off
chcp 65001 >nul
setlocal EnableExtensions
pushd "%~dp0"
title Dừng Hệ Thống Thư Viện Phân Tán

echo ==============================================================================
echo                 ĐANG DỪNG HỆ THỐNG THƯ VIỆN PHÂN TÁN...
echo ==============================================================================
echo.

where docker >nul 2>nul
if errorlevel 1 (
    echo [LỖI] Không tìm thấy Docker trên máy tính!
    echo.
    goto :fail
)

docker info >nul 2>nul
if errorlevel 1 (
    echo [LỖI] Docker Desktop chưa được khởi động nên không thể dừng container.
    echo.
    goto :fail
)

docker compose down
if errorlevel 1 (
    echo.
    echo [LỖI] Dừng dịch vụ thất bại! Vui lòng kiểm tra thông báo lỗi ở trên.
    echo.
    goto :fail
)

echo.
echo Đã dừng toàn bộ dịch vụ và giải phóng tài nguyên thành công!
echo (Dữ liệu PostgreSQL và hàng đợi RabbitMQ vẫn được lưu trong Docker Volumes;
echo  nếu muốn xóa sạch dữ liệu để khởi tạo lại từ đầu, hãy chạy: docker compose down -v)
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
