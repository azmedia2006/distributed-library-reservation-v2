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
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Library.API.Endpoints;

public static class SystemEndpoints
{
    private static readonly JsonSerializerOptions SseJsonOptions = new(JsonSerializerDefaults.Web);

    public static IEndpointRouteBuilder MapSystemEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/", (HttpContext ctx) =>
        {
            var accept = ctx.Request.Headers.Accept.ToString();
            if (accept.Contains("text/html", StringComparison.OrdinalIgnoreCase))
            {
                return Results.Redirect("/swagger/index.html");
            }

            return Results.Ok(new
            {
                service = "Library.API",
                topic = "Đề tài 20 - Hệ thống thư viện và đặt mượn sách phân tán",
                version = "v1",
                status = "Running",
                links = new
                {
                    swagger = "/swagger",
                    health = "/health",
                    metrics = "/metrics",
                    books = "/books",
                    reservations = "/reservations",
                    users = "/users",
                    queues = "/queues",
                    stats = "/stats",
                    events = "/events/stream"
                }
            });
        })
        .ExcludeFromDescription();

        app.MapGet("/favicon.ico", () => Results.NoContent())
            .ExcludeFromDescription();

        app.MapGet("/health", async (
            HealthCheckService healthCheckService,
            DashboardTelemetryService telemetry,
            CancellationToken ct) =>
        {
            var (payload, overallStatus) = await telemetry.GetHealthAsync(healthCheckService, ct);
            var statusCode = overallStatus == HealthStatus.Healthy
                ? StatusCodes.Status200OK
                : StatusCodes.Status503ServiceUnavailable;

            return Results.Json(payload, statusCode: statusCode);
        })
        .WithName("HealthCheck")
        .WithTags("System")
        .WithSummary("Kiểm tra tình trạng kết nối thực tế của Cơ sở dữ liệu và RabbitMQ (200 Healthy / 503 Degraded-Unhealthy)");

        app.MapGet("/dashboard/snapshot", async (
            HealthCheckService healthCheckService,
            LibraryDbContext db,
            DashboardTelemetryService telemetry,
            CancellationToken ct) =>
        {
            var snapshot = await telemetry.GetDashboardSnapshotAsync(healthCheckService, db, ct);
            return Results.Ok(snapshot);
        })
        .WithName("GetDashboardSnapshot")
        .WithTags("System")
        .WithSummary("Tải gộp Health, Thống kê, Hàng đợi/Outbox và Hiệu năng trong một yêu cầu duy nhất");

        app.MapGet("/queues", async (
            LibraryDbContext db,
            DashboardTelemetryService telemetry,
            CancellationToken ct) =>
        {
            var queues = await telemetry.GetQueuesAsync(db, ct);
            return Results.Ok(queues);
        })
        .WithName("GetQueueMetrics")
        .WithTags("System")
        .WithSummary("Số liệu trực tiếp hàng đợi RabbitMQ (Main/DLQ) và Transactional Outbox");

        app.MapGet("/audit-logs", async (
            HttpContext ctx,
            [FromQuery] string? service,
            [FromQuery] string? search,
            [FromQuery] int? limit,
            [FromQuery] int? page,
            [FromQuery] int? pageSize,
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

            var query = db.AuditLogs.AsNoTracking().AsQueryable();

            if (!string.IsNullOrWhiteSpace(service))
            {
                var trimmedService = service.Trim();
                query = query.Where(a => a.ServiceName == trimmedService);
            }

            if (!string.IsNullOrWhiteSpace(search))
            {
                var kw = search.Trim().ToLower();
                query = query.Where(a =>
                    a.CorrelationId.ToLower().Contains(kw) ||
                    a.EventType.ToLower().Contains(kw) ||
                    a.Message.ToLower().Contains(kw));
            }

            var totalCount = await query.CountAsync(ct);
            ctx.Response.Headers["X-Total-Count"] = totalCount.ToString();

            var ordered = query.OrderByDescending(a => a.CreatedAt).AsQueryable();
            if (page.HasValue || pageSize.HasValue)
            {
                var resolvedPage = page ?? 1;
                var resolvedSize = Math.Clamp(pageSize ?? 40, 1, 200);
                ordered = ordered.Skip((resolvedPage - 1) * resolvedSize).Take(resolvedSize);
            }
            else
            {
                var takeCount = limit is > 0 and <= 100 ? limit.Value : 40;
                ordered = ordered.Take(takeCount);
            }

            var logs = await ordered.ToListAsync(ct);
            return Results.Ok(logs);
        })
        .AddEndpointFilter<RequireLibrarianEndpointFilter>()
        .WithName("GetAuditLogs")
        .WithTags("System")
        .WithSummary("Tra cứu nhật ký xử lý giữa API và Worker (yêu cầu quyền Thủ thư)");

        app.MapGet("/audit-logs/export.csv", async (
            [FromQuery] int? take,
            [FromQuery] string? service,
            [FromQuery] string? search,
            LibraryDbContext db,
            CancellationToken ct) =>
        {
            var resolvedTake = Math.Clamp(take ?? 500, 1, 1000);
            var query = db.AuditLogs.AsNoTracking().AsQueryable();

            if (!string.IsNullOrWhiteSpace(service))
            {
                var trimmedService = service.Trim();
                query = query.Where(a => a.ServiceName == trimmedService);
            }

            if (!string.IsNullOrWhiteSpace(search))
            {
                var kw = search.Trim().ToLower();
                query = query.Where(a =>
                    a.CorrelationId.ToLower().Contains(kw) ||
                    a.EventType.ToLower().Contains(kw) ||
                    a.Message.ToLower().Contains(kw));
            }

            var logs = await query
                .OrderByDescending(a => a.CreatedAt)
                .Take(resolvedTake)
                .ToListAsync(ct);

            var sb = new StringBuilder();
            sb.AppendLine(CsvExportHelper.BuildRow(
                "AuditId", "CreatedAtUtc", "ServiceName", "EventType", "ReservationId", "CorrelationId", "Message"));

            foreach (var log in logs)
            {
                sb.AppendLine(CsvExportHelper.BuildRow(
                    log.Id.ToString(),
                    log.CreatedAt.ToString("O"),
                    log.ServiceName,
                    log.EventType,
                    log.ReservationId?.ToString() ?? string.Empty,
                    log.CorrelationId,
                    log.Message));
            }

            var bytes = CsvExportHelper.ToUtf8BomBytes(sb.ToString());
            var fileName = $"library-audit-logs-{DateTime.UtcNow:yyyyMMdd-HHmmss}.csv";
            return Results.File(bytes, "text/csv; charset=utf-8", fileName);
        })
        .AddEndpointFilter<RequireLibrarianEndpointFilter>()
        .WithName("ExportAuditLogsCsv")
        .WithTags("System")
        .WithSummary("Xuất nhật ký xử lý ra tệp CSV (UTF-8 BOM, yêu cầu Thủ thư)");

        app.MapGet("/stats", async (
            LibraryDbContext db,
            DashboardTelemetryService telemetry,
            CancellationToken ct) =>
        {
            var stats = await telemetry.GetStatsAsync(db, ct);
            return Results.Ok(stats);
        })
        .WithName("GetStats")
        .WithTags("System")
        .WithSummary("Thống kê tổng quan kho sách, tỷ lệ duyệt, phiếu quá hạn và hàng đợi Outbox");

        app.MapGet("/metrics", async (
            LibraryDbContext db,
            IMessagePublisher publisher,
            LibraryMetrics metrics,
            DashboardTelemetryService telemetry,
            CancellationToken ct) =>
        {
            var dbConnected = false;
            var outboxPending = 0;
            var outboxFailed = 0;

            try
            {
                dbConnected = await db.Database.CanConnectAsync(ct);
                if (dbConnected)
                {
                    var outbox = await telemetry.GetOutboxSummaryAsync(db, ct);
                    outboxPending = outbox.Pending;
                    outboxFailed = outbox.Failed;
                }
            }
            catch
            {
                dbConnected = false;
            }

            var mqConnected = publisher.CheckHealth();
            var text = metrics.RenderPrometheusText(outboxPending, outboxFailed, dbConnected, mqConnected);
            return Results.Text(text, "text/plain; version=0.0.4; charset=utf-8");
        })
        .WithName("GetPrometheusMetrics")
        .WithTags("Observability")
        .WithSummary("Xuất chỉ số giám sát hiệu năng chuẩn Prometheus (text/plain; version=0.0.4)");

        app.MapGet("/metrics/summary", async (
            LibraryDbContext db,
            LibraryMetrics metrics,
            DashboardTelemetryService telemetry,
            CancellationToken ct) =>
        {
            var outboxPending = 0;
            var outboxFailed = 0;

            try
            {
                var outbox = await telemetry.GetOutboxSummaryAsync(db, ct);
                outboxPending = outbox.Pending;
                outboxFailed = outbox.Failed;
            }
            catch
            {
                // Keep zero fallback when DB is temporarily unreachable.
            }

            var summary = metrics.GetSummary(outboxPending, outboxFailed);
            return Results.Ok(summary);
        })
        .WithName("GetMetricsSummary")
        .WithTags("Observability")
        .WithSummary("Tóm tắt chỉ số hiệu năng JSON (uptime, throughput, avg/p95 latency, SSE, Idempotency, Outbox)");

        app.MapGet("/events/stream", async (
            HttpContext ctx,
            LibraryEventBus eventBus,
            CancellationToken ct) =>
        {
            ctx.Response.Headers.ContentType = "text/event-stream; charset=utf-8";
            ctx.Response.Headers.CacheControl = "no-cache, no-transform";
            ctx.Response.Headers["X-Accel-Buffering"] = "no";
            ctx.Response.Headers.Connection = "keep-alive";

            var (subscriptionId, reader) = eventBus.Subscribe();
            try
            {
                var connectedPayload = JsonSerializer.Serialize(
                    new { status = "connected", timestampUtc = DateTime.UtcNow },
                    SseJsonOptions);
                await ctx.Response.WriteAsync($"event: connected\ndata: {connectedPayload}\n\n", ct);
                await ctx.Response.Body.FlushAsync(ct);

                while (!ct.IsCancellationRequested)
                {
                    using var heartbeatCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    heartbeatCts.CancelAfter(TimeSpan.FromSeconds(15));

                    bool hasData;
                    try
                    {
                        hasData = await reader.WaitToReadAsync(heartbeatCts.Token);
                    }
                    catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                    {
                        await ctx.Response.WriteAsync(": heartbeat\n\n", ct);
                        await ctx.Response.Body.FlushAsync(ct);
                        continue;
                    }

                    if (!hasData)
                    {
                        break;
                    }

                    while (reader.TryRead(out var evt))
                    {
                        var json = JsonSerializer.Serialize(evt, SseJsonOptions);
                        await ctx.Response.WriteAsync($"event: library-update\ndata: {json}\n\n", ct);
                    }

                    await ctx.Response.Body.FlushAsync(ct);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                // Client disconnected cleanly.
            }
            finally
            {
                eventBus.Unsubscribe(subscriptionId);
            }
        })
        .WithName("StreamLibraryEvents")
        .WithTags("Observability")
        .WithSummary("Luồng sự kiện thời gian thực Server-Sent Events (SSE) phát sự kiện từ API & Worker");

        var diagnostics = app.MapGroup("/diagnostics")
            .WithTags("Diagnostics")
            .AddEndpointFilter<RequireLibrarianEndpointFilter>();

        diagnostics.MapPost("/republish/{reservationId:guid}", async (
            Guid reservationId,
            HttpContext ctx,
            LibraryDbContext db,
            IMessagePublisher publisher,
            LibraryMetrics metrics,
            LibraryEventBus eventBus,
            ILoggerFactory loggerFactory,
            CancellationToken ct) =>
        {
            var logger = loggerFactory.CreateLogger("Library.API.Diagnostics");
            var reservation = await db.Reservations
                .AsNoTracking()
                .FirstOrDefaultAsync(r => r.Id == reservationId, ct);

            if (reservation is null)
            {
                return ApiResponses.Problem(
                    ctx,
                    StatusCodes.Status404NotFound,
                    "Không tìm thấy phiếu",
                    "Không tìm thấy phiếu đặt mượn để phát lặp lại.");
            }

            var cid = !string.IsNullOrWhiteSpace(reservation.CorrelationId)
                ? reservation.CorrelationId
                : ApiResponses.GetCorrelationId(ctx);

            var duplicateMsg = new ReservationRequestedMessage
            {
                ReservationId = reservation.Id,
                BookId = reservation.BookId,
                UserId = reservation.UserId,
                RequestedAt = reservation.CreatedAt,
                CorrelationId = cid
            };

            try
            {
                await publisher.PublishAsync(
                    RabbitMqConstants.ExchangeName,
                    RabbitMqConstants.ReservationRoutingKey,
                    duplicateMsg,
                    cid,
                    retryCount: 0,
                    ct: ct);
                metrics.RecordRabbitMqPublish(true);
            }
            catch (Exception ex)
            {
                metrics.RecordRabbitMqPublish(false);
                logger.LogError(ex, "[CorrelationId: {CorrelationId}] Failed to republish duplicate message for {ReservationId}", cid, reservationId);
                return ApiResponses.Problem(
                    ctx,
                    StatusCodes.Status503ServiceUnavailable,
                    "RabbitMQ tạm thời gián đoạn",
                    "Không thể phát lặp lại bản tin vì RabbitMQ hiện đang ngắt kết nối.");
            }

            var actor = ctx.Items[RequireLibrarianEndpointFilter.StaffUsernameItemKey]?.ToString();
            db.AuditLogs.Add(new AuditLog
            {
                ReservationId = reservation.Id,
                CorrelationId = cid,
                ServiceName = "Library.API",
                EventType = "DuplicateTestSent",
                Message = AuditMessageHelper.ClampMessage(
                    $"Thủ thư '{actor}' phát lặp lại bản tin đặt mượn của phiếu #{reservation.Id.ToString()[..8]} vào RabbitMQ để kiểm chứng Idempotent Consumer.")
            });
            await db.SaveChangesAsync(ct);
            eventBus.NotifyLocalChange();

            return Results.Ok(new
            {
                reservationId = reservation.Id,
                correlationId = cid,
                message = "Đã phát lặp lại thông điệp vào RabbitMQ. Worker sẽ kiểm tra trạng thái và bỏ qua an toàn không trừ kho lần hai."
            });
        })
        .WithName("RepublishDuplicateMessage")
        .WithSummary("Phát lặp lại thông điệp đặt mượn để kiểm chứng Idempotent Consumer (yêu cầu quyền Thủ thư)");

        diagnostics.MapPost("/poison-message", async (
            HttpContext ctx,
            LibraryDbContext db,
            IMessagePublisher publisher,
            LibraryMetrics metrics,
            LibraryEventBus eventBus,
            ILoggerFactory loggerFactory,
            CancellationToken ct) =>
        {
            var logger = loggerFactory.CreateLogger("Library.API.Diagnostics");
            var cid = $"dlq-{Guid.NewGuid().ToString("N")[..8]}";
            const string corruptedPayload = "{ \"corrupted\": true, \"broken_json\": ";

            try
            {
                await publisher.PublishRawAsync(
                    RabbitMqConstants.ExchangeName,
                    RabbitMqConstants.ReservationRoutingKey,
                    corruptedPayload,
                    cid,
                    ct);
                metrics.RecordRabbitMqPublish(true);
            }
            catch (Exception ex)
            {
                metrics.RecordRabbitMqPublish(false);
                logger.LogError(ex, "[CorrelationId: {CorrelationId}] Failed to publish poison diagnostic message", cid);
                return ApiResponses.Problem(
                    ctx,
                    StatusCodes.Status503ServiceUnavailable,
                    "RabbitMQ tạm thời gián đoạn",
                    "Không thể gửi gói tin kiểm thử DLQ vì RabbitMQ hiện đang ngắt kết nối.");
            }

            var actor = ctx.Items[RequireLibrarianEndpointFilter.StaffUsernameItemKey]?.ToString();
            db.AuditLogs.Add(new AuditLog
            {
                CorrelationId = cid,
                ServiceName = "Library.API",
                EventType = "PoisonTestSent",
                Message = AuditMessageHelper.ClampMessage(
                    $"Thủ thư '{actor}' gửi gói tin hỏng định dạng JSON vào {RabbitMqConstants.ExchangeName} để kiểm chứng định tuyến sang Dead Letter Queue.")
            });
            await db.SaveChangesAsync(ct);
            eventBus.NotifyLocalChange();

            return Results.Ok(new
            {
                correlationId = cid,
                deadLetterQueue = RabbitMqConstants.DeadLetterQueueName,
                message = $"Đã đẩy gói tin lỗi vào RabbitMQ. Worker sẽ từ chối (BasicReject) và chuyển sang hàng đợi {RabbitMqConstants.DeadLetterQueueName}."
            });
        })
        .WithName("PublishPoisonMessage")
        .WithSummary("Gửi gói tin hỏng JSON để kiểm chứng định tuyến Dead Letter Queue (yêu cầu quyền Thủ thư)");

        diagnostics.MapPost("/replay-dlq", async (
            HttpContext ctx,
            [FromQuery] int? maxCount,
            [FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Allow)] ReplayDeadLetterRequest? body,
            LibraryDbContext db,
            IMessagePublisher publisher,
            LibraryEventBus eventBus,
            ILoggerFactory loggerFactory,
            CancellationToken ct) =>
        {
            var logger = loggerFactory.CreateLogger("Library.API.Diagnostics");
            var requestedCount = maxCount ?? body?.MaxCount ?? 10;
            if (requestedCount is < 1 or > 100)
            {
                return ApiResponses.Problem(
                    ctx,
                    StatusCodes.Status400BadRequest,
                    "Tham số không hợp lệ",
                    "Số lượng bản tin cần phát lại (maxCount) phải nằm trong khoảng từ 1 đến 100.");
            }

            var cid = ApiResponses.GetCorrelationId(ctx);
            DeadLetterReplayResult replayResult;
            try
            {
                replayResult = await publisher.ReplayDeadLetterQueueAsync(requestedCount, cid, ct);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "[CorrelationId: {CorrelationId}] Failed to replay Dead Letter Queue", cid);
                return ApiResponses.Problem(
                    ctx,
                    StatusCodes.Status503ServiceUnavailable,
                    "RabbitMQ tạm thời gián đoạn",
                    "Không thể phát lại bản tin từ Dead Letter Queue vì RabbitMQ hiện đang ngắt kết nối.");
            }

            var actor = ctx.Items[RequireLibrarianEndpointFilter.StaffUsernameItemKey]?.ToString();
            db.AuditLogs.Add(new AuditLog
            {
                CorrelationId = cid,
                ServiceName = "Library.API",
                EventType = "DeadLetterReplayed",
                Message = AuditMessageHelper.ClampMessage(
                    $"Thủ thư '{actor}' đã phát lại {replayResult.ReplayedCount} bản tin từ '{RabbitMqConstants.DeadLetterQueueName}' về hàng đợi chính (còn lại {replayResult.RemainingDeadLetterMessages} bản tin trong DLQ).")
            });
            await db.SaveChangesAsync(ct);
            eventBus.NotifyLocalChange();

            var responseMessage = replayResult.ReplayedCount > 0
                ? $"Đã phát lại {replayResult.ReplayedCount} bản tin từ {RabbitMqConstants.DeadLetterQueueName} về hàng đợi chính (còn {replayResult.RemainingDeadLetterMessages} bản tin trong DLQ)."
                : $"Hàng đợi {RabbitMqConstants.DeadLetterQueueName} hiện đang trống, không có bản tin nào cần phát lại.";

            return Results.Ok(new
            {
                replayedCount = replayResult.ReplayedCount,
                remainingDeadLetterMessages = replayResult.RemainingDeadLetterMessages,
                deadLetterQueue = RabbitMqConstants.DeadLetterQueueName,
                correlationId = cid,
                message = responseMessage
            });
        })
        .WithName("ReplayDeadLetterQueue")
        .WithSummary("Phát lại các bản tin từ Dead Letter Queue về hàng đợi chính (yêu cầu quyền Thủ thư)");

        return app;
    }
}
