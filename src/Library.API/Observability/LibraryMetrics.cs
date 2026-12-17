using System.Diagnostics;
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
    DateTime TimestampUtc,
    double WorkingSetMb,
    IReadOnlyDictionary<string, long> ResponsesByStatusClass);

public sealed class LibraryMetrics : IDisposable
{
    public const string MeterName = "Library.DistributedSystem";

    private const int RingBufferCapacity = 512;

    private readonly DateTimeOffset _startedAtUtc = DateTimeOffset.UtcNow;
    private readonly Meter _meter = new(MeterName, "3.0.0");
    private readonly Counter<long> _httpRequestsCounter;
    private readonly Counter<long> _httpErrorsCounter;
    private readonly Counter<long> _httpResponsesByStatusClassCounter;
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
    private long _responses2xx;
    private long _responses3xx;
    private long _responses4xx;
    private long _responses5xx;
    private long _activeSseConnections;
    private long _reservationsCreated;
    private long _idempotencyReplays;
    private long _rabbitmqPublishSucceeded;
    private long _rabbitmqPublishFailed;

    public LibraryMetrics()
    {
        _httpRequestsCounter = _meter.CreateCounter<long>("library_http_requests_total", "requests", "Total HTTP requests processed by Library.API.");
        _httpErrorsCounter = _meter.CreateCounter<long>("library_http_errors_total", "requests", "Total HTTP 5xx error responses.");
        _httpResponsesByStatusClassCounter = _meter.CreateCounter<long>("library_http_responses_total", "requests", "Total HTTP responses grouped by status class (2xx, 3xx, 4xx, 5xx).");
        _httpRequestDurationMs = _meter.CreateHistogram<double>("library_http_request_duration_ms", "ms", "HTTP request execution latency in milliseconds.");
        _reservationsCreatedCounter = _meter.CreateCounter<long>("library_reservations_created_total", "reservations", "Total reservations accepted by Library.API.");
        _idempotencyReplaysCounter = _meter.CreateCounter<long>("library_idempotency_replays_total", "requests", "Total idempotent replay hits via Idempotency-Key.");
        _rabbitmqPublishSucceededCounter = _meter.CreateCounter<long>("library_rabbitmq_publish_succeeded_total", "messages", "Total confirmed RabbitMQ publishes.");
        _rabbitmqPublishFailedCounter = _meter.CreateCounter<long>("library_rabbitmq_publish_failed_total", "messages", "Total failed RabbitMQ publish attempts.");
        _activeSseConnectionsCounter = _meter.CreateUpDownCounter<long>("library_sse_connections_active", "connections", "Active real-time SSE client streams.");
    }

    public void RecordRequest(double latencyMs, bool isError) =>
        RecordRequest(latencyMs, isError, isError ? 500 : 200);

    public void RecordRequest(double latencyMs, bool isError, int statusCode)
    {
        var safeLatency = Math.Max(0, latencyMs);
        Interlocked.Increment(ref _totalRequests);
        _httpRequestsCounter.Add(1);
        _httpRequestDurationMs.Record(safeLatency);

        var statusClass = ClassifyStatusCode(statusCode, isError);
        switch (statusClass)
        {
            case "2xx":
                Interlocked.Increment(ref _responses2xx);
                break;
            case "3xx":
                Interlocked.Increment(ref _responses3xx);
                break;
            case "4xx":
                Interlocked.Increment(ref _responses4xx);
                break;
            case "5xx":
                Interlocked.Increment(ref _responses5xx);
                break;
        }

        if (statusClass is not null)
        {
            _httpResponsesByStatusClassCounter.Add(1, new KeyValuePair<string, object?>("status_class", statusClass));
        }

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
        var runtime = CaptureRuntimeMetrics();
        return BuildSummary(outboxPending, outboxFailed, runtime);
    }

    public string RenderPrometheusText(int outboxPending, int outboxFailed, bool dbConnected, bool mqConnected)
    {
        var runtime = CaptureRuntimeMetrics();
        var s = BuildSummary(outboxPending, outboxFailed, runtime);
        var inv = CultureInfo.InvariantCulture;
        var sb = new StringBuilder(2048);

        sb.AppendLine("# HELP library_uptime_seconds Process uptime in seconds.");
        sb.AppendLine("# TYPE library_uptime_seconds gauge");
        sb.AppendLine(string.Create(inv, $"library_uptime_seconds {s.UptimeSeconds}"));

        sb.AppendLine("# HELP library_http_requests_total Total HTTP requests processed.");
        sb.AppendLine("# TYPE library_http_requests_total counter");
        sb.AppendLine(string.Create(inv, $"library_http_requests_total {s.TotalRequests}"));

        sb.AppendLine("# HELP library_http_errors_total Total HTTP 5xx error responses.");
        sb.AppendLine("# TYPE library_http_errors_total counter");
        sb.AppendLine(string.Create(inv, $"library_http_errors_total {s.ErrorRequests}"));

        sb.AppendLine("# HELP library_http_responses_total Total HTTP responses by status class.");
        sb.AppendLine("# TYPE library_http_responses_total counter");
        sb.AppendLine(string.Create(inv, $"library_http_responses_total{{status_class=\"2xx\"}} {s.ResponsesByStatusClass["2xx"]}"));
        sb.AppendLine(string.Create(inv, $"library_http_responses_total{{status_class=\"3xx\"}} {s.ResponsesByStatusClass["3xx"]}"));
        sb.AppendLine(string.Create(inv, $"library_http_responses_total{{status_class=\"4xx\"}} {s.ResponsesByStatusClass["4xx"]}"));
        sb.AppendLine(string.Create(inv, $"library_http_responses_total{{status_class=\"5xx\"}} {s.ResponsesByStatusClass["5xx"]}"));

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

        sb.AppendLine("# HELP library_process_working_set_bytes Process working set memory in bytes.");
        sb.AppendLine("# TYPE library_process_working_set_bytes gauge");
        sb.AppendLine(string.Create(inv, $"library_process_working_set_bytes {runtime.WorkingSetBytes}"));

        sb.AppendLine("# HELP library_process_gc_heap_bytes Managed .NET GC heap memory in bytes.");
        sb.AppendLine("# TYPE library_process_gc_heap_bytes gauge");
        sb.AppendLine(string.Create(inv, $"library_process_gc_heap_bytes {runtime.GcHeapBytes}"));

        sb.AppendLine("# HELP library_process_threads_count Active OS threads in the process.");
        sb.AppendLine("# TYPE library_process_threads_count gauge");
        sb.AppendLine(string.Create(inv, $"library_process_threads_count {runtime.ThreadsCount}"));

        return sb.ToString();
    }

    private MetricsSummaryDto BuildSummary(int outboxPending, int outboxFailed, RuntimeMetricsSnapshot runtime)
    {
        var (avgMs, p95Ms) = ComputeLatencyPercentiles();
        var uptime = Math.Max(0, (long)(DateTimeOffset.UtcNow - _startedAtUtc).TotalSeconds);
        var workingSetMb = Math.Round(runtime.WorkingSetBytes / (1024.0 * 1024.0), 2);
        var responsesByStatusClass = new Dictionary<string, long>(4, StringComparer.Ordinal)
        {
            ["2xx"] = Interlocked.Read(ref _responses2xx),
            ["3xx"] = Interlocked.Read(ref _responses3xx),
            ["4xx"] = Interlocked.Read(ref _responses4xx),
            ["5xx"] = Interlocked.Read(ref _responses5xx)
        };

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
            TimestampUtc: DateTime.UtcNow,
            WorkingSetMb: workingSetMb,
            ResponsesByStatusClass: responsesByStatusClass);
    }

    private static string? ClassifyStatusCode(int statusCode, bool isError) => statusCode switch
    {
        >= 200 and < 300 => "2xx",
        >= 300 and < 400 => "3xx",
        >= 400 and < 500 => "4xx",
        >= 500 and < 600 => "5xx",
        _ => isError ? "5xx" : null
    };

    private static RuntimeMetricsSnapshot CaptureRuntimeMetrics()
    {
        var workingSetBytes = Math.Max(0L, Environment.WorkingSet);
        var gcHeapBytes = Math.Max(0L, GC.GetTotalMemory(forceFullCollection: false));
        var threadsCount = Math.Max(1, ThreadPool.ThreadCount);

        try
        {
            using var process = Process.GetCurrentProcess();
            if (process.WorkingSet64 > 0)
            {
                workingSetBytes = process.WorkingSet64;
            }

            if (process.Threads.Count > 0)
            {
                threadsCount = process.Threads.Count;
            }
        }
        catch
        {
            // Fall back to Environment.WorkingSet and ThreadPool.ThreadCount in restricted environments.
        }

        return new RuntimeMetricsSnapshot(workingSetBytes, gcHeapBytes, threadsCount);
    }

    private readonly record struct RuntimeMetricsSnapshot(long WorkingSetBytes, long GcHeapBytes, int ThreadsCount);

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
