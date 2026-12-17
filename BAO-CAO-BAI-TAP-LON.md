# BÁO CÁO BÀI TẬP LỚN
## HỌC PHẦN: PHÁT TRIỂN ỨNG DỤNG PHÂN TÁN
### ĐỀ TÀI 20: HỆ THỐNG THƯ VIỆN VÀ ĐẶT MƯỢN SÁCH PHÂN TÁN

---

## MỤC LỤC

- [Chương 1. Tổng quan đề tài và phân tích yêu cầu](#chương-1-tổng-quan-đề-tài-và-phân-tích-yêu-cầu)
- [Chương 2. Thiết kế kiến trúc hệ thống và cơ sở dữ liệu](#chương-2-thiết-kế-kiến-trúc-hệ-thống-và-cơ-sở-dữ-liệu)
- [Chương 3. Cài đặt các cơ chế phân tán và đảm bảo độ tin cậy](#chương-3-cài-đặt-các-cơ-chế-phân-tán-và-đảm-bảo-độ-tin-cậy)
- [Chương 4. Triển khai, cấu hình môi trường và đóng gói](#chương-4-triển-khai-cấu-hình-môi-trường-và-đóng-gói)
- [Chương 5. Kiểm thử, kết quả thực nghiệm và đánh giá](#chương-5-kiểm-thử-kết-quả-thực-nghiệm-và-đánh-giá)

---

## Chương 1. Tổng quan đề tài và phân tích yêu cầu

### 1.1. Đặt vấn đề

Ở thư viện đại học, nhu cầu mượn giáo trình thường không phân bổ đều theo thời gian mà tập trung mạnh vào đầu học kỳ và mùa thi. Khi nhiều sinh viên cùng gửi yêu cầu đặt mượn cho một đầu sách chỉ còn ít bản in, cách xử lý đồng bộ trực tiếp trong luồng HTTP API dễ gặp ba vấn đề thực tế:

1. **Tranh chấp dữ liệu tồn kho (*Race Condition* / *Overbooking*):** hai hay nhiều luồng đồng thời đọc thấy `AvailableCopies = 1` và cùng duyệt thành công, dẫn đến số bản khả dụng bị âm hoặc vượt quá số bản thực tế đang có trên kệ.
2. **Nghẽn kết nối khi tải tăng đột biến:** việc giữ giao dịch CSDL lâu trong lúc xét duyệt làm cạn *connection pool*, ảnh hưởng trực tiếp tới các thao tác chỉ đọc như tra cứu sách.
3. **Độ sẵn sàng thấp khi thành phần phụ thuộc gián đoạn:** nếu tiến trình xử lý nghiệp vụ hoặc kết nối tới message broker gặp sự cố ngắn, người dùng lập tức nhận lỗi `500` hoặc bị thất lạc yêu cầu giữa bước ghi CSDL và bước gửi thông điệp (*dual-write*).

Để giải quyết các bài toán này, đề tài thiết kế hệ thống thư viện và đặt mượn sách theo mô hình **xử lý bất đồng bộ qua hàng đợi thông điệp** với kiến trúc tối thiểu theo đề bài:

```text
Client -> Library API -> RabbitMQ -> Reservation Worker -> Database
             |                              |
             +----------> Database <--------+
```

### 1.2. Tác nhân và quy trình nghiệp vụ

Hệ thống phục vụ hai nhóm tác nhân tách biệt rõ ràng cả trên giao diện Web lẫn tầng API:
- **Bạn đọc (Reader):** truy cập công khai **Cổng Bạn đọc** (2 màn hình: *Danh mục sách* và *Tra cứu phiếu*) để tìm kiếm sách, xem số bản khả dụng, gửi yêu cầu đặt mượn, theo dõi trạng thái phiếu theo mã phiếu hoặc danh sách cá nhân, và hủy phiếu khi chưa nhận sách.
- **Thủ thư (Librarian):** đăng nhập nhận Bearer Token HMAC-SHA256 (`thuthu` / `123456`, có `jti` duy nhất và hỗ trợ đăng xuất thu hồi tức thì) để mở khóa **Khu Quản trị Thủ thư** (6 màn hình) và **14 API quản trị**: thêm đầu sách mới, điều chỉnh số lượng bản lưu kho, đăng ký bạn đọc mới, xem toàn bộ danh sách phiếu & nhật ký xử lý, xác nhận giao sách (`Reserved -> Borrowed`), gia hạn mượn nguyên tử (`POST /reservations/{id}/renew`), theo dõi báo cáo quá hạn & sắp hết hạn giữ (`GET /reservations/overdue`), xác nhận trả sách (`Borrowed -> Returned`), xuất báo cáo CSV, đăng xuất thu hồi phiên (`POST /auth/logout`) và vận hành công cụ kiểm thử/phát lại Dead Letter Queue.

Quy trình chuẩn của một phiếu đặt mượn gồm bốn bước: bạn đọc gửi yêu cầu (`Pending`) -> `Library.Worker` kiểm tra tồn kho và xác nhận giữ sách (`Reserved`, có thời hạn giữ 48 giờ) hoặc từ chối (`Rejected`) -> thủ thư giao sách tại quầy (`Borrowed`, hạn trả 14 ngày) -> bạn đọc trả sách (`Returned`, hoàn trả `+1` bản khả dụng).

### 1.3. Phân tích yêu cầu chức năng và phi chức năng

#### Yêu cầu chức năng (bám sát Đề tài 20)

| STT | Chức năng | Thành phần đảm nhiệm |
| :---: | :--- | :--- |
| 1 | Tra cứu danh sách sách (tìm kiếm theo tên, tác giả, ISBN; lọc còn bản) và xem chi tiết sách | `Library.API` (`GET /books`, `GET /books/{id}`), Web/Console Client |
| 2 | Tra cứu số bản đang khả dụng theo thời gian thực | `Books.AvailableCopies`, `GET /books`, `GET /stats` |
| 3 | Gửi yêu cầu đặt mượn sách và nhận mã phiếu ngay lập tức (`202 Accepted`) | `Library.API` (`POST /reservations`) |
| 4 | Đưa yêu cầu vào RabbitMQ kèm cơ chế Transactional Outbox | `ReservationEndpoints`, `OutboxMessages`, `RabbitMqPublisher` |
| 5 | Worker kiểm tra số bản khả dụng và xác nhận giữ sách hoặc từ chối | `Library.Worker`, `ReservationService.ProcessReservationAsync` |
| 6 | Quản lý và cập nhật đủ 5 trạng thái: `Pending`, `Reserved`, `Rejected`, `Borrowed`, `Returned` | `ReservationService` (`UpdateStatusAsync`, `CancelReservationAsync`, `ExpireStaleHoldsAsync`) |
| 7 | Tra cứu chi tiết trạng thái và nhật ký của một phiếu đặt mượn | `GET /reservations/{id}` kèm `auditTrail` |
| 8 | Tra cứu danh sách sách đang đặt/mượn hoặc toàn bộ lịch sử của một bạn đọc | `GET /users/{userId}/reservations` (`?activeOnly=true`, `?status=...`) |

#### Yêu cầu phi chức năng (bám sát `HUONG-DAN-CHUNG.md`)

- **Nền tảng kỹ thuật:** sử dụng C# 14 trên .NET 10 (`net10.0`), ASP.NET Core Minimal API, bật `Nullable` và biên dịch sạch không có cảnh báo (`/warnaserror`).
- **Tách biệt dịch vụ và đóng gói:** mỗi dịch vụ (`Library.API`, `Library.Worker`, `Library.WebClient`, `Library.ConsoleClient`) có `Dockerfile` riêng, vận hành qua `docker-compose.yml` và giao tiếp bằng service name trên `library_network`.
- **Tách cấu hình khỏi mã nguồn:** chuỗi kết nối CSDL, loại provider (`Postgres` hoặc `Sqlite`), tham số RabbitMQ, tài khoản thủ thư, cấu hình Rate Limiting và URL dịch vụ đều cấu hình qua `appsettings.json` và biến môi trường, kiểm tra hợp lệ khi khởi động (`ValidateOnStart`).
- **Quan sát và chịu lỗi:** hỗ trợ Correlation ID xuyên dịch vụ, nhật ký `AuditLogs`, Health Check đa thành phần, Prometheus `/metrics`, khả năng tự phục hồi khi Worker hoặc RabbitMQ tạm dừng.

---

## Chương 2. Thiết kế kiến trúc hệ thống và cơ sở dữ liệu

### 2.1. Kiến trúc tổng thể và lý do lựa chọn thành phần

![Sơ đồ kiến trúc hệ thống](./docs/assets/architecture.svg)

Hệ thống được tổ chức theo hướng phân tầng gọn nhẹ trong giải pháp `LibraryDistributedSystem.slnx`:
- **`Library.Domain`:** chứa các thực thể thuần (POCO) và hợp đồng thông điệp (`Book`, `User`, `Reservation`, `OutboxMessage`, `AuditLog`, `ReservationStatus`, `ReservationRequestedMessage`), không phụ thuộc thư viện hạ tầng.
- **`Library.Infrastructure`:** chứa `LibraryDbContext`, các lớp nghiệp vụ dùng chung (`ReservationService`, `BookInventoryService`, `ConcurrencyExecutionHelper`), lớp cấu hình `Options/`, trình giao tiếp RabbitMQ (`RabbitMqPublisher`, `RabbitMqTopology`) và `SqlitePragmaInterceptor`. Việc đặt logic tồn kho tại đây giúp API, Worker và bộ kiểm thử xUnit dùng chung một nguồn chân lý duy nhất.
- **`Library.API`:** cung cấp 30 Minimal API endpoints phân tách rõ theo nhóm (`Endpoints/`), lớp bảo mật (`Security/`), middleware (`Middleware/`), Health Checks (`Health/`), kênh đẩy thời gian thực SSE (`Realtime/`) và bộ đếm hiệu năng (`Observability/`).
- **`Library.Worker`:** tiến trình nền (`BackgroundService`) chạy độc lập khỏi API, vừa tiêu thụ hàng đợi RabbitMQ vừa chạy vòng Outbox Relay và quét thu hồi phiếu quá hạn giữ.
- **`Library.WebClient`:** vừa phục vụ giao diện Web tĩnh (`wwwroot/`), vừa đóng vai trò reverse proxy nội bộ chuyển tiếp `/api/*` tới `http://library-api:5000` qua mạng Docker (tránh lộ cổng nội bộ và tránh lỗi CORS trên trình duyệt).
- **`Library.ConsoleClient`:** ứng dụng dòng lệnh .NET 10 hỗ trợ kiểm thử nhanh toàn bộ chức năng, kiểm thử gửi đồng thời (*Burst Test*) và chống gửi trùng (`Idempotency-Key`).

**Lý do chọn PostgreSQL 16 (và hỗ trợ thêm SQLite WAL):** PostgreSQL cung cấp đầy đủ ràng buộc `CHECK`, chỉ mục duy nhất có điều kiện (*filtered unique index*), `pg_advisory_lock` khi khởi tạo đa tiến trình và hỗ trợ cập nhật nguyên tử tin cậy. Bên cạnh đó, dự án bổ sung cấu hình `Database:Provider = Sqlite` (kích hoạt chế độ `WAL` và `busy_timeout=5000` trong `SqlitePragmaInterceptor.cs`) nhằm phục vụ kiểm thử đồng thời thực tế trong xUnit và cho phép chạy trực tiếp trên máy Windows có `.NET 10 SDK` mà không bắt buộc phải cài Docker.

**Lý do chọn RabbitMQ:** phù hợp với bài toán điều phối hàng đợi tác vụ theo giao thức AMQP 0-9-1, hỗ trợ sẵn hàng đợi bền vững (`durable`), xác nhận phía gửi (*Publisher Confirms*), xác nhận thủ công phía nhận (`BasicAck`/`BasicReject`), `prefetchCount = 1` và Dead Letter Exchange (`DLX`/`DLQ`).

### 2.2. Thiết kế cơ sở dữ liệu (5 bảng)

Trong `LibraryDbContext.cs`, cơ sở dữ liệu gồm **5 bảng**: `Books`, `Users`, `Reservations`, `OutboxMessages` và `AuditLogs`. Hệ thống không cần tạo thêm bảng `ProcessedMessages` riêng cho Idempotent Consumer vì mỗi thông điệp đặt mượn gắn 1-1 với một bản ghi `Reservation`; điều kiện nguyên tử `WHERE Id = @id AND Status = Pending` ngay trên bảng `Reservations` đã đảm bảo mỗi phiếu chỉ được duyệt đúng một lần.

```mermaid
erDiagram
    BOOKS ||--o{ RESERVATIONS : "duoc dat muon"
    USERS ||--o{ RESERVATIONS : "gui yeu cau"

    BOOKS {
        uuid Id PK
        varchar Title
        varchar Author
        varchar ISBN
        varchar Description
        int TotalCopies "CHECK khong am"
        int AvailableCopies "CHECK 0..TotalCopies"
        timestamptz CreatedAt
    }

    USERS {
        uuid Id PK
        varchar FullName
        varchar Email "UNIQUE (Email khac rong)"
        varchar PhoneNumber
        timestamptz CreatedAt
    }

    RESERVATIONS {
        uuid Id PK
        uuid BookId FK
        uuid UserId FK
        int Status
        varchar ReasonMessage
        varchar CorrelationId
        varchar IdempotencyKey "UNIQUE (NOT NULL)"
        bool PublishedToQueue
        timestamptz CreatedAt
        timestamptz ProcessedAt
        timestamptz HoldExpiresAtUtc
        timestamptz BorrowedAt
        timestamptz DueAtUtc
        timestamptz ReturnedAt
        int RenewalCount "CHECK khong am"
    }

    OUTBOX_MESSAGES {
        uuid Id PK
        uuid AggregateId
        varchar EventType
        text Payload
        varchar CorrelationId
        timestamptz CreatedAtUtc
        timestamptz ProcessedAtUtc
        int RetryCount
        varchar LastError
    }

    AUDIT_LOGS {
        uuid Id PK
        uuid ReservationId
        varchar CorrelationId
        varchar ServiceName
        varchar EventType
        varchar Message
        timestamptz CreatedAt
    }
```

Các chỉ mục quan trọng đã cấu hình trong `OnModelCreating`:
- `Books`: `IX_Books_ISBN` và 3 ràng buộc `CHECK` bảo vệ bất biến tồn kho ở tầng CSDL.
- `Users`: chỉ mục duy nhất có điều kiện trên `Email` (`"Email" <> ''`).
- `Reservations`: `IX_Reservations_UserId_Status`, `IX_Reservations_Status_CreatedAt`, `IX_Reservations_Status_HoldExpiresAtUtc`, `IX_Reservations_Status_DueAtUtc`, ràng buộc `CHECK ("RenewalCount" >= 0)` và chỉ mục duy nhất có điều kiện trên `IdempotencyKey`.
- `OutboxMessages`: chỉ mục kép `(ProcessedAtUtc, CreatedAtUtc)` giúp truy vấn nhanh các tin chưa gửi, cùng chỉ mục `AggregateId`.
- `AuditLogs`: chỉ mục trên `CreatedAt`, `CorrelationId` và `ReservationId`.

### 2.3. Máy trạng thái vòng đời phiếu đặt mượn

```mermaid
stateDiagram-v2
    direction LR
    [*] --> Pending : POST /reservations
    Pending --> Reserved : Worker duyet (-1 ban, han giu 48h)
    Pending --> Rejected : Het sach / Ban doc huy (0)
    Reserved --> Borrowed : Thu thu giao sach (han tra 14 ngay)
    Reserved --> Rejected : Huy phieu / Qua han giu 48h (+1 ban)
    Borrowed --> Returned : Thu thu nhan tra sach (+1 ban)
    Rejected --> [*]
    Returned --> [*]
```

Mọi chuyển đổi không hợp lệ (ví dụ chuyển trực tiếp `Pending -> Borrowed`, `Rejected -> Borrowed`, hay trả lại phiếu đã `Returned`) đều bị từ chối ở `ReservationService` và trả về mã `400 Bad Request` kèm thông báo tiếng Việt rõ ràng.

### 2.4. Đặc tả giao diện API (30 endpoints)

Hệ thống cài đặt đủ **5 endpoint tối thiểu** của Đề tài 20 (`GET /books`, `GET /books/{id}`, `POST /reservations`, `GET /reservations/{id}`, `GET /users/{userId}/reservations`) cùng **25 endpoint mở rộng** phục vụ đầy đủ nghiệp vụ quầy thư viện, xác thực, giám sát, xuất file CSV và kiểm thử phân tán:
- **Quản lý sách và bạn đọc:** `POST /books` *(Thủ thư)*, `PUT /books/{id}` *(Thủ thư)*, `GET /users`, `POST /users` *(Thủ thư)*.
- **Điều phối phiếu mượn:** `GET /reservations` *(Thủ thư)*, `GET /reservations/overdue` *(Thủ thư)*, `PUT /reservations/{id}/status` *(Thủ thư)*, `POST /reservations/{id}/renew` *(Thủ thư)*, `POST /reservations/{id}/cancel`.
- **Xác thực Thủ thư:** `POST /auth/login` (Rate Limit), `GET /auth/me`, `POST /auth/logout` *(Thủ thư)*.
- **Quan sát, thời gian thực và báo cáo:** `GET /dashboard/snapshot`, `GET /health` (`200`/`503`), `GET /queues`, `GET /stats`, `GET /metrics`, `GET /metrics/summary`, `GET /events/stream` (SSE), `GET /audit-logs` *(Thủ thư)*, `GET /reservations/export.csv` *(Thủ thư)*, `GET /audit-logs/export.csv` *(Thủ thư)*.
- **Kiểm thử chẩn đoán *(Thủ thư)*:** `POST /diagnostics/republish/{reservationId}`, `POST /diagnostics/poison-message`, `POST /diagnostics/replay-dlq`.

Các endpoint danh sách (`GET /books`, `GET /reservations`, `GET /audit-logs`) hỗ trợ thêm phân trang tùy chọn (`?page=&pageSize=`) và trả về header `X-Total-Count`, đồng thời vẫn giữ nguyên phản hồi dạng mảng JSON khi không truyền `page` để tương thích tuyệt đối với đề bài.

---

## Chương 3. Cài đặt các cơ chế phân tán và đảm bảo độ tin cậy

### 3.1. Khóa tồn kho nguyên tử và chống tranh chấp đồng thời

Điểm cốt lõi của Đề tài 20 là đảm bảo không xảy ra *overbooking* và không bị rò rỉ số bản sách khi nhiều thao tác xảy ra cùng lúc (nhiều Worker, bạn đọc hủy đơn đúng lúc Worker duyệt, hoặc thủ thư bấm trả sách hai lần).

Trong `src/Library.Infrastructure/ReservationService.cs` và `BookInventoryService.cs`, tất cả thao tác biến đổi kho đều thực thi trong giao dịch CSDL tường minh kết hợp câu lệnh SQL có điều kiện nguyên tử (`ExecuteUpdateAsync`) và tuân thủ **thứ tự khóa thống nhất `Reservations -> Books`** để tránh deadlock:
- **Duyệt phiếu (`ProcessReservationAsync`):** trước tiên kiểm tra và trừ kho bằng điều kiện `WHERE Id = bookId AND AvailableCopies > 0`; tiếp đó cập nhật phiếu với điều kiện `WHERE Id = reservationId AND Status = Pending`. Nếu phiếu đã bị hủy hoặc đã được xử lý trước đó (số dòng ảnh hưởng = `0`), giao dịch lập tức `Rollback`, đảm bảo không bao giờ mất bản sách.
- **Trả sách và hủy phiếu (`UpdateStatusAsync`, `CancelReservationAsync`):** chuyển trạng thái có điều kiện (`WHERE Status = Borrowed` hoặc `WHERE Status = Reserved`) trước, chỉ khi đúng `1` dòng được cập nhật mới cộng `+1` vào `AvailableCopies` (giới hạn `AvailableCopies < TotalCopies`).
- **Điều chỉnh tổng số bản (`BookInventoryService.UpdateBookAsync`):** tính độ lệch `delta = newTotal - oldTotal` và cập nhật nguyên tử với điều kiện `AvailableCopies + delta >= 0`, trả `409 Conflict` nếu giảm tổng số bản nhỏ hơn số sách đang có người giữ/mượn.
- **Thử lại xung đột tạm thời (`ConcurrencyExecutionHelper.cs`):** tự động retry tối đa 3 lần khi gặp mã lỗi serialization/deadlock của PostgreSQL (`40001`, `40P01`) hoặc khóa bận của SQLite (`SQLITE_BUSY` / `SQLITE_LOCKED`).

### 3.2. Transactional Outbox và Publisher Confirms

Để loại bỏ rủi ro mất tin nhắn khi RabbitMQ tạm gián đoạn ngay sau khi API ghi đơn vào DB, `ReservationEndpoints.cs` lưu `Reservation`, `OutboxMessage` và `AuditLog` trong **cùng một giao dịch CSDL**. Sau khi commit thành công, API mới gọi `RabbitMqPublisher.PublishAsync`:
- `src/Library.Infrastructure/RabbitMqPublisher.cs` sử dụng `System.Threading.Lock` (.NET 10) đồng bộ truy cập kênh AMQP, bật **Publisher Confirms** (`_channel.ConfirmSelect()` và `_channel.WaitForConfirmsOrDie(...)`) kèm thời gian chờ kết nối ngắn để không làm treo API khi Broker dừng.
- Nếu RabbitMQ xác nhận đã lưu tin, API cập nhật `OutboxMessage.ProcessedAtUtc` và `Reservation.PublishedToQueue = true`.
- Nếu RabbitMQ mất kết nối, API vẫn trả `202 Accepted` (kèm `queued: false`), còn bản ghi trong `OutboxMessages` được giữ nguyên để `Library.Worker` phát bù tự động.

### 3.3. Worker đa vòng lặp, Retry lùi mũ, DLQ và thu hồi phiếu quá hạn

`src/Library.Worker/Worker.cs` tách hoạt động thành ba vòng chạy độc lập và không chặn khởi động nếu RabbitMQ đang tắt:
1. **Vòng tiêu thụ AMQP (`RunConsumerLoopAsync`):** dùng `AsyncEventingBasicConsumer` với `BasicQos(prefetchCount: 1)` và đồng bộ mọi lệnh trên `IModel` bằng một `Lock` duy nhất. Khi gặp ngoại lệ tạm thời, Worker đọc header `x-retry-count`, chờ lùi mũ `1s -> 2s -> 4s` (tối đa 3 lần) rồi phát lại; nếu quá 3 lần hoặc gặp JSON hỏng định dạng thì gọi `BasicReject(requeue: false)` để RabbitMQ đẩy sang `library.reservations.dlq`. Khi tắt tiến trình (`OperationCanceledException`), Worker gọi `BasicNack(requeue: true)` để không làm rơi thông điệp đang dở dang.
2. **Vòng Outbox Relay & dự phòng (`RunRecoveryLoopAsync`):** khi RabbitMQ đang kết nối, định kỳ lấy các `OutboxMessage` chưa xử lý (tối đa 5 lần thử với lùi mũ) để phát lên RabbitMQ; khi RabbitMQ ngoại tuyến (ví dụ chạy chế độ SQLite cục bộ), Worker duyệt trực tiếp các phiếu `Pending` qua `ReservationService` và đóng bản ghi Outbox tương ứng.
3. **Vòng thu hồi phiếu quá hạn giữ (`RunHoldExpiryLoopAsync`):** định kỳ gọi `ReservationService.ExpireStaleHoldsAsync` để tự động chuyển các phiếu `Reserved` quá 48 giờ chưa đến nhận sang `Rejected`, hoàn `+1` bản khả dụng và ghi sự kiện `HoldExpired`.

Ngoài ra, endpoint `POST /diagnostics/replay-dlq` gọi `RabbitMqPublisher.ReplayDeadLetterQueueAsync` cho phép thủ thư rút tối đa `100` bản tin từ `library.reservations.dlq`, đặt lại `x-retry-count = 0` và phát lại về `library.exchange`.

### 3.4. Chống gửi trùng API (`Idempotency-Key`) và Idempotent Consumer

Hệ thống bảo vệ tính lũy đẳng ở cả hai tầng:
- **Tầng HTTP API:** `POST /reservations` đọc và chuẩn hóa header `Idempotency-Key` (tối đa 64 ký tự `[A-Za-z0-9._:-]`). Nhờ chỉ mục duy nhất trên `Reservations.IdempotencyKey` (kèm xử lý tranh chấp nếu hai request cùng key tới song song), yêu cầu gửi trùng trả về `200 OK`, header `Idempotency-Replayed: true` và nguyên mã phiếu cũ.
- **Tầng RabbitMQ Consumer:** khi cùng một thông điệp được giao lại (*at-least-once delivery*), `ReservationService.ProcessReservationAsync` thấy `Status != Pending` sẽ bỏ qua an toàn, ghi `AuditLog` loại `IdempotentSkipped` và trả `BasicAck`.

### 3.5. Truy vết Correlation ID, SSE, Metrics, Bảo mật và Xuất CSV

- **Correlation ID & Structured Logging:** `CorrelationIdMiddleware.cs` chuẩn hóa `X-Correlation-ID` (tối đa 64 ký tự an toàn), đính vào response, mở `ILogger.BeginScope` (đã bật `Console:IncludeScopes = true`) và truyền xuyên suốt vào `Reservations`, `OutboxMessages`, thuộc tính `IBasicProperties.CorrelationId` của RabbitMQ và `AuditLogs`.
- **Cập nhật trực tiếp bằng Server-Sent Events (SSE):** `LibraryEventBus.cs` cấp một `Channel<LibraryRealtimeEvent>` có giới hạn (`DropOldest`) cho từng kết nối để tránh rò rỉ bộ nhớ nếu client chậm; `AuditChangeWatcherService.cs` chỉ truy vấn phát hiện thay đổi từ Worker khi có ít nhất một client SSE đang mở. Phía `Library.WebClient`, `ApiProxyService.ForwardSseAsync` dùng `HttpClient` riêng có `Timeout.InfiniteTimeSpan` và tắt response buffering để chuyển tiếp từng chunk sự kiện.
- **Health Check, Prometheus Metrics & Grafana:** `DatabaseHealthCheck` và `RabbitMqHealthCheck` tích hợp vào `GET /health` (trả `200` khi cả hai ổn định, `503` kèm JSON chi tiết khi một thành phần gián đoạn). `LibraryMetrics.cs` sử dụng `System.Diagnostics.Metrics.Meter("Library.DistributedSystem")` và ring buffer 512 mẫu để xuất `GET /metrics` (định dạng Prometheus 0.0.4, bổ sung gauge runtime `working_set`/`gc_heap`/`threads` và counter `library_http_responses_total` theo `status_class` `2xx`–`5xx`) và `GET /metrics/summary` (`averageLatencyMs`, `p95LatencyMs`, `workingSetMb`, `responsesByStatusClass`, `totalRequests`, `idempotencyReplays`...). Hệ thống cấu hình sẵn profile tùy chọn `monitoring` (`Prometheus` + `Grafana` kèm dashboard 10 biểu đồ tại `monitoring/`).
- **Bảo mật, Thu hồi phiên & Rate Limiting:** `StaffTokenService.cs` ký và kiểm tra Bearer Token HMAC-SHA256 kèm mã định danh phiên `jti` duy nhất bằng `CryptographicOperations.FixedTimeEquals`, đồng thời duy trì kho thu hồi an toàn đa luồng (tự dọn mục hết hạn) cho `POST /auth/logout`; `RequireLibrarianEndpointFilter.cs` cưỡng chế xác thực (`401 Unauthorized`) trên toàn bộ **14 API quản trị và chẩn đoán** (`POST/PUT /books`, `POST /users`, `GET /reservations`, `GET /reservations/overdue`, `PUT /reservations/{id}/status`, `POST /reservations/{id}/renew`, `POST /auth/logout`, `GET /audit-logs`, 2 API xuất CSV, 3 API `/diagnostics/*`) trong khi vẫn giữ công khai 5 API tối thiểu và luồng đặt/hủy phiếu của bạn đọc; `ObservabilityAndSecurityMiddleware.cs` chèn `X-Response-Time-Ms` và các header bảo mật (`X-Content-Type-Options: nosniff`, `X-Frame-Options: DENY`, `Referrer-Policy`, `Permissions-Policy`); ASP.NET Core Rate Limiter giới hạn `POST /auth/login` (15 req/phút/IP) và `POST /reservations` (120 req/phút/IP), trả `429 Too Many Requests` kèm `Retry-After`.
- **Xuất Excel CSV an toàn (`CsvExportHelper.cs`):** gắn UTF-8 BOM (`\uFEFF`) để Microsoft Excel hiển thị đúng dấu tiếng Việt, thoát ký tự theo RFC 4180 và thêm tiền tố `'` trước các ô bắt đầu bằng `=`, `+`, `-`, `@` để chống lỗi CSV Formula Injection.

---

## Chương 4. Triển khai, cấu hình môi trường và đóng gói

### 4.1. Đóng gói Docker và phòng tránh nhiễu build trên Windows

Bốn dịch vụ .NET đều có `Dockerfile` đa tầng dùng image chính thức của Microsoft (`mcr.microsoft.com/dotnet/sdk:10.0`, `aspnet:10.0`, `runtime:10.0`) với `WORKDIR /src` thống nhất và `--no-restore /p:UseAppHost=false`. Tệp `.dockerignore` ở thư mục gốc loại trừ `**/bin/`, `**/obj/`, `.git/`, `.localdata/`, `*.db*` giúp build context chỉ còn ~110–165 KB và ngăn tuyệt đối việc thư mục `obj/` trên Windows ghi đè kết quả restore trong container Linux.

### 4.2. Điều phối bằng `docker-compose.yml`

Tệp `docker-compose.yml` đặt tên project `name: library-reservation-v2`, **không gán cứng `container_name`** để tránh xung đột với các stack Docker khác trên cùng máy tính cá nhân và cho phép chạy nhiều bản sao Worker. Toàn bộ cổng host được tham số hóa qua biến môi trường (`WEB_PORT`, `API_PORT`, `POSTGRES_PORT`, `RABBITMQ_AMQP_PORT`, `RABBITMQ_UI_PORT`, cùng `PROMETHEUS_PORT` và `GRAFANA_PORT` cho profile tùy chọn `monitoring`), cấu hình volume bền vững cho PostgreSQL (`postgres_data`), RabbitMQ (`rabbitmq_data`), Prometheus (`prometheus_data`) và Grafana (`grafana_data`), giới hạn bộ nhớ (`mem_limit`) và xoay vòng log JSON (`max-size: 10m`, `max-file: 3`).

### 4.3. Hỗ trợ vận hành trên Windows và tích hợp liên tục (CI)

- **`start-windows.bat`:** chuyển thư mục bằng `pushd "%~dp0"` (an toàn với đường dẫn tiếng Việt có dấu cách), tự dò cổng TCP đang bận để chuyển sang cổng trống, build tuần tự từng service (tránh lỗi Buildx gRPC header với đường dẫn non-ASCII trên Windows), chờ `/health` của API và WebClient sẵn sàng rồi mới mở trình duyệt.
- **`run-console-windows.bat`:** kiểm tra đúng `.NET 10 SDK` (`10.*`); nếu máy chưa cài SDK thì kiểm tra `library-api` đang chạy và mở container `console-client` với `--no-deps`.
- **`stop-windows.bat`:** dừng stack an toàn và kiểm tra mã thoát rõ ràng.
- **`start-windows-local.bat`:** chạy trực tiếp 3 tiến trình `Library.API`, `Library.Worker`, `Library.WebClient` bằng `.NET 10 SDK` cùng cơ sở dữ liệu SQLite WAL tại `.localdata\library.db` mà không cần Docker Desktop.
- **GitHub Actions (`.github/workflows/ci.yml`):** tự động chạy trên mỗi `push`/`pull_request` tới nhánh `main` để kiểm tra `dotnet restore`, `dotnet build --configuration Release /warnaserror`, `dotnet test` và `docker compose config --quiet`.

---

## Chương 5. Kiểm thử, kết quả thực nghiệm và đánh giá

### 5.1. Kết quả kiểm thử tự động (57/57 test đạt)

Toàn bộ giải pháp biên dịch với cờ `--configuration Release /warnaserror` đạt **0 lỗi, 0 cảnh báo** trên cả 7 project. Bộ kiểm thử tự động `tests/Library.Tests/` đạt **57/57 pass**:

| Tệp kiểm thử | Số test | Nội dung kiểm chứng chính | Kết quả |
| :--- | :---: | :--- | :---: |
| `ReservationProcessingTests.cs` | 11 | Duyệt giữ chỗ, từ chối hết sách, Idempotent Consumer, các chuyển đổi trạng thái hợp lệ/không hợp lệ, hủy đơn hoàn kho, ghi nhận AuditLog | 11/11 Đạt |
| `SqliteConcurrencyTests.cs` | 7 | Bắn đồng thời 10 luồng (`Task.WhenAll`) tranh chấp 1 bản sách (duyệt đúng 1, từ chối 9, kho = 0); hủy song song với Worker duyệt; trả sách/hủy phiếu 2 lần song song; điều chỉnh tổng số bản; `ExpireStaleHoldsAsync`; seed đồng thời | 7/7 Đạt |
| `LibraryApiIntegrationTests.cs` | 7 | 5 API tối thiểu công khai không cần token, cưỡng chế `401` trên nhóm API Thủ thư & xác thực Bearer Token, tạo phiếu khi RabbitMQ tắt, `/health` (`200`/`503`), kiểm tra dữ liệu đầu vào & lọc `X-Correlation-ID`, `503` trên `/diagnostics/replay-dlq` khi MQ tắt | 7/7 Đạt |
| `DistributedFeaturesTests.cs` | 13 | `Idempotency-Key` replay (`202 -> 200`), lưu & dọn `OutboxMessage`, `/dashboard/snapshot` + nén Gzip (không nén SSE), RabbitMQ cooldown fast-fail, `/metrics` loại trừ infra/health `503`, xuất CSV (`401`/`200`, UTF-8 BOM, chống formula injection), Rate Limiting theo `X-Forwarded-For` (`429`), SSE `/events/stream`, `GET /` → Swagger/JSON, `/favicon.ico` `204`, JSON lỗi trả `400` ProblemDetails | 13/13 Đạt |
| `WorkerHelpersTests.cs` | 3 | Đọc `x-retry-count` nhiều kiểu dữ liệu, giới hạn độ dài `AuditLog.Message`, chuẩn hóa `CorrelationId` | 3/3 Đạt |
| `AuthSecurityTests.cs` | 7 | 4 unit test `StaffTokenServiceTests` (`jti` duy nhất, thu hồi độc lập từng token, từ chối token giả/hết hạn/thiếu `jti`, tự động dọn mục thu hồi hết hạn) và 3 integration test `AuthSecurityTests` (`POST /auth/logout` thu hồi ngay, trả `401` khi tái sử dụng trên `/auth/me` & API Thủ thư, ghi `AuditLog`, không ảnh hưởng phiên khác) | 7/7 Đạt |
| `LoanLifecycleTests.cs` | 6 | Gia hạn mượn nguyên tử `POST /reservations/{id}/renew` (tối đa 2 lần, body rỗng mặc định 7 ngày, chặn trạng thái không hợp lệ/quá hạn, tranh chấp 6 luồng đồng thời không vượt quá giới hạn), `GET /reservations/overdue` (`?expiringWithinHours`), nâng cấp an toàn schema SQLite cũ thiếu cột `RenewalCount` | 6/6 Đạt |
| `ObservabilityTests.cs` | 3 | Bộ đếm HTTP theo `status_class` (`2xx`–`5xx`), gauge runtime (`working_set`, `gc_heap`, `threads`) trên `/metrics` & `/metrics/summary` (giữ tương thích overload cũ), kiểm tra tồn tại & cú pháp cấu hình `monitoring/` (Prometheus & Grafana dashboard) | 3/3 Đạt |

### 5.2. Kết quả thực nghiệm trên môi trường Docker Windows

Hệ thống được chạy thực nghiệm trên Windows Docker Desktop (mạng `library_network`, tự động chuyển cổng RabbitMQ sang `5673`/`15673` khi cổng mặc định bị stack khác chiếm dụng):
- **Luồng đặt mượn chuẩn & SSE:** gửi `POST /api/reservations` trả `202 Accepted`; Worker tiêu thụ từ RabbitMQ duyệt sang `Reserved` (kèm `holdExpiresAtUtc` +48h), giảm `AvailableCopies` từ `1 -> 0` và giao diện Web cập nhật tức thì qua `GET /api/events/stream`. Sau khi đăng nhập thủ thư (`thuthu`/`123456`), chuyển `Borrowed` (gắn `dueAtUtc` +14 ngày) và `Returned` hoàn lại `AvailableCopies = 1`.
- **Chống gửi trùng & tranh chấp:** hai yêu cầu liên tiếp cùng `Idempotency-Key` trả `202` và `200` (`Idempotency-Replayed: true`) với cùng một mã phiếu; bắn đồng thời 5 yêu cầu vào sách 1 bản chỉ duyệt đúng 1 phiếu.
- **Chịu lỗi và phục hồi:** khi khởi động lại `rabbitmq`, `Library.API` và `Library.Worker` tự kết nối lại thành công; khi gửi gói tin JSON lỗi qua `/diagnostics/poison-message`, số bản tin trong `library.reservations.dlq` tăng lên `1` và `/diagnostics/replay-dlq` phát lại thành công (`replayedCount = 1, remaining = 0`).
- **Xuất báo cáo & Console CLI:** cả hai endpoint `/reservations/export.csv` và `/audit-logs/export.csv` đều chặn `401` khi chưa đăng nhập và trả file có UTF-8 BOM (`EF BB BF`) kèm `Content-Disposition` khi có Bearer Token; Console Client chạy sạch và thoát êm khi gặp EOF.

### 5.3. Đánh giá, hạn chế hiện tại và hướng phát triển

**Điểm đạt được:** hệ thống hoàn thành đầy đủ yêu cầu của Đề tài 20 và `HUONG-DAN-CHUNG.md`, giải quyết tốt bài toán đồng thời tồn kho, chịu lỗi khi broker/worker gián đoạn, tách biệt cấu hình và đóng gói sẵn sàng trình diễn trực tiếp trên Windows.

**Hạn chế hiện tại (nhận định trung thực):**
1. **RabbitMQ và PostgreSQL đang chạy đơn node:** trong phạm vi đồ án, hạ tầng mới cấu hình một container PostgreSQL và một container RabbitMQ, chưa thiết lập RabbitMQ Cluster / Quorum Queues hay PostgreSQL Replication để chịu lỗi mức máy chủ vật lý.
2. **Kênh SSE `LibraryEventBus` lưu danh sách kết nối trong bộ nhớ của tiến trình `Library.API`:** nếu triển khai nhiều bản sao `Library.API` phía sau load balancer, sự kiện phát trực tiếp trong RAM của instance này sẽ chưa tức thì tới client đang nối vào instance khác (dù `AuditChangeWatcherService` vẫn đồng bộ được sau khoảng 2 giây từ CSDL).
3. **Quản lý tài khoản thủ thư còn đơn giản:** dù hệ thống đã bổ sung cơ chế thu hồi token tức thì theo `jti` qua `POST /auth/logout`, danh sách thu hồi hiện lưu trong bộ nhớ tiến trình `Library.API` (chưa đồng bộ phân tán giữa nhiều bản sao API) và mới cấu hình tĩnh một tài khoản quản trị trong `StaffAuth`, chưa có bảng quản lý nhiều thủ thư, phân quyền chi tiết theo vai trò hay *refresh token*.
4. **Chưa có dịch vụ gửi thông báo bên ngoài:** hệ thống mới đánh dấu cờ quá hạn (`isOverdue`), cung cấp báo cáo quá hạn & sắp hết hạn giữ (`GET /reservations/overdue`) và tự thu hồi giữ chỗ trong CSDL, chưa tích hợp gửi email/SMS nhắc hạn cho bạn đọc.

**Hướng phát triển tiếp theo:**
- Kết nối Redis Pub/Sub làm backplane cho `LibraryEventBus` (SSE), Distributed Rate Limiting và kho thu hồi token (`jti`) dùng chung khi mở rộng nhiều bản sao `Library.API`.
- Nâng cấp RabbitMQ sang cụm 3 node với Quorum Queues và tích hợp Alertmanager / cảnh báo tự động trên nền stack **Prometheus + Grafana** đã dựng sẵn (profile `monitoring`).
- Bổ sung quản lý tài khoản đa vai trò (Bạn đọc / Thủ thư / Quản trị viên) trong cơ sở dữ liệu với băm mật khẩu (Argon2/BCrypt), *refresh token* và bổ sung Notification Worker gửi email nhắc hạn trả sách.
