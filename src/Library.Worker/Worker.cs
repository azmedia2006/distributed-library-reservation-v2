using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using Library.Domain;
using Library.Infrastructure;
using Library.Infrastructure.Messaging;
using Library.Infrastructure.Options;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;

namespace Library.Worker;

public sealed class Worker(
    ILogger<Worker> logger,
    IOptions<RabbitMqOptions> rabbitMqOptions,
    IOptions<WorkerOptions> workerOptions,
    IServiceProvider serviceProvider,
    IMessagePublisher publisher) : BackgroundService
{
    private readonly ILogger<Worker> _logger = logger;
    private readonly RabbitMqOptions _rabbitMqOptions = rabbitMqOptions.Value;
    private readonly WorkerOptions _workerOptions = workerOptions.Value;
    private readonly IServiceProvider _serviceProvider = serviceProvider;
    private readonly IMessagePublisher _publisher = publisher;

    // RabbitMQ.Client IModel is not thread-safe; serialize Ack/Nack/Reject and reconnect disposal under one lock.
    private readonly Lock _channelLock = new();
    private readonly ConcurrentDictionary<Guid, DateTime> _outboxNextRetryUtc = new();
    private IConnection? _connection;
    private IModel? _channel;

    public override Task StartAsync(CancellationToken cancellationToken)
    {
        _logger.LogInformation(
            "Reservation Worker starting (RabbitMQ={Host}:{Port}, OutboxPoll={Recovery}s, FallbackPoll={Fallback}s, HoldExpiry={HoldHours}h, LoanDue={LoanDays}d)...",
            _rabbitMqOptions.Host,
            _rabbitMqOptions.Port,
            _workerOptions.RecoveryPollIntervalSeconds,
            _workerOptions.FallbackPollIntervalSeconds,
            _workerOptions.HoldExpiryHours,
            _workerOptions.LoanDurationDays);
        return base.StartAsync(cancellationToken);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var consumerTask = RunRabbitMqConsumerLoopAsync(stoppingToken);
        var outboxRecoveryTask = RunOutboxAndRecoveryLoopAsync(stoppingToken);
        var holdExpiryTask = RunHoldExpiryLoopAsync(stoppingToken);

        await Task.WhenAll(consumerTask, outboxRecoveryTask, holdExpiryTask);
    }

    private async Task RunRabbitMqConsumerLoopAsync(CancellationToken stoppingToken)
    {
        var wasDisconnectedLogged = false;

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (!IsConsumerConnected())
                {
                    ConnectAndSubscribe(stoppingToken);
                    wasDisconnectedLogged = false;
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                CloseConsumerChannelSafe();

                if (!wasDisconnectedLogged)
                {
                    _logger.LogWarning(
                        "RabbitMQ unavailable ({Host}:{Port}): {Message}. Worker will keep retrying every {Interval}s while DB fallback loop processes Pending reservations.",
                        _rabbitMqOptions.Host,
                        _rabbitMqOptions.Port,
                        ex.Message,
                        _workerOptions.RabbitMqReconnectIntervalSeconds);
                    wasDisconnectedLogged = true;
                }
                else
                {
                    _logger.LogDebug("RabbitMQ reconnect retry failed: {Message}", ex.Message);
                }
            }

            try
            {
                await Task.Delay(TimeSpan.FromSeconds(_workerOptions.RabbitMqReconnectIntervalSeconds), stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
        }
    }

    private async Task RunOutboxAndRecoveryLoopAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(2), stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            return;
        }

        while (!stoppingToken.IsCancellationRequested)
        {
            var mqConnected = IsConsumerConnected();
            var pollDelaySeconds = mqConnected
                ? _workerOptions.RecoveryPollIntervalSeconds
                : _workerOptions.FallbackPollIntervalSeconds;

            try
            {
                if (mqConnected)
                {
                    await DispatchOutboxMessagesAsync(stoppingToken);
                    await RepublishOrphanStalePendingAsync(stoppingToken);
                }
                else
                {
                    await FallbackProcessPendingDirectlyAsync(stoppingToken);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Outbox/recovery sweep warning: {Message}", ex.Message);
            }

            try
            {
                await Task.Delay(TimeSpan.FromSeconds(pollDelaySeconds), stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
        }
    }

    private async Task RunHoldExpiryLoopAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(10), stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            return;
        }

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                using var scope = _serviceProvider.CreateScope();
                var reservationService = scope.ServiceProvider.GetRequiredService<IReservationService>();
                var released = await reservationService.ExpireStaleHoldsAsync(stoppingToken);
                if (released > 0)
                {
                    _logger.LogInformation("Hold expiry sweep automatically released {Count} expired reservation hold(s).", released);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Hold expiry sweep warning: {Message}", ex.Message);
            }

            try
            {
                await Task.Delay(TimeSpan.FromSeconds(_workerOptions.HoldExpirySweepIntervalSeconds), stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
        }
    }

    private bool IsConsumerConnected()
    {
        lock (_channelLock)
        {
            return _connection is { IsOpen: true } && _channel is { IsOpen: true };
        }
    }

    private void CloseConsumerChannelSafe()
    {
        lock (_channelLock)
        {
            try { _channel?.Dispose(); } catch { /* ignore cleanup error */ }
            try { _connection?.Dispose(); } catch { /* ignore cleanup error */ }
            _channel = null;
            _connection = null;
        }
    }

    private void ConnectAndSubscribe(CancellationToken stoppingToken)
    {
        lock (_channelLock)
        {
            if (_connection is { IsOpen: true } && _channel is { IsOpen: true })
            {
                return;
            }

            try { _channel?.Dispose(); } catch { /* ignore */ }
            try { _connection?.Dispose(); } catch { /* ignore */ }
            _channel = null;
            _connection = null;

            var factory = RabbitMqTopology.CreateConnectionFactory(_rabbitMqOptions, automaticRecovery: false);
            var connection = factory.CreateConnection("library-reservation-worker");
            var channel = connection.CreateModel();

            RabbitMqTopology.EnsureDeclared(channel);
            channel.BasicQos(prefetchSize: 0, prefetchCount: 1, global: false);

            connection.ConnectionShutdown += (_, args) =>
            {
                _logger.LogWarning("RabbitMQ worker connection closed: {ReplyText}", args.ReplyText);
            };
            channel.ModelShutdown += (_, args) =>
            {
                _logger.LogWarning("RabbitMQ worker channel closed: {ReplyText}", args.ReplyText);
            };

            var consumer = new AsyncEventingBasicConsumer(channel);
            consumer.Received += (_, ea) => HandleReceivedDeliveryAsync(channel, ea, stoppingToken);

            channel.BasicConsume(
                queue: RabbitMqConstants.ReservationQueueName,
                autoAck: false,
                consumer: consumer);

            _connection = connection;
            _channel = channel;

            _logger.LogInformation(
                "Worker subscribed to queue '{Queue}' (DLQ: '{Dlq}'). Waiting for reservation requests...",
                RabbitMqConstants.ReservationQueueName,
                RabbitMqConstants.DeadLetterQueueName);
        }
    }

    private async Task HandleReceivedDeliveryAsync(
        IModel deliveryChannel,
        BasicDeliverEventArgs ea,
        CancellationToken stoppingToken)
    {
        var correlationId = AuditMessageHelper.SanitizeCorrelationId(ea.BasicProperties?.CorrelationId);
        var retryCount = GetRetryCount(ea.BasicProperties);
        var maxRetries = _rabbitMqOptions.MaxRetryCount;

        try
        {
            var json = Encoding.UTF8.GetString(ea.Body.ToArray());

            using (_logger.BeginScope("CorrelationId:{CorrelationId}", correlationId))
            {
                _logger.LogInformation(
                    "[Worker] [Step 3/4 Consumed] CorrelationId={CorrelationId} Queue={Queue} Attempt={Attempt}/{MaxAttempts} Payload={Json}",
                    correlationId, RabbitMqConstants.ReservationQueueName, retryCount + 1, maxRetries + 1, json);

                ReservationRequestedMessage? message;
                try
                {
                    message = JsonSerializer.Deserialize<ReservationRequestedMessage>(json);
                }
                catch (JsonException jsonEx)
                {
                    _logger.LogError(
                        jsonEx,
                        "[Worker] [DLQ] CorrelationId={CorrelationId} Malformed JSON -> BasicReject(requeue=false) to {Dlq}",
                        correlationId, RabbitMqConstants.DeadLetterQueueName);

                    await RecordWorkerAuditAsync(
                        null,
                        correlationId,
                        "DeadLetterRouted",
                        $"Phát hiện gói tin hỏng định dạng JSON — đã từ chối (BasicReject) và chuyển sang '{RabbitMqConstants.DeadLetterQueueName}'.",
                        stoppingToken);

                    SafeBasicReject(deliveryChannel, ea.DeliveryTag, requeue: false);
                    return;
                }

                if (message is null || message.ReservationId == Guid.Empty)
                {
                    _logger.LogWarning(
                        "[Worker] [DLQ] CorrelationId={CorrelationId} Missing ReservationId -> BasicReject(requeue=false) to {Dlq}",
                        correlationId, RabbitMqConstants.DeadLetterQueueName);

                    await RecordWorkerAuditAsync(
                        null,
                        correlationId,
                        "DeadLetterRouted",
                        $"Gói tin thiếu ReservationId hợp lệ — đã cô lập sang '{RabbitMqConstants.DeadLetterQueueName}'.",
                        stoppingToken);

                    SafeBasicReject(deliveryChannel, ea.DeliveryTag, requeue: false);
                    return;
                }

                try
                {
                    using var scope = _serviceProvider.CreateScope();
                    var reservationService = scope.ServiceProvider.GetRequiredService<IReservationService>();
                    var result = await reservationService.ProcessReservationAsync(message, correlationId, stoppingToken);

                    if (result.Outcome == ReservationProcessOutcome.NotFound)
                    {
                        await HandleRetryOrDeadLetterAsync(
                            deliveryChannel,
                            ea.DeliveryTag,
                            message,
                            correlationId,
                            retryCount,
                            "Không tìm thấy bản ghi phiếu trong DB",
                            stoppingToken);
                        return;
                    }

                    SafeBasicAck(deliveryChannel, ea.DeliveryTag);
                    _logger.LogInformation(
                        "[Worker] [Step 4/4 Acked] CorrelationId={CorrelationId} ReservationId={ReservationId} BookId={BookId} Outcome={Outcome} Status={Status} AvailableCopies={AvailableCopies}",
                        correlationId, message.ReservationId, message.BookId, result.Outcome, result.Reservation?.Status, result.AvailableCopies);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    _logger.LogInformation(
                        "[CorrelationId: {CorrelationId}] Worker shutting down while processing Reservation {ReservationId}; requeuing delivery.",
                        correlationId, message.ReservationId);
                    SafeBasicNack(deliveryChannel, ea.DeliveryTag, requeue: true);
                }
                catch (Exception ex)
                {
                    _logger.LogError(
                        ex,
                        "[CorrelationId: {CorrelationId}] Transient error processing Reservation {ReservationId}",
                        correlationId, message.ReservationId);

                    await HandleRetryOrDeadLetterAsync(
                        deliveryChannel,
                        ea.DeliveryTag,
                        message,
                        correlationId,
                        retryCount,
                        ex.Message,
                        stoppingToken);
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            SafeBasicNack(deliveryChannel, ea.DeliveryTag, requeue: true);
        }
        catch (Exception fatalEx)
        {
            _logger.LogError(
                fatalEx,
                "[CorrelationId: {CorrelationId}] Unhandled error in RabbitMQ consumer handler; requeuing delivery.",
                correlationId);
            SafeBasicNack(deliveryChannel, ea.DeliveryTag, requeue: true);
        }
    }

    private async Task HandleRetryOrDeadLetterAsync(
        IModel deliveryChannel,
        ulong deliveryTag,
        ReservationRequestedMessage message,
        string correlationId,
        int currentRetryCount,
        string reason,
        CancellationToken ct)
    {
        var maxRetries = _rabbitMqOptions.MaxRetryCount;

        if (currentRetryCount < maxRetries)
        {
            var nextRetry = currentRetryCount + 1;
            var delaySeconds = Math.Pow(2, currentRetryCount);
            _logger.LogWarning(
                "[Worker] [Retry] CorrelationId={CorrelationId} ReservationId={ReservationId} NextAttempt={NextRetry}/{MaxRetries} Delay={Delay}s Reason={Reason}",
                correlationId, message.ReservationId, nextRetry, maxRetries, delaySeconds, reason);

            await RecordWorkerAuditAsync(
                message.ReservationId,
                correlationId,
                "WorkerRetryScheduled",
                $"Thử lại lần {nextRetry}/{maxRetries} sau {delaySeconds}s do lỗi tạm thời: {reason}",
                ct);

            try
            {
                await Task.Delay(TimeSpan.FromSeconds(delaySeconds), ct);
                await _publisher.PublishAsync(
                    RabbitMqConstants.ExchangeName,
                    RabbitMqConstants.ReservationRoutingKey,
                    message,
                    correlationId,
                    nextRetry,
                    ct);

                SafeBasicAck(deliveryChannel, deliveryTag);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                SafeBasicNack(deliveryChannel, deliveryTag, requeue: true);
            }
            catch (Exception publishEx)
            {
                _logger.LogError(
                    publishEx,
                    "[CorrelationId: {CorrelationId}] Failed to publish retry {NextRetry} for Reservation {ReservationId}; requeuing original delivery.",
                    correlationId, nextRetry, message.ReservationId);
                SafeBasicNack(deliveryChannel, deliveryTag, requeue: true);
            }
        }
        else
        {
            await RecordWorkerAuditAsync(
                message.ReservationId,
                correlationId,
                "DeadLetterRouted",
                $"Đã vượt quá {maxRetries} lần thử lại ({reason}) — chuyển thông điệp sang '{RabbitMqConstants.DeadLetterQueueName}'.",
                ct);

            SafeBasicReject(deliveryChannel, deliveryTag, requeue: false);
            _logger.LogError(
                "[Worker] [DLQ] CorrelationId={CorrelationId} ReservationId={ReservationId} MaxRetries={MaxRetries} Reason={Reason} -> Routed to {Dlq}",
                correlationId, message.ReservationId, maxRetries, reason, RabbitMqConstants.DeadLetterQueueName);
        }
    }

    private async Task DispatchOutboxMessagesAsync(CancellationToken ct)
    {
        var graceCutoff = DateTime.UtcNow.AddSeconds(-2);
        var maxRetries = _workerOptions.OutboxMaxRetries;

        List<OutboxDispatchItem> pendingOutbox;
        using (var queryScope = _serviceProvider.CreateScope())
        {
            var db = queryScope.ServiceProvider.GetRequiredService<LibraryDbContext>();
            pendingOutbox = await db.OutboxMessages
                .AsNoTracking()
                .Where(o => o.ProcessedAtUtc == null &&
                            o.RetryCount < maxRetries &&
                            o.CreatedAtUtc <= graceCutoff)
                .OrderBy(o => o.CreatedAtUtc)
                .Take(_workerOptions.RecoveryBatchSize)
                .Select(o => new OutboxDispatchItem(o.Id, o.AggregateId, o.EventType, o.Payload, o.CorrelationId, o.RetryCount, o.CreatedAtUtc))
                .ToListAsync(ct);
        }

        foreach (var item in pendingOutbox)
        {
            ct.ThrowIfCancellationRequested();
            var corrId = AuditMessageHelper.SanitizeCorrelationId(item.CorrelationId);

            // Exponential backoff measured from the last failed relay attempt (not original CreatedAtUtc).
            if (_outboxNextRetryUtc.TryGetValue(item.Id, out var nextRetryUtc) && DateTime.UtcNow < nextRetryUtc)
            {
                continue;
            }

            try
            {
                var payloadMsg = JsonSerializer.Deserialize<ReservationRequestedMessage>(item.Payload);
                if (payloadMsg is not null)
                {
                    await _publisher.PublishAsync(
                        RabbitMqConstants.ExchangeName,
                        RabbitMqConstants.ReservationRoutingKey,
                        payloadMsg,
                        corrId,
                        retryCount: 0,
                        ct: ct);
                }
                else
                {
                    await _publisher.PublishRawAsync(
                        RabbitMqConstants.ExchangeName,
                        RabbitMqConstants.ReservationRoutingKey,
                        item.Payload,
                        corrId,
                        ct);
                }

                using var updateScope = _serviceProvider.CreateScope();
                var db = updateScope.ServiceProvider.GetRequiredService<LibraryDbContext>();
                var now = DateTime.UtcNow;

                if (db.Database.IsRelational())
                {
                    await db.OutboxMessages
                        .Where(o => o.Id == item.Id && o.ProcessedAtUtc == null)
                        .ExecuteUpdateAsync(s => s
                            .SetProperty(o => o.ProcessedAtUtc, now)
                            .SetProperty(o => o.LastError, (string?)null), ct);

                    await db.Reservations
                        .Where(r => r.Id == item.AggregateId && !r.PublishedToQueue)
                        .ExecuteUpdateAsync(s => s.SetProperty(r => r.PublishedToQueue, true), ct);
                }

                _outboxNextRetryUtc.TryRemove(item.Id, out _);

                _logger.LogInformation(
                    "[CorrelationId: {CorrelationId}] Outbox Relay dispatched message {OutboxId} for Reservation {ReservationId} to RabbitMQ.",
                    corrId, item.Id, item.AggregateId);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                var nextRetry = item.RetryCount + 1;
                var errorText = AuditMessageHelper.ClampMessage(ex.Message, 480);

                using var errScope = _serviceProvider.CreateScope();
                var db = errScope.ServiceProvider.GetRequiredService<LibraryDbContext>();
                if (db.Database.IsRelational())
                {
                    await db.OutboxMessages
                        .Where(o => o.Id == item.Id && o.ProcessedAtUtc == null)
                        .ExecuteUpdateAsync(s => s
                            .SetProperty(o => o.RetryCount, nextRetry)
                            .SetProperty(o => o.LastError, errorText), ct);
                }

                if (nextRetry >= maxRetries)
                {
                    _outboxNextRetryUtc.TryRemove(item.Id, out _);
                }
                else
                {
                    var backoffSeconds = Math.Min(60, Math.Pow(2, nextRetry));
                    _outboxNextRetryUtc[item.Id] = DateTime.UtcNow.AddSeconds(backoffSeconds);
                }

                _logger.LogWarning(
                    ex,
                    "[CorrelationId: {CorrelationId}] Outbox Relay failed for {OutboxId} (Retry {Retry}/{MaxRetries}): {Message}",
                    corrId, item.Id, nextRetry, maxRetries, ex.Message);
            }
        }
    }

    private async Task RepublishOrphanStalePendingAsync(CancellationToken ct)
    {
        var staleCutoff = DateTime.UtcNow.AddSeconds(-_workerOptions.StalePendingThresholdSeconds);

        List<PendingReservationItem> candidates;
        using (var queryScope = _serviceProvider.CreateScope())
        {
            var db = queryScope.ServiceProvider.GetRequiredService<LibraryDbContext>();
            candidates = await db.Reservations
                .AsNoTracking()
                .Where(r => r.Status == ReservationStatus.Pending &&
                            r.CreatedAt <= staleCutoff &&
                            !db.OutboxMessages.Any(o => o.AggregateId == r.Id && o.ProcessedAtUtc == null))
                .OrderBy(r => r.CreatedAt)
                .Take(_workerOptions.RecoveryBatchSize)
                .Select(r => new PendingReservationItem(r.Id, r.BookId, r.UserId, r.CreatedAt, r.CorrelationId))
                .ToListAsync(ct);
        }

        foreach (var item in candidates)
        {
            ct.ThrowIfCancellationRequested();
            var corrId = AuditMessageHelper.SanitizeCorrelationId(item.CorrelationId);

            try
            {
                var msg = new ReservationRequestedMessage
                {
                    ReservationId = item.Id,
                    BookId = item.BookId,
                    UserId = item.UserId,
                    RequestedAt = item.CreatedAt,
                    CorrelationId = corrId
                };

                await _publisher.PublishAsync(
                    RabbitMqConstants.ExchangeName,
                    RabbitMqConstants.ReservationRoutingKey,
                    msg,
                    corrId,
                    retryCount: 0,
                    ct: ct);

                using var updateScope = _serviceProvider.CreateScope();
                var db = updateScope.ServiceProvider.GetRequiredService<LibraryDbContext>();
                if (db.Database.IsRelational())
                {
                    await db.Reservations
                        .Where(r => r.Id == item.Id && !r.PublishedToQueue)
                        .ExecuteUpdateAsync(s => s.SetProperty(r => r.PublishedToQueue, true), ct);
                }

                _logger.LogInformation(
                    "[CorrelationId: {CorrelationId}] Re-published stale Pending reservation {ReservationId} to RabbitMQ.",
                    corrId, item.Id);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(
                    ex,
                    "[CorrelationId: {CorrelationId}] Failed to re-publish stale Pending reservation {ReservationId}: {Message}",
                    corrId, item.Id, ex.Message);
            }
        }
    }

    private async Task FallbackProcessPendingDirectlyAsync(CancellationToken ct)
    {
        List<PendingReservationItem> pendingItems;
        using (var queryScope = _serviceProvider.CreateScope())
        {
            var db = queryScope.ServiceProvider.GetRequiredService<LibraryDbContext>();
            pendingItems = await db.Reservations
                .AsNoTracking()
                .Where(r => r.Status == ReservationStatus.Pending)
                .OrderBy(r => r.CreatedAt)
                .Take(_workerOptions.RecoveryBatchSize)
                .Select(r => new PendingReservationItem(r.Id, r.BookId, r.UserId, r.CreatedAt, r.CorrelationId))
                .ToListAsync(ct);
        }

        foreach (var item in pendingItems)
        {
            ct.ThrowIfCancellationRequested();
            var corrId = AuditMessageHelper.SanitizeCorrelationId(item.CorrelationId);

            try
            {
                using var itemScope = _serviceProvider.CreateScope();
                var reservationService = itemScope.ServiceProvider.GetRequiredService<IReservationService>();
                var db = itemScope.ServiceProvider.GetRequiredService<LibraryDbContext>();

                _logger.LogInformation(
                    "[CorrelationId: {CorrelationId}] RabbitMQ offline — directly processing Pending reservation {ReservationId} via fallback loop.",
                    corrId, item.Id);

                var msg = new ReservationRequestedMessage
                {
                    ReservationId = item.Id,
                    BookId = item.BookId,
                    UserId = item.UserId,
                    RequestedAt = item.CreatedAt,
                    CorrelationId = corrId
                };

                await reservationService.ProcessReservationAsync(msg, corrId, ct);

                // Mark matching OutboxMessage as processed so Outbox stays clean in SQLite/offline mode.
                if (db.Database.IsRelational())
                {
                    var now = DateTime.UtcNow;
                    await db.OutboxMessages
                        .Where(o => o.AggregateId == item.Id && o.ProcessedAtUtc == null)
                        .ExecuteUpdateAsync(s => s
                            .SetProperty(o => o.ProcessedAtUtc, now)
                            .SetProperty(o => o.LastError, (string?)null), ct);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogError(
                    ex,
                    "[CorrelationId: {CorrelationId}] Fallback direct processing failed for Pending reservation {ReservationId}: {Message}",
                    corrId, item.Id, ex.Message);
            }
        }
    }

    private async Task RecordWorkerAuditAsync(
        Guid? reservationId,
        string correlationId,
        string eventType,
        string message,
        CancellationToken ct)
    {
        try
        {
            using var scope = _serviceProvider.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<LibraryDbContext>();
            db.AuditLogs.Add(new AuditLog
            {
                ReservationId = reservationId,
                CorrelationId = AuditMessageHelper.SanitizeCorrelationId(correlationId),
                ServiceName = "Library.Worker",
                EventType = eventType,
                Message = AuditMessageHelper.ClampMessage(message)
            });
            await db.SaveChangesAsync(ct);
        }
        catch (Exception ex)
        {
            _logger.LogWarning("Could not write worker audit log: {Message}", ex.Message);
        }
    }

    private void SafeBasicAck(IModel channel, ulong deliveryTag)
    {
        lock (_channelLock)
        {
            try
            {
                if (channel.IsOpen)
                {
                    channel.BasicAck(deliveryTag: deliveryTag, multiple: false);
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning("SafeBasicAck failed (deliveryTag {Tag}): {Message}", deliveryTag, ex.Message);
            }
        }
    }

    private void SafeBasicNack(IModel channel, ulong deliveryTag, bool requeue)
    {
        lock (_channelLock)
        {
            try
            {
                if (channel.IsOpen)
                {
                    channel.BasicNack(deliveryTag: deliveryTag, multiple: false, requeue: requeue);
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning("SafeBasicNack failed (deliveryTag {Tag}): {Message}", deliveryTag, ex.Message);
            }
        }
    }

    private void SafeBasicReject(IModel channel, ulong deliveryTag, bool requeue)
    {
        lock (_channelLock)
        {
            try
            {
                if (channel.IsOpen)
                {
                    channel.BasicReject(deliveryTag: deliveryTag, requeue: requeue);
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning("SafeBasicReject failed (deliveryTag {Tag}): {Message}", deliveryTag, ex.Message);
            }
        }
    }

    public static int GetRetryCount(IBasicProperties? props)
    {
        if (props?.Headers is null ||
            !props.Headers.TryGetValue(RabbitMqConstants.RetryHeaderName, out var raw) ||
            raw is null)
        {
            return 0;
        }

        return raw switch
        {
            int i => i,
            long l => (int)l,
            short s => s,
            byte b => b,
            sbyte sb => sb,
            byte[] bytes when int.TryParse(Encoding.UTF8.GetString(bytes), out var parsed) => parsed,
            string str when int.TryParse(str, out var parsed) => parsed,
            _ => 0
        };
    }

    public override void Dispose()
    {
        CloseConsumerChannelSafe();
        base.Dispose();
    }

    private readonly record struct PendingReservationItem(
        Guid Id,
        Guid BookId,
        Guid UserId,
        DateTime CreatedAt,
        string? CorrelationId);

    private readonly record struct OutboxDispatchItem(
        Guid Id,
        Guid AggregateId,
        string EventType,
        string Payload,
        string CorrelationId,
        int RetryCount,
        DateTime CreatedAtUtc);
}
