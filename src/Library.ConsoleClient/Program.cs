using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Library.ConsoleClient.Models;

Console.OutputEncoding = Encoding.UTF8;
Console.InputEncoding = Encoding.UTF8;

var useColor = string.IsNullOrEmpty(Environment.GetEnvironmentVariable("NO_COLOR"))
               && !Console.IsOutputRedirected;

var rawBaseUrl = ResolveBaseUrl(args);
if (!Uri.TryCreate(rawBaseUrl, UriKind.Absolute, out var baseUri) ||
    (baseUri.Scheme != Uri.UriSchemeHttp && baseUri.Scheme != Uri.UriSchemeHttps))
{
    WriteError($"Địa chỉ Library API không hợp lệ: '{rawBaseUrl}'. Vui lòng truyền URI HTTP/HTTPS hợp lệ qua --url <url> hoặc biến môi trường API_BASE_URL.");
    return 1;
}

var jsonOptions = new JsonSerializerOptions(JsonSerializerDefaults.Web);
using var httpClient = new HttpClient
{
    BaseAddress = baseUri,
    Timeout = TimeSpan.FromSeconds(15)
};

string? staffToken = null;
string? staffUser = null;
string? readerToken = null;
Guid? activeUserId = null;
string? activeUserName = null;
string? activeUserEmail = null;

PrintBanner(baseUri.ToString());

while (true)
{
    Console.WriteLine();
    PrintMenuHeader(staffToken, staffUser, activeUserId, activeUserName, activeUserEmail);
    Console.WriteLine("  1. Tra cứu danh sách sách & lọc theo từ khóa / còn bản     (GET /books)");
    Console.WriteLine("  2. Xem chi tiết sách & thống kê giữ/mượn                   (GET /books/{id})");
    Console.WriteLine("  3. Xem danh sách bạn đọc / Đăng ký thẻ mới [Thủ thư]       (GET, POST /users)");
    Console.WriteLine("  4. Gửi yêu cầu đặt mượn bất đồng bộ + Idempotency-Key      (POST /reservations)");
    Console.WriteLine("  5. Tra cứu phiếu, Hạn giữ/trả, Trace ID & Audit Trail      (GET /reservations/{id})");
    Console.WriteLine("  6. Tra cứu sách đang đặt/mượn hoặc lịch sử bạn đọc         (GET /users/{id}/reservations)");
    Console.WriteLine("  7. Giao/Trả sách [Thủ thư] hoặc Hủy đơn đặt mượn           (PUT /status, POST /cancel)");
    Console.WriteLine("  8. Kiểm tra Health Check, Hàng đợi RabbitMQ & Thống kê     (GET /health, /queues, /stats)");
    Console.WriteLine("  9. Mô phỏng Đặt mượn Đồng thời — Chống Overbooking         (Burst Concurrency Test)");
    Console.WriteLine(" 10. Đăng nhập / Đăng xuất Thủ thư                           (POST /auth/login, /auth/logout)");
    Console.WriteLine(" 11. Phát lại gói tin từ Dead Letter Queue [Thủ thư]         (POST /diagnostics/replay-dlq)");
    Console.WriteLine(" 12. Thống kê hiệu năng (P95) & trạng thái Outbox            (GET /metrics/summary, /queues)");
    Console.WriteLine(" 13. Kiểm thử chống gửi trùng (Idempotency-Key, gửi 2 lần)   (POST /reservations)");
    Console.WriteLine(" 14. Gia hạn phiếu đang mượn (+7 ngày) [Thủ thư]             (POST /reservations/{id}/renew)");
    Console.WriteLine(" 15. Báo cáo phiếu quá hạn & sắp hết hạn giữ [Thủ thư]       (GET /reservations/overdue)");
    Console.WriteLine(" 16. Đăng nhập Bạn đọc (email/mật khẩu) & Đăng xuất          (POST /auth/reader/login, /register, /logout)");
    Console.WriteLine("  0. Thoát");
    Console.Write("Chọn thao tác [0-16]: ");

    var rawChoice = Console.ReadLine();
    if (rawChoice is null)
    {
        Console.WriteLine("\nĐã đóng luồng nhập (EOF). Thoát Console Client.");
        break;
    }

    var choice = rawChoice.Trim();
    if (choice == "0") break;

    try
    {
        switch (choice)
        {
            case "1": await ListBooksAsync(); break;
            case "2": await GetBookDetailAsync(); break;
            case "3": await ManageUsersAsync(); break;
            case "4": await CreateReservationAsync(); break;
            case "5": await LookupReservationAsync(); break;
            case "6": await ListUserReservationsAsync(); break;
            case "7": await UpdateOrCancelReservationAsync(); break;
            case "8": await CheckHealthAndStatsAsync(); break;
            case "9": await RunBurstConcurrencyTestAsync(); break;
            case "10": await ManageStaffAuthAsync(); break;
            case "11": await ReplayDeadLetterQueueAsync(); break;
            case "12": await ShowMetricsAndOutboxAsync(); break;
            case "13": await RunIdempotencyReplayDemoAsync(); break;
            case "14": await RenewReservationAsync(); break;
            case "15": await ShowOverdueReportAsync(); break;
            case "16": await ManageReaderAuthAsync(); break;
            default:
                Console.WriteLine("Lựa chọn không hợp lệ, vui lòng nhập từ 0 đến 16.");
                break;
        }
    }
    catch (HttpRequestException)
    {
        WriteError($"Không thể kết nối tới Library API tại {baseUri}. Vui lòng kiểm tra dịch vụ API / Docker đã khởi chạy chưa.");
    }
    catch (TaskCanceledException)
    {
        WriteError($"Yêu cầu tới Library API ({baseUri}) quá thời gian phản hồi (timeout).");
    }
    catch (Exception ex)
    {
        WriteError($"Lỗi thực thi: {ex.Message}");
    }
}

return 0;

string? ReadPrompt(string label)
{
    Console.Write(label);
    return Console.ReadLine()?.Trim();
}

string NewCorrelationId() => $"cli-{Guid.NewGuid():N}"[..16];

string NewIdempotencyKey(string prefix = "cli-idem") => $"{prefix}-{Guid.NewGuid():N}"[..24];

bool TryPromptUserId(out Guid userId)
{
    userId = Guid.Empty;
    var defaultId = activeUserId ?? Guid.Parse("11111111-1111-1111-1111-111111111111");
    var prompt = activeUserId.HasValue
        ? $"Nhập User ID (GUID, Enter = bạn đọc đang đăng nhập {activeUserName ?? "Bạn đọc"} [{activeUserId.Value.ToString()[..8]}...]): "
        : "Nhập User ID (GUID, Enter = 11111111-...): ";

    var userInput = ReadPrompt(prompt);
    if (userInput is null)
    {
        return false;
    }

    if (string.IsNullOrWhiteSpace(userInput))
    {
        userId = defaultId;
        return true;
    }

    if (!Guid.TryParse(userInput, out userId))
    {
        Console.WriteLine("User ID không hợp lệ!");
        return false;
    }

    return true;
}

HttpRequestMessage CreateRequest(
    HttpMethod method,
    string path,
    object? jsonBody = null,
    bool includeAuth = false,
    string? idempotencyKey = null,
    string? bearerToken = null)
{
    var req = new HttpRequestMessage(method, path);
    req.Headers.TryAddWithoutValidation("X-Correlation-ID", NewCorrelationId());

    if (!string.IsNullOrWhiteSpace(idempotencyKey))
    {
        req.Headers.TryAddWithoutValidation("Idempotency-Key", idempotencyKey);
    }

    var tokenToUse = !string.IsNullOrEmpty(bearerToken)
        ? bearerToken
        : includeAuth
            ? staffToken
            : null;

    if (!string.IsNullOrEmpty(tokenToUse))
    {
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", tokenToUse);
    }

    if (jsonBody is not null)
    {
        req.Content = JsonContent.Create(jsonBody, options: jsonOptions);
    }

    return req;
}

async Task<string> ReadErrorMessageAsync(HttpResponseMessage response, string fallback)
{
    var raw = await response.Content.ReadAsStringAsync();
    if (string.IsNullOrWhiteSpace(raw))
    {
        return $"{fallback} (HTTP {(int)response.StatusCode})";
    }

    try
    {
        using var doc = JsonDocument.Parse(raw);
        if (doc.RootElement.ValueKind == JsonValueKind.Object)
        {
            if (doc.RootElement.TryGetProperty("message", out var msg) && !string.IsNullOrWhiteSpace(msg.GetString()))
                return msg.GetString()!;
            if (doc.RootElement.TryGetProperty("detail", out var detail) && !string.IsNullOrWhiteSpace(detail.GetString()))
                return detail.GetString()!;
            if (doc.RootElement.TryGetProperty("title", out var title) && !string.IsNullOrWhiteSpace(title.GetString()))
                return title.GetString()!;
        }
    }
    catch (JsonException)
    {
        // Fall through
    }

    return raw.Length <= 300 ? raw : $"{raw[..297]}...";
}

async Task<bool> HandleRateLimitOrUnauthorizedAsync(HttpResponseMessage response, bool allowReaderHint = false)
{
    if (response.StatusCode == HttpStatusCode.Unauthorized)
    {
        var fallback = allowReaderHint
            ? "Thao tác này yêu cầu đăng nhập Thủ thư hoặc Bạn đọc."
            : "Chức năng quản trị yêu cầu đăng nhập Thủ thư.";
        var msg = await ReadErrorMessageAsync(response, fallback);
        WriteError($"[401 UNAUTHORIZED] {msg}");
        if (allowReaderHint)
        {
            Console.WriteLine("Gợi ý: Chọn Mục 10 để đăng nhập Thủ thư (mặc định: thuthu / 123456) hoặc Mục 16 để đăng nhập Bạn đọc bằng email/mật khẩu.");
        }
        else
        {
            Console.WriteLine("Gợi ý: Chức năng quản trị yêu cầu đăng nhập Thủ thư — chọn Mục 10 (mặc định: thuthu / 123456).");
        }
        return true;
    }

    if (response.StatusCode == HttpStatusCode.TooManyRequests)
    {
        var retryAfter = response.Headers.TryGetValues("Retry-After", out var vals)
            ? vals.FirstOrDefault()
            : null;
        var msg = await ReadErrorMessageAsync(response, "Bạn đang gửi yêu cầu quá nhanh (Rate Limit 429).");
        var waitHint = string.IsNullOrWhiteSpace(retryAfter) ? "" : $" Vui lòng thử lại sau {retryAfter} giây.";
        WriteWarn($"[429 RATE LIMITED] {msg}{waitHint}");
        return true;
    }

    return false;
}

async Task ListBooksAsync()
{
    var search = ReadPrompt("Từ khóa tìm kiếm (Enter để bỏ qua): ");
    if (search is null) return;
    var onlyAvailInput = ReadPrompt("Chỉ hiện sách còn bản khả dụng? [y/N]: ");
    if (onlyAvailInput is null) return;
    var onlyAvail = string.Equals(onlyAvailInput, "y", StringComparison.OrdinalIgnoreCase);

    List<string> qs = [];
    if (!string.IsNullOrWhiteSpace(search)) qs.Add($"search={Uri.EscapeDataString(search)}");
    if (onlyAvail) qs.Add("availableOnly=true");
    var url = qs.Count == 0 ? "/books" : $"/books?{string.Join('&', qs)}";

    using var req = CreateRequest(HttpMethod.Get, url);
    using var res = await httpClient.SendAsync(req);
    if (!res.IsSuccessStatusCode)
    {
        WriteError(await ReadErrorMessageAsync(res, "Không tải được danh sách sách"));
        return;
    }

    var books = await res.Content.ReadFromJsonAsync<List<BookDto>>(jsonOptions) ?? [];
    if (books.Count == 0)
    {
        Console.WriteLine("Không có đầu sách nào khớp điều kiện.");
        return;
    }

    PrintBoxTable(
        "DANH MỤC SÁCH THƯ VIỆN",
        [("Book ID", 36), ("Tiêu đề", 36), ("Tác giả", 22), ("Khả dụng", 10)],
        books.Select(b => new[]
        {
            b.Id.ToString(),
            Truncate(b.Title, 36),
            Truncate(b.Author, 22),
            $"{b.AvailableCopies}/{b.TotalCopies}"
        }).ToList());
}

async Task GetBookDetailAsync()
{
    var rawId = ReadPrompt("Nhập Book ID (GUID): ");
    if (rawId is null) return;
    if (!Guid.TryParse(rawId, out var id))
    {
        Console.WriteLine("GUID không hợp lệ!");
        return;
    }

    using var req = CreateRequest(HttpMethod.Get, $"/books/{id}");
    using var response = await httpClient.SendAsync(req);
    if (!response.IsSuccessStatusCode)
    {
        WriteError(await ReadErrorMessageAsync(response, $"Không tìm thấy sách ({response.StatusCode})"));
        return;
    }

    var book = await response.Content.ReadFromJsonAsync<BookDetailDto>(jsonOptions);
    if (book is null) return;

    PrintKeyValueBox("CHI TIẾT ĐẦU SÁCH", [
        ("Book ID", book.Id.ToString()),
        ("Tiêu đề", book.Title),
        ("Tác giả", book.Author),
        ("ISBN", book.ISBN ?? "—"),
        ("Tồn kho", $"{book.AvailableCopies}/{book.TotalCopies} quyển khả dụng"),
        ("Đang xử lý", $"{book.ReservedCount} Reserved | {book.BorrowedCount} Borrowed | {book.PendingCount} Pending"),
        ("Mô tả", book.Description ?? "—")
    ]);
}

async Task ManageUsersAsync()
{
    using var listReq = CreateRequest(HttpMethod.Get, "/users", includeAuth: true);
    using var listRes = await httpClient.SendAsync(listReq);
    if (listRes.StatusCode == HttpStatusCode.Unauthorized)
    {
        var msg = await ReadErrorMessageAsync(listRes, "Danh sách bạn đọc yêu cầu quyền Thủ thư.");
        WriteError($"[401 UNAUTHORIZED] {msg}");
        Console.WriteLine("Gợi ý:");
        Console.WriteLine("  - Chọn Mục 10 để đăng nhập Thủ thư (mặc định: thuthu / 123456) nếu bạn cần xem danh sách toàn bộ bạn đọc.");
        Console.WriteLine("  - Hoặc chọn Mục 16 để đăng nhập Bạn đọc bằng email/mật khẩu của chính bạn.");
        return;
    }

    if (await HandleRateLimitOrUnauthorizedAsync(listRes)) return;

    if (!listRes.IsSuccessStatusCode)
    {
        WriteError(await ReadErrorMessageAsync(listRes, "Không lấy được danh sách bạn đọc"));
        return;
    }

    var users = await listRes.Content.ReadFromJsonAsync<List<UserDto>>(jsonOptions) ?? [];
    PrintBoxTable(
        "DANH SÁCH ĐỘC GIẢ",
        [("User ID", 36), ("Họ và tên", 24), ("Email", 30), ("Điện thoại", 14)],
        users.Select(u => new[]
        {
            u.Id.ToString(),
            Truncate(u.FullName, 24),
            Truncate(u.Email, 30),
            Truncate(u.PhoneNumber, 14)
        }).ToList());

    var confirm = ReadPrompt("\nBạn có muốn đăng ký thêm độc giả mới không? [y/N]: ");
    if (confirm is null || !string.Equals(confirm, "y", StringComparison.OrdinalIgnoreCase)) return;

    var name = ReadPrompt("Họ và tên: ");
    if (name is null) return;
    var email = ReadPrompt("Email: ");
    if (email is null) return;
    var phone = ReadPrompt("Số điện thoại: ");
    if (phone is null) return;

    using var createReq = CreateRequest(
        HttpMethod.Post,
        "/users",
        new { FullName = name, Email = email, PhoneNumber = phone },
        includeAuth: true);
    using var res = await httpClient.SendAsync(createReq);

    if (await HandleRateLimitOrUnauthorizedAsync(res)) return;

    if (res.IsSuccessStatusCode)
    {
        var created = await res.Content.ReadFromJsonAsync<UserDto>(jsonOptions);
        WriteSuccess($"[THÀNH CÔNG] Đã đăng ký độc giả '{created?.FullName}' (ID: {created?.Id}).");
    }
    else
    {
        WriteError(await ReadErrorMessageAsync(res, "Đăng ký bạn đọc thất bại"));
    }
}

async Task CreateReservationAsync()
{
    if (!TryPromptUserId(out var userId)) return;

    var bookInput = ReadPrompt("Nhập Book ID (GUID): ");
    if (bookInput is null) return;
    if (!Guid.TryParse(bookInput, out var bookId))
    {
        Console.WriteLine("Book ID không hợp lệ!");
        return;
    }

    var customKey = ReadPrompt("Nhập Idempotency-Key tùy chọn (Enter để tự sinh): ");
    if (customKey is null) return;
    var idemKey = string.IsNullOrWhiteSpace(customKey) ? NewIdempotencyKey() : customKey;

    using var req = CreateRequest(
        HttpMethod.Post,
        "/reservations",
        new { BookId = bookId, UserId = userId },
        idempotencyKey: idemKey,
        bearerToken: readerToken ?? staffToken);
    using var res = await httpClient.SendAsync(req);

    if (await HandleRateLimitOrUnauthorizedAsync(res, allowReaderHint: true)) return;

    if (res.IsSuccessStatusCode)
    {
        var accepted = await res.Content.ReadFromJsonAsync<AcceptedReservationDto>(jsonOptions);
        var replayed = res.Headers.TryGetValues("Idempotency-Replayed", out var repVals)
            && string.Equals(repVals.FirstOrDefault(), "true", StringComparison.OrdinalIgnoreCase);

        WriteSuccess($"\n[HTTP {(int)res.StatusCode}{(replayed ? " — IDEMPOTENCY REPLAYED" : " — ACCEPTED")}] Mã phiếu: {accepted?.Id}");
        Console.WriteLine($"  Trạng thái:       {accepted?.Status}");
        Console.WriteLine($"  CorrelationId:    {accepted?.CorrelationId ?? "—"}");
        Console.WriteLine($"  Idempotency-Key:  {accepted?.IdempotencyKey ?? idemKey}");
        Console.WriteLine($"  Đã đẩy RabbitMQ:  {(accepted?.Queued == true ? "Có (Confirmed)" : "Outbox chờ Worker")}");
        if (!string.IsNullOrWhiteSpace(accepted?.Message))
        {
            Console.WriteLine($"  Thông báo:        {accepted.Message}");
        }
    }
    else
    {
        WriteError(await ReadErrorMessageAsync(res, "Không gửi được yêu cầu đặt mượn"));
    }
}

async Task LookupReservationAsync()
{
    var idInput = ReadPrompt("Nhập Reservation ID (GUID): ");
    if (idInput is null) return;
    if (!Guid.TryParse(idInput, out var resId))
    {
        Console.WriteLine("GUID không hợp lệ!");
        return;
    }

    using var req = CreateRequest(HttpMethod.Get, $"/reservations/{resId}", bearerToken: readerToken ?? staffToken);
    using var res = await httpClient.SendAsync(req);
    if (await HandleRateLimitOrUnauthorizedAsync(res, allowReaderHint: true)) return;
    if (!res.IsSuccessStatusCode)
    {
        WriteError(await ReadErrorMessageAsync(res, $"Không tìm thấy đơn đặt mượn ({res.StatusCode})"));
        return;
    }

    var detail = await res.Content.ReadFromJsonAsync<ReservationDetailDto>(jsonOptions);
    if (detail is null) return;

    var overdueTag = detail.IsOverdue ? " [QUÁ HẠN]" : "";
    PrintKeyValueBox($"THÔNG TIN PHIẾU #{detail.Id.ToString()[..8]}", [
        ("Mã phiếu", detail.Id.ToString()),
        ("Trạng thái", $"{detail.Status}{overdueTag}"),
        ("Correlation ID", detail.CorrelationId ?? "—"),
        ("Idempotency-Key", detail.IdempotencyKey ?? "—"),
        ("Sách", $"{detail.BookTitle} ({detail.BookId})"),
        ("Độc giả", $"{detail.UserName} ({detail.UserId})"),
        ("Ghi chú", detail.ReasonMessage ?? "—"),
        ("Tạo lúc", FormatUtc(detail.CreatedAt)),
        ("Worker duyệt", FormatUtc(detail.ProcessedAt)),
        ("Hạn giữ sách", FormatUtc(detail.HoldExpiresAtUtc)),
        ("Nhận sách", FormatUtc(detail.BorrowedAt)),
        ("Hạn trả sách", FormatUtc(detail.DueAtUtc)),
        ("Số lần gia hạn", $"{detail.RenewalCount}/2"),
        ("Trả sách", FormatUtc(detail.ReturnedAt))
    ]);

    if (detail.AuditTrail is { Count: > 0 })
    {
        Console.WriteLine("\n--- NHẬT KÝ KIỂM TOÁN XUYÊN DỊCH VỤ (AUDIT TRAIL) ---");
        foreach (var entry in detail.AuditTrail)
        {
            Console.WriteLine($"  [{entry.CreatedAt:HH:mm:ss} UTC] [{entry.ServiceName,-14}] {entry.EventType,-22} {entry.Message}");
        }
    }
}

async Task ListUserReservationsAsync()
{
    if (!TryPromptUserId(out var userId)) return;

    var activeInput = ReadPrompt("Chỉ xem các sách ĐANG ĐẶT / ĐANG MƯỢN (activeOnly)? [y/N]: ");
    if (activeInput is null) return;
    var activeOnly = string.Equals(activeInput, "y", StringComparison.OrdinalIgnoreCase);

    var url = activeOnly ? $"/users/{userId}/reservations?activeOnly=true" : $"/users/{userId}/reservations";
    using var req = CreateRequest(HttpMethod.Get, url, bearerToken: readerToken ?? staffToken);
    using var res = await httpClient.SendAsync(req);
    if (await HandleRateLimitOrUnauthorizedAsync(res, allowReaderHint: true)) return;
    if (!res.IsSuccessStatusCode)
    {
        WriteError(await ReadErrorMessageAsync(res, $"Không lấy được danh sách ({res.StatusCode})"));
        return;
    }

    var list = await res.Content.ReadFromJsonAsync<List<ReservationDetailDto>>(jsonOptions) ?? [];
    if (list.Count == 0)
    {
        Console.WriteLine("Không có đơn đặt mượn nào.");
        return;
    }

    PrintBoxTable(
        $"PHIẾU CỦA ĐỘC GIẢ ({list.Count} ĐƠN)",
        [("Mã phiếu", 10), ("Trạng thái", 11), ("Nhan đề sách", 32), ("Hạn giữ / Hạn trả", 21), ("Trace", 14)],
        list.Select(r =>
        {
            var deadline = r.IsOverdue
                ? $"QUÁ HẠN {r.DueAtUtc:dd/MM HH:mm}"
                : r.DueAtUtc.HasValue
                    ? $"Trả {r.DueAtUtc:dd/MM HH:mm} UTC"
                    : r.HoldExpiresAtUtc.HasValue && r.Status == "Reserved"
                        ? $"Giữ {r.HoldExpiresAtUtc:dd/MM HH:mm} UTC"
                        : "—";
            return new[]
            {
                r.Id.ToString()[..8],
                r.IsOverdue ? "OVERDUE" : r.Status,
                Truncate(r.BookTitle, 32),
                Truncate(deadline, 21),
                Truncate(r.CorrelationId ?? "—", 14)
            };
        }).ToList());
}

async Task UpdateOrCancelReservationAsync()
{
    var idInput = ReadPrompt("Nhập Reservation ID (GUID): ");
    if (idInput is null) return;
    if (!Guid.TryParse(idInput, out var resId))
    {
        Console.WriteLine("GUID không hợp lệ!");
        return;
    }

    Console.WriteLine("Chọn thao tác:");
    Console.WriteLine("  1. Borrowed (Giao sách — yêu cầu đăng nhập Thủ thư)");
    Console.WriteLine("  2. Returned (Nhận trả sách — hoàn tồn kho, yêu cầu Thủ thư)");
    Console.WriteLine("  3. Cancel   (Hủy đơn đang Pending/Reserved)");
    var op = ReadPrompt("Chọn [1-3]: ");
    if (op is null) return;

    HttpRequestMessage req;
    var allowReaderHint = false;
    if (op is "1" or "2")
    {
        var statusName = op == "1" ? "Borrowed" : "Returned";
        req = CreateRequest(
            HttpMethod.Put,
            $"/reservations/{resId}/status",
            new { NewStatus = statusName },
            includeAuth: true);
    }
    else if (op == "3")
    {
        allowReaderHint = true;
        req = CreateRequest(
            HttpMethod.Post,
            $"/reservations/{resId}/cancel",
            new { Reason = "Hủy từ Console Client." },
            bearerToken: staffToken ?? readerToken);
    }
    else
    {
        Console.WriteLine("Lựa chọn không hợp lệ.");
        return;
    }

    using (req)
    using (var res = await httpClient.SendAsync(req))
    {
        if (await HandleRateLimitOrUnauthorizedAsync(res, allowReaderHint: allowReaderHint)) return;

        if (res.IsSuccessStatusCode)
        {
            var body = await res.Content.ReadAsStringAsync();
            try
            {
                using var doc = JsonDocument.Parse(body);
                var root = doc.RootElement;
                var status = root.TryGetProperty("status", out var sEl) ? sEl.GetString() : "OK";
                var reason = root.TryGetProperty("reasonMessage", out var rEl) ? rEl.GetString() : null;
                var avail = root.TryGetProperty("availableCopies", out var aEl) && aEl.ValueKind == JsonValueKind.Number
                    ? aEl.GetInt32().ToString()
                    : null;
                var availPart = avail is not null ? $" | Tồn kho khả dụng: {avail}" : "";
                WriteSuccess($"[THÀNH CÔNG] Trạng thái mới: {status}{availPart}");
                if (!string.IsNullOrWhiteSpace(reason))
                {
                    Console.WriteLine($"  Ghi chú: {reason}");
                }
            }
            catch (JsonException)
            {
                WriteSuccess($"[THÀNH CÔNG] {body}");
            }
        }
        else
        {
            WriteError(await ReadErrorMessageAsync(res, "Cập nhật phiếu thất bại"));
        }
    }
}

async Task CheckHealthAndStatsAsync()
{
    using var healthReq = CreateRequest(HttpMethod.Get, "/health");
    using var healthRes = await httpClient.SendAsync(healthReq);
    HealthResponseDto? health = null;
    try
    {
        health = await healthRes.Content.ReadFromJsonAsync<HealthResponseDto>(jsonOptions);
    }
    catch (JsonException)
    {
        health = null;
    }

    if (health is not null)
    {
        PrintKeyValueBox("HEALTH CHECK HẠ TẦNG", [
            ("Tổng thể", $"{health.Status} (HTTP {(int)healthRes.StatusCode})"),
            ("Cơ sở dữ liệu", $"{health.Database}{(string.IsNullOrWhiteSpace(health.DatabaseProvider) ? "" : $" ({health.DatabaseProvider})")}"),
            ("RabbitMQ Broker", health.RabbitMqStatus),
            ("Thời điểm", FormatUtc(health.ResolvedTimestamp))
        ]);
    }
    else
    {
        WriteError($"Không đọc được dữ liệu Health Check (HTTP {(int)healthRes.StatusCode}).");
    }

    using var queueReq = CreateRequest(HttpMethod.Get, "/queues");
    using var queueRes = await httpClient.SendAsync(queueReq);
    if (queueRes.IsSuccessStatusCode)
    {
        var q = await queueRes.Content.ReadFromJsonAsync<QueueMetricsResponseDto>(jsonOptions);
        if (q is not null)
        {
            PrintKeyValueBox("HÀNG ĐỢI RABBITMQ & OUTBOX", [
                ("Kết nối Broker", q.Connected ? "Đang kết nối" : "Gián đoạn (Fallback Sweep)"),
                ("Hàng đợi chính", $"{q.MainQueueName} ({q.MainQueueMessages} chờ, {q.MainQueueConsumers} Worker)"),
                ("Dead Letter Queue", $"{q.DeadLetterQueueName} ({q.DeadLetterMessages} lỗi, tối đa {q.MaxRetryCount} retry)"),
                ("Transactional Outbox", q.Outbox is not null
                    ? $"Pending={q.Outbox.Pending} | Failed={q.Outbox.Failed} | Processed24h={q.Outbox.ProcessedLast24h}"
                    : "—")
            ]);
        }
    }

    using var statsReq = CreateRequest(HttpMethod.Get, "/stats");
    using var statsRes = await httpClient.SendAsync(statsReq);
    if (!statsRes.IsSuccessStatusCode)
    {
        WriteError(await ReadErrorMessageAsync(statsRes, "Không lấy được số liệu thống kê"));
        return;
    }

    var stats = await statsRes.Content.ReadFromJsonAsync<StatsResponseDto>(jsonOptions);
    if (stats is not null)
    {
        PrintKeyValueBox("THỐNG KÊ TỔNG QUAN THƯ VIỆN", [
            ("Kho tài liệu", $"{stats.TotalBooks} đầu sách ({stats.AvailableCopies}/{stats.TotalCopies} khả dụng — {stats.InventoryUtilizationPercent:F1}% đang dùng)"),
            ("Độc giả", stats.TotalUsers.ToString()),
            ("Tổng phiếu / Tỷ lệ duyệt", $"{stats.TotalReservations} phiếu (Tỷ lệ duyệt: {stats.ApprovalRatePercent:F1}% | Quá hạn: {stats.OverdueLoans})"),
            ("Phân bổ trạng thái", $"Pending={stats.PendingReservations} | Reserved={stats.ReservedReservations} | Borrowed={stats.BorrowedReservations} | Returned={stats.ReturnedReservations} | Rejected={stats.RejectedReservations}")
        ]);
    }
}

async Task RunBurstConcurrencyTestAsync()
{
    if (!TryPromptUserId(out var userId)) return;

    var bInput = ReadPrompt("Nhập Book ID (GUID, Enter = sách 1 bản cccccccc-...): ");
    if (bInput is null) return;
    Guid bookId;
    if (string.IsNullOrWhiteSpace(bInput))
    {
        bookId = Guid.Parse("cccccccc-cccc-cccc-cccc-cccccccccccc");
    }
    else if (!Guid.TryParse(bInput, out bookId))
    {
        Console.WriteLine("Book ID không phải GUID hợp lệ!");
        return;
    }

    var nInput = ReadPrompt("Số lượng yêu cầu bắn song song [mặc định 5, tối đa 20]: ");
    if (nInput is null) return;
    var count = int.TryParse(nInput, out var parsedCount) && parsedCount > 0
        ? Math.Min(parsedCount, 20)
        : 5;

    Console.WriteLine($"\nĐang gửi đồng thời {count} yêu cầu POST /reservations lên API...");
    var tasks = Enumerable.Range(1, count).Select(async i =>
    {
        using var req = CreateRequest(
            HttpMethod.Post,
            "/reservations",
            new { BookId = bookId, UserId = userId },
            idempotencyKey: NewIdempotencyKey($"burst{i}"),
            bearerToken: readerToken ?? staffToken);
        using var r = await httpClient.SendAsync(req);
        if (!r.IsSuccessStatusCode)
        {
            var err = await ReadErrorMessageAsync(r, $"HTTP {(int)r.StatusCode}");
            return (Accepted: (AcceptedReservationDto?)null, Error: (string?)err);
        }

        var dto = await r.Content.ReadFromJsonAsync<AcceptedReservationDto>(jsonOptions);
        return (Accepted: dto, Error: (string?)null);
    });

    var responses = await Task.WhenAll(tasks);
    var accepted = responses
        .Where(x => x.Accepted is not null && x.Accepted.Id != Guid.Empty)
        .Select(x => x.Accepted!)
        .ToList();
    var failed = responses.Where(x => x.Error is not null).ToList();

    if (failed.Count > 0)
    {
        WriteError($"Có {failed.Count}/{count} yêu cầu bị từ chối tại API: {failed[0].Error}");
    }

    if (accepted.Count == 0) return;

    Console.WriteLine($"Đã xếp hàng {accepted.Count}/{count} yêu cầu (202 Accepted). Đang chờ Worker hoàn tất (tối đa 15s)...");

    Dictionary<Guid, ReservationDetailDto> latestDetails = [];
    var deadline = DateTime.UtcNow.AddSeconds(15);

    while (DateTime.UtcNow < deadline)
    {
        var pendingCount = 0;
        foreach (var item in accepted)
        {
            using var getReq = CreateRequest(HttpMethod.Get, $"/reservations/{item.Id}", bearerToken: readerToken ?? staffToken);
            using var getRes = await httpClient.SendAsync(getReq);
            if (!getRes.IsSuccessStatusCode) continue;

            var detail = await getRes.Content.ReadFromJsonAsync<ReservationDetailDto>(jsonOptions);
            if (detail is null) continue;

            latestDetails[item.Id] = detail;
            if (string.Equals(detail.Status, "Pending", StringComparison.OrdinalIgnoreCase))
            {
                pendingCount++;
            }
        }

        if (pendingCount == 0 && latestDetails.Count == accepted.Count) break;
        await Task.Delay(500);
    }

    int reserved = 0, rejected = 0, pending = 0;
    foreach (var item in accepted)
    {
        if (!latestDetails.TryGetValue(item.Id, out var detail))
        {
            pending++;
            continue;
        }

        if (detail.Status == "Reserved") reserved++;
        else if (detail.Status == "Rejected") rejected++;
        else pending++;

        Console.WriteLine($" - Đơn {detail.Id} | {detail.Status,-8} | {detail.ReasonMessage}");
    }

    using var bookReq = CreateRequest(HttpMethod.Get, $"/books/{bookId}");
    using var bookRes = await httpClient.SendAsync(bookReq);
    var bookAfter = bookRes.IsSuccessStatusCode
        ? await bookRes.Content.ReadFromJsonAsync<BookDetailDto>(jsonOptions)
        : null;

    WriteInfo($"\n[KẾT QUẢ CHỐNG OVERBOOKING] Duyệt giữ chỗ: {reserved} | Từ chối hết sách: {rejected} | Còn chờ: {pending}");
    if (bookAfter is not null)
    {
        WriteInfo($"[TỒN KHO SAU XỬ LÝ]         AvailableCopies = {bookAfter.AvailableCopies}/{bookAfter.TotalCopies} (Không bao giờ âm!)");
    }
}

async Task ManageStaffAuthAsync()
{
    if (!string.IsNullOrEmpty(staffToken))
    {
        var logout = ReadPrompt($"Đang đăng nhập với tài khoản '{staffUser}'. Bạn muốn đăng xuất? [y/N]: ");
        if (logout is null) return;
        if (string.Equals(logout, "y", StringComparison.OrdinalIgnoreCase))
        {
            string? serverMessage = null;
            try
            {
                using var logoutReq = CreateRequest(HttpMethod.Post, "/auth/logout", includeAuth: true);
                using var logoutRes = await httpClient.SendAsync(logoutReq);
                if (logoutRes.IsSuccessStatusCode)
                {
                    var logoutDto = await logoutRes.Content.ReadFromJsonAsync<StaffLogoutResponse>(jsonOptions);
                    serverMessage = logoutDto?.Message;
                }
            }
            catch (HttpRequestException)
            {
                // Vẫn xóa phiên cục bộ nếu API tạm gián đoạn.
            }
            catch (TaskCanceledException)
            {
                // Vẫn xóa phiên cục bộ nếu yêu cầu đăng xuất quá thời gian chờ.
            }
            catch (JsonException)
            {
                // Bỏ qua nếu phản hồi đăng xuất không có thân JSON chuẩn.
            }

            staffToken = null;
            staffUser = null;
            WriteSuccess(string.IsNullOrWhiteSpace(serverMessage)
                ? "Đã đăng xuất phiên Thủ thư."
                : $"[THÀNH CÔNG] {serverMessage}");
        }
        return;
    }

    var username = ReadPrompt("Tài khoản Thủ thư (Enter = thuthu): ");
    if (username is null) return;
    if (string.IsNullOrWhiteSpace(username)) username = "thuthu";

    Console.Write("Mật khẩu Thủ thư: ");
    var password = ReadSecretInput();
    if (password is null) return;

    using var req = CreateRequest(HttpMethod.Post, "/auth/login", new { Username = username, Password = password });
    using var res = await httpClient.SendAsync(req);

    if (res.StatusCode == HttpStatusCode.TooManyRequests)
    {
        await HandleRateLimitOrUnauthorizedAsync(res);
        return;
    }

    if (!res.IsSuccessStatusCode)
    {
        WriteError(await ReadErrorMessageAsync(res, "Đăng nhập Thủ thư thất bại"));
        return;
    }

    var login = await res.Content.ReadFromJsonAsync<StaffLoginResponse>(jsonOptions);
    if (login is null || string.IsNullOrWhiteSpace(login.Token))
    {
        WriteError("Phản hồi đăng nhập không chứa Bearer Token hợp lệ.");
        return;
    }

    staffToken = login.Token;
    staffUser = login.Username;
    WriteSuccess($"[THÀNH CÔNG] Đã đăng nhập quyền {login.DisplayName ?? login.Role ?? "Librarian"} ({login.Username}).");
}

async Task ManageReaderAuthAsync()
{
    if (!string.IsNullOrEmpty(readerToken) || activeUserId.HasValue)
    {
        var identity = string.IsNullOrWhiteSpace(activeUserEmail)
            ? $"{activeUserName ?? "Bạn đọc"} ({activeUserId})"
            : $"{activeUserName ?? "Bạn đọc"} <{activeUserEmail}>";
        var logout = ReadPrompt($"Đang đăng nhập Bạn đọc '{identity}'. Bạn muốn đăng xuất? [y/N]: ");
        if (logout is null) return;
        if (string.Equals(logout, "y", StringComparison.OrdinalIgnoreCase))
        {
            string? serverMessage = null;
            if (!string.IsNullOrEmpty(readerToken))
            {
                try
                {
                    using var logoutReq = CreateRequest(HttpMethod.Post, "/auth/reader/logout", bearerToken: readerToken);
                    using var logoutRes = await httpClient.SendAsync(logoutReq);
                    if (logoutRes.IsSuccessStatusCode)
                    {
                        var logoutDto = await logoutRes.Content.ReadFromJsonAsync<ReaderLogoutResponse>(jsonOptions);
                        serverMessage = logoutDto?.Message;
                    }
                }
                catch (HttpRequestException)
                {
                    // Vẫn xóa phiên cục bộ nếu API tạm gián đoạn.
                }
                catch (TaskCanceledException)
                {
                    // Vẫn xóa phiên cục bộ nếu yêu cầu đăng xuất quá thời gian chờ.
                }
                catch (JsonException)
                {
                    // Bỏ qua nếu phản hồi đăng xuất không có thân JSON chuẩn.
                }
            }

            readerToken = null;
            activeUserId = null;
            activeUserName = null;
            activeUserEmail = null;
            WriteSuccess(string.IsNullOrWhiteSpace(serverMessage)
                ? "Đã đăng xuất phiên Bạn đọc."
                : $"[THÀNH CÔNG] {serverMessage}");
        }
        return;
    }

    Console.WriteLine("Tài khoản Bạn đọc:");
    Console.WriteLine("  1. Đăng nhập Bạn đọc (email/mật khẩu)         (POST /auth/reader/login)");
    Console.WriteLine("  2. Đăng ký tài khoản Bạn đọc mới              (POST /auth/reader/register)");
    var mode = ReadPrompt("Chọn [1-2, Enter = 1]: ");
    if (mode is null) return;

    if (string.IsNullOrWhiteSpace(mode) || mode == "1")
    {
        var email = ReadPrompt("Email Bạn đọc: ");
        if (email is null) return;
        if (string.IsNullOrWhiteSpace(email))
        {
            WriteError("Email không được để trống.");
            return;
        }

        Console.Write("Mật khẩu Bạn đọc: ");
        var password = ReadSecretInput();
        if (password is null) return;
        if (string.IsNullOrEmpty(password))
        {
            WriteError("Mật khẩu không được để trống.");
            return;
        }

        using var req = CreateRequest(
            HttpMethod.Post,
            "/auth/reader/login",
            new ReaderLoginRequest(email, password));
        using var res = await httpClient.SendAsync(req);

        if (res.StatusCode == HttpStatusCode.TooManyRequests)
        {
            await HandleRateLimitOrUnauthorizedAsync(res);
            return;
        }

        if (!res.IsSuccessStatusCode)
        {
            WriteError(await ReadErrorMessageAsync(res, "Đăng nhập Bạn đọc thất bại"));
            return;
        }

        var login = await res.Content.ReadFromJsonAsync<ReaderLoginResponse>(jsonOptions);
        if (login is null || string.IsNullOrWhiteSpace(login.Token) || login.User is null || login.User.Id == Guid.Empty)
        {
            WriteError("Phản hồi đăng nhập Bạn đọc không chứa Bearer Token hoặc thông tin tài khoản hợp lệ.");
            return;
        }

        readerToken = login.Token;
        activeUserId = login.User.Id;
        activeUserName = login.User.FullName;
        activeUserEmail = login.User.Email;
        WriteSuccess($"[THÀNH CÔNG] Đã đăng nhập Bạn đọc '{activeUserName}' (ID: {activeUserId}).");
        if (login.ExpiresAtUtc.HasValue)
        {
            Console.WriteLine($"  Hết hạn phiên: {FormatUtc(login.ExpiresAtUtc)}");
        }
    }
    else if (mode == "2")
    {
        var fullName = ReadPrompt("Họ và tên: ");
        if (fullName is null) return;
        if (string.IsNullOrWhiteSpace(fullName))
        {
            WriteError("Họ và tên không được để trống.");
            return;
        }

        var email = ReadPrompt("Email: ");
        if (email is null) return;
        if (string.IsNullOrWhiteSpace(email))
        {
            WriteError("Email không được để trống.");
            return;
        }

        var phone = ReadPrompt("Số điện thoại (Enter để bỏ qua): ");
        if (phone is null) return;

        Console.Write("Mật khẩu: ");
        var password = ReadSecretInput();
        if (password is null) return;
        if (string.IsNullOrEmpty(password))
        {
            WriteError("Mật khẩu không được để trống.");
            return;
        }

        using var req = CreateRequest(
            HttpMethod.Post,
            "/auth/reader/register",
            new ReaderRegisterRequest(
                fullName,
                email,
                string.IsNullOrWhiteSpace(phone) ? null : phone,
                password));
        using var res = await httpClient.SendAsync(req);

        if (res.StatusCode == HttpStatusCode.TooManyRequests)
        {
            await HandleRateLimitOrUnauthorizedAsync(res);
            return;
        }

        if (!res.IsSuccessStatusCode)
        {
            WriteError(await ReadErrorMessageAsync(res, "Đăng ký tài khoản Bạn đọc thất bại"));
            return;
        }

        var registered = await res.Content.ReadFromJsonAsync<ReaderLoginResponse>(jsonOptions);
        if (registered is null || string.IsNullOrWhiteSpace(registered.Token) || registered.User is null || registered.User.Id == Guid.Empty)
        {
            WriteError("Phản hồi đăng ký Bạn đọc không chứa Bearer Token hoặc thông tin tài khoản hợp lệ.");
            return;
        }

        readerToken = registered.Token;
        activeUserId = registered.User.Id;
        activeUserName = registered.User.FullName;
        activeUserEmail = registered.User.Email;
        WriteSuccess($"[THÀNH CÔNG] Đã đăng ký và đăng nhập Bạn đọc '{activeUserName}' (ID: {activeUserId}).");
        if (registered.ExpiresAtUtc.HasValue)
        {
            Console.WriteLine($"  Hết hạn phiên: {FormatUtc(registered.ExpiresAtUtc)}");
        }
    }
    else
    {
        Console.WriteLine("Lựa chọn không hợp lệ.");
    }
}

async Task ReplayDeadLetterQueueAsync()
{
    var countInput = ReadPrompt("Số lượng gói tin tối đa cần phát lại từ DLQ [mặc định 10, tối đa 100]: ");
    if (countInput is null) return;
    var maxCount = int.TryParse(countInput, out var parsed) && parsed is > 0 and <= 100 ? parsed : 10;

    using var req = CreateRequest(
        HttpMethod.Post,
        $"/diagnostics/replay-dlq?maxCount={maxCount}",
        new { MaxCount = maxCount },
        includeAuth: true);
    using var res = await httpClient.SendAsync(req);

    if (await HandleRateLimitOrUnauthorizedAsync(res)) return;

    if (!res.IsSuccessStatusCode)
    {
        WriteError(await ReadErrorMessageAsync(res, "Không thể phát lại gói tin từ Dead Letter Queue"));
        return;
    }

    var result = await res.Content.ReadFromJsonAsync<ReplayDlqResponseDto>(jsonOptions);
    WriteSuccess($"[THÀNH CÔNG] {result?.Message ?? $"Đã phát lại {result?.ReplayedCount ?? 0} gói tin từ DLQ."}");
    if (result is not null)
    {
        Console.WriteLine($"  Đã phát lại: {result.ReplayedCount} | Còn lại trong DLQ: {result.RemainingDeadLetterMessages} | Trace: {result.CorrelationId ?? "—"}");
    }
}

async Task ShowMetricsAndOutboxAsync()
{
    using var mReq = CreateRequest(HttpMethod.Get, "/metrics/summary");
    using var mRes = await httpClient.SendAsync(mReq);
    if (!mRes.IsSuccessStatusCode)
    {
        WriteError(await ReadErrorMessageAsync(mRes, "Không lấy được /metrics/summary"));
        return;
    }

    var m = await mRes.Content.ReadFromJsonAsync<MetricsSummaryResponseDto>(jsonOptions);
    using var qReq = CreateRequest(HttpMethod.Get, "/queues");
    using var qRes = await httpClient.SendAsync(qReq);
    var q = qRes.IsSuccessStatusCode
        ? await qRes.Content.ReadFromJsonAsync<QueueMetricsResponseDto>(jsonOptions)
        : null;

    if (m is not null)
    {
        PrintKeyValueBox("THỐNG KÊ HIỆU NĂNG & OUTBOX", [
            ("API Uptime", $"{m.UptimeSeconds:F0} giây"),
            ("Lưu lượng HTTP", $"{m.TotalRequests} tổng req | {m.ErrorRequests} lỗi (5xx)"),
            ("Độ trễ API", $"Trung bình: {m.AverageLatencyMs:F2} ms | P95: {m.P95LatencyMs:F2} ms"),
            ("Kết nối SSE Live", $"{m.ActiveSseConnections} client đang lắng nghe"),
            ("Đặt mượn & Idempotency", $"{m.ReservationsCreated} đơn tạo mới | {m.IdempotencyReplays} lần Idempotency Replay"),
            ("RabbitMQ Publisher", $"{m.RabbitmqPublishSucceeded} thành công | {m.RabbitmqPublishFailed} thất bại"),
            ("Transactional Outbox", $"Pending={m.OutboxPending} | Failed={m.OutboxFailed}{(q?.Outbox is not null ? $" | Processed24h={q.Outbox.ProcessedLast24h}" : "")}"),
            ("Hàng đợi AMQP", q is not null
                ? $"Main={q.MainQueueMessages} ({q.MainQueueConsumers} Worker) | DLQ={q.DeadLetterMessages}"
                : "—")
        ]);
    }
}

async Task RunIdempotencyReplayDemoAsync()
{
    if (!TryPromptUserId(out var userId)) return;

    var bInput = ReadPrompt("Nhập Book ID (GUID, Enter = aaaaaaaa-...): ");
    if (bInput is null) return;
    Guid bookId;
    if (string.IsNullOrWhiteSpace(bInput))
    {
        bookId = Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa");
    }
    else if (!Guid.TryParse(bInput, out bookId))
    {
        Console.WriteLine("Book ID không phải GUID hợp lệ!");
        return;
    }

    var sharedKey = NewIdempotencyKey("demo-idem");
    Console.WriteLine($"\nĐang gửi 2 yêu cầu POST /reservations giống hệt nhau với cùng Idempotency-Key = '{sharedKey}'...");

    using var req1 = CreateRequest(HttpMethod.Post, "/reservations", new { BookId = bookId, UserId = userId }, idempotencyKey: sharedKey, bearerToken: readerToken ?? staffToken);
    using var res1 = await httpClient.SendAsync(req1);
    if (await HandleRateLimitOrUnauthorizedAsync(res1, allowReaderHint: true)) return;
    if (!res1.IsSuccessStatusCode)
    {
        WriteError(await ReadErrorMessageAsync(res1, "Request #1 thất bại"));
        return;
    }
    var dto1 = await res1.Content.ReadFromJsonAsync<AcceptedReservationDto>(jsonOptions);

    using var req2 = CreateRequest(HttpMethod.Post, "/reservations", new { BookId = bookId, UserId = userId }, idempotencyKey: sharedKey, bearerToken: readerToken ?? staffToken);
    using var res2 = await httpClient.SendAsync(req2);
    if (await HandleRateLimitOrUnauthorizedAsync(res2, allowReaderHint: true)) return;
    if (!res2.IsSuccessStatusCode)
    {
        WriteError(await ReadErrorMessageAsync(res2, "Request #2 thất bại"));
        return;
    }
    var dto2 = await res2.Content.ReadFromJsonAsync<AcceptedReservationDto>(jsonOptions);

    var replayedHeader = res2.Headers.TryGetValues("Idempotency-Replayed", out var vals)
        ? vals.FirstOrDefault() ?? "false"
        : "false";

    PrintKeyValueBox("KẾT QUẢ KIỂM THỬ CHỐNG GỬI TRÙNG (IDEMPOTENCY-KEY)", [
        ("Idempotency-Key", sharedKey),
        ("Request #1", $"HTTP {(int)res1.StatusCode} | Reservation ID = {dto1?.Id} | Replayed = {dto1?.IdempotencyReplayed ?? false}"),
        ("Request #2", $"HTTP {(int)res2.StatusCode} | Reservation ID = {dto2?.Id} | Header Idempotency-Replayed = {replayedHeader}"),
        ("Kết luận", dto1 is not null && dto2 is not null && dto1.Id == dto2.Id
            ? "THÀNH CÔNG — Trả lại đúng cùng 1 Reservation ID, không tạo đơn trùng!"
            : "CẢNH BÁO — Hai Reservation ID không khớp!")
    ]);
}

async Task RenewReservationAsync()
{
    var idInput = ReadPrompt("Nhập Reservation ID cần gia hạn (GUID): ");
    if (idInput is null) return;
    if (!Guid.TryParse(idInput, out var resId))
    {
        Console.WriteLine("GUID không hợp lệ!");
        return;
    }

    var daysInput = ReadPrompt("Số ngày gia hạn thêm [1-14, Enter = 7]: ");
    if (daysInput is null) return;
    var extraDays = 7;
    if (!string.IsNullOrWhiteSpace(daysInput))
    {
        if (!int.TryParse(daysInput, out extraDays) || extraDays is < 1 or > 14)
        {
            WriteError("Số ngày gia hạn phải là số nguyên từ 1 đến 14.");
            return;
        }
    }

    using var req = CreateRequest(
        HttpMethod.Post,
        $"/reservations/{resId}/renew",
        new { ExtraDays = extraDays },
        includeAuth: true);
    using var res = await httpClient.SendAsync(req);

    if (await HandleRateLimitOrUnauthorizedAsync(res)) return;

    if (!res.IsSuccessStatusCode)
    {
        WriteError(await ReadErrorMessageAsync(res, "Không thể gia hạn phiếu mượn"));
        return;
    }

    var renewed = await res.Content.ReadFromJsonAsync<RenewReservationResponseDto>(jsonOptions);
    if (renewed is null)
    {
        WriteSuccess("[THÀNH CÔNG] Đã gia hạn phiếu mượn.");
        return;
    }

    WriteSuccess($"[THÀNH CÔNG] {renewed.Message ?? $"Đã gia hạn thêm {extraDays} ngày."}");
    PrintKeyValueBox($"KẾT QUẢ GIA HẠN #{renewed.Id.ToString()[..8]}", [
        ("Mã phiếu", renewed.Id.ToString()),
        ("Trạng thái", renewed.Status),
        ("Hạn trả mới", FormatUtc(renewed.DueAtUtc)),
        ("Số lần gia hạn", $"{renewed.RenewalCount}/{renewed.MaxRenewals}")
    ]);
}

async Task ShowOverdueReportAsync()
{
    var hoursInput = ReadPrompt("Cảnh báo phiếu giữ sắp hết hạn trong bao nhiêu giờ? [1-48, Enter = 6]: ");
    if (hoursInput is null) return;
    var expiringWithinHours = 6;
    if (!string.IsNullOrWhiteSpace(hoursInput))
    {
        if (!int.TryParse(hoursInput, out expiringWithinHours) || expiringWithinHours is < 1 or > 48)
        {
            WriteError("Số giờ cảnh báo phải là số nguyên từ 1 đến 48.");
            return;
        }
    }

    using var req = CreateRequest(
        HttpMethod.Get,
        $"/reservations/overdue?expiringWithinHours={expiringWithinHours}",
        includeAuth: true);
    using var res = await httpClient.SendAsync(req);

    if (await HandleRateLimitOrUnauthorizedAsync(res)) return;

    if (!res.IsSuccessStatusCode)
    {
        WriteError(await ReadErrorMessageAsync(res, "Không lấy được báo cáo quá hạn"));
        return;
    }

    var report = await res.Content.ReadFromJsonAsync<OverdueSummaryResponseDto>(jsonOptions);
    if (report is null)
    {
        WriteError("Không đọc được dữ liệu báo cáo quá hạn từ API.");
        return;
    }

    PrintKeyValueBox("BÁO CÁO QUÁ HẠN & SẮP HẾT HẠN GIỮ", [
        ("Thời điểm thống kê", FormatUtc(report.GeneratedAtUtc)),
        ("Phiếu quá hạn trả", $"{report.OverdueCount} phiếu"),
        ($"Sắp hết hạn giữ (≤{expiringWithinHours}g)", $"{report.ExpiringSoonCount} phiếu")
    ]);

    if (report.OverdueCount == 0 && report.ExpiringSoonCount == 0)
    {
        WriteSuccess("Hiện không có phiếu quá hạn trả hoặc phiếu giữ sắp hết hạn.");
        return;
    }

    if (report.OverdueReservations is { Count: > 0 })
    {
        PrintBoxTable(
            $"PHIẾU QUÁ HẠN TRẢ ({report.OverdueReservations.Count})",
            [("Mã phiếu", 10), ("Nhan đề sách", 28), ("Bạn đọc", 20), ("Hạn trả (UTC)", 16), ("Quá hạn", 10), ("GH", 5)],
            report.OverdueReservations.Select(o => new[]
            {
                o.Id.ToString()[..8],
                Truncate(o.BookTitle, 28),
                Truncate(o.UserName, 20),
                o.DueAtUtc.HasValue ? $"{o.DueAtUtc:dd/MM HH:mm} UTC" : "—",
                $"{o.HoursOverdue:F1}g",
                $"{o.RenewalCount}/2"
            }).ToList());
    }

    if (report.ExpiringSoonHolds is { Count: > 0 })
    {
        PrintBoxTable(
            $"PHIẾU GIỮ SẮP HẾT HẠN TRONG {expiringWithinHours} GIỜ ({report.ExpiringSoonHolds.Count})",
            [("Mã phiếu", 10), ("Nhan đề sách", 30), ("Bạn đọc", 22), ("Hạn giữ (UTC)", 16), ("Còn lại", 10)],
            report.ExpiringSoonHolds.Select(h => new[]
            {
                h.Id.ToString()[..8],
                Truncate(h.BookTitle, 30),
                Truncate(h.UserName, 22),
                h.HoldExpiresAtUtc.HasValue ? $"{h.HoldExpiresAtUtc:dd/MM HH:mm} UTC" : "—",
                $"{h.HoursRemaining:F1}g"
            }).ToList());
    }
}

void PrintBanner(string apiUrl)
{
    const int width = 76;
    Console.WriteLine($"┌{new string('─', width)}┐");
    Console.WriteLine($"│{"   HỆ THỐNG THƯ VIỆN PHÂN TÁN — CONSOLE CLIENT (ĐỀ TÀI 20 · .NET 10)",-width}│");
    Console.WriteLine($"│{$"   Library API: {Truncate(apiUrl, width - 16)}",-width}│");
    Console.WriteLine($"└{new string('─', width)}┘");
}

void PrintMenuHeader(string? token, string? user, Guid? readerId, string? readerName, string? readerEmail)
{
    var staffStatus = string.IsNullOrEmpty(token)
        ? "Chưa đăng nhập"
        : $"{user} (Đã xác thực Bearer)";
    var readerStatus = readerId.HasValue
        ? string.IsNullOrWhiteSpace(readerEmail)
            ? $"{readerName ?? "Bạn đọc"} ({readerId.Value.ToString()[..8]}...)"
            : $"{readerName ?? "Bạn đọc"} <{readerEmail}>"
        : "Chưa đăng nhập";
    Console.WriteLine("┌────────────────────────────────────────────────────────────────────────────┐");
    Console.WriteLine($"│ MENU CHỨC NĂNG  │  Thủ thư: {Truncate(staffStatus, 46),-46} │");
    Console.WriteLine($"│                 │  Bạn đọc: {Truncate(readerStatus, 46),-46} │");
    Console.WriteLine("└────────────────────────────────────────────────────────────────────────────┘");
}

void PrintKeyValueBox(string title, List<(string Key, string Value)> rows)
{
    const int keyW = 24;
    const int valW = 64;
    Console.WriteLine();
    Console.WriteLine($"┌{new string('─', keyW + valW + 5)}┐");
    Console.WriteLine($"│ {Truncate(title, keyW + valW + 3),-(keyW + valW + 3)} │");
    Console.WriteLine($"├{new string('─', keyW + 2)}┬{new string('─', valW + 2)}┤");
    foreach (var (key, value) in rows)
    {
        Console.WriteLine($"│ {Truncate(key, keyW),-keyW} │ {Truncate(value, valW),-valW} │");
    }
    Console.WriteLine($"└{new string('─', keyW + 2)}┴{new string('─', valW + 2)}┘");
}

void PrintBoxTable(string title, List<(string Header, int Width)> columns, List<string[]> rows)
{
    var totalInner = columns.Sum(c => c.Width + 3) - 1;
    Console.WriteLine();
    Console.WriteLine($"┌{new string('─', totalInner)}┐");
    Console.WriteLine($"│ {Truncate(title, totalInner - 2).PadRight(totalInner - 2)} │");
    Console.WriteLine($"├{string.Join('┬', columns.Select(c => new string('─', c.Width + 2)))}┤");
    Console.WriteLine($"│ {string.Join(" │ ", columns.Select(c => Truncate(c.Header, c.Width).PadRight(c.Width)))} │");
    Console.WriteLine($"├{string.Join('┼', columns.Select(c => new string('─', c.Width + 2)))}┤");
    foreach (var row in rows)
    {
        var cells = columns.Select((c, i) => Truncate(i < row.Length ? row[i] : "", c.Width).PadRight(c.Width));
        Console.WriteLine($"│ {string.Join(" │ ", cells)} │");
    }
    Console.WriteLine($"└{string.Join('┴', columns.Select(c => new string('─', c.Width + 2)))}┘");
}

void WriteSuccess(string text)
{
    if (useColor) Console.ForegroundColor = ConsoleColor.Green;
    Console.WriteLine(text);
    if (useColor) Console.ResetColor();
}

void WriteWarn(string text)
{
    if (useColor) Console.ForegroundColor = ConsoleColor.Yellow;
    Console.WriteLine(text);
    if (useColor) Console.ResetColor();
}

void WriteInfo(string text)
{
    if (useColor) Console.ForegroundColor = ConsoleColor.Cyan;
    Console.WriteLine(text);
    if (useColor) Console.ResetColor();
}

void WriteError(string text)
{
    if (useColor) Console.ForegroundColor = ConsoleColor.Red;
    Console.WriteLine(text);
    if (useColor) Console.ResetColor();
}

static string ResolveBaseUrl(string[] cliArgs)
{
    for (var i = 0; i < cliArgs.Length; i++)
    {
        if (string.Equals(cliArgs[i], "--url", StringComparison.OrdinalIgnoreCase) && i + 1 < cliArgs.Length)
        {
            return cliArgs[i + 1].Trim();
        }

        if (cliArgs[i].StartsWith("--url=", StringComparison.OrdinalIgnoreCase))
        {
            return cliArgs[i]["--url=".Length..].Trim();
        }
    }

    return Environment.GetEnvironmentVariable("API_BASE_URL")?.Trim() is { Length: > 0 } envUrl
        ? envUrl
        : "http://localhost:5005";
}

static string? ReadSecretInput()
{
    if (Console.IsInputRedirected)
    {
        return Console.ReadLine();
    }

    var sb = new StringBuilder();
    while (true)
    {
        var key = Console.ReadKey(intercept: true);
        if (key.Key == ConsoleKey.Enter)
        {
            Console.WriteLine();
            return sb.ToString();
        }

        if (key.Key == ConsoleKey.Backspace)
        {
            if (sb.Length > 0)
            {
                sb.Length--;
                Console.Write("\b \b");
            }
            continue;
        }

        if (!char.IsControl(key.KeyChar))
        {
            sb.Append(key.KeyChar);
            Console.Write('*');
        }
    }
}

static string FormatUtc(DateTime? dt) =>
    dt.HasValue ? $"{dt.Value:yyyy-MM-dd HH:mm:ss} UTC" : "—";

static string Truncate(string? val, int max)
{
    if (string.IsNullOrEmpty(val) || max <= 0) return string.Empty;
    if (val.Length <= max) return val;
    return max <= 3 ? val[..max] : $"{val[..(max - 3)]}...";
}
