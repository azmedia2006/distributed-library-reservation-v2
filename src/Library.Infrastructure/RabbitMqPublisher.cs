using System.Text;
using System.Text.Json;
using Library.Infrastructure.Messaging;
using Library.Infrastructure.Options;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using RabbitMQ.Client;

namespace Library.Infrastructure;

public record RabbitMqQueueMetrics(
    bool Connected,
    string MainQueueName,
    uint MainQueueMessages,
    uint MainQueueConsumers,
    string DeadLetterQueueName,
    uint DeadLetterMessages);

public record DeadLetterReplayResult(
    int ReplayedCount,
    uint RemainingDeadLetterMessages);

public interface IMessagePublisher
{
    Task PublishAsync<T>(
        string exchange,
        string routingKey,
        T message,
        string? correlationId = null,
        int retryCount = 0,
        CancellationToken ct = default);

    Task PublishRawAsync(
        string exchange,
        string routingKey,
        string rawPayload,
        string? correlationId = null,
        CancellationToken ct = default);

    Task<DeadLetterReplayResult> ReplayDeadLetterQueueAsync(
        int maxCount,
        string correlationId,
        CancellationToken ct = default);

    RabbitMqQueueMetrics GetQueueMetrics();
    bool CheckHealth();
}

public sealed class RabbitMqPublisher(
    IOptions<RabbitMqOptions> options,
    ILogger<RabbitMqPublisher> logger) : IMessagePublisher, IDisposable
{
    private static readonly TimeSpan TelemetryCacheTtl = TimeSpan.FromMilliseconds(1500);
    private static readonly TimeSpan ConnectFailureCooldown = TimeSpan.FromSeconds(3);

    private readonly RabbitMqOptions _options = options.Value;
    private readonly ILogger<RabbitMqPublisher> _logger = logger;

    // _ioLock serializes RabbitMQ.Client IModel operations; _stateLock guards fast in-memory cache/cooldown checks without blocking on TCP I/O.
    private readonly Lock _ioLock = new();
    private readonly Lock _stateLock = new();

    private IConnection? _connection;
    private IModel? _channel;
    private bool _disposed;

    private RabbitMqQueueMetrics? _cachedMetrics;
    private DateTimeOffset _cachedMetricsExpiresAtUtc = DateTimeOffset.MinValue;
    private bool _cachedHealth;
    private DateTimeOffset _cachedHealthExpiresAtUtc = DateTimeOffset.MinValue;
    private DateTimeOffset _connectCooldownUntilUtc = DateTimeOffset.MinValue;

    private static RabbitMqQueueMetrics DisconnectedMetrics() =>
        new(false,
            RabbitMqConstants.ReservationQueueName,
            0,
            0,
            RabbitMqConstants.DeadLetterQueueName,
            0);

    private void InvalidateTelemetryCache()
    {
        lock (_stateLock)
        {
            _cachedMetricsExpiresAtUtc = DateTimeOffset.MinValue;
            _cachedHealthExpiresAtUtc = DateTimeOffset.MinValue;
        }
    }

    private void RecordConnectFailure()
    {
        var now = DateTimeOffset.UtcNow;
        lock (_stateLock)
        {
            _connectCooldownUntilUtc = now + ConnectFailureCooldown;
            _cachedHealth = false;
            _cachedHealthExpiresAtUtc = now + TelemetryCacheTtl;
            _cachedMetrics = DisconnectedMetrics();
            _cachedMetricsExpiresAtUtc = now + TelemetryCacheTtl;
        }
    }

    private bool IsInConnectCooldown(DateTimeOffset now)
    {
        lock (_stateLock)
        {
            return now < _connectCooldownUntilUtc;
        }
    }

    private void EnsureConnectedLocked()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (_connection is { IsOpen: true } && _channel is { IsOpen: true })
        {
            return;
        }

        ResetConnectionLocked();

        var factory = RabbitMqTopology.CreateConnectionFactory(_options, automaticRecovery: false);
        _connection = factory.CreateConnection("library-publisher");
        _channel = _connection.CreateModel();

        RabbitMqTopology.EnsureDeclared(_channel);
        _channel.ConfirmSelect();

        lock (_stateLock)
        {
            _connectCooldownUntilUtc = DateTimeOffset.MinValue;
        }

        _logger.LogInformation(
            "Connected to RabbitMQ ({Host}:{Port}) with Publisher Confirms enabled and topology verified.",
            _options.Host, _options.Port);
    }

    private void ResetConnectionLocked()
    {
        try { _channel?.Dispose(); } catch { /* ignore cleanup error */ }
        try { _connection?.Dispose(); } catch { /* ignore cleanup error */ }
        _channel = null;
        _connection = null;
        InvalidateTelemetryCache();
    }

    public Task PublishAsync<T>(
        string exchange,
        string routingKey,
        T message,
        string? correlationId = null,
        int retryCount = 0,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        var resolvedCorrelationId = AuditMessageHelper.SanitizeCorrelationId(correlationId);
        var body = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(message));
        var confirmTimeout = TimeSpan.FromSeconds(_options.PublishConfirmTimeoutSeconds);

        lock (_ioLock)
        {
            try
            {
                EnsureConnectedLocked();

                var props = _channel!.CreateBasicProperties();
                props.Persistent = true;
                props.ContentType = "application/json";
                props.CorrelationId = resolvedCorrelationId;
                props.Timestamp = new AmqpTimestamp(DateTimeOffset.UtcNow.ToUnixTimeSeconds());
                props.Headers = new Dictionary<string, object>
                {
                    [RabbitMqConstants.RetryHeaderName] = retryCount
                };

                _channel.BasicPublish(
                    exchange: exchange,
                    routingKey: routingKey,
                    mandatory: false,
                    basicProperties: props,
                    body: body);

                _channel.WaitForConfirmsOrDie(confirmTimeout);
                InvalidateTelemetryCache();
            }
            catch
            {
                ResetConnectionLocked();
                RecordConnectFailure();
                throw;
            }
        }

        _logger.LogInformation(
            "[RabbitMQ] Published & confirmed Exchange={Exchange} RoutingKey={RoutingKey} CorrelationId={CorrelationId} Retry={RetryCount}",
            exchange, routingKey, resolvedCorrelationId, retryCount);

        return Task.CompletedTask;
    }

    public Task PublishRawAsync(
        string exchange,
        string routingKey,
        string rawPayload,
        string? correlationId = null,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        var resolvedCorrelationId = AuditMessageHelper.SanitizeCorrelationId(correlationId);
        var body = Encoding.UTF8.GetBytes(rawPayload);
        var confirmTimeout = TimeSpan.FromSeconds(_options.PublishConfirmTimeoutSeconds);

        lock (_ioLock)
        {
            try
            {
                EnsureConnectedLocked();

                var props = _channel!.CreateBasicProperties();
                props.Persistent = true;
                props.ContentType = "application/json";
                props.CorrelationId = resolvedCorrelationId;
                props.Timestamp = new AmqpTimestamp(DateTimeOffset.UtcNow.ToUnixTimeSeconds());

                _channel.BasicPublish(
                    exchange: exchange,
                    routingKey: routingKey,
                    mandatory: false,
                    basicProperties: props,
                    body: body);

                _channel.WaitForConfirmsOrDie(confirmTimeout);
                InvalidateTelemetryCache();
            }
            catch
            {
                ResetConnectionLocked();
                RecordConnectFailure();
                throw;
            }
        }

        _logger.LogInformation(
            "[RabbitMQ] Published & confirmed raw payload Exchange={Exchange} RoutingKey={RoutingKey} CorrelationId={CorrelationId}",
            exchange, routingKey, resolvedCorrelationId);

        return Task.CompletedTask;
    }

    public Task<DeadLetterReplayResult> ReplayDeadLetterQueueAsync(
        int maxCount,
        string correlationId,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        var limit = Math.Clamp(maxCount, 1, 100);
        var fallbackCorrelationId = AuditMessageHelper.SanitizeCorrelationId(correlationId);
        var confirmTimeout = TimeSpan.FromSeconds(_options.PublishConfirmTimeoutSeconds);
        var replayed = 0;
        uint remaining = 0;

        lock (_ioLock)
        {
            try
            {
                EnsureConnectedLocked();

                // Pull up to the current DLQ depth FIRST before republishing so a poison message rejected
                // back into DLQ by Worker cannot be re-popped multiple times inside the same replay batch.
                var initialDlq = _channel!.QueueDeclarePassive(RabbitMqConstants.DeadLetterQueueName);
                var targetCount = (int)Math.Min((uint)limit, initialDlq.MessageCount);
                var batch = new List<BasicGetResult>(targetCount);

                for (var i = 0; i < targetCount; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    var delivery = _channel.BasicGet(RabbitMqConstants.DeadLetterQueueName, autoAck: false);
                    if (delivery is null)
                    {
                        break;
                    }

                    batch.Add(delivery);
                }

                for (var idx = 0; idx < batch.Count; idx++)
                {
                    var delivery = batch[idx];
                    ct.ThrowIfCancellationRequested();

                    var messageCorrelationId = AuditMessageHelper.SanitizeCorrelationId(
                        string.IsNullOrWhiteSpace(delivery.BasicProperties?.CorrelationId)
                            ? fallbackCorrelationId
                            : delivery.BasicProperties.CorrelationId);

                    var props = _channel.CreateBasicProperties();
                    props.Persistent = true;
                    props.ContentType = delivery.BasicProperties?.ContentType ?? "application/json";
                    props.CorrelationId = messageCorrelationId;
                    props.Timestamp = new AmqpTimestamp(DateTimeOffset.UtcNow.ToUnixTimeSeconds());
                    props.Headers = new Dictionary<string, object>
                    {
                        [RabbitMqConstants.RetryHeaderName] = 0,
                        [RabbitMqConstants.ReplayedFromDlqHeaderName] = true
                    };

                    try
                    {
                        _channel.BasicPublish(
                            exchange: RabbitMqConstants.ExchangeName,
                            routingKey: RabbitMqConstants.ReservationRoutingKey,
                            mandatory: false,
                            basicProperties: props,
                            body: delivery.Body);

                        _channel.WaitForConfirmsOrDie(confirmTimeout);
                        _channel.BasicAck(delivery.DeliveryTag, multiple: false);
                        replayed++;
                    }
                    catch
                    {
                        for (var r = idx; r < batch.Count; r++)
                        {
                            try
                            {
                                if (_channel.IsOpen)
                                {
                                    _channel.BasicNack(batch[r].DeliveryTag, multiple: false, requeue: true);
                                }
                            }
                            catch
                            {
                                // Connection already dropped; broker will requeue unacked deliveries.
                            }
                        }

                        throw;
                    }
                }

                var dlqOk = _channel.QueueDeclarePassive(RabbitMqConstants.DeadLetterQueueName);
                remaining = dlqOk.MessageCount;
                InvalidateTelemetryCache();
            }
            catch
            {
                ResetConnectionLocked();
                RecordConnectFailure();
                throw;
            }
        }

        _logger.LogInformation(
            "[CorrelationId: {CorrelationId}] Replayed {Replayed} message(s) from '{Dlq}' to '{Exchange}/{RoutingKey}'. Remaining in DLQ: {Remaining}.",
            fallbackCorrelationId, replayed, RabbitMqConstants.DeadLetterQueueName,
            RabbitMqConstants.ExchangeName, RabbitMqConstants.ReservationRoutingKey, remaining);

        return Task.FromResult(new DeadLetterReplayResult(replayed, remaining));
    }

    public RabbitMqQueueMetrics GetQueueMetrics()
    {
        var now = DateTimeOffset.UtcNow;
        lock (_stateLock)
        {
            if (_cachedMetrics is not null && now < _cachedMetricsExpiresAtUtc)
            {
                return _cachedMetrics;
            }
        }

        if (IsInConnectCooldown(now))
        {
            return DisconnectedMetrics();
        }

        try
        {
            RabbitMqQueueMetrics fresh;
            lock (_ioLock)
            {
                var afterLockNow = DateTimeOffset.UtcNow;
                lock (_stateLock)
                {
                    if (_cachedMetrics is not null && afterLockNow < _cachedMetricsExpiresAtUtc)
                    {
                        return _cachedMetrics;
                    }
                }

                EnsureConnectedLocked();
                var mainOk = _channel!.QueueDeclarePassive(RabbitMqConstants.ReservationQueueName);
                var dlqOk = _channel.QueueDeclarePassive(RabbitMqConstants.DeadLetterQueueName);

                fresh = new RabbitMqQueueMetrics(
                    true,
                    RabbitMqConstants.ReservationQueueName,
                    mainOk.MessageCount,
                    mainOk.ConsumerCount,
                    RabbitMqConstants.DeadLetterQueueName,
                    dlqOk.MessageCount);
            }

            var updatedAt = DateTimeOffset.UtcNow;
            lock (_stateLock)
            {
                _cachedMetrics = fresh;
                _cachedMetricsExpiresAtUtc = updatedAt + TelemetryCacheTtl;
                _cachedHealth = true;
                _cachedHealthExpiresAtUtc = updatedAt + TelemetryCacheTtl;
            }

            return fresh;
        }
        catch (Exception ex)
        {
            lock (_ioLock)
            {
                ResetConnectionLocked();
            }

            RecordConnectFailure();
            _logger.LogWarning("Unable to inspect RabbitMQ queue metrics: {Message}", ex.Message);
            return DisconnectedMetrics();
        }
    }

    public bool CheckHealth()
    {
        var now = DateTimeOffset.UtcNow;
        lock (_stateLock)
        {
            if (now < _cachedHealthExpiresAtUtc)
            {
                return _cachedHealth;
            }
        }

        if (IsInConnectCooldown(now))
        {
            return false;
        }

        try
        {
            bool healthy;
            lock (_ioLock)
            {
                var afterLockNow = DateTimeOffset.UtcNow;
                lock (_stateLock)
                {
                    if (afterLockNow < _cachedHealthExpiresAtUtc)
                    {
                        return _cachedHealth;
                    }
                }

                EnsureConnectedLocked();
                healthy = _connection is { IsOpen: true } && _channel is { IsOpen: true };
            }

            lock (_stateLock)
            {
                _cachedHealth = healthy;
                _cachedHealthExpiresAtUtc = DateTimeOffset.UtcNow + TelemetryCacheTtl;
            }

            return healthy;
        }
        catch (Exception ex)
        {
            lock (_ioLock)
            {
                ResetConnectionLocked();
            }

            RecordConnectFailure();
            _logger.LogWarning("RabbitMQ health check failed: {Message}", ex.Message);
            return false;
        }
    }

    public void Dispose()
    {
        lock (_ioLock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            ResetConnectionLocked();
        }
    }
}
