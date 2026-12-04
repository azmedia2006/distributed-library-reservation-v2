# Đề tài 20 — Hệ thống thư viện và đặt mượn sách phân tán

Bài tập lớn học phần **Phát triển ứng dụng phân tán**, xây dựng bằng **C# 14** trên nền tảng **.NET 10 (`net10.0`)**, sử dụng **ASP.NET Core Minimal API**, **RabbitMQ**, **PostgreSQL 16** (kèm chế độ dự phòng **SQLite WAL** khi chạy trực tiếp trên Windows không cần Docker) và **Docker Compose**.

Tài liệu liên quan trong repository:
- Yêu cầu đề tài: [20-he-thong-thu-vien-dat-muon-sach.md](./20-he-thong-thu-vien-dat-muon-sach.md)
- Quy định kỹ thuật chung: [HUONG-DAN-CHUNG.md](./HUONG-DAN-CHUNG.md)
- Báo cáo bài tập lớn: [BAO-CAO-BAI-TAP-LON.md](./BAO-CAO-BAI-TAP-LON.md)
- Kịch bản trình bày và câu hỏi vấn đáp: [docs/KICH-BAN-DEMO-BAO-VE.md](./docs/KICH-BAN-DEMO-BAO-VE.md)

---

## 1. Giới thiệu bài toán

Hệ thống cho phép bạn đọc tra cứu danh mục sách, kiểm tra số bản đang khả dụng, gửi yêu cầu đặt mượn và theo dõi trạng thái xử lý theo thời gian thực. Thay vì kiểm tra và trừ số bản tồn kho trực tiếp trên luồng HTTP đồng bộ (dễ gây nghẽn khóa và lỗi *overbooking* khi nhiều người cùng đặt cuốn sách cuối cùng), yêu cầu đặt mượn được tách bất đồng bộ qua hàng đợi **RabbitMQ** để tiến trình nền `Library.Worker` xét duyệt tuần tự và cập nhật tồn kho nguyên tử trong cơ sở dữ liệu.

Hệ thống đáp ứng đầy đủ 8 chức năng chính, 5 trạng thái (`Pending`, `Reserved`, `Rejected`, `Borrowed`, `Returned`) và 5 API tối thiểu của Đề tài 20, đồng thời bổ sung các cơ chế đảm bảo độ tin cậy theo mục mở rộng của `HUONG-DAN-CHUNG.md`: Transactional Outbox, chống gửi trùng `Idempotency-Key`, Idempotent Consumer, Retry lùi mũ + Dead Letter Queue + Replay DLQ, thu hồi tự động phiếu quá hạn giữ sách, Correlation ID, Server-Sent Events (SSE), Health Checks, Metrics (`/metrics`), Rate Limiting, xác thực Thủ thư (Bearer Token HMAC-SHA256) và xuất báo cáo CSV cho Excel.

---

## 2. Kiến trúc hệ thống và luồng xử lý

![Sơ đồ kiến trúc hệ thống](./docs/assets/architecture.svg)

Các thành phần chạy độc lập và giao tiếp qua tên dịch vụ (*service name*) trong mạng cầu nối `library_network` của Docker Compose:

| Dịch vụ | Cổng Host (mặc định) | Cổng nội bộ | Vai trò |
| :--- | :---: | :---: | :--- |
| `web-client` | `${WEB_PORT:-8088}` | `8080` | Giao diện Web (8 màn hình) và reverse proxy `/api/*` (REST, CSV, SSE) |
| `console-client` *(profile `cli`)* | Interactive | — | Ứng dụng dòng lệnh 13 chức năng (`--no-deps`) |
| `library-api` | `${API_PORT:-5005}` | `5000` | ASP.NET Core Minimal API (26 endpoints), Swagger UI, SSE, Metrics |
| `reservation-worker` | Nền | — | Tiêu thụ RabbitMQ (`prefetch = 1`), duyệt tồn kho nguyên tử, Outbox Relay, quét hết hạn giữ |
| `rabbitmq` | `${RABBITMQ_AMQP_PORT:-5672}` / `${RABBITMQ_UI_PORT:-15672}` | `5672` / `15672` | Broker AMQP 0-9-1 (`library.exchange`, `library.reservations.queue`, DLX/DLQ) |
| `postgres-db` | `${POSTGRES_PORT:-5432}` | `5432` | Cơ sở dữ liệu PostgreSQL 16 (`library_db`, 5 bảng) |

### Luồng xử lý một yêu cầu đặt mượn

1. Client (Web hoặc Console) gửi `POST /reservations` kèm header `X-Correlation-ID` và `Idempotency-Key`.
2. Nếu `Idempotency-Key` đã tồn tại trong bảng `Reservations`, `Library.API` trả về `200 OK` cùng header `Idempotency-Replayed: true` và không tạo bản ghi trùng.
3. Với yêu cầu mới, `Library.API` mở một giao dịch CSDL duy nhất để lưu đồng thời 3 bản ghi: `Reservation` (`Pending`), `OutboxMessage` (`ReservationRequested`) và `AuditLog` (`ReservationAccepted`).
4. `Library.API` thực hiện phát nhanh thông điệp bền vững lên `library.exchange` có bật **Publisher Confirms** (`ConfirmSelect` + `WaitForConfirmsOrDie`). Nếu RabbitMQ xác nhận thành công, bản ghi `OutboxMessage` được đánh dấu `ProcessedAtUtc` và `PublishedToQueue = true`. Nếu RabbitMQ đang tắt, API vẫn trả `202 Accepted` và để `Library.Worker` phát bù qua Outbox Relay khi Broker hoạt động lại.
5. `Library.Worker` nhận tin nhắn từ `library.reservations.queue`, thực thi câu lệnh cập nhật có điều kiện nguyên tử (`ExecuteUpdateAsync` trong `ReservationService.ProcessReservationAsync`): chỉ trừ `AvailableCopies` khi `AvailableCopies > 0` và phiếu vẫn đang ở trạng thái `Pending`, sau đó chuyển sang `Reserved` (gắn hạn giữ 48 giờ) hoặc `Rejected` (nếu hết bản khả dụng) và gọi `BasicAck`.
6. Nếu xảy ra lỗi tạm thời, Worker thử lại tối đa 3 lần với thời gian lùi mũ (`1s`, `2s`, `4s`); quá số lần thử hoặc gặp gói tin JSON lỗi sẽ `BasicReject(requeue: false)` để RabbitMQ định tuyến sang `library.reservations.dlq`.
7. `AuditChangeWatcherService` phát hiện thay đổi mới và đẩy sự kiện `library-update` qua kênh `GET /events/stream` (SSE) để giao diện Web cập nhật trạng thái ngay lập tức.

### Cơ sở dữ liệu (5 bảng)

Schema được định nghĩa trong `src/Library.Infrastructure/LibraryDbContext.cs` (hỗ trợ cả PostgreSQL 16 và SQLite WAL):
- `Books`: thông tin sách, `TotalCopies`, `AvailableCopies` kèm 3 ràng buộc `CHECK` (`TotalCopies >= 0`, `AvailableCopies >= 0`, `AvailableCopies <= TotalCopies`).
- `Users`: thông tin bạn đọc, chỉ mục duy nhất có lọc trên `Email`.
- `Reservations`: trạng thái vòng đời (`Pending`, `Reserved`, `Rejected`, `Borrowed`, `Returned`), `CorrelationId`, `IdempotencyKey` (unique index), `PublishedToQueue`, `HoldExpiresAtUtc`, `DueAtUtc` và 4 mốc thời gian.
- `OutboxMessages`: hàng đợi gửi tin giao dịch (`AggregateId`, `EventType`, `Payload`, `ProcessedAtUtc`, `RetryCount`, `LastError`).
- `AuditLogs`: nhật ký sự kiện xuyên dịch vụ từ `Library.API` và `Library.Worker`.

Khi khởi chạy lần đầu, hệ thống tự động khởi tạo schema an toàn đa tiến trình (dùng `pg_advisory_lock` trên PostgreSQL) và nạp sẵn 3 bạn đọc cùng 5 đầu sách, trong đó cuốn *Building Microservices: Designing Fine-Grained Systems* (`cccccccc-cccc-cccc-cccc-cccccccccccc`) có đúng **1 bản** để kiểm thử tranh chấp đồng thời.

---

## 3. Công nghệ sử dụng

- **Ngôn ngữ & Runtime:** C# 14, .NET 10 (`net10.0`), ASP.NET Core Minimal API, Generic Host (`BackgroundService`).
- **CSDL & ORM:** Entity Framework Core 10, Npgsql (PostgreSQL 16), Microsoft.EntityFrameworkCore.Sqlite (SQLite chế độ WAL + `busy_timeout=5000`).
- **Message Broker:** RabbitMQ 3.x (AMQP 0-9-1, `RabbitMQ.Client`, Direct Exchange, Publisher Confirms, DLX/DLQ).
- **Quan sát & Kiểm thử:** ASP.NET Core Health Checks, `System.Diagnostics.Metrics` (Prometheus text exposition), Server-Sent Events, xUnit, `WebApplicationFactory<Program>`.
- **Đóng gói & CI:** Docker (multi-stage Dockerfile dùng image chính thức `.NET 10`), Docker Compose, GitHub Actions (`.github/workflows/ci.yml`).

---

## 4. Hướng dẫn cài đặt và chạy trên Windows

### Cách 1: Chạy bằng Docker Desktop (khuyến nghị)

Yêu cầu: đã cài và bật **Docker Desktop for Windows**.

1. **Khởi chạy toàn bộ hệ thống:** nhấp đúp tệp `start-windows.bat` (hoặc chạy trong Command Prompt). Script tự chuyển vào thư mục gốc dự án (an toàn với đường dẫn tiếng Việt có dấu cách), tự kiểm tra các cổng đang bận trên máy Windows (ví dụ `5672`/`15672` nếu trùng container khác) và tự động đổi sang cổng trống, build tuần tự từng service rồi khởi động 5 dịch vụ chính, chờ `/health` sẵn sàng trước khi mở trình duyệt.
2. **Mở ứng dụng dòng lệnh Console Client:** nhấp đúp `run-console-windows.bat`. Script tự kiểm tra `.NET 10 SDK`; nếu máy chưa cài SDK thì tự chạy container `console-client` với cờ `--no-deps` để không ảnh hưởng các cổng đã được gán lại.
3. **Dừng hệ thống:** nhấp đúp `stop-windows.bat` (giữ lại volume dữ liệu; dùng `docker compose down -v` nếu cần xóa sạch dữ liệu khởi tạo lại từ đầu).

Các địa chỉ mặc định khi không trùng cổng (có thể tùy chỉnh qua tệp `.env` tham khảo từ [.env.example](./.env.example)):
- Giao diện Web: `http://localhost:8088`
- Swagger UI: `http://localhost:5005/swagger`
- Health Check: `http://localhost:5005/health`
- RabbitMQ Management: `http://localhost:15672` (tài khoản `guest` / `guest`)
- Tài khoản Thủ thư mặc định (`StaffAuth`): `thuthu` / `123456`

Nếu chạy thủ công bằng dòng lệnh trên Windows trong thư mục có dấu tiếng Việt:
```bash
docker compose build library-api
docker compose build reservation-worker
docker compose build web-client
docker compose up -d
```
*(Ghi chú: Docker Desktop Buildx trên Windows có thể báo lỗi header gRPC `x-docker-expose-session-sharedkey` nếu chạy `docker compose up -d --build` song song trong thư mục chứa ký tự không phải ASCII. Build tuần tự từng service như trên hoặc dùng `start-windows.bat` sẽ tránh hoàn toàn lỗi này và tiết kiệm RAM WSL2.)*

### Cách 2: Chạy trực tiếp trên Windows với .NET 10 SDK (không cần Docker)

Yêu cầu: máy đã cài **.NET 10 SDK**.
- Nhấp đúp `start-windows-local.bat`. Script sẽ biên dịch solution một lần, tạo tệp CSDL SQLite WAL tại `.localdata\library.db`, mở 3 cửa sổ cho `Library.API`, `Library.Worker` và `Library.WebClient`. Khi không có RabbitMQ chạy cục bộ, Worker tự động duyệt các đơn `Pending` qua vòng quét dự phòng mỗi ~3 giây.

---

## 5. Đặc tả RESTful API (26 endpoints)

| Nhóm | Phương thức | Endpoint | Quyền | Mô tả | Mã HTTP |
| :--- | :---: | :--- | :---: | :--- | :---: |
| Sách | `GET` | `/books` | Công khai | Danh sách sách (`?search=&availableOnly=&page=&pageSize=`, header `X-Total-Count`) | `200` |
| Sách | `GET` | `/books/{id}` | Công khai | Chi tiết sách, số bản khả dụng và danh sách phiếu đang giữ/mượn | `200`, `404` |
| Sách | `POST` | `/books` | Thủ thư | Thêm đầu sách mới | `201`, `400`, `401` |
| Sách | `PUT` | `/books/{id}` | Thủ thư | Cập nhật thông tin / điều chỉnh `TotalCopies` theo delta nguyên tử | `200`, `400`, `401`, `404`, `409` |
| Đặt mượn | `POST` | `/reservations` | Công khai | Tạo đơn `Pending` + Outbox + RabbitMQ (hỗ trợ `Idempotency-Key`, Rate Limit) | `202`, `200`, `400`, `404`, `429` |
| Đặt mượn | `GET` | `/reservations` | Công khai | Danh sách toàn bộ phiếu (`?status=&search=&page=&pageSize=`, `X-Total-Count`) | `200`, `400` |
| Đặt mượn | `GET` | `/reservations/{id}` | Công khai | Trạng thái phiếu, 4 mốc thời gian, hạn giữ/hạn trả, `auditTrail` | `200`, `404` |
| Đặt mượn | `PUT` | `/reservations/{id}/status` | Thủ thư | Chuyển sang `Borrowed` (hạn trả 14 ngày) hoặc `Returned` (hoàn kho `+1`) | `200`, `400`, `401`, `404` |
| Đặt mượn | `POST` | `/reservations/{id}/cancel` | Công khai | Hủy phiếu đang `Pending` hoặc `Reserved` (hoàn `+1` nếu đã giữ) | `200`, `400`, `404` |
| Xuất file | `GET` | `/reservations/export.csv` | Thủ thư | Xuất danh sách phiếu định dạng CSV UTF-8 BOM cho Excel | `200`, `401` |
| Bạn đọc | `GET` | `/users` | Công khai | Danh sách thẻ bạn đọc | `200` |
| Bạn đọc | `POST` | `/users` | Công khai | Đăng ký bạn đọc mới (kiểm tra trùng email) | `201`, `400`, `409` |
| Bạn đọc | `GET` | `/users/{userId}/reservations` | Công khai | Sách đang đặt/mượn (`?activeOnly=true`) hoặc lọc theo `status` | `200`, `400`, `404` |
| Xác thực | `POST` | `/auth/login` | Công khai | Đăng nhập thủ thư, trả Bearer Token HMAC-SHA256 (Rate Limit 15/phút) | `200`, `401`, `429` |
| Xác thực | `GET` | `/auth/me` | Thủ thư | Kiểm tra tính hợp lệ của Bearer Token hiện tại | `200`, `401` |
| Trực tiếp | `GET` | `/events/stream` | Công khai | Kênh Server-Sent Events (`text/event-stream`, heartbeat 15s) | `200` |
| Giám sát | `GET` | `/health` | Công khai | Health Check CSDL và RabbitMQ (`200` Healthy / `503` Degraded-Unhealthy) | `200`, `503` |
| Giám sát | `GET` | `/queues` | Công khai | Số bản tin Main Queue, DLQ, số Worker consumer và trạng thái `outbox` | `200` |
| Giám sát | `GET` | `/stats` | Công khai | Thống kê kho, tỷ lệ sử dụng, tỷ lệ duyệt, số phiếu quá hạn và Outbox | `200` |
| Giám sát | `GET` | `/metrics` | Công khai | Bộ đếm định dạng Prometheus (`text/plain; version=0.0.4`) | `200` |
| Giám sát | `GET` | `/metrics/summary` | Công khai | Tóm tắt JSON (`uptimeSeconds`, `averageLatencyMs`, `p95LatencyMs`, `idempotencyReplays`...) | `200` |
| Nhật ký | `GET` | `/audit-logs` | Công khai | Nhật ký xuyên dịch vụ (`?service=&search=&limit=&page=&pageSize=`) | `200` |
| Xuất file | `GET` | `/audit-logs/export.csv` | Thủ thư | Xuất nhật ký xử lý CSV UTF-8 BOM (`?take=` tối đa 1000) | `200`, `401` |
| Kiểm thử | `POST` | `/diagnostics/republish/{reservationId}` | Thủ thư | Phát lặp lại bản tin của phiếu đã xử lý (kiểm thử Idempotent Consumer) | `200`, `401`, `404`, `503` |
| Kiểm thử | `POST` | `/diagnostics/poison-message` | Thủ thư | Gửi gói tin JSON hỏng định dạng để kiểm thử định tuyến vào DLQ | `200`, `401`, `503` |
| Kiểm thử | `POST` | `/diagnostics/replay-dlq` | Thủ thư | Đọc tối đa `maxCount` (`1..100`) tin từ DLQ và phát lại vào hàng đợi chính | `200`, `400`, `401`, `503` |

---

## 6. Kiểm thử tự động

Chạy toàn bộ build (coi cảnh báo là lỗi) và 33 test tự động bằng xUnit:

```bash
dotnet build LibraryDistributedSystem.slnx --configuration Release /warnaserror
dotnet test LibraryDistributedSystem.slnx --configuration Release --no-build --verbosity normal
```

Các nhóm kiểm thử trong `tests/Library.Tests/`:
- `ReservationProcessingTests.cs` (11 test): nghiệp vụ lõi của `ReservationService` (duyệt, từ chối, Idempotent Consumer, các chuyển đổi trạng thái, hủy hoàn kho, ghi nhận AuditLog).
- `SqliteConcurrencyTests.cs` (7 test): kiểm thử tranh chấp song song thực tế bằng `Task.WhenAll` trên SQLite (10 luồng tranh chấp 1 bản sách, hủy song song với Worker duyệt, trả sách hai lần đồng thời, hủy hai lần đồng thời, thu hồi phiếu quá hạn giữ `ExpireStaleHoldsAsync`, khởi tạo seed đồng thời).
- `LibraryApiIntegrationTests.cs` (6 test): kiểm thử tích hợp qua `WebApplicationFactory<Program>` cho 5 API bắt buộc, phân quyền `401`/Bearer Token, Health Check `200`/`503`, kiểm tra đầu vào và chuẩn hóa `X-Correlation-ID`.
- `DistributedFeaturesTests.cs` (6 test): kiểm thử `Idempotency-Key` replay, lưu `OutboxMessage` khi RabbitMQ tắt, `/metrics` và `/metrics/summary`, xuất CSV UTF-8 BOM + chống formula injection, Rate Limiting `429` và kết nối SSE `/events/stream`.
- `WorkerHelpersTests.cs` (3 test): đọc header `x-retry-count`, cắt giới hạn độ dài thông điệp audit và chuẩn hóa `CorrelationId`.

---

## 7. Cấu trúc thư mục

```text
.
├── .github/workflows/ci.yml              # CI tự động build /warnaserror, chạy 33 test và kiểm tra Compose
├── .editorconfig                         # Quy ước code style C# / .NET 10
├── .dockerignore                         # Loại trừ bin/, obj/, .git/, .localdata/ khi build image
├── .env.example                          # Mẫu biến môi trường cổng host và tài khoản thủ thư
├── docker-compose.yml                    # Điều phối 6 dịch vụ, log rotation và giới hạn RAM
├── LibraryDistributedSystem.slnx         # Solution .NET 10
├── src/
│   ├── Library.Domain/                   # Các thực thể: Book, User, Reservation, OutboxMessage, AuditLog
│   ├── Library.Infrastructure/           # EF Core (Postgres & SQLite WAL), Atomic SQL, RabbitMQ Confirms
│   ├── Library.API/                      # Minimal API (26 endpoints), SSE, Metrics, Rate Limiter, Auth
│   ├── Library.Worker/                   # Consumer RabbitMQ, Outbox Relay, Hold Expiry Sweeper, DLQ
│   ├── Library.WebClient/                # Reverse Proxy (REST/CSV/SSE) và giao diện Web (HTML/CSS/JS)
│   └── Library.ConsoleClient/            # Ứng dụng dòng lệnh CLI (13 chức năng)
├── tests/Library.Tests/                  # 33 kiểm thử tự động (xUnit)
├── docs/
│   ├── KICH-BAN-DEMO-BAO-VE.md           # Kịch bản demo 5-7 phút và 12 câu hỏi vấn đáp
│   └── assets/architecture.svg           # Sơ đồ kiến trúc hệ thống
├── start-windows.bat                     # Khởi chạy Docker trên Windows (tự xử lý trùng cổng)
├── start-windows-local.bat               # Khởi chạy trực tiếp .NET 10 + SQLite không cần Docker
├── run-console-windows.bat               # Mở Console Client (Native .NET 10 hoặc Docker --no-deps)
├── stop-windows.bat                      # Dừng toàn bộ hệ thống Docker
├── 20-he-thong-thu-vien-dat-muon-sach.md
├── HUONG-DAN-CHUNG.md
└── BAO-CAO-BAI-TAP-LON.md
```
