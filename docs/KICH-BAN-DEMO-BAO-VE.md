# Kịch bản Demo Bảo vệ & Bộ Câu hỏi Vấn đáp (Đề tài 20)

Tài liệu hướng dẫn quy trình trình bày trực tiếp trước hội đồng trong **5–7 phút** và tổng hợp **12 câu hỏi vấn đáp** giảng viên thường hỏi khi chấm bài tập lớn **Phát triển ứng dụng phân tán — Đề tài 20**.

---

## Phần 1. Kịch bản Demo trực tiếp (5–7 phút)

### Chuẩn bị trước giờ vào phòng thi (2 phút)
1. Bật **Docker Desktop** trước khi gọi lên trình bày.
2. Chạy `start-windows.bat` (script tự kiểm tra cổng trống, build nếu cần, chờ `/health` ổn định và tự mở `http://localhost:8088`).
3. Mở sẵn 3 tab trình duyệt:
   - Tab 1: Giao diện Web `http://localhost:8088`
   - Tab 2: Swagger UI `http://localhost:5005/swagger`
   - Tab 3: RabbitMQ Management `http://localhost:15672` (`guest` / `guest`, vào sẵn mục **Queues and Streams**)
4. Mở sẵn một cửa sổ PowerShell ở thư mục gốc dự án để gõ lệnh demo tắt/bật container và xem log.

---

### Phút 0:00 – 1:15 | Cổng Bạn đọc công khai & Luồng đặt mượn bất đồng bộ (SSE)
1. Trên **Tab 1 (`http://localhost:8088`)**: hệ thống mở mặc định tại **Cổng Bạn đọc / Danh mục sách** (không cần đăng nhập). Chỉ rõ thanh điều hướng tách 2 khu vực: **Cổng Bạn đọc** (mở công khai) và **Quản trị Thủ thư** (6 mục có biểu tượng khóa). Các nút thao tác quầy (`+ Thêm đầu sách`, `3×`, `Nhận sách`/`Trả sách`) được ẩn gọn với bạn đọc.
2. Chỉ **thanh chọn bạn đọc** (`Đang đặt mượn cho: [Nguyễn Văn An ▼]`) và bấm **Đặt mượn** ở một đầu sách còn bản (ví dụ *Clean Architecture*).
3. Quan sát ngay **thanh theo dõi luồng đặt mượn 4 bước** mở tự động phía trên danh mục sách: `1. Gửi Library API (Pending)` → `2. Đưa vào RabbitMQ` → `3. Worker kiểm tra kho` → `4. Kết quả (Reserved / Rejected)`, kèm mã `Correlation ID` (nhấp để sao chép), thời gian xử lý và nút **Xem chi tiết phiếu**. Đồng thời cột phải (`GET /users/{id}/reservations`) tự chuyển từ **Pending** sang **Reserved** (kèm **Hạn giữ sách +48 giờ**) mà **không cần tải lại trang** nhờ kênh SSE.
4. Bấm **Xem sách của bạn đọc này** hoặc mở **Tra cứu phiếu** để minh họa trực tiếp đủ 5 API tối thiểu Đề tài 20 hoạt động công khai cho bạn đọc.

### Phút 1:15 – 2:30 | Khóa Quản trị Thủ thư, Trang `/login` riêng & Vòng đời Giao/Trả sách
1. Bấm vào một mục đang khóa trong nhóm **Quản trị Thủ thư** (ví dụ **Tổng quan hệ thống** hoặc **Quản lý phiếu mượn**): giao diện hiển thị **màn hình khóa Quản trị Thủ thư** (không phát sinh lỗi `401` thừa trên console). Bấm **Đăng nhập Thủ thư (`thuthu`)** để chuyển sang trang đăng nhập riêng `http://localhost:8088/login?next=manage` (hoặc truy cập trực tiếp `/login`), nhập `thuthu` / `123456`.
2. Sau khi xác thực Bearer Token thành công, trình duyệt tự chuyển về đúng mục vừa chọn (`/?view=manage`) và mở khóa toàn bộ 6 mục quản trị.
3. Trên **Tổng quan hệ thống**: chỉ 4 thẻ KPI, **Sơ đồ luồng xử lý phân tán cập nhật trực tiếp**, huy hiệu xanh **SSE trực tiếp**, trạng thái PostgreSQL và RabbitMQ. Mở nhanh **Tab 3 (RabbitMQ UI)** (`library.reservations.queue` có 1 consumer là `Library.Worker`, và `library.reservations.dlq`) và **Tab 2 (Swagger UI)** (giới thiệu 5 API tối thiểu công khai cùng 11 API quản trị yêu cầu nút **Authorize**).
4. Vào **Quản lý phiếu mượn**: bấm **Giao sách** -> trạng thái chuyển `Borrowed` (gắn **Hạn trả +14 ngày**). Bấm **Nhận trả** -> trạng thái chuyển `Returned`, số bản khả dụng tăng trở lại. Nhấp mã phiếu để mở **ngăn chi tiết** -> chỉ rõ 4 mốc thời gian, `Correlation ID`, `Idempotency-Key` và nhật ký xuyên suốt từ `Library.API` sang `Library.Worker`.

### Phút 2:30 – 4:00 | Chống Overbooking & Chặn gửi trùng (`Idempotency-Key`)
1. Vào mục **Kiểm thử kịch bản**.
2. Bấm **Kịch bản 2 — Gửi trùng cùng khóa (2 lần)**: chỉ ngay bảng đối chiếu — lần 1 trả `HTTP 202`, lần 2 trả `HTTP 200` kèm header `Idempotency-Replayed: true` và **cùng một mã phiếu** (không tạo đơn trùng trong CSDL).
3. Bấm **Kịch bản 1 — Gửi song song 5 yêu cầu** (vào cuốn *Building Microservices* chỉ còn 1 bản): mở mục **Phiếu đặt mượn** chứng minh Worker duyệt đúng **1 phiếu `Reserved`** và từ chối **4 phiếu `Rejected`** (*Hết sách khả dụng*), tồn kho dừng ở `0/1`, không bao giờ âm.

### Phút 4:00 – 5:30 | Chịu lỗi thực tế (tắt Worker / RabbitMQ & Dead Letter Queue)
1. Trong PowerShell, chạy lệnh tắt Worker:
   ```powershell
   docker compose stop reservation-worker
   ```
2. Quay lại Web đặt thêm 1 cuốn sách: API vẫn trả `202 Accepted` không lỗi; mở **RabbitMQ UI** thấy `library.reservations.queue` có **1 Ready message** đang nằm an toàn.
3. Khởi động lại Worker:
   ```powershell
   docker compose start reservation-worker
   ```
   Quan sát sau vài giây RabbitMQ về `0 Ready` và trên Web phiếu tự chuyển `Reserved` qua SSE.
4. Quay lại **Kiểm thử kịch bản**, bấm **Kịch bản 4 (Giả lập lỗi vào DLQ)** -> thấy bộ đếm DLQ tăng lên `1` -> bấm **Kịch bản 5 (Phát lại DLQ)** để đưa bản tin từ DLQ về hàng đợi chính.

### Phút 5:30 – 6:30 | Quan sát, xuất Excel CSV và Console Client
- Vào **Hàng đợi & Outbox** bấm **Tải `/metrics`** cho thấy bộ đếm Prometheus.
- Vào **Quản lý phiếu mượn** bấm **Xuất Excel (.csv)** để tải file CSV (UTF-8 BOM mở đúng tiếng Việt); sau đó bấm **Thoát** ở góc phải trên để thấy giao diện tự khóa lại khu quản trị và quay về **Cổng Bạn đọc**.
- Chạy nhanh `run-console-windows.bat`, chỉ rõ các mục có nhãn `[Thủ thư]` (`3`, `7`, `11` yêu cầu đăng nhập ở Mục `10`), chọn mục `12` (Thống kê hiệu năng & Outbox) và mục `1` (Danh mục sách) rồi `0` để thoát.

---

## Phần 2. 12 Câu hỏi Vấn đáp thường gặp & Gợi ý trả lời

### 1. Vì sao không xử lý trừ số lượng sách ngay trong `POST /reservations` mà phải đẩy qua RabbitMQ và Worker?
- **Trả lời:** Nếu trừ kho đồng bộ trong HTTP API, khi lượng người đặt tăng đột biến vào cùng một cuốn sách, các giao dịch sẽ xếp hàng chờ khóa dòng trên PostgreSQL, làm tăng độ trễ và có thể cạn connection pool ảnh hưởng luôn việc đọc danh mục sách. Tách qua RabbitMQ giúp API phản hồi ngay `202 Accepted` (load leveling), còn Worker xử lý tuần tự với `prefetchCount = 1`, đồng thời vẫn giữ an toàn yêu cầu ngay cả khi Worker tạm dừng.
- **Minh chứng code:** `src/Library.API/Endpoints/ReservationEndpoints.cs` (`POST /reservations`), `src/Library.Worker/Worker.cs`.

### 2. Nếu 10 sinh viên đặt cùng lúc cuốn sách chỉ còn 1 bản, hệ thống chống âm kho (Overbooking) bằng cách nào?
- **Trả lời:** Bảo vệ theo 3 lớp: (1) Worker đặt `prefetchCount = 1`; (2) trong `ReservationService.ProcessReservationAsync`, việc trừ kho dùng câu lệnh SQL cập nhật có điều kiện nguyên tử `ExecuteUpdateAsync` (`WHERE Id = bookId AND AvailableCopies > 0`) cùng khóa phiếu `WHERE Status = Pending` bên trong một giao dịch tường minh, tự động retry tối đa 3 lần nếu PostgreSQL báo `40001`/`40P01` hoặc SQLite báo `SQLITE_BUSY`; (3) tầng CSDL có ràng buộc `CHECK ("AvailableCopies" >= 0 AND "AvailableCopies" <= "TotalCopies")`.
- **Minh chứng code:** `src/Library.Infrastructure/ReservationService.cs` (`ProcessReservationAsync`), `src/Library.Infrastructure/ConcurrencyExecutionHelper.cs`, `src/Library.Infrastructure/LibraryDbContext.cs`, `tests/Library.Tests/SqliteConcurrencyTests.cs`.

### 3. Điều gì xảy ra nếu bạn đọc hủy đơn đúng lúc Worker đang duyệt đơn `Pending` đó? Có bị rò rỉ tồn kho không?
- **Trả lời:** Không. Cả `ProcessReservationAsync` và `CancelReservationAsync` đều chạy trong giao dịch, tuân thủ thứ tự khóa thống nhất (`Reservations -> Books`) và kiểm tra số dòng ảnh hưởng của điều kiện `WHERE Status = Pending`. Nếu bạn đọc hủy trước (chuyển sang `Rejected`), bước cập nhật phiếu của Worker trả `0` dòng ảnh hưởng và giao dịch của Worker sẽ `Rollback` hoàn toàn thao tác trừ kho. Kịch bản này đã có test tự động chạy song song 10 vòng kiểm chứng.
- **Minh chứng code:** `src/Library.Infrastructure/ReservationService.cs` (`CancelReservationAsync`), `tests/Library.Tests/SqliteConcurrencyTests.cs` (`CancelVsProcess_ConcurrentRaceOnPendingReservation_NeverLeaksInventory`).

### 4. Nếu `Library.API` đã lưu phiếu vào PostgreSQL nhưng ngay lúc đó RabbitMQ bị sập thì đơn có bị treo mãi ở `Pending` không?
- **Trả lời:** Không. Hệ thống áp dụng mẫu **Transactional Outbox**: `POST /reservations` lưu đồng thời `Reservation`, `OutboxMessage` và `AuditLog` trong **một giao dịch CSDL duy nhất**, sau đó mới phát lên RabbitMQ có bật **Publisher Confirms**. Nếu RabbitMQ lỗi, API vẫn trả `202 Accepted` (`queued: false`) và giữ nguyên bản ghi `OutboxMessage` chưa xử lý. Vòng `RunRecoveryLoopAsync` của Worker sẽ tự động phát bù lên RabbitMQ khi Broker bật lại (hoặc tự xử lý trực tiếp qua DB nếu chạy chế độ không có Broker).
- **Minh chứng code:** `src/Library.Domain/OutboxMessage.cs`, `src/Library.API/Endpoints/ReservationEndpoints.cs`, `src/Library.Worker/Worker.cs` (`DispatchOutboxMessagesAsync`).

### 5. Hệ thống xử lý thế nào nếu người dùng bấm đúp nút Đặt mượn hoặc client retry do rớt mạng?
- **Trả lời:** Qua cơ chế **Idempotency-Key** trên `POST /reservations`. Client gửi kèm header `Idempotency-Key` (được lưu vào cột `Reservations.IdempotencyKey` có chỉ mục duy nhất trong CSDL). Khi request thứ hai mang cùng khóa tới, API phát hiện bản ghi cũ (hoặc bắt lỗi trùng khóa nếu hai request tới đồng thời) và trả về `200 OK` kèm header `Idempotency-Replayed: true` với nguyên mã phiếu đã tạo, không ghi trùng và không phát lại tin nhắn.
- **Minh chứng code:** `src/Library.API/Endpoints/ReservationEndpoints.cs` (`BuildIdempotentReplayResult`), `tests/Library.Tests/DistributedFeaturesTests.cs`.

### 6. Nếu RabbitMQ giao lặp cùng một tin nhắn 2 lần (At-least-once delivery), tồn kho có bị trừ 2 lần không?
- **Trả lời:** Không, nhờ **Idempotent Consumer**. Trước khi trừ kho và ngay trong câu lệnh `ExecuteUpdateAsync`, `ReservationService.ProcessReservationAsync` kiểm tra `reservation.Status != ReservationStatus.Pending`. Nếu phiếu đã chuyển sang `Reserved` hoặc `Rejected`, Worker bỏ qua an toàn, ghi log sự kiện `IdempotentSkipped` và gửi `BasicAck` để xóa tin nhắn lặp khỏi hàng đợi.
- **Minh chứng code:** `src/Library.Infrastructure/ReservationService.cs`, `src/Library.API/Endpoints/SystemEndpoints.cs` (`POST /diagnostics/republish/{reservationId}`).

### 7. Cơ chế Retry và Dead Letter Queue (DLQ) hoạt động ra sao? Làm sao xử lý tin đã rơi vào DLQ?
- **Trả lời:** Hàng đợi chính `library.reservations.queue` được gắn tham số `x-dead-letter-exchange: library.exchange.dlx` và `x-dead-letter-routing-key: reservation.deadletter` trỏ tới `library.reservations.dlq`. Khi xử lý gặp lỗi tạm thời, Worker tăng header `x-retry-count` và phát lại sau `1s`, `2s`, `4s` (tối đa 3 lần). Nếu vượt quá 3 lần hoặc gặp JSON hỏng, Worker gọi `BasicReject(requeue: false)` để đẩy vào DLQ. Khi muốn khôi phục, thủ thư gọi `POST /diagnostics/replay-dlq` để rút tin từ DLQ, đặt lại `x-retry-count = 0` và phát lại về `library.exchange`.
- **Minh chứng code:** `src/Library.Infrastructure/Messaging/RabbitMqTopology.cs`, `src/Library.Worker/Worker.cs` (`HandleRetryOrDeadLetterAsync`), `src/Library.Infrastructure/RabbitMqPublisher.cs` (`ReplayDeadLetterQueueAsync`).

### 8. Tại sao cần dùng `Lock` khi gọi `RabbitMQ.Client` ở cả API và Worker?
- **Trả lời:** Trong `RabbitMQ.Client` 6.x, đối tượng `IModel` (channel) không an toàn khi nhiều luồng gọi đồng thời (`BasicPublish`, `BasicAck`, `BasicReject`). Nếu nhiều HTTP request cùng gọi `BasicPublish` song song trên một singleton channel, frame AMQP sẽ bị hỏng và ngắt kết nối. Vì vậy cả `RabbitMqPublisher` và `Worker` đều đồng bộ hóa truy cập kênh bằng `System.Threading.Lock` của .NET 10.
- **Minh chứng code:** `src/Library.Infrastructure/RabbitMqPublisher.cs`, `src/Library.Worker/Worker.cs`.

### 9. Bạn đọc đặt giữ sách nhưng không đến nhận thì sách có bị giữ mãi không?
- **Trả lời:** Không. Khi Worker duyệt `Pending -> Reserved`, hệ thống tự gán `HoldExpiresAtUtc = now + 48 giờ` (cấu hình được qua `Worker:HoldExpiryHours`). Định kỳ Worker chạy `RunHoldExpiryLoopAsync` gọi `ReservationService.ExpireStaleHoldsAsync` để tự động chuyển các phiếu giữ quá hạn về `Rejected`, hoàn `+1` bản khả dụng và ghi nhật ký `HoldExpired`.
- **Minh chứng code:** `src/Library.Infrastructure/Options/WorkerOptions.cs`, `src/Library.Infrastructure/ReservationService.cs` (`ExpireStaleHoldsAsync`), `src/Library.Worker/Worker.cs`.

### 10. Giao diện Web cập nhật trạng thái từ `Pending` sang `Reserved` tức thì bằng cách nào? Tại sao dùng SSE thay vì polling liên tục?
- **Trả lời:** Hệ thống dùng **Server-Sent Events (`GET /events/stream`)** một chiều từ server tới trình duyệt. Vì luồng thông báo trạng thái phiếu chỉ cần server đẩy về client (không cần giao tiếp hai chiều như chat), SSE nhẹ hơn WebSocket, chạy trên HTTP chuẩn, trình duyệt tự động kết nối lại qua `EventSource`. Khi `Library.Worker` cập nhật DB xong, `AuditChangeWatcherService` đẩy sự kiện vào `LibraryEventBus` (`Channel<T>` giới hạn `DropOldest`), đi qua proxy không đệm `ApiProxyService.ForwardSseAsync` tới trình duyệt.
- **Minh chứng code:** `src/Library.API/Realtime/LibraryEventBus.cs`, `src/Library.API/Realtime/AuditChangeWatcherService.cs`, `src/Library.WebClient/Proxy/ApiProxyService.cs` (`ForwardSseAsync`).

### 11. `Correlation ID` được truyền xuyên suốt hệ thống như thế nào để truy vết lỗi?
- **Trả lời:** Client tạo hoặc truyền header `X-Correlation-ID`. `CorrelationIdMiddleware` chuẩn hóa độ dài và ký tự an toàn, trả lại trong response header, mở `ILogger.BeginScope` (có bật `IncludeScopes: true`), lưu vào bảng `Reservations`, `OutboxMessages`, `AuditLogs` và gán vào `IBasicProperties.CorrelationId` khi gửi sang RabbitMQ. Khi `Library.Worker` nhận tin, nó lấy lại `ea.BasicProperties.CorrelationId` để mở log scope và ghi tiếp `AuditLogs`, giúp lọc toàn bộ hành trình của một yêu cầu chỉ bằng một mã duy nhất.
- **Minh chứng code:** `src/Library.API/Middleware/CorrelationIdMiddleware.cs`, `src/Library.Infrastructure/RabbitMqPublisher.cs`, `src/Library.Worker/Worker.cs`.

### 12. Nếu hệ thống phải mở rộng lên nhiều instance `Library.API` và `Library.Worker` trong thực tế, chỗ nào chạy tốt ngay và chỗ nào cần nâng cấp?
- **Trả lời:** `Library.Worker` có thể chạy nhiều bản sao ngay lập tức (`docker compose up --scale reservation-worker=3`) vì không gán cứng `container_name`, dùng `prefetchCount = 1` và mọi cập nhật tồn kho đều là Atomic Conditional SQL trên PostgreSQL. Tuy nhiên, nếu mở rộng nhiều instance `Library.API` sau load balancer, hai thành phần đang lưu trong RAM (`LibraryEventBus` cho SSE và ASP.NET Core Rate Limiter mặc định) cần được chuyển sang dùng chung qua Redis (Redis Pub/Sub và Distributed Rate Limiting), đồng thời RabbitMQ nên nâng lên cụm nhiều node dùng Quorum Queues.
