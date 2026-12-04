using System.Diagnostics.Metrics;
using System.Globalization;
using System.Text;

namespace Library.API.Observability;

public sealed record MetricsSummaryDto(
    long UptimeSeconds,
    long TotalRequests,
    long ErrorRequests,
    double AverageLatencyMs,
    double P95LatencyMs,
    long ActiveSseConnections,
    long ReservationsCreated,
    long IdempotencyReplays,
    long RabbitmqPublishSucceeded,
    long RabbitmqPublishFailed,
    int OutboxPending,
    int OutboxFailed,
    DateTime TimestampUtc);

public sealed class LibraryMetrics : IDisposable
{
    public const string MeterName = "Library.DistributedSystem";

    private const int RingBufferCapacity = 512;

    private readonly DateTimeOffset _startedAtUtc = DateTimeOffset.UtcNow;
    private readonly Meter _meter = new(MeterName, "3.0.0");
    private readonly Counter<long> _httpRequestsCounter;
    private readonly Counter<long> _httpErrorsCounter;
    private readonly Histogram<double> _httpRequestDurationMs;
    private readonly Counter<long> _reservationsCreatedCounter;
    private readonly Counter<long> _idempotencyReplaysCounter;
    private readonly Counter<long> _rabbitmqPublishSucceededCounter;
    private readonly Counter<long> _rabbitmqPublishFailedCounter;
    private readonly UpDownCounter<long> _activeSseConnectionsCounter;

    private readonly Lock _latencyLock = new();
    private readonly double[] _latencySamples = new double[RingBufferCapacity];
    private int _latencyWriteIndex;
    private int _latencySampleCount;

    private long _totalRequests;
    private long _errorRequests;
    private long _activeSseConnections;
    private long _reservationsCreated;
    private long _idempotencyReplays;
    private long _rabbitmqPublishSucceeded;
    private long _rabbitmqPublishFailed;

    public LibraryMetrics()
    {
        _httpRequestsCounter = _meter.CreateCounter<long>("library_http_requests_total", "requests", "Total HTTP requests processed by Library.API.");
        _httpErrorsCounter = _meter.CreateCounter<long>("library_http_errors_total", "requests", "Total HTTP 5xx error responses.");
        _httpRequestDurationMs = _meter.CreateHistogram<double>("library_http_request_duration_ms", "ms", "HTTP request execution latency in milliseconds.");
        _reservationsCreatedCounter = _meter.CreateCounter<long>("library_reservations_created_total", "reservations", "Total reservations accepted by Library.API.");
        _idempotencyReplaysCounter = _meter.CreateCounter<long>("library_idempotency_replays_total", "requests", "Total idempotent replay hits via Idempotency-Key.");
        _rabbitmqPublishSucceededCounter = _meter.CreateCounter<long>("library_rabbitmq_publish_succeeded_total", "messages", "Total confirmed RabbitMQ publishes.");
        _rabbitmqPublishFailedCounter = _meter.CreateCounter<long>("library_rabbitmq_publish_failed_total", "messages", "Total failed RabbitMQ publish attempts.");
        _activeSseConnectionsCounter = _meter.CreateUpDownCounter<long>("library_sse_connections_active", "connections", "Active real-time SSE client streams.");
    }

    public void RecordRequest(double latencyMs, bool isError)
    {
        var safeLatency = Math.Max(0, latencyMs);
        Interlocked.Increment(ref _totalRequests);
        _httpRequestsCounter.Add(1);
        _httpRequestDurationMs.Record(safeLatency);

        if (isError)
        {
            Interlocked.Increment(ref _errorRequests);
            _httpErrorsCounter.Add(1);
        }

        lock (_latencyLock)
        {
            _latencySamples[_latencyWriteIndex] = safeLatency;
            _latencyWriteIndex = (_latencyWriteIndex + 1) % RingBufferCapacity;
            if (_latencySampleCount < RingBufferCapacity)
            {
                _latencySampleCount++;
            }
        }
    }

    public void RecordReservationCreated()
    {
        Interlocked.Increment(ref _reservationsCreated);
        _reservationsCreatedCounter.Add(1);
    }

    public void RecordIdempotencyReplay()
    {
        Interlocked.Increment(ref _idempotencyReplays);
        _idempotencyReplaysCounter.Add(1);
    }

    public void RecordRabbitMqPublish(bool succeeded)
    {
        if (succeeded)
        {
            Interlocked.Increment(ref _rabbitmqPublishSucceeded);
            _rabbitmqPublishSucceededCounter.Add(1);
        }
        else
        {
            Interlocked.Increment(ref _rabbitmqPublishFailed);
            _rabbitmqPublishFailedCounter.Add(1);
        }
    }

    public void IncrementSseConnections()
    {
        Interlocked.Increment(ref _activeSseConnections);
        _activeSseConnectionsCounter.Add(1);
    }

    public void DecrementSseConnections()
    {
        Interlocked.Decrement(ref _activeSseConnections);
        _activeSseConnectionsCounter.Add(-1);
    }

    public MetricsSummaryDto GetSummary(int outboxPending, int outboxFailed)
    {
        var (avgMs, p95Ms) = ComputeLatencyPercentiles();
        var uptime = Math.Max(0, (long)(DateTimeOffset.UtcNow - _startedAtUtc).TotalSeconds);

        return new MetricsSummaryDto(
            UptimeSeconds: uptime,
            TotalRequests: Interlocked.Read(ref _totalRequests),
            ErrorRequests: Interlocked.Read(ref _errorRequests),
            AverageLatencyMs: avgMs,
            P95LatencyMs: p95Ms,
            ActiveSseConnections: Math.Max(0, Interlocked.Read(ref _activeSseConnections)),
            ReservationsCreated: Interlocked.Read(ref _reservationsCreated),
            IdempotencyReplays: Interlocked.Read(ref _idempotencyReplays),
            RabbitmqPublishSucceeded: Interlocked.Read(ref _rabbitmqPublishSucceeded),
            RabbitmqPublishFailed: Interlocked.Read(ref _rabbitmqPublishFailed),
            OutboxPending: outboxPending,
            OutboxFailed: outboxFailed,
            TimestampUtc: DateTime.UtcNow);
    }

    public string RenderPrometheusText(int outboxPending, int outboxFailed, bool dbConnected, bool mqConnected)
    {
        var s = GetSummary(outboxPending, outboxFailed);
        var inv = CultureInfo.InvariantCulture;
        var sb = new StringBuilder(1024);

        sb.AppendLine("# HELP library_uptime_seconds Process uptime in seconds.");
        sb.AppendLine("# TYPE library_uptime_seconds gauge");
        sb.AppendLine(string.Create(inv, $"library_uptime_seconds {s.UptimeSeconds}"));

        sb.AppendLine("# HELP library_http_requests_total Total HTTP requests processed.");
        sb.AppendLine("# TYPE library_http_requests_total counter");
        sb.AppendLine(string.Create(inv, $"library_http_requests_total {s.TotalRequests}"));

        sb.AppendLine("# HELP library_http_errors_total Total HTTP 5xx error responses.");
        sb.AppendLine("# TYPE library_http_errors_total counter");
        sb.AppendLine(string.Create(inv, $"library_http_errors_total {s.ErrorRequests}"));

        sb.AppendLine("# HELP library_http_latency_average_ms Rolling average HTTP latency in milliseconds.");
        sb.AppendLine("# TYPE library_http_latency_average_ms gauge");
        sb.AppendLine(string.Create(inv, $"library_http_latency_average_ms {s.AverageLatencyMs:F2}"));

        sb.AppendLine("# HELP library_http_latency_p95_ms Rolling 95th percentile HTTP latency in milliseconds.");
        sb.AppendLine("# TYPE library_http_latency_p95_ms gauge");
        sb.AppendLine(string.Create(inv, $"library_http_latency_p95_ms {s.P95LatencyMs:F2}"));

        sb.AppendLine("# HELP library_sse_connections_active Active SSE client connections.");
        sb.AppendLine("# TYPE library_sse_connections_active gauge");
        sb.AppendLine(string.Create(inv, $"library_sse_connections_active {s.ActiveSseConnections}"));

        sb.AppendLine("# HELP library_reservations_created_total Total new reservations created.");
        sb.AppendLine("# TYPE library_reservations_created_total counter");
        sb.AppendLine(string.Create(inv, $"library_reservations_created_total {s.ReservationsCreated}"));

        sb.AppendLine("# HELP library_idempotency_replays_total Total Idempotency-Key replays served.");
        sb.AppendLine("# TYPE library_idempotency_replays_total counter");
        sb.AppendLine(string.Create(inv, $"library_idempotency_replays_total {s.IdempotencyReplays}"));

        sb.AppendLine("# HELP library_rabbitmq_publish_succeeded_total Confirmed RabbitMQ publishes.");
        sb.AppendLine("# TYPE library_rabbitmq_publish_succeeded_total counter");
        sb.AppendLine(string.Create(inv, $"library_rabbitmq_publish_succeeded_total {s.RabbitmqPublishSucceeded}"));

        sb.AppendLine("# HELP library_rabbitmq_publish_failed_total Failed RabbitMQ publish attempts.");
        sb.AppendLine("# TYPE library_rabbitmq_publish_failed_total counter");
        sb.AppendLine(string.Create(inv, $"library_rabbitmq_publish_failed_total {s.RabbitmqPublishFailed}"));

        sb.AppendLine("# HELP library_outbox_pending Pending transactional outbox messages.");
        sb.AppendLine("# TYPE library_outbox_pending gauge");
        sb.AppendLine(string.Create(inv, $"library_outbox_pending {s.OutboxPending}"));

        sb.AppendLine("# HELP library_outbox_failed Failed transactional outbox messages exceeding retry limit.");
        sb.AppendLine("# TYPE library_outbox_failed gauge");
        sb.AppendLine(string.Create(inv, $"library_outbox_failed {s.OutboxFailed}"));

        sb.AppendLine("# HELP library_dependency_up Dependency connectivity status (1=up, 0=down).");
        sb.AppendLine("# TYPE library_dependency_up gauge");
        sb.AppendLine(string.Create(inv, $"library_dependency_up{{dependency=\"database\"}} {(dbConnected ? 1 : 0)}"));
        sb.AppendLine(string.Create(inv, $"library_dependency_up{{dependency=\"rabbitmq\"}} {(mqConnected ? 1 : 0)}"));

        return sb.ToString();
    }

    private (double AverageMs, double P95Ms) ComputeLatencyPercentiles()
    {
        double[] snapshot;
        lock (_latencyLock)
        {
            if (_latencySampleCount == 0)
            {
                return (0, 0);
            }

            snapshot = new double[_latencySampleCount];
            Array.Copy(_latencySamples, snapshot, _latencySampleCount);
        }

        Array.Sort(snapshot);
        double sum = 0;
        for (var i = 0; i < snapshot.Length; i++)
        {
            sum += snapshot[i];
        }

        var avg = Math.Round(sum / snapshot.Length, 2);
        var p95Index = Math.Clamp((int)Math.Ceiling(snapshot.Length * 0.95) - 1, 0, snapshot.Length - 1);
        var p95 = Math.Round(snapshot[p95Index], 2);
        return (avg, p95);
    }

    public void Dispose() => _meter.Dispose();
}
