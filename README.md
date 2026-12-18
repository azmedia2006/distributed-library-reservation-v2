<div align="center">

![Hệ thống Thư viện & Đặt mượn sách Phân tán](./docs/assets/banner.svg)

<p>
  <a href="https://github.com/azmedia2006/distributed-library-reservation-v2/actions/workflows/ci.yml">
    <img src="https://github.com/azmedia2006/distributed-library-reservation-v2/actions/workflows/ci.yml/badge.svg" alt="CI Build &amp; Tests">
  </a>
  <img src="https://img.shields.io/badge/.NET-10.0-512BD4?logo=dotnet&logoColor=white" alt=".NET 10">
  <img src="https://img.shields.io/badge/C%23-14-2563EB" alt="C# 14">
  <img src="https://img.shields.io/badge/PostgreSQL-16-336791?logo=postgresql&logoColor=white" alt="PostgreSQL 16">
  <img src="https://img.shields.io/badge/RabbitMQ-3-FF6600?logo=rabbitmq&logoColor=white" alt="RabbitMQ 3">
  <img src="https://img.shields.io/badge/Docker-Compose-2496ED?logo=docker&logoColor=white" alt="Docker Compose">
</p>

<p>
  <a href="#giao-dien-thuc-te">Giao diện thực tế</a> ·
  <a href="#dap-ung-de-tai">Đáp ứng đề tài</a> ·
  <a href="#kien-truc">Kiến trúc</a> ·
  <a href="#chay-nhanh-windows">Chạy nhanh trên Windows</a> ·
  <a href="#truy-cap-tai-khoan">Link &amp; Tài khoản</a> ·
  <a href="#danh-sach-api">Danh sách API</a> ·
  <a href="#kiem-thu">Kiểm thử</a> ·
  <a href="#tai-lieu">Tài liệu</a>
</p>

</div>

---

Bài tập lớn học phần **Phát triển ứng dụng phân tán — Đề tài 20**, xây dựng bằng **C# 14** trên nền tảng **.NET 10 (`net10.0`)** với **ASP.NET Core Minimal API**, **RabbitMQ**, **Background Worker**, **PostgreSQL 16** (kèm chế độ dự phòng **SQLite WAL** khi chạy trực tiếp trên Windows không cần Docker) và **Docker Compose**.

Hệ thống tách toàn bộ luồng đặt mượn sách ra khỏi yêu cầu HTTP đồng bộ: `Library.API` ghi nhận phiếu `Pending` kèm bản ghi **Transactional Outbox**, phát bản tin lên **RabbitMQ** và phản hồi ngay `202 Accepted`; tiến trình nền `Library.Worker` đọc tuần tự (`prefetch = 1`), cập nhật tồn kho nguyên tử (**Atomic Conditional SQL**) để chống *overbooking*, và đẩy trạng thái mới về trình duyệt ngay lập tức qua **Server-Sent Events (SSE)**.

> [!TIP]
> **Chạy nhanh 1 cú nhấp trên Windows:** Nhấp đúp [`start-windows.bat`](./start-windows.bat) (cần bật Docker Desktop). Script tự xử lý đường dẫn tiếng Việt có dấu cách, tự phát hiện và đổi cổng host nếu máy đang bận (`5672`/`15672`...), build tuần tự các service và chờ `/health` đạt `200 Healthy` trước khi mở trình duyệt tại `http://localhost:8088`.

---

<a id="giao-dien-thuc-te"></a>

## 1. Giao diện thực tế

### Giao diện Sáng Editorial mới (Hero Diamond Hub động, cURL sống & Endpoint Reference)
Cổng Bạn đọc (`http://localhost:8088`) và trang `/login` sử dụng giao diện sáng editorial (**Newsreader Serif** + **Inter** + **JetBrains Mono**, nền sứ lưới chấm, nút obsidian pill) gồm:
- **Hero Showcase & Sơ đồ Diamond Hub động:** 8 hạt dữ liệu (`<animateMotion>`) + vệt năng lượng chạy liên tục dọc 8 đường cong Bezier qua 4 khối thoi trung tâm (`API · OUTBOX · BROKER · WORKER`) tới `PostgreSQL`, `Atomic SQL`, `Retry & DLQ`, `Prometheus`.
- **Dải KPI trực tiếp & 4 thẻ quy trình viền màu (`01`–`04`)** minh họa luồng xử lý bất đồng bộ.
- **Terminal cURL sống & Danh mục Endpoint/Protocols tương tác (`01`–`04`):** bấm vào từng đầu sách để tự điền `bookId`/`userId` thật vào lệnh `curl` và sao chép một chạm.

### Màn hình Tổng quan & Sơ đồ luồng phân tán trực tiếp (SSE)
![Màn hình Tổng quan - Giao diện Sáng](./docs/assets/ui-overview-light.png)

### Danh mục sách (Luồng 4 bước trực tiếp) & Chế độ Tối (Dark Mode)
<table>
  <tr>
    <td width="50%" align="center">
      <img src="./docs/assets/ui-catalog-pipeline.png" alt="Danh mục sách và thanh theo dõi luồng đặt mượn 4 bước">
      <br>
      <sub><b>Danh mục sách &amp; Thanh theo dõi 4 bước bất đồng bộ</b><br>Tự động mở khi bấm "Đặt mượn", hiển thị trực tiếp <code>API → RabbitMQ → Worker → Reserved/Rejected</code> và mã <code>CorrelationId</code>.</sub>
    </td>
    <td width="50%" align="center">
      <img src="./docs/assets/ui-overview-dark.png" alt="Chế độ Tối Dark Mode">
      <br>
      <sub><b>Chế độ Tối (Dark Mode)</b><br>Chuyển đổi tức thì trên thanh công cụ, đồng bộ màu sắc cho thẻ số liệu, sơ đồ SVG, bảng dữ liệu và ngăn chi tiết.</sub>
    </td>
  </tr>
</table>

---

<a id="dap-ung-de-tai"></a>

## 2. Đáp ứng yêu cầu Đề tài 20 & Điểm mở rộng

| Hạng mục | Yêu cầu theo đề bài & hướng dẫn chung | Cách triển khai trong dự án |
| :--- | :--- | :--- |
| **8 chức năng chính** | Danh sách sách, tìm kiếm, kiểm tra số bản, gửi đặt mượn, xử lý hàng đợi, lưu trạng thái, tra cứu trạng thái, xem sách đang đặt/mượn của bạn đọc | Đáp ứng đầy đủ trên cả **Web Client (8 màn hình, cảnh báo quá hạn, gia hạn mượn & phím tắt)** và **Console Client (15 chức năng)** |
| **5 trạng thái vòng đời** | `Pending`, `Reserved`, `Rejected`, `Borrowed`, `Returned` | Kiểm soát chuyển trạng thái chặt chẽ trong `ReservationService`, hoàn kho tự động khi hủy hoặc trả |
| **5 API tối thiểu** | `GET /books`, `GET /books/{id}`, `POST /reservations`, `GET /reservations/{id}`, `GET /users/{userId}/reservations` | Khai báo rõ ràng kèm OpenAPI/Swagger UI và tích hợp kiểm thử qua `WebApplicationFactory` |
| **Chống Overbooking** | Không bao giờ âm tồn kho khi nhiều yêu cầu đặt song song | 3 lớp bảo vệ: Worker `prefetch = 1`, câu lệnh `ExecuteUpdateAsync` nguyên tử (`AvailableCopies > 0`), và ràng buộc `CHECK` tại CSDL |
| **Transactional Outbox** | Không mất phiếu nếu RabbitMQ tạm ngừng ngay sau khi lưu DB | `POST /reservations` lưu nguyên tử `Reservation + OutboxMessage + AuditLog` trong 1 giao dịch; Worker tự phát bù khi Broker phục hồi |
| **Chống gửi trùng & Xử lý lặp** | Bảo vệ khi bấm đúp hoặc AMQP giao lặp tin nhắn | Header `Idempotency-Key` (chỉ mục duy nhất, trả `200` + `Idempotency-Replayed: true`) kết hợp **Idempotent Consumer** tại Worker |
| **Retry, DLQ & Replay** | Cô lập gói tin lỗi, không làm treo hàng đợi chính | Retry lùi mũ 3 lần (`1s → 2s → 4s`), chuyển `library.reservations.dlq` qua DLX và hỗ trợ phát lại qua `POST /diagnostics/replay-dlq` |
| **Chính sách giữ/trả & gia hạn** | Tránh giữ sách vô thời hạn khi bạn đọc không đến nhận | Hạn giữ mặc định **48 giờ** (Worker tự thu hồi & hoàn kho), hạn trả **14 ngày**, gia hạn mượn nguyên tử tối đa **2 lần** (`1–14` ngày/lần) và API/banner cảnh báo quá hạn & sắp hết hạn giữ (`GET /reservations/overdue`) |
| **Cập nhật trực tiếp & Giám sát** | Theo dõi luồng phân tán không cần tải lại trang | Kênh **SSE** (`GET /events/stream`), `X-Correlation-ID` xuyên suốt log API/Worker, `/health`, `/queues`, `/metrics` (Prometheus kèm gauge runtime & status-class) và profile tùy chọn **Prometheus + Grafana** (`--profile monitoring`) |
| **Bảo mật & Xuất báo cáo** | Phân quyền thao tác thủ thư, chống spam và xuất dữ liệu | Tách **Cổng Bạn đọc** (công khai) và **Khu Quản trị Thủ thư** (khóa bởi Bearer Token HMAC-SHA256 kèm thu hồi phiên tức thì theo `jti` qua `POST /auth/logout` cho **14 API quản trị**), Rate Limiting (`429`), xuất báo cáo **Excel CSV (UTF-8 BOM)** chống formula injection |

---

<a id="kien-truc"></a>

## 3. Kiến trúc hệ thống & Luồng xử lý

![Sơ đồ kiến trúc hệ thống](./docs/assets/architecture.svg)

### Luồng tuần tự một yêu cầu đặt mượn sách

```mermaid
sequenceDiagram
    autonumber
    participant C as Web / Console Client
    participant API as Library.API
    participant DB as PostgreSQL 16 (5 bảng)
    participant MQ as RabbitMQ (Direct + DLX)
    participant W as Library.Worker

    C->>API: POST /reservations (Idempotency-Key, X-Correlation-ID)
    API->>DB: Lưu nguyên tử Pending + OutboxMessage + AuditLog
    API->>MQ: Publish bền vững (Publisher Confirms)
    API-->>C: 202 Accepted (hoặc 200 Idempotency-Replayed nếu trùng khóa)
    MQ->>W: Consume tuần tự (prefetch = 1)
    W->>DB: Atomic SQL (WHERE Status = Pending, kiểm tra còn bản)
    alt Còn bản khả dụng
        W->>DB: Cập nhật Reserved (+48h giữ sách) và trừ 1 bản
    else Hết sách
        W->>DB: Cập nhật Rejected (Hết bản khả dụng)
    end
    W->>MQ: BasicAck (lỗi tạm thời thử lại 1s, 2s, 4s - quá 3 lần đẩy DLQ)
    API-->>C: Đẩy sự kiện library-update qua SSE (/events/stream)
```

### Các dịch vụ trong Docker Compose (`library_network`)

| Dịch vụ | Cổng Host (mặc định) | Cổng nội bộ | Vai trò |
| :--- | :---: | :---: | :--- |
| `web-client` | `${WEB_PORT:-8088}` | `8080` | Giao diện Web sáng editorial (Hero Diamond Hub động, Terminal cURL sống, Endpoint Reference, tách 2 màn hình Bạn đọc công khai + 6 màn hình Thủ thư khóa đăng nhập), hỗ trợ đăng xuất máy chủ, gia hạn mượn, cảnh báo quá hạn, phím tắt (`/`, `Escape`, `r`) và reverse proxy `/api/*` |
| `console-client` *(profile `cli`)* | Interactive | — | Ứng dụng dòng lệnh **15 chức năng** (`--no-deps`), bổ sung gia hạn mượn, báo cáo quá hạn và đăng xuất thu hồi phiên |
| `library-api` | `${API_PORT:-5005}` | `5000` | ASP.NET Core Minimal API (**30 endpoints**), Swagger UI, SSE, Metrics mở rộng |
| `reservation-worker` | Nền | — | Consumer RabbitMQ (`prefetch = 1`), Atomic SQL, Outbox Relay, quét hết hạn giữ |
| `rabbitmq` | `${RABBITMQ_AMQP_PORT:-5672}` / `${RABBITMQ_UI_PORT:-15672}` | `5672` / `15672` | Message Broker (`library.exchange`, `library.reservations.queue`, `library.reservations.dlq`) |
| `postgres-db` | `${POSTGRES_PORT:-5432}` | `5432` | Cơ sở dữ liệu PostgreSQL 16 (`library_db`) |
| `prometheus` *(profile `monitoring`)* | `${PROMETHEUS_PORT:-9090}` | `9090` | Thu thập bộ đếm Prometheus từ `library-api:5000/metrics` mỗi 10 giây (tùy chọn) |
| `grafana` *(profile `monitoring`)* | `${GRAFANA_PORT:-3000}` | `3000` | Bảng điều khiển giám sát dựng sẵn 10 biểu đồ (`monitoring/grafana/provisioning/dashboards/library-overview.json`, tùy chọn) |

### Cơ sở dữ liệu (5 bảng)

Schema định nghĩa trong [`src/Library.Infrastructure/LibraryDbContext.cs`](./src/Library.Infrastructure/LibraryDbContext.cs), hỗ trợ cả **PostgreSQL 16** và **SQLite WAL** (`busy_timeout=5000`), tự khởi tạo an toàn đa tiến trình (dùng `pg_advisory_lock` trên PostgreSQL):
- `Books`: thông tin đầu sách, `TotalCopies`, `AvailableCopies` kèm 3 ràng buộc `CHECK` (`TotalCopies >= 0`, `AvailableCopies >= 0`, `AvailableCopies <= TotalCopies`).
- `Users`: thông tin bạn đọc, chỉ mục duy nhất có lọc trên `Email`.
- `Reservations`: 5 trạng thái, `CorrelationId`, `IdempotencyKey` (unique index), `PublishedToQueue`, `HoldExpiresAtUtc`, `DueAtUtc`, `RenewalCount` (`CHECK >= 0`, tối đa 2 lần gia hạn), chỉ mục `IX_Reservations_Status_DueAtUtc` và 4 mốc thời gian.
- `OutboxMessages`: hàng đợi gửi tin giao dịch (`AggregateId`, `EventType`, `Payload`, `ProcessedAtUtc`, `RetryCount`, `LastError`).
- `AuditLogs`: nhật ký xử lý xuyên dịch vụ từ `Library.API` và `Library.Worker`.

---

<a id="chay-nhanh-windows"></a>

## 4. Chạy nhanh trên Windows

### Các script hỗ trợ sẵn trên Windows

| Tệp script | Yêu cầu | Chức năng |
| :--- | :--- | :--- |
| [`start-windows.bat`](./start-windows.bat) | Docker Desktop | Tự kiểm tra & đổi cổng bận, build tuần tự các service, khởi chạy 5 container, chờ `/health` rồi tự mở Web UI |
| [`start-windows-local.bat`](./start-windows-local.bat) | `.NET 10 SDK` *(không cần Docker)* | Khởi chạy trực tiếp `API` + `Worker` + `WebClient` dùng **SQLite WAL** (`.localdata\library.db`), Worker tự quét bù CSDL |
| [`run-console-windows.bat`](./run-console-windows.bat) | `.NET 10 SDK` hoặc Docker | Mở Console Client **15 chức năng** (ưu tiên .NET 10 cài sẵn; tự chuyển sang Docker `--no-deps` nếu chưa có SDK) |
| [`stop-windows.bat`](./stop-windows.bat) | Docker Desktop | Dừng gọn toàn bộ hệ thống Docker (giữ volume dữ liệu; dùng `docker compose down -v` để xóa sạch và nạp lại dữ liệu mẫu) |

<a id="truy-cap-tai-khoan"></a>

### Địa chỉ truy cập, tài khoản & dữ liệu mẫu mặc định

| Thành phần | Địa chỉ truy cập (Localhost) | Tài khoản | Mật khẩu | Ghi chú |
| :--- | :--- | :---: | :---: | :--- |
| **Web Client (Cổng Bạn đọc)** | [http://localhost:8088](http://localhost:8088) | Công khai | — | Mặc định mở **Cổng Bạn đọc** (Danh mục sách & Tra cứu phiếu); 6 màn hình **Quản trị Thủ thư** khóa sau `/login` |
| **Trang đăng nhập Thủ thư** | [http://localhost:8088/login](http://localhost:8088/login) | `thuthu` | `123456` | Trang đăng nhập riêng vào Khu Quản trị (hỗ trợ `?next=<view>`, tự chuyển nếu đã có phiên hợp lệ) |
| **Swagger UI (API Docs)** | [http://localhost:5005/swagger](http://localhost:5005/swagger) | `thuthu` | `123456` | Gọi `POST /auth/login` lấy Bearer Token rồi dán vào nút **Authorize** |
| **Library API (Base URL)** | [http://localhost:5005](http://localhost:5005) | — | — | REST API (**30 endpoints**, hỗ trợ `X-Correlation-ID` & `Idempotency-Key`) |
| **Health Check** | [http://localhost:5005/health](http://localhost:5005/health) | Công khai | — | Trả `200` (Healthy) hoặc `503` (Degraded/Unhealthy) kèm chi tiết CSDL & RabbitMQ |
| **Metrics (Prometheus)** | [http://localhost:5005/metrics](http://localhost:5005/metrics) | Công khai | — | Bộ đếm định dạng `text/plain; version=0.0.4` gồm gauge runtime & status-class (JSON tại `/metrics/summary`) |
| **Prometheus UI** *(tùy chọn)* | [http://localhost:9090](http://localhost:9090) | Công khai | — | Khởi chạy qua `docker compose --profile monitoring up -d`, tự scrape `library-api:5000/metrics` |
| **Grafana Dashboard** *(tùy chọn)* | [http://localhost:3000](http://localhost:3000) | `admin` | `admin` | Khởi chạy qua `--profile monitoring`, nạp sẵn datasource Prometheus và dashboard 10 biểu đồ |
| **RabbitMQ Management UI** | [http://localhost:15672](http://localhost:15672) | `guest` | `guest` | Giao diện Web quản trị RabbitMQ (tự đổi sang `http://localhost:15673` nếu cổng `15672` đang bận) |
| **RabbitMQ AMQP** *(nội bộ)* | `localhost:5672` *(không mở trình duyệt)* | `guest` | `guest` | Giao thức AMQP nhị phân chỉ dùng cho code `API`/`Worker` (tự đổi sang `5673` nếu bận) — **KHÔNG mở bằng trình duyệt** (sẽ báo `ERR_INVALID_HTTP_RESPONSE`), hãy dùng cổng Web UI `15672`/`15673` ở trên |
| **PostgreSQL 16** | `localhost:5432` · DB `library_db` | `postgres` | `postgrespassword` | Kết nối trực tiếp qua DBeaver / pgAdmin / `psql` |

> [!NOTE]
> **Tùy chỉnh cổng & tài khoản:** Sao chép [`.env.example`](./.env.example) thành tệp `.env` (đã nằm trong `.gitignore`) để đổi các cổng host (`WEB_PORT`, `API_PORT`, `POSTGRES_PORT`, `RABBITMQ_AMQP_PORT`, `RABBITMQ_UI_PORT`, `PROMETHEUS_PORT`, `GRAFANA_PORT`) hoặc thông tin đăng nhập (`STAFF_USERNAME`, `STAFF_PASSWORD`, `POSTGRES_USER`, `POSTGRES_PASSWORD`, `RABBITMQ_USER`, `RABBITMQ_PASSWORD`, `GRAFANA_ADMIN_USER`, `GRAFANA_ADMIN_PASSWORD`).

<details>
<summary><strong>Xem dữ liệu mẫu khởi tạo sẵn (3 bạn đọc &amp; 5 đầu sách kèm GUID thật để test Swagger/Postman)</strong></summary>

#### 3 Bạn đọc mẫu (`Users`)

| Họ tên | Email | SĐT | User ID (GUID) |
| :--- | :--- | :---: | :--- |
| Nguyễn Văn An | `an.nguyen@library.edu.vn` | `0901234567` | `11111111-1111-1111-1111-111111111111` |
| Trần Thị Bình | `binh.tran@library.edu.vn` | `0912345678` | `22222222-2222-2222-2222-222222222222` |
| Lê Hoàng Cường | `cuong.le@library.edu.vn` | `0987654321` | `33333333-3333-3333-3333-333333333333` |

#### 5 Đầu sách mẫu (`Books` — tổng 12 bản)

| Nhan đề sách | Tác giả | ISBN | Số bản | Book ID (GUID) |
| :--- | :--- | :---: | :---: | :--- |
| Designing Data-Intensive Applications | Martin Kleppmann | `978-1449373320` | 3 | `aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa` |
| Distributed Systems: Principles and Paradigms | Andrew S. Tanenbaum, Maarten van Steen | `978-1543057386` | 2 | `bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb` |
| Building Microservices: Designing Fine-Grained Systems *(test tranh chấp 1 bản)* | Sam Newman | `978-1492034025` | **1** | `cccccccc-cccc-cccc-cccc-cccccccccccc` |
| Clean Architecture: A Craftsman's Guide | Robert C. Martin | `978-0134494166` | 4 | `dddddddd-dddd-dddd-dddd-dddddddddddd` |
| Enterprise Integration Patterns | Gregor Hohpe, Bobby Woolf | `978-0321200686` | 2 | `eeeeeeee-eeee-eeee-eeee-eeeeeeeeeeee` |

</details>

### Chạy thủ công bằng dòng lệnh Docker

```powershell
docker compose build library-api
docker compose build reservation-worker
docker compose build web-client
docker compose up -d

# (Tùy chọn) Khởi chạy kèm stack giám sát Prometheus (9090) & Grafana (3000):
docker compose --profile monitoring up -d
```

*(Ghi chú: Trên Windows, nếu thư mục dự án chứa dấu tiếng Việt, build tuần tự từng service như trên hoặc dùng `start-windows.bat` sẽ tránh lỗi header gRPC `x-docker-expose-session-sharedkey` của Docker Buildx và tiết kiệm RAM WSL2.)*

---

<a id="danh-sach-api"></a>

## 5. Danh sách API (30 endpoints)

### 5 API tối thiểu theo Đề tài 20

| Phương thức | Endpoint | Mô tả | Mã HTTP |
| :---: | :--- | :--- | :---: |
| `GET` | `/books` | Danh sách sách (`?search=&availableOnly=&page=&pageSize=`, header `X-Total-Count`) | `200` |
| `GET` | `/books/{id}` | Chi tiết sách, số bản khả dụng và danh sách phiếu đang giữ/mượn | `200`, `404` |
| `POST` | `/reservations` | Tạo phiếu `Pending` + Outbox + RabbitMQ (hỗ trợ `Idempotency-Key`, Rate Limit) | `202`, `200`, `400`, `404`, `429` |
| `GET` | `/reservations/{id}` | Tra cứu trạng thái, 4 mốc thời gian, hạn giữ/trả và `auditTrail` của phiếu | `200`, `404` |
| `GET` | `/users/{userId}/reservations` | Danh sách sách đang đặt/mượn (`?activeOnly=true`) hoặc lọc theo `status` | `200`, `400`, `404` |

<details>
<summary><strong>Xem đầy đủ 25 API vận hành, giám sát, xác thực &amp; báo cáo</strong></summary>

| Nhóm | Phương thức | Endpoint | Quyền | Mô tả | Mã HTTP |
| :--- | :---: | :--- | :---: | :--- | :---: |
| Sách | `POST` | `/books` | Thủ thư | Thêm đầu sách mới | `201`, `400`, `401` |
| Sách | `PUT` | `/books/{id}` | Thủ thư | Cập nhật thông tin / điều chỉnh `TotalCopies` theo delta nguyên tử | `200`, `400`, `401`, `404`, `409` |
| Đặt mượn | `GET` | `/reservations` | Thủ thư | Danh sách toàn bộ phiếu (`?status=&search=&page=&pageSize=`, `X-Total-Count`) | `200`, `400`, `401` |
| Đặt mượn | `GET` | `/reservations/overdue` | Thủ thư | Báo cáo phiếu đang mượn quá hạn và phiếu giữ chỗ sắp hết hạn (`?expiringWithinHours=6`, `1..48`) | `200`, `400`, `401` |
| Đặt mượn | `PUT` | `/reservations/{id}/status` | Thủ thư | Chuyển sang `Borrowed` (hạn trả 14 ngày) hoặc `Returned` (hoàn kho `+1`) | `200`, `400`, `401`, `404` |
| Đặt mượn | `POST` | `/reservations/{id}/renew` | Thủ thư | Gia hạn phiếu đang `Borrowed` nguyên tử (mặc định `7` ngày, `1..14` ngày, tối đa 2 lần, từ chối nếu đã quá hạn) | `200`, `400`, `401`, `404` |
| Đặt mượn | `POST` | `/reservations/{id}/cancel` | Công khai | Hủy phiếu đang `Pending` hoặc `Reserved` (hoàn `+1` nếu đã giữ chỗ) | `200`, `400`, `404` |
| Xuất file | `GET` | `/reservations/export.csv` | Thủ thư | Xuất danh sách phiếu định dạng CSV UTF-8 BOM cho Excel | `200`, `401` |
| Bạn đọc | `GET` | `/users` | Công khai | Danh sách thẻ bạn đọc | `200` |
| Bạn đọc | `POST` | `/users` | Thủ thư | Đăng ký bạn đọc mới (kiểm tra trùng email, ghi nhận thủ thư thực hiện) | `201`, `400`, `401`, `409` |
| Xác thực | `POST` | `/auth/login` | Công khai | Đăng nhập thủ thư, trả Bearer Token HMAC-SHA256 kèm `jti` duy nhất (Rate Limit 15/phút) | `200`, `401`, `429` |
| Xác thực | `GET` | `/auth/me` | Thủ thư | Kiểm tra tính hợp lệ của Bearer Token hiện tại | `200`, `401` |
| Xác thực | `POST` | `/auth/logout` | Thủ thư | Đăng xuất và thu hồi tức thì Bearer Token hiện tại theo `jti`, ghi `AuditLog` (`StaffLoggedOut`) | `200`, `401` |
| Trực tiếp | `GET` | `/events/stream` | Công khai | Kênh Server-Sent Events (`text/event-stream`, heartbeat 15s) | `200` |
| Giám sát | `GET` | `/dashboard/snapshot` | Công khai | Ảnh chụp gộp (`health`, `stats`, `queues`, `metrics`) có micro-cache 1 giây giúp tải Dashboard chỉ trong 1 roundtrip | `200` |
| Giám sát | `GET` | `/health` | Công khai | Health Check CSDL và RabbitMQ (`200` Healthy / `503` Degraded-Unhealthy) | `200`, `503` |
| Giám sát | `GET` | `/queues` | Công khai | Số bản tin Main Queue, DLQ, số Worker consumer và trạng thái `outbox` | `200` |
| Giám sát | `GET` | `/stats` | Công khai | Thống kê kho, tỷ lệ sử dụng, tỷ lệ duyệt, số phiếu quá hạn và Outbox | `200` |
| Giám sát | `GET` | `/metrics` | Công khai | Bộ đếm định dạng Prometheus (`text/plain; version=0.0.4`), gồm gauge runtime tiến trình và counter theo `status_class` (`2xx`–`5xx`) | `200` |
| Giám sát | `GET` | `/metrics/summary` | Công khai | Tóm tắt JSON (`uptimeSeconds`, `averageLatencyMs`, `p95LatencyMs`, `workingSetMb`, `responsesByStatusClass`, `idempotencyReplays`...) | `200` |
| Nhật ký | `GET` | `/audit-logs` | Thủ thư | Nhật ký xuyên dịch vụ (`?service=&search=&limit=&page=&pageSize=`) | `200`, `401` |
| Xuất file | `GET` | `/audit-logs/export.csv` | Thủ thư | Xuất nhật ký xử lý CSV UTF-8 BOM (`?take=` tối đa 1000) | `200`, `401` |
| Kiểm thử | `POST` | `/diagnostics/republish/{reservationId}` | Thủ thư | Phát lặp lại bản tin của phiếu đã xử lý (kiểm thử Idempotent Consumer) | `200`, `401`, `404`, `503` |
| Kiểm thử | `POST` | `/diagnostics/poison-message` | Thủ thư | Gửi gói tin JSON hỏng định dạng để kiểm thử định tuyến vào DLQ | `200`, `401`, `503` |
| Kiểm thử | `POST` | `/diagnostics/replay-dlq` | Thủ thư | Đọc tối đa `maxCount` (`1..100`) tin từ DLQ và phát lại về hàng đợi chính | `200`, `400`, `401`, `503` |

</details>

---

<a id="kiem-thu"></a>

## 6. Kiểm thử tự động (57 xUnit Tests)

Toàn bộ solution biên dịch sạch **0 Warnings / 0 Errors** với cờ `/warnaserror` (tự động kiểm tra trên GitHub Actions tại [`.github/workflows/ci.yml`](./.github/workflows/ci.yml)):

```bash
dotnet build LibraryDistributedSystem.slnx --configuration Release /warnaserror
dotnet test LibraryDistributedSystem.slnx --configuration Release --no-build --verbosity normal
```

<details>
<summary><strong>Chi tiết 57 kịch bản kiểm thử trong <code>tests/Library.Tests/</code></strong></summary>

| Tệp kiểm thử | Số test | Phạm vi kiểm chứng |
| :--- | :---: | :--- |
| `ReservationProcessingTests.cs` | 11 | Nghiệp vụ lõi `ReservationService`: duyệt, từ chối, Idempotent Consumer, chuyển trạng thái `Borrowed`/`Returned`, hủy hoàn kho, ghi `AuditLog` |
| `SqliteConcurrencyTests.cs` | 7 | Tranh chấp song song thực tế bằng `Task.WhenAll` trên SQLite WAL: 10 luồng đặt 1 bản sách, hủy song song Worker duyệt, trả/hủy đúp đồng thời, thu hồi quá hạn giữ `ExpireStaleHoldsAsync`, seed đồng thời |
| `LibraryApiIntegrationTests.cs` | 7 | Kiểm thử tích hợp qua `WebApplicationFactory<Program>`: 5 API tối thiểu hoạt động công khai không cần token, cưỡng chế `401` trên nhóm API Thủ thư và xác thực Bearer Token, Health Check `200`/`503`, chuẩn hóa `X-Correlation-ID` |
| `DistributedFeaturesTests.cs` | 13 | `Idempotency-Key` replay (`202` → `200`), lưu & dọn `OutboxMessage`, `/dashboard/snapshot` & nén Gzip (loại trừ SSE), RabbitMQ negative cooldown fast-fail, `/metrics` loại trừ infra/health `503`, CSV UTF-8 BOM chống formula injection, Rate Limiting theo `X-Forwarded-For` (`429`), SSE `/events/stream`, `GET /` → Swagger/JSON, `/favicon.ico` `204`, JSON hỏng trả `400` ProblemDetails |
| `WorkerHelpersTests.cs` | 3 | Đọc header `x-retry-count`, cắt giới hạn độ dài thông điệp audit và chuẩn hóa `CorrelationId` |
| `AuthSecurityTests.cs` | 7 | **4 unit test** (`StaffTokenServiceTests`: cấp `jti` duy nhất, thu hồi độc lập từng phiên, từ chối token giả/hết hạn/thiếu `jti`, tự động dọn mục thu hồi hết hạn) + **3 integration test** (`AuthSecurityTests`: `POST /auth/logout` thu hồi ngay, chặn `401` trên `/auth/me` & endpoint Thủ thư, ghi `AuditLog`, cô lập nhiều phiên đang hoạt động) |
| `LoanLifecycleTests.cs` | 6 | Gia hạn mượn nguyên tử `POST /reservations/{id}/renew` (tối đa 2 lần, body rỗng mặc định 7 ngày, từ chối trạng thái không hợp lệ/quá hạn, tranh chấp 6 luồng đồng thời không vượt quá giới hạn), `GET /reservations/overdue` (`?expiringWithinHours`), nâng cấp an toàn schema SQLite cũ thiếu cột `RenewalCount` |
| `ObservabilityTests.cs` | 3 | Bộ đếm HTTP theo `status_class` (`2xx`–`5xx`) và gauge runtime tiến trình (`working_set`, `gc_heap`, `threads`) trên `/metrics` & `/metrics/summary` (giữ tương thích overload cũ), xác thực tồn tại và cú pháp cấu hình `monitoring/` (Prometheus & Grafana dashboard) |

</details>

---

## 7. Cấu trúc thư mục

```text
.
├── .github/workflows/ci.yml              # CI build /warnaserror, chạy 57 xUnit tests và kiểm tra Compose
├── .editorconfig                         # Quy ước định dạng mã nguồn C# / .NET 10
├── .dockerignore                         # Loại trừ bin/, obj/, .git/, .localdata/ khi build image
├── .env.example                          # Mẫu biến môi trường cổng host, tài khoản thủ thư và monitoring
├── docker-compose.yml                    # Điều phối 8 dịch vụ (5 mặc định + profile cli & monitoring), log rotation và giới hạn bộ nhớ
├── monitoring/                           # Cấu hình Prometheus scrape và Grafana provisioning + dashboard 10 biểu đồ
├── LibraryDistributedSystem.slnx         # Solution .NET 10 (7 project)
├── src/
│   ├── Library.Domain/                   # Thực thể nghiệp vụ: Book, User, Reservation, OutboxMessage, AuditLog
│   ├── Library.Infrastructure/           # EF Core (PostgreSQL & SQLite WAL), Atomic SQL, RabbitMQ Confirms
│   ├── Library.API/                      # Minimal API (30 endpoints), SSE, Metrics mở rộng, Rate Limiter, Bearer Auth & Revocation
│   ├── Library.Worker/                   # Consumer RabbitMQ, Outbox Relay, Hold Expiry Sweeper, Retry & DLQ
│   ├── Library.WebClient/                # Reverse Proxy (REST/CSV/SSE), giao diện Web 2 khu vực, logout máy chủ, gia hạn mượn, cảnh báo quá hạn & phím tắt
│   └── Library.ConsoleClient/            # Ứng dụng dòng lệnh CLI (15 chức năng)
├── tests/Library.Tests/                  # 57 kiểm thử tự động (xUnit)
├── docs/
│   ├── KICH-BAN-DEMO-BAO-VE.md           # Kịch bản trình bày 5–7 phút và 12 câu hỏi vấn đáp
│   └── assets/                           # Banner, sơ đồ kiến trúc SVG và ảnh chụp giao diện thực tế
├── start-windows.bat                     # Khởi chạy Docker 1-click trên Windows (tự đổi cổng trùng)
├── start-windows-local.bat               # Khởi chạy thuần .NET 10 + SQLite không cần Docker
├── run-console-windows.bat               # Mở Console Client (Native .NET 10 hoặc Docker --no-deps)
├── stop-windows.bat                      # Dừng toàn bộ hệ thống Docker
├── 20-he-thong-thu-vien-dat-muon-sach.md
├── HUONG-DAN-CHUNG.md
└── BAO-CAO-BAI-TAP-LON.md
```

---

<a id="tai-lieu"></a>

## 8. Tài liệu nộp bài & bảo vệ

| Tài liệu | Nội dung |
| :--- | :--- |
| [20-he-thong-thu-vien-dat-muon-sach.md](./20-he-thong-thu-vien-dat-muon-sach.md) | Đề bài gốc Đề tài 20: 8 chức năng chính, 5 trạng thái và 5 API tối thiểu |
| [HUONG-DAN-CHUNG.md](./HUONG-DAN-CHUNG.md) | Quy định kỹ thuật chung, cấu trúc nộp bài và các điểm cộng mở rộng |
| [BAO-CAO-BAI-TAP-LON.md](./BAO-CAO-BAI-TAP-LON.md) | Báo cáo bài tập lớn đầy đủ 5 chương (kiến trúc, CSDL, triển khai, kết quả kiểm thử, hạn chế) |
| [docs/KICH-BAN-DEMO-BAO-VE.md](./docs/KICH-BAN-DEMO-BAO-VE.md) | Kịch bản demo trực tiếp 5–7 phút trước hội đồng và 12 câu hỏi vấn đáp kèm dẫn chứng mã nguồn |

<!-- docs-sync-11 -->
