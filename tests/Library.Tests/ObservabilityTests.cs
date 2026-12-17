using System.Globalization;
using System.Net;
using System.Text.Json;
using Library.API.Observability;
using Library.Infrastructure;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Library.Tests;

public sealed class ObservabilityTests : IDisposable
{
    private readonly string _dbPath;
    private readonly WebApplicationFactory<Program> _factory;
    private readonly HttpClient _client;

    public ObservabilityTests()
    {
        _dbPath = Path.Combine(Path.GetTempPath(), $"library-obs-{Guid.NewGuid():N}.db");

        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Testing");
            builder.UseSetting("Database:Provider", "Sqlite");
            builder.UseSetting("ConnectionStrings:LibraryDb", $"Data Source={_dbPath}");
            builder.UseSetting("StaffAuth:Username", "thuthu");
            builder.UseSetting("StaffAuth:Password", "obs-pass-123");
            builder.UseSetting("StaffAuth:SigningKey", "ObservabilityTest-SigningKey-Min16Chars!");
            builder.UseSetting("StaffAuth:TokenLifetimeHours", "12");
            builder.UseSetting("RateLimiting:AuthPermitLimit", "50");
            builder.UseSetting("RateLimiting:ReservationsPermitLimit", "200");

            builder.ConfigureServices(services =>
            {
                services.RemoveAll<IMessagePublisher>();
                services.AddSingleton<IMessagePublisher>(new StubMessagePublisher());
            });
        });

        _client = _factory.CreateClient();
    }

    [Fact]
    public void LibraryMetrics_TracksStatusClassesAndRuntimeGauges_WhileKeepingBackwardCompatibleOverload()
    {
        using var metrics = new LibraryMetrics();

        // Exercise both the legacy 2-argument overload and the status-code-aware overload.
        metrics.RecordRequest(10.0, isError: false);
        metrics.RecordRequest(15.0, isError: false, statusCode: 201);
        metrics.RecordRequest(8.0, isError: false, statusCode: 302);
        metrics.RecordRequest(12.0, isError: false, statusCode: 404);
        metrics.RecordRequest(45.0, isError: true, statusCode: 503);
        metrics.RecordRequest(30.0, isError: true);

        var summary = metrics.GetSummary(outboxPending: 2, outboxFailed: 1);

        Assert.Equal(6, summary.TotalRequests);
        Assert.Equal(2, summary.ErrorRequests);
        Assert.True(summary.WorkingSetMb > 0, $"Expected positive WorkingSetMb, got {summary.WorkingSetMb}");
        Assert.Equal(2, summary.ResponsesByStatusClass["2xx"]);
        Assert.Equal(1, summary.ResponsesByStatusClass["3xx"]);
        Assert.Equal(1, summary.ResponsesByStatusClass["4xx"]);
        Assert.Equal(2, summary.ResponsesByStatusClass["5xx"]);

        var promText = metrics.RenderPrometheusText(outboxPending: 2, outboxFailed: 1, dbConnected: true, mqConnected: true);

        Assert.Contains("# HELP library_http_responses_total ", promText);
        Assert.Contains("# TYPE library_http_responses_total counter", promText);
        Assert.Contains("library_http_responses_total{status_class=\"2xx\"} 2", promText);
        Assert.Contains("library_http_responses_total{status_class=\"3xx\"} 1", promText);
        Assert.Contains("library_http_responses_total{status_class=\"4xx\"} 1", promText);
        Assert.Contains("library_http_responses_total{status_class=\"5xx\"} 2", promText);

        Assert.Contains("# HELP library_process_working_set_bytes ", promText);
        Assert.Contains("# TYPE library_process_working_set_bytes gauge", promText);
        Assert.Contains("# HELP library_process_gc_heap_bytes ", promText);
        Assert.Contains("# TYPE library_process_gc_heap_bytes gauge", promText);
        Assert.Contains("# HELP library_process_threads_count ", promText);
        Assert.Contains("# TYPE library_process_threads_count gauge", promText);

        Assert.True(ParsePrometheusLongGauge(promText, "library_process_working_set_bytes") > 0);
        Assert.True(ParsePrometheusLongGauge(promText, "library_process_gc_heap_bytes") > 0);
        Assert.True(ParsePrometheusLongGauge(promText, "library_process_threads_count") >= 1);
    }

    [Fact]
    public async Task MetricsEndpoints_ExposeRuntimeGauges_StatusClassCounters_AndExtendedSummary()
    {
        var okRes = await _client.GetAsync("/books");
        Assert.Equal(HttpStatusCode.OK, okRes.StatusCode);

        var notFoundRes = await _client.GetAsync($"/books/{Guid.Empty}");
        Assert.Equal(HttpStatusCode.NotFound, notFoundRes.StatusCode);

        var promRes = await _client.GetAsync("/metrics");
        Assert.Equal(HttpStatusCode.OK, promRes.StatusCode);
        Assert.Equal("text/plain", promRes.Content.Headers.ContentType?.MediaType);
        var promText = await promRes.Content.ReadAsStringAsync();

        Assert.Contains("# HELP library_http_responses_total ", promText);
        Assert.Contains("# TYPE library_http_responses_total counter", promText);
        Assert.Contains("library_http_responses_total{status_class=\"2xx\"}", promText);
        Assert.Contains("library_http_responses_total{status_class=\"3xx\"}", promText);
        Assert.Contains("library_http_responses_total{status_class=\"4xx\"}", promText);
        Assert.Contains("library_http_responses_total{status_class=\"5xx\"}", promText);

        Assert.Contains("# HELP library_process_working_set_bytes ", promText);
        Assert.Contains("# TYPE library_process_working_set_bytes gauge", promText);
        Assert.Contains("# HELP library_process_gc_heap_bytes ", promText);
        Assert.Contains("# TYPE library_process_gc_heap_bytes gauge", promText);
        Assert.Contains("# HELP library_process_threads_count ", promText);
        Assert.Contains("# TYPE library_process_threads_count gauge", promText);

        Assert.True(ParsePrometheusLongGauge(promText, "library_process_working_set_bytes") > 0);
        Assert.True(ParsePrometheusLongGauge(promText, "library_process_gc_heap_bytes") > 0);
        Assert.True(ParsePrometheusLongGauge(promText, "library_process_threads_count") >= 1);
        Assert.True(ParsePrometheusLongGauge(promText, "library_http_responses_total{status_class=\"2xx\"}") >= 1);
        Assert.True(ParsePrometheusLongGauge(promText, "library_http_responses_total{status_class=\"4xx\"}") >= 1);

        var summaryRes = await _client.GetAsync("/metrics/summary");
        Assert.Equal(HttpStatusCode.OK, summaryRes.StatusCode);
        using var summaryDoc = JsonDocument.Parse(await summaryRes.Content.ReadAsStringAsync());
        var root = summaryDoc.RootElement;

        // Existing properties preserved.
        Assert.True(root.TryGetProperty("uptimeSeconds", out _));
        Assert.True(root.GetProperty("totalRequests").GetInt64() >= 2);
        Assert.True(root.TryGetProperty("errorRequests", out _));
        Assert.True(root.TryGetProperty("averageLatencyMs", out _));
        Assert.True(root.TryGetProperty("p95LatencyMs", out _));
        Assert.True(root.TryGetProperty("activeSseConnections", out _));
        Assert.True(root.TryGetProperty("reservationsCreated", out _));
        Assert.True(root.TryGetProperty("idempotencyReplays", out _));
        Assert.True(root.TryGetProperty("rabbitmqPublishSucceeded", out _));
        Assert.True(root.TryGetProperty("rabbitmqPublishFailed", out _));
        Assert.True(root.TryGetProperty("outboxPending", out _));
        Assert.True(root.TryGetProperty("outboxFailed", out _));
        Assert.True(root.TryGetProperty("timestampUtc", out _));

        // New additive properties present with valid values.
        Assert.True(root.TryGetProperty("workingSetMb", out var workingSetProp));
        Assert.True(workingSetProp.GetDouble() > 0);

        Assert.True(root.TryGetProperty("responsesByStatusClass", out var statusClassProp));
        Assert.Equal(JsonValueKind.Object, statusClassProp.ValueKind);
        Assert.True(statusClassProp.GetProperty("2xx").GetInt64() >= 1);
        Assert.True(statusClassProp.GetProperty("3xx").GetInt64() >= 0);
        Assert.True(statusClassProp.GetProperty("4xx").GetInt64() >= 1);
        Assert.True(statusClassProp.GetProperty("5xx").GetInt64() >= 0);
    }

    [Fact]
    public void MonitoringConfigsAndGrafanaDashboard_ExistAndParseCleanly()
    {
        var repoRoot = FindRepositoryRoot();

        var prometheusConfigPath = Path.Combine(repoRoot, "monitoring", "prometheus.yml");
        var datasourceConfigPath = Path.Combine(repoRoot, "monitoring", "grafana", "provisioning", "datasources", "prometheus.yml");
        var dashboardProviderPath = Path.Combine(repoRoot, "monitoring", "grafana", "provisioning", "dashboards", "dashboard.yml");
        var dashboardJsonPath = Path.Combine(repoRoot, "monitoring", "grafana", "provisioning", "dashboards", "library-overview.json");

        Assert.True(File.Exists(prometheusConfigPath), $"Missing {prometheusConfigPath}");
        Assert.True(File.Exists(datasourceConfigPath), $"Missing {datasourceConfigPath}");
        Assert.True(File.Exists(dashboardProviderPath), $"Missing {dashboardProviderPath}");
        Assert.True(File.Exists(dashboardJsonPath), $"Missing {dashboardJsonPath}");

        var promYaml = File.ReadAllText(prometheusConfigPath);
        Assert.Contains("library-api:5000", promYaml);
        Assert.Contains("/metrics", promYaml);
        Assert.Contains("10s", promYaml);

        var datasourceYaml = File.ReadAllText(datasourceConfigPath);
        Assert.Contains("http://prometheus:9090", datasourceYaml);

        var dashboardRaw = File.ReadAllText(dashboardJsonPath);
        using var dashboardDoc = JsonDocument.Parse(dashboardRaw);
        var root = dashboardDoc.RootElement;

        Assert.Equal(JsonValueKind.Object, root.ValueKind);
        Assert.False(string.IsNullOrWhiteSpace(root.GetProperty("title").GetString()));
        Assert.False(string.IsNullOrWhiteSpace(root.GetProperty("uid").GetString()));
        Assert.True(root.GetProperty("schemaVersion").GetInt32() > 0);

        var panels = root.GetProperty("panels");
        Assert.Equal(JsonValueKind.Array, panels.ValueKind);
        Assert.True(panels.GetArrayLength() >= 6);

        Assert.Contains("library_http_requests_total", dashboardRaw);
        Assert.Contains("library_http_latency_p95_ms", dashboardRaw);
        Assert.Contains("library_http_errors_total", dashboardRaw);
        Assert.Contains("library_http_responses_total", dashboardRaw);
        Assert.Contains("library_idempotency_replays_total", dashboardRaw);
        Assert.Contains("library_process_working_set_bytes", dashboardRaw);
    }

    public void Dispose()
    {
        _client.Dispose();
        _factory.Dispose();
        SqliteConnection.ClearAllPools();
        TryDelete(_dbPath);
        TryDelete($"{_dbPath}-wal");
        TryDelete($"{_dbPath}-shm");
    }

    private static long ParsePrometheusLongGauge(string prometheusText, string metricPrefix)
    {
        var prefixWithSpace = $"{metricPrefix} ";
        using var reader = new StringReader(prometheusText);
        while (reader.ReadLine() is { } line)
        {
            if (line.StartsWith(prefixWithSpace, StringComparison.Ordinal))
            {
                var valuePart = line[prefixWithSpace.Length..].Trim();
                Assert.True(
                    long.TryParse(valuePart, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed),
                    $"Expected integer value for '{metricPrefix}', got '{valuePart}'.");
                return parsed;
            }
        }

        Assert.Fail($"Metric line starting with '{metricPrefix}' not found in Prometheus output.");
        return 0;
    }

    private static string FindRepositoryRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "LibraryDistributedSystem.slnx")))
            {
                return dir.FullName;
            }

            dir = dir.Parent;
        }

        throw new InvalidOperationException("Could not locate repository root containing LibraryDistributedSystem.slnx.");
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
            // Ignore temp file cleanup errors.
        }
    }

    private sealed class StubMessagePublisher : IMessagePublisher
    {
        public Task PublishAsync<T>(string exchange, string routingKey, T message, string? correlationId = null, int retryCount = 0, CancellationToken ct = default) =>
            Task.CompletedTask;

        public Task PublishRawAsync(string exchange, string routingKey, string rawPayload, string? correlationId = null, CancellationToken ct = default) =>
            Task.CompletedTask;

        public Task<DeadLetterReplayResult> ReplayDeadLetterQueueAsync(int maxCount, string correlationId, CancellationToken ct = default) =>
            Task.FromResult(new DeadLetterReplayResult(0, 0));

        public RabbitMqQueueMetrics GetQueueMetrics() =>
            new(true, RabbitMqConstants.ReservationQueueName, 0, 1u, RabbitMqConstants.DeadLetterQueueName, 0);

        public bool CheckHealth() => true;
    }
}
