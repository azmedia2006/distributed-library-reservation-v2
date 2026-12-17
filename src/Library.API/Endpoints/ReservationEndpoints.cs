using System.Data;
using System.Text;
using System.Text.Json;
using Library.API.Contracts;
using Library.API.Observability;
using Library.API.Realtime;
using Library.API.Security;
using Library.Domain;
using Library.Infrastructure;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Library.API.Endpoints;

public static class ReservationEndpoints
{
    public const string IdempotencyKeyHeaderName = "Idempotency-Key";
    public const string IdempotencyReplayedHeaderName = "Idempotency-Replayed";

    public static IEndpointRouteBuilder MapReservationEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/reservations").WithTags("Reservations");

        group.MapPost("/", async (
            HttpContext httpContext,
            [FromBody] CreateReservationRequest request,
            LibraryDbContext db,
            IMessagePublisher publisher,
            LibraryMetrics metrics,
            LibraryEventBus eventBus,
            ILoggerFactory loggerFactory,
            CancellationToken ct) =>
        {
            var logger = loggerFactory.CreateLogger("Library.API.Reservations");

            if (request.BookId == Guid.Empty || request.UserId == Guid.Empty)
            {
                return ApiResponses.Problem(
                    httpContext,
                    StatusCodes.Status400BadRequest,
                    "Dữ liệu không hợp lệ",
                    "BookId và UserId không hợp lệ.");
            }

            var rawIdempotencyKey = httpContext.Request.Headers[IdempotencyKeyHeaderName].FirstOrDefault();
            var idempotencyKey = AuditMessageHelper.SanitizeIdempotencyKey(rawIdempotencyKey);

            if (idempotencyKey is not null)
            {
                var existing = await db.Reservations
                    .AsNoTracking()
                    .Include(r => r.Book)
                    .Include(r => r.User)
                    .FirstOrDefaultAsync(r => r.IdempotencyKey == idempotencyKey, ct);

                if (existing is not null)
                {
                    metrics.RecordIdempotencyReplay();
                    logger.LogInformation(
                        "[API] [IdempotencyReplay] CorrelationId={CorrelationId} IdempotencyKey={IdempotencyKey} -> Replayed ReservationId={ReservationId} BookId={BookId} Status={Status}",
                        existing.CorrelationId, idempotencyKey, existing.Id, existing.BookId, existing.Status);
                    return BuildIdempotentReplayResult(httpContext, existing);
                }
            }

            var book = await db.Books.AsNoTracking().FirstOrDefaultAsync(b => b.Id == request.BookId, ct);
            if (book is null)
            {
                return ApiResponses.Problem(
                    httpContext,
                    StatusCodes.Status404NotFound,
                    "Không tìm thấy sách",
                    $"Không tìm thấy sách có ID {request.BookId}.");
            }

            var user = await db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == request.UserId, ct);
            if (user is null)
            {
                return ApiResponses.Problem(
                    httpContext,
                    StatusCodes.Status404NotFound,
                    "Không tìm thấy bạn đọc",
                    $"Không tìm thấy bạn đọc có ID {request.UserId}.");
            }

            var correlationId = ApiResponses.GetCorrelationId(httpContext);
            var now = DateTime.UtcNow;

            var reservation = new Reservation
            {
                Id = Guid.NewGuid(),
                BookId = request.BookId,
                UserId = request.UserId,
                Status = ReservationStatus.Pending,
                CorrelationId = correlationId,
                IdempotencyKey = idempotencyKey,
                PublishedToQueue = false,
                ReasonMessage = "Yêu cầu đang xếp hàng chờ Reservation Worker kiểm tra số bản khả dụng.",
                CreatedAt = now
            };

            var queueMessage = new ReservationRequestedMessage
            {
                ReservationId = reservation.Id,
                BookId = reservation.BookId,
                UserId = reservation.UserId,
                RequestedAt = reservation.CreatedAt,
                CorrelationId = correlationId
            };

            var outboxMessage = new OutboxMessage
            {
                Id = Guid.NewGuid(),
                AggregateId = reservation.Id,
                EventType = "ReservationRequested",
                Payload = JsonSerializer.Serialize(queueMessage),
                CorrelationId = correlationId,
                CreatedAtUtc = now,
                RetryCount = 0
            };

            var auditEntry = new AuditLog
            {
                ReservationId = reservation.Id,
                CorrelationId = correlationId,
                ServiceName = "Library.API",
                EventType = "ReservationAccepted",
                Message = AuditMessageHelper.ClampMessage(
                    $"Tiếp nhận phiếu #{reservation.Id.ToString()[..8]} ('{book.Title}' — {user.FullName}), ghi nguyên tử Pending + OutboxMessage.")
            };

            // Save Reservation, OutboxMessage, and AuditLog atomically so a broker outage never drops an accepted request.
            try
            {
                if (db.Database.IsRelational())
                {
                    await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
                    try
                    {
                        db.Reservations.Add(reservation);
                        db.OutboxMessages.Add(outboxMessage);
                        db.AuditLogs.Add(auditEntry);
                        await db.SaveChangesAsync(ct);
                        await transaction.CommitAsync(ct);
                    }
                    catch
                    {
                        await transaction.RollbackAsync(CancellationToken.None);
                        throw;
                    }
                }
                else
                {
                    db.Reservations.Add(reservation);
                    db.OutboxMessages.Add(outboxMessage);
                    db.AuditLogs.Add(auditEntry);
                    await db.SaveChangesAsync(ct);
                }
            }
            catch (DbUpdateException ex) when (idempotencyKey is not null && IsUniqueConstraintViolation(ex))
            {
                db.ChangeTracker.Clear();
                var racedExisting = await db.Reservations
                    .AsNoTracking()
                    .Include(r => r.Book)
                    .Include(r => r.User)
                    .FirstOrDefaultAsync(r => r.IdempotencyKey == idempotencyKey, ct);

                if (racedExisting is not null)
                {
                    metrics.RecordIdempotencyReplay();
                    return BuildIdempotentReplayResult(httpContext, racedExisting);
                }

                throw;
            }

            metrics.RecordReservationCreated();
            logger.LogInformation(
                "[API] [Step 1/4 Saved] CorrelationId={CorrelationId} ReservationId={ReservationId} BookId={BookId} UserId={UserId} Status=Pending OutboxId={OutboxId} IdempotencyKey={IdempotencyKey}",
                correlationId, reservation.Id, reservation.BookId, reservation.UserId, outboxMessage.Id, idempotencyKey ?? "none");

            // Attempt immediate RabbitMQ publish; on failure, the Outbox row remains unprocessed for Worker relay.
            var publishedToQueue = false;
            try
            {
                await publisher.PublishAsync(
                    RabbitMqConstants.ExchangeName,
                    RabbitMqConstants.ReservationRoutingKey,
                    queueMessage,
                    correlationId,
                    retryCount: 0,
                    ct: ct);

                publishedToQueue = true;
                metrics.RecordRabbitMqPublish(true);

                var processedAt = DateTime.UtcNow;
                if (db.Database.IsRelational())
                {
                    await db.OutboxMessages
                        .Where(o => o.Id == outboxMessage.Id)
                        .ExecuteUpdateAsync(s => s
                            .SetProperty(o => o.ProcessedAtUtc, processedAt)
                            .SetProperty(o => o.LastError, (string?)null), ct);

                    await db.Reservations
                        .Where(r => r.Id == reservation.Id)
                        .ExecuteUpdateAsync(s => s.SetProperty(r => r.PublishedToQueue, true), ct);
                }
                else
                {
                    outboxMessage.ProcessedAtUtc = processedAt;
                    reservation.PublishedToQueue = true;
                    await db.SaveChangesAsync(ct);
                }

                logger.LogInformation(
                    "[API] [Step 2/4 Enqueued] CorrelationId={CorrelationId} ReservationId={ReservationId} BookId={BookId} Exchange={Exchange} RoutingKey={RoutingKey} OutboxProcessed=true",
                    correlationId, reservation.Id, reservation.BookId, RabbitMqConstants.ExchangeName, RabbitMqConstants.ReservationRoutingKey);
            }
            catch (Exception ex)
            {
                metrics.RecordRabbitMqPublish(false);
                logger.LogWarning(
                    ex,
                    "[API] [Step 2/4 DeferredToOutbox] CorrelationId={CorrelationId} ReservationId={ReservationId} BookId={BookId} OutboxId={OutboxId} Reason={Reason}",
                    correlationId, reservation.Id, reservation.BookId, outboxMessage.Id, ex.Message);

                db.AuditLogs.Add(new AuditLog
                {
                    ReservationId = reservation.Id,
                    CorrelationId = correlationId,
                    ServiceName = "Library.API",
                    EventType = "OutboxDeferred",
                    Message = AuditMessageHelper.ClampMessage(
                        $"RabbitMQ tạm gián đoạn khi phát phiếu #{reservation.Id.ToString()[..8]} — đã lưu an toàn trong Transactional Outbox để Worker tự động chuyển tiếp.")
                });
                await db.SaveChangesAsync(ct);
            }

            eventBus.NotifyLocalChange();

            return Results.Accepted($"/reservations/{reservation.Id}", new
            {
                reservation.Id,
                reservation.BookId,
                BookTitle = book.Title,
                reservation.UserId,
                UserName = user.FullName,
                Status = reservation.Status.ToString(),
                reservation.CreatedAt,
                reservation.HoldExpiresAtUtc,
                reservation.DueAtUtc,
                reservation.RenewalCount,
                IsOverdue = false,
                correlationId,
                idempotencyKey,
                idempotencyReplayed = false,
                queued = publishedToQueue,
                message = publishedToQueue
                    ? "Yêu cầu đặt mượn đã được tiếp nhận (Outbox đã xác nhận phát vào RabbitMQ xử lý bất đồng bộ)."
                    : "Yêu cầu đặt mượn đã được lưu an toàn trong Transactional Outbox; Worker sẽ tự động xử lý ngay khi hàng đợi phục hồi."
            });
        })
        .RequireRateLimiting("reservations")
        .WithName("CreateReservation")
        .WithSummary("Gửi yêu cầu đặt mượn bất đồng bộ (hỗ trợ Transactional Outbox & Idempotency-Key)");

        group.MapGet("/export.csv", async (
            HttpContext ctx,
            [FromQuery] string? status,
            [FromQuery] string? search,
            LibraryDbContext db,
            CancellationToken ct) =>
        {
            ReservationStatus? parsedStatus = null;
            if (!string.IsNullOrWhiteSpace(status))
            {
                if (!Enum.TryParse<ReservationStatus>(status.Trim(), ignoreCase: true, out var statusVal) ||
                    !Enum.IsDefined(statusVal))
                {
                    return ApiResponses.Problem(
                        ctx,
                        StatusCodes.Status400BadRequest,
                        "Trạng thái lọc không hợp lệ",
                        $"Trạng thái '{status}' không hợp lệ. Các giá trị cho phép: Pending, Reserved, Rejected, Borrowed, Returned.");
                }

                parsedStatus = statusVal;
            }

            var query = db.Reservations
                .AsNoTracking()
                .Include(r => r.Book)
                .Include(r => r.User)
                .AsQueryable();

            if (parsedStatus.HasValue)
            {
                query = query.Where(r => r.Status == parsedStatus.Value);
            }

            if (!string.IsNullOrWhiteSpace(search))
            {
                var kw = search.Trim().ToLower();
                query = query.Where(r =>
                    (r.Book != null && r.Book.Title.ToLower().Contains(kw)) ||
                    (r.User != null && r.User.FullName.ToLower().Contains(kw)) ||
                    (r.CorrelationId != null && r.CorrelationId.ToLower().Contains(kw)));
            }

            var rows = await query
                .OrderByDescending(r => r.CreatedAt)
                .Take(2000)
                .ToListAsync(ct);

            var now = DateTime.UtcNow;
            var sb = new StringBuilder();
            sb.AppendLine(CsvExportHelper.BuildRow(
                "ReservationId", "BookTitle", "UserName", "UserEmail", "Status",
                "CreatedAtUtc", "ProcessedAtUtc", "HoldExpiresAtUtc", "BorrowedAtUtc",
                "DueAtUtc", "ReturnedAtUtc", "IsOverdue", "RenewalCount", "CorrelationId", "IdempotencyKey", "ReasonMessage"));

            foreach (var r in rows)
            {
                var isOverdue = r.Status == ReservationStatus.Borrowed && r.DueAtUtc.HasValue && r.DueAtUtc.Value < now;
                sb.AppendLine(CsvExportHelper.BuildRow(
                    r.Id.ToString(),
                    r.Book?.Title ?? string.Empty,
                    r.User?.FullName ?? string.Empty,
                    r.User?.Email ?? string.Empty,
                    r.Status.ToString(),
                    r.CreatedAt.ToString("O"),
                    r.ProcessedAt?.ToString("O") ?? string.Empty,
                    r.HoldExpiresAtUtc?.ToString("O") ?? string.Empty,
                    r.BorrowedAt?.ToString("O") ?? string.Empty,
                    r.DueAtUtc?.ToString("O") ?? string.Empty,
                    r.ReturnedAt?.ToString("O") ?? string.Empty,
                    isOverdue ? "true" : "false",
                    r.RenewalCount.ToString(),
                    r.CorrelationId ?? string.Empty,
                    r.IdempotencyKey ?? string.Empty,
                    r.ReasonMessage ?? string.Empty));
            }

            var bytes = CsvExportHelper.ToUtf8BomBytes(sb.ToString());
            var fileName = $"library-reservations-{DateTime.UtcNow:yyyyMMdd-HHmmss}.csv";
            return Results.File(bytes, "text/csv; charset=utf-8", fileName);
        })
        .AddEndpointFilter<RequireLibrarianEndpointFilter>()
        .WithName("ExportReservationsCsv")
        .WithSummary("Xuất danh sách phiếu đặt mượn ra tệp CSV (UTF-8 BOM, yêu cầu Thủ thư)");

        group.MapGet("/overdue", async (
            HttpContext ctx,
            [FromQuery] int? expiringWithinHours,
            LibraryDbContext db,
            CancellationToken ct) =>
        {
            var windowHours = expiringWithinHours ?? 6;
            if (windowHours is < 1 or > 48)
            {
                return ApiResponses.Problem(
                    ctx,
                    StatusCodes.Status400BadRequest,
                    "Tham số không hợp lệ",
                    "Tham số 'expiringWithinHours' phải nằm trong khoảng từ 1 đến 48 giờ.");
            }

            var now = DateTime.UtcNow;
            var expiringCutoff = now.AddHours(windowHours);

            var overdueRows = await db.Reservations
                .AsNoTracking()
                .Include(r => r.Book)
                .Include(r => r.User)
                .Where(r => r.Status == ReservationStatus.Borrowed &&
                            r.DueAtUtc != null &&
                            r.DueAtUtc < now)
                .OrderBy(r => r.DueAtUtc)
                .ToListAsync(ct);

            var expiringRows = await db.Reservations
                .AsNoTracking()
                .Include(r => r.Book)
                .Include(r => r.User)
                .Where(r => r.Status == ReservationStatus.Reserved &&
                            r.HoldExpiresAtUtc != null &&
                            r.HoldExpiresAtUtc > now &&
                            r.HoldExpiresAtUtc <= expiringCutoff)
                .OrderBy(r => r.HoldExpiresAtUtc)
                .ToListAsync(ct);

            var overdueReservations = overdueRows.Select(r =>
            {
                var dueAtUtc = DateTime.SpecifyKind(r.DueAtUtc!.Value, DateTimeKind.Utc);
                var hoursOverdue = Math.Round(Math.Max(0, (now - dueAtUtc).TotalHours), 2);
                return new OverdueReservationItem(
                    r.Id,
                    r.BookId,
                    r.Book?.Title ?? string.Empty,
                    r.UserId,
                    r.User?.FullName ?? string.Empty,
                    r.Status.ToString(),
                    dueAtUtc,
                    r.RenewalCount,
                    hoursOverdue);
            }).ToList();

            var expiringSoonHolds = expiringRows.Select(r =>
            {
                var holdExpiresAtUtc = DateTime.SpecifyKind(r.HoldExpiresAtUtc!.Value, DateTimeKind.Utc);
                var hoursRemaining = Math.Round(Math.Max(0, (holdExpiresAtUtc - now).TotalHours), 2);
                return new ExpiringHoldItem(
                    r.Id,
                    r.BookId,
                    r.Book?.Title ?? string.Empty,
                    r.UserId,
                    r.User?.FullName ?? string.Empty,
                    r.Status.ToString(),
                    holdExpiresAtUtc,
                    hoursRemaining);
            }).ToList();

            return Results.Ok(new OverdueSummaryResponse(
                now,
                overdueReservations.Count,
                expiringSoonHolds.Count,
                overdueReservations,
                expiringSoonHolds));
        })
        .AddEndpointFilter<RequireLibrarianEndpointFilter>()
        .WithName("GetOverdueReservations")
        .WithSummary("Báo cáo danh sách phiếu mượn quá hạn và phiếu giữ chỗ sắp hết hạn (yêu cầu quyền Thủ thư)");

        group.MapGet("/{id:guid}", async (Guid id, HttpContext ctx, LibraryDbContext db, CancellationToken ct) =>
        {
            var reservation = await db.Reservations
                .AsNoTracking()
                .Include(r => r.Book)
                .Include(r => r.User)
                .FirstOrDefaultAsync(r => r.Id == id, ct);

            if (reservation is null)
            {
                return ApiResponses.Problem(
                    ctx,
                    StatusCodes.Status404NotFound,
                    "Không tìm thấy đơn đặt mượn",
                    $"Không tìm thấy yêu cầu đặt mượn có ID {id}.");
            }

            var auditTrail = await db.AuditLogs
                .AsNoTracking()
                .Where(a => a.ReservationId == id)
                .OrderBy(a => a.CreatedAt)
                .ToListAsync(ct);

            var now = DateTime.UtcNow;
            var isOverdue = reservation.Status == ReservationStatus.Borrowed &&
                            reservation.DueAtUtc.HasValue &&
                            reservation.DueAtUtc.Value < now;

            return Results.Ok(new
            {
                reservation.Id,
                reservation.BookId,
                BookTitle = reservation.Book?.Title,
                BookISBN = reservation.Book?.ISBN,
                AvailableCopies = reservation.Book?.AvailableCopies,
                reservation.UserId,
                UserName = reservation.User?.FullName,
                UserEmail = reservation.User?.Email,
                UserPhone = reservation.User?.PhoneNumber,
                Status = reservation.Status.ToString(),
                reservation.ReasonMessage,
                reservation.CorrelationId,
                reservation.IdempotencyKey,
                reservation.CreatedAt,
                reservation.ProcessedAt,
                reservation.HoldExpiresAtUtc,
                reservation.BorrowedAt,
                reservation.DueAtUtc,
                reservation.ReturnedAt,
                reservation.RenewalCount,
                isOverdue,
                auditTrail
            });
        })
        .WithName("GetReservationById")
        .WithSummary("Tra cứu trạng thái, hạn giữ/mượn và nhật ký xử lý (Audit Trail) của phiếu đặt mượn");

        group.MapGet("/", async (
            [FromQuery] string? status,
            [FromQuery] string? search,
            [FromQuery] int? page,
            [FromQuery] int? pageSize,
            HttpContext ctx,
            LibraryDbContext db,
            CancellationToken ct) =>
        {
            if (page.HasValue && page.Value < 1)
            {
                return ApiResponses.Problem(ctx, StatusCodes.Status400BadRequest, "Tham số phân trang không hợp lệ", "Tham số 'page' phải lớn hơn hoặc bằng 1.");
            }
            if (pageSize.HasValue && pageSize.Value < 1)
            {
                return ApiResponses.Problem(ctx, StatusCodes.Status400BadRequest, "Tham số phân trang không hợp lệ", "Tham số 'pageSize' phải lớn hơn hoặc bằng 1.");
            }

            ReservationStatus? parsedStatus = null;
            if (!string.IsNullOrWhiteSpace(status))
            {
                if (!Enum.TryParse<ReservationStatus>(status.Trim(), ignoreCase: true, out var statusVal) ||
                    !Enum.IsDefined(statusVal))
                {
                    return ApiResponses.Problem(
                        ctx,
                        StatusCodes.Status400BadRequest,
                        "Trạng thái lọc không hợp lệ",
                        $"Trạng thái '{status}' không hợp lệ. Các giá trị cho phép: Pending, Reserved, Rejected, Borrowed, Returned.");
                }

                parsedStatus = statusVal;
            }

            var query = db.Reservations
                .AsNoTracking()
                .Include(r => r.Book)
                .Include(r => r.User)
                .AsQueryable();

            if (parsedStatus.HasValue)
            {
                query = query.Where(r => r.Status == parsedStatus.Value);
            }

            if (!string.IsNullOrWhiteSpace(search))
            {
                var kw = search.Trim().ToLower();
                query = query.Where(r =>
                    (r.Book != null && r.Book.Title.ToLower().Contains(kw)) ||
                    (r.User != null && r.User.FullName.ToLower().Contains(kw)) ||
                    (r.CorrelationId != null && r.CorrelationId.ToLower().Contains(kw)));
            }

            var totalCount = await query.CountAsync(ct);
            ctx.Response.Headers["X-Total-Count"] = totalCount.ToString();

            var ordered = query.OrderByDescending(r => r.CreatedAt).AsQueryable();
            if (page.HasValue || pageSize.HasValue)
            {
                var resolvedPage = page ?? 1;
                var resolvedSize = Math.Clamp(pageSize ?? 20, 1, 200);
                ordered = ordered.Skip((resolvedPage - 1) * resolvedSize).Take(resolvedSize);
            }

            var now = DateTime.UtcNow;
            var list = await ordered
                .Select(r => new
                {
                    r.Id,
                    r.BookId,
                    BookTitle = r.Book != null ? r.Book.Title : string.Empty,
                    r.UserId,
                    UserName = r.User != null ? r.User.FullName : string.Empty,
                    UserPhone = r.User != null ? r.User.PhoneNumber : string.Empty,
                    Status = r.Status.ToString(),
                    r.ReasonMessage,
                    r.CorrelationId,
                    r.IdempotencyKey,
                    r.CreatedAt,
                    r.ProcessedAt,
                    r.HoldExpiresAtUtc,
                    r.BorrowedAt,
                    r.DueAtUtc,
                    r.ReturnedAt,
                    r.RenewalCount,
                    IsOverdue = r.Status == ReservationStatus.Borrowed && r.DueAtUtc.HasValue && r.DueAtUtc.Value < now
                })
                .ToListAsync(ct);

            return Results.Ok(list);
        })
        .AddEndpointFilter<RequireLibrarianEndpointFilter>()
        .WithName("GetAllReservations")
        .WithSummary("Tra cứu danh sách toàn bộ phiếu đặt mượn (yêu cầu quyền Thủ thư)");

        group.MapPut("/{id:guid}/status", async (
            Guid id,
            HttpContext ctx,
            [FromBody] UpdateReservationStatusRequest req,
            IReservationService reservationService,
            LibraryEventBus eventBus,
            CancellationToken ct) =>
        {
            var cid = ApiResponses.GetCorrelationId(ctx);
            var staffName = ctx.Items[RequireLibrarianEndpointFilter.StaffUsernameItemKey]?.ToString();

            var result = await reservationService.UpdateStatusAsync(id, req.NewStatus, cid, staffName, ct);
            if (result.NotFound)
            {
                return ApiResponses.Problem(
                    ctx,
                    StatusCodes.Status404NotFound,
                    "Không tìm thấy đơn đặt mượn",
                    result.ErrorMessage ?? "Không tìm thấy yêu cầu đặt mượn.");
            }

            if (!result.Success || result.Reservation is null)
            {
                return ApiResponses.Problem(
                    ctx,
                    StatusCodes.Status400BadRequest,
                    "Chuyển trạng thái không hợp lệ",
                    result.ErrorMessage ?? "Không thể cập nhật trạng thái đơn đặt mượn.");
            }

            eventBus.NotifyLocalChange();
            var now = DateTime.UtcNow;
            var isOverdue = result.Reservation.Status == ReservationStatus.Borrowed &&
                            result.Reservation.DueAtUtc.HasValue &&
                            result.Reservation.DueAtUtc.Value < now;

            return Results.Ok(new
            {
                result.Reservation.Id,
                Status = result.Reservation.Status.ToString(),
                result.Reservation.ReasonMessage,
                result.Reservation.HoldExpiresAtUtc,
                result.Reservation.BorrowedAt,
                result.Reservation.DueAtUtc,
                result.Reservation.ReturnedAt,
                result.Reservation.RenewalCount,
                isOverdue,
                AvailableCopies = result.AvailableCopies
            });
        })
        .AddEndpointFilter<RequireLibrarianEndpointFilter>()
        .WithName("UpdateReservationStatus")
        .WithSummary("Xác nhận bàn giao sách (Borrowed) hoặc hoàn trả sách (Returned) (yêu cầu quyền Thủ thư)");

        group.MapPost("/{id:guid}/renew", async (
            Guid id,
            HttpContext ctx,
            [FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Allow)] RenewReservationRequest? req,
            IReservationService reservationService,
            LibraryEventBus eventBus,
            CancellationToken ct) =>
        {
            var extraDays = req?.ExtraDays ?? ReservationService.DefaultRenewalDays;
            if (extraDays is < ReservationService.MinRenewalDays or > ReservationService.MaxRenewalDays)
            {
                return ApiResponses.Problem(
                    ctx,
                    StatusCodes.Status400BadRequest,
                    "Số ngày gia hạn không hợp lệ",
                    $"Số ngày gia hạn (extraDays) phải nằm trong khoảng từ {ReservationService.MinRenewalDays} đến {ReservationService.MaxRenewalDays} ngày.");
            }

            var cid = ApiResponses.GetCorrelationId(ctx);
            var staffName = ctx.Items[RequireLibrarianEndpointFilter.StaffUsernameItemKey]?.ToString();

            var result = await reservationService.RenewReservationAsync(id, extraDays, staffName, cid, ct);
            if (result.Outcome == ReservationRenewalOutcome.NotFound)
            {
                return ApiResponses.Problem(
                    ctx,
                    StatusCodes.Status404NotFound,
                    "Không tìm thấy đơn đặt mượn",
                    result.ErrorMessage ?? "Không tìm thấy yêu cầu đặt mượn.");
            }

            if (result.Outcome != ReservationRenewalOutcome.Success || result.Reservation is null)
            {
                return ApiResponses.Problem(
                    ctx,
                    StatusCodes.Status400BadRequest,
                    "Không thể gia hạn phiếu mượn",
                    result.ErrorMessage ?? "Phiếu mượn không đủ điều kiện gia hạn.");
            }

            eventBus.NotifyLocalChange();

            return Results.Ok(new RenewReservationResponse(
                result.Reservation.Id,
                result.Reservation.Status.ToString(),
                result.Reservation.DueAtUtc,
                result.Reservation.RenewalCount,
                result.MaxRenewals,
                $"Đã gia hạn phiếu mượn thêm {extraDays} ngày (lần {result.Reservation.RenewalCount}/{result.MaxRenewals})."));
        })
        .AddEndpointFilter<RequireLibrarianEndpointFilter>()
        .WithName("RenewReservation")
        .WithSummary("Gia hạn phiếu đang mượn (Borrowed, tối đa 2 lần, mỗi lần 1-14 ngày, yêu cầu quyền Thủ thư)");

        group.MapPost("/{id:guid}/cancel", async (
            Guid id,
            HttpContext ctx,
            [FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Allow)] CancelReservationRequest? req,
            StaffTokenService tokenService,
            IReservationService reservationService,
            LibraryEventBus eventBus,
            CancellationToken ct) =>
        {
            if (req?.Reason is { Length: > 500 })
            {
                return ApiResponses.Problem(
                    ctx,
                    StatusCodes.Status400BadRequest,
                    "Dữ liệu không hợp lệ",
                    "Lý do hủy đơn không được vượt quá 500 ký tự.");
            }

            var cid = ApiResponses.GetCorrelationId(ctx);
            var auth = tokenService.ValidateRequest(ctx);
            var actor = auth.IsValid ? auth.Username : null;

            var result = await reservationService.CancelReservationAsync(id, req?.Reason, cid, actor, ct);
            if (result.NotFound)
            {
                return ApiResponses.Problem(
                    ctx,
                    StatusCodes.Status404NotFound,
                    "Không tìm thấy đơn đặt mượn",
                    result.ErrorMessage ?? "Không tìm thấy yêu cầu đặt mượn.");
            }

            if (!result.Success || result.Reservation is null)
            {
                return ApiResponses.Problem(
                    ctx,
                    StatusCodes.Status400BadRequest,
                    "Không thể hủy đơn",
                    result.ErrorMessage ?? "Chỉ có thể hủy đơn đang ở trạng thái Pending hoặc Reserved.");
            }

            eventBus.NotifyLocalChange();
            return Results.Ok(new
            {
                result.Reservation.Id,
                Status = result.Reservation.Status.ToString(),
                result.Reservation.ReasonMessage,
                AvailableCopies = result.AvailableCopies
            });
        })
        .WithName("CancelReservation")
        .WithSummary("Hủy phiếu đặt mượn đang Pending hoặc Reserved (tự động hoàn bản sách nếu đã giữ)");

        return app;
    }

    private static IResult BuildIdempotentReplayResult(HttpContext httpContext, Reservation existing)
    {
        httpContext.Response.Headers[IdempotencyReplayedHeaderName] = "true";
        var now = DateTime.UtcNow;
        var isOverdue = existing.Status == ReservationStatus.Borrowed &&
                        existing.DueAtUtc.HasValue &&
                        existing.DueAtUtc.Value < now;

        return Results.Ok(new
        {
            existing.Id,
            existing.BookId,
            BookTitle = existing.Book?.Title ?? string.Empty,
            existing.UserId,
            UserName = existing.User?.FullName ?? string.Empty,
            Status = existing.Status.ToString(),
            existing.CreatedAt,
            existing.HoldExpiresAtUtc,
            existing.DueAtUtc,
            existing.RenewalCount,
            isOverdue,
            correlationId = existing.CorrelationId,
            idempotencyKey = existing.IdempotencyKey,
            idempotencyReplayed = true,
            queued = existing.PublishedToQueue,
            message = "Phát hiện trùng khóa Idempotency-Key — trả về phiếu đặt mượn đã tiếp nhận trước đó (không tạo bản ghi trùng lặp)."
        });
    }

    private static bool IsUniqueConstraintViolation(DbUpdateException ex)
    {
        for (var current = ex.InnerException; current is not null; current = current.InnerException)
        {
            if (current is PostgresException pgEx && pgEx.SqlState == PostgresErrorCodes.UniqueViolation)
            {
                return true;
            }

            if (current is SqliteException sqliteEx && sqliteEx.SqliteErrorCode == 19)
            {
                return true;
            }
        }

        return false;
    }
}
