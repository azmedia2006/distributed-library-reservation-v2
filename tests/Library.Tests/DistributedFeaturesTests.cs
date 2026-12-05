using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Library.API.Contracts;
using Library.Domain;
using Library.Infrastructure;
using Library.Infrastructure.Options;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Library.Tests;

public sealed class DistributedFeaturesTests : IDisposable
{
    private readonly string _dbPath;
    private readonly TestPublisher _publisher = new();
    private readonly WebApplicationFactory<Program> _factory;
    private readonly HttpClient _client;

    private static readonly Guid SeedUserId = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid SeedBookId = Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa");

    public DistributedFeaturesTests()
    {
        _dbPath = Path.Combine(Path.GetTempPath(), $"library-dist-{Guid.NewGuid():N}.db");

        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Testing");
            builder.UseSetting("Database:Provider", "Sqlite");
            builder.UseSetting("ConnectionStrings:LibraryDb", $"Data Source={_dbPath}");
            builder.UseSetting("StaffAuth:Username", "thuthu");
            builder.UseSetting("StaffAuth:Password", "test-pass-123");
            builder.UseSetting("StaffAuth:SigningKey", "TestOnly-SigningKey-Min16Chars-2026!");
            builder.UseSetting("StaffAuth:TokenLifetimeHours", "12");
            builder.UseSetting("RateLimiting:AuthPermitLimit", "50");
            builder.UseSetting("RateLimiting:ReservationsPermitLimit", "200");

            builder.ConfigureServices(services =>
            {
                services.RemoveAll<IMessagePublisher>();
                services.AddSingleton<IMessagePublisher>(_publisher);
            });
        });

        _client = _factory.CreateClient();
    }

    private async Task<string> LoginAsLibrarianAsync()
    {
        var res = await _client.PostAsJsonAsync("/auth/login", new { username = "thuthu", password = "test-pass-123" });
        res.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
        return doc.RootElement.GetProperty("token").GetString()!;
    }

    [Fact]
    public async Task IdempotencyKey_ReplaysExistingReservationWithoutDuplicatingDbOrQueue()
    {
        const string idemKey = "idem-order-001";

        using var req1 = new HttpRequestMessage(HttpMethod.Post, "/reservations")
        {
            Content = JsonContent.Create(new { bookId = SeedBookId, userId = SeedUserId })
        };
        req1.Headers.Add("Idempotency-Key", idemKey);

        var res1 = await _client.SendAsync(req1);
        Assert.Equal(HttpStatusCode.Accepted, res1.StatusCode);
        using var doc1 = JsonDocument.Parse(await res1.Content.ReadAsStringAsync());
        var firstId = doc1.RootElement.GetProperty("id").GetGuid();
        Assert.False(doc1.RootElement.GetProperty("idempotencyReplayed").GetBoolean());
        Assert.Equal(idemKey, doc1.RootElement.GetProperty("idempotencyKey").GetString());

        using var req2 = new HttpRequestMessage(HttpMethod.Post, "/reservations")
        {
            Content = JsonContent.Create(new { bookId = SeedBookId, userId = SeedUserId })
        };
        req2.Headers.Add("Idempotency-Key", idemKey);

        var res2 = await _client.SendAsync(req2);
        Assert.Equal(HttpStatusCode.OK, res2.StatusCode);
        Assert.Equal("true", res2.Headers.GetValues("Idempotency-Replayed").Single());
        using var doc2 = JsonDocument.Parse(await res2.Content.ReadAsStringAsync());
        Assert.Equal(firstId, doc2.RootElement.GetProperty("id").GetGuid());
        Assert.True(doc2.RootElement.GetProperty("idempotencyReplayed").GetBoolean());

        Assert.Equal(1, _publisher.PublishCount);

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LibraryDbContext>();
        var resCount = await db.Reservations.CountAsync(r => r.IdempotencyKey == idemKey);
        var outbox = await db.OutboxMessages.FirstOrDefaultAsync(o => o.AggregateId == firstId);
        Assert.Equal(1, resCount);
        Assert.NotNull(outbox);
        Assert.NotNull(outbox.ProcessedAtUtc);
    }

    [Fact]
    public async Task TransactionalOutbox_PersistsUnprocessedRecordWhenRabbitMqIsDown()
    {
        _publisher.ThrowOnPublish = true;

        var res = await _client.PostAsJsonAsync("/reservations", new { bookId = SeedBookId, userId = SeedUserId });
        Assert.Equal(HttpStatusCode.Accepted, res.StatusCode);
        using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
        var reservationId = doc.RootElement.GetProperty("id").GetGuid();
        Assert.False(doc.RootElement.GetProperty("queued").GetBoolean());

        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<LibraryDbContext>();
            var outbox = await db.OutboxMessages.AsNoTracking().FirstOrDefaultAsync(o => o.AggregateId == reservationId);
            Assert.NotNull(outbox);
            Assert.Null(outbox.ProcessedAtUtc);
            Assert.Equal("ReservationRequested", outbox.EventType);
        }

        var queuesRes = await _client.GetAsync("/queues");
        queuesRes.EnsureSuccessStatusCode();
        using var qDoc = JsonDocument.Parse(await queuesRes.Content.ReadAsStringAsync());
        Assert.True(qDoc.RootElement.GetProperty("outbox").GetProperty("pending").GetInt32() >= 1);

        var statsRes = await _client.GetAsync("/stats");
        statsRes.EnsureSuccessStatusCode();
        using var sDoc = JsonDocument.Parse(await statsRes.Content.ReadAsStringAsync());
        Assert.True(sDoc.RootElement.GetProperty("outboxPending").GetInt32() >= 1);
        Assert.True(sDoc.RootElement.TryGetProperty("approvalRatePercent", out _));
        Assert.True(sDoc.RootElement.TryGetProperty("inventoryUtilizationPercent", out _));
        Assert.True(sDoc.RootElement.TryGetProperty("overdueLoans", out _));
    }

    [Fact]
    public async Task MetricsEndpoints_AndSecurityTimingHeaders_WorkProperly()
    {
        var booksRes = await _client.GetAsync("/books?page=1&pageSize=2");
        Assert.Equal(HttpStatusCode.OK, booksRes.StatusCode);

        Assert.True(booksRes.Headers.Contains("X-Response-Time-Ms"));
        Assert.Equal("nosniff", booksRes.Headers.GetValues("X-Content-Type-Options").Single());
        Assert.Equal("DENY", booksRes.Headers.GetValues("X-Frame-Options").Single());
        Assert.Equal("strict-origin-when-cross-origin", booksRes.Headers.GetValues("Referrer-Policy").Single());
        Assert.True(booksRes.Headers.Contains("Permissions-Policy"));
        Assert.True(int.Parse(booksRes.Headers.GetValues("X-Total-Count").Single()) >= 5);

        using var pagedDoc = JsonDocument.Parse(await booksRes.Content.ReadAsStringAsync());
        Assert.Equal(2, pagedDoc.RootElement.GetArrayLength());

        var promRes = await _client.GetAsync("/metrics");
        Assert.Equal(HttpStatusCode.OK, promRes.StatusCode);
        Assert.Equal("text/plain", promRes.Content.Headers.ContentType?.MediaType);
        var promText = await promRes.Content.ReadAsStringAsync();
        Assert.Contains("library_http_requests_total", promText);
        Assert.Contains("library_outbox_pending", promText);
        Assert.Contains("library_dependency_up{dependency=\"database\"} 1", promText);

        var summaryRes = await _client.GetAsync("/metrics/summary");
        Assert.Equal(HttpStatusCode.OK, summaryRes.StatusCode);
        using var sumDoc = JsonDocument.Parse(await summaryRes.Content.ReadAsStringAsync());
        Assert.True(sumDoc.RootElement.GetProperty("totalRequests").GetInt64() >= 1);
        Assert.True(sumDoc.RootElement.TryGetProperty("averageLatencyMs", out _));
        Assert.True(sumDoc.RootElement.TryGetProperty("p95LatencyMs", out _));
        Assert.True(sumDoc.RootElement.TryGetProperty("activeSseConnections", out _));
        Assert.True(sumDoc.RootElement.TryGetProperty("reservationsCreated", out _));
        Assert.True(sumDoc.RootElement.TryGetProperty("idempotencyReplays", out _));
        Assert.True(sumDoc.RootElement.TryGetProperty("rabbitmqPublishSucceeded", out _));
        Assert.True(sumDoc.RootElement.TryGetProperty("rabbitmqPublishFailed", out _));
        Assert.True(sumDoc.RootElement.TryGetProperty("outboxPending", out _));
        Assert.True(sumDoc.RootElement.TryGetProperty("outboxFailed", out _));
    }

    [Fact]
    public async Task CsvExports_RequireAuth_EmitUtf8Bom_AndNeutralizeFormulaInjection()
    {
        var unauthResCsv = await _client.GetAsync("/reservations/export.csv");
        Assert.Equal(HttpStatusCode.Unauthorized, unauthResCsv.StatusCode);

        var unauthAuditCsv = await _client.GetAsync("/audit-logs/export.csv");
        Assert.Equal(HttpStatusCode.Unauthorized, unauthAuditCsv.StatusCode);

        var token = await LoginAsLibrarianAsync();
        using var authClient = _factory.CreateClient();
        authClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        var formulaBookRes = await authClient.PostAsJsonAsync("/books", new
        {
            title = "=CMD|' /C calc'!A0",
            author = "+TestAuthor",
            isbn = "978-formula",
            description = "Formula escaping test",
            totalCopies = 2
        });
        Assert.Equal(HttpStatusCode.Created, formulaBookRes.StatusCode);
        using var bookDoc = JsonDocument.Parse(await formulaBookRes.Content.ReadAsStringAsync());
        var formulaBookId = bookDoc.RootElement.GetProperty("id").GetGuid();

        var createRes = await authClient.PostAsJsonAsync("/reservations", new
        {
            bookId = formulaBookId,
            userId = SeedUserId
        });
        Assert.Equal(HttpStatusCode.Accepted, createRes.StatusCode);

        var resCsv = await authClient.GetAsync("/reservations/export.csv");
        Assert.Equal(HttpStatusCode.OK, resCsv.StatusCode);
        Assert.Equal("text/csv", resCsv.Content.Headers.ContentType?.MediaType);
        Assert.NotNull(resCsv.Content.Headers.ContentDisposition?.FileName);

        var resBytes = await resCsv.Content.ReadAsByteArrayAsync();
        Assert.True(resBytes.Length > 3);
        Assert.Equal(0xEF, resBytes[0]);
        Assert.Equal(0xBB, resBytes[1]);
        Assert.Equal(0xBF, resBytes[2]);

        var resText = Encoding.UTF8.GetString(resBytes, 3, resBytes.Length - 3);
        Assert.Contains("'=CMD|' /C calc'!A0", resText);

        var auditCsv = await authClient.GetAsync("/audit-logs/export.csv?take=100");
        Assert.Equal(HttpStatusCode.OK, auditCsv.StatusCode);
        var auditBytes = await auditCsv.Content.ReadAsByteArrayAsync();
        Assert.Equal(0xEF, auditBytes[0]);
        Assert.Equal(0xBB, auditBytes[1]);
        Assert.Equal(0xBF, auditBytes[2]);

        Assert.Equal("'=SUM(A1:A2)", CsvExportHelper.EscapeField("=SUM(A1:A2)"));
        Assert.Equal("'+123", CsvExportHelper.EscapeField("+123"));
        Assert.Equal("'-cmd", CsvExportHelper.EscapeField("-cmd"));
        Assert.Equal("'@user", CsvExportHelper.EscapeField("@user"));
        Assert.Equal("\"hello, \"\"world\"\"\"", CsvExportHelper.EscapeField("hello, \"world\""));
    }

    [Fact]
    public async Task RateLimiting_OnAuthFlood_Returns429WithRetryAfterAndProblemDetails()
    {
        var rlDbPath = Path.Combine(Path.GetTempPath(), $"library-rl-{Guid.NewGuid():N}.db");
        using var rlFactory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Testing");
            builder.UseSetting("Database:Provider", "Sqlite");
            builder.UseSetting("ConnectionStrings:LibraryDb", $"Data Source={rlDbPath}");
            builder.UseSetting("StaffAuth:Username", "thuthu");
            builder.UseSetting("StaffAuth:Password", "rl-pass-123");
            builder.UseSetting("StaffAuth:SigningKey", "RateLimitTest-SigningKey-Min16Chars-2026!");
            builder.UseSetting("RateLimiting:AuthPermitLimit", "2");
            builder.UseSetting("RateLimiting:AuthWindowSeconds", "60");

            builder.ConfigureServices(services =>
            {
                services.RemoveAll<IMessagePublisher>();
                services.AddSingleton<IMessagePublisher>(new TestPublisher());
            });
        });

        try
        {
            using var rlClient = rlFactory.CreateClient();
            for (var i = 0; i < 2; i++)
            {
                var okAttempt = await rlClient.PostAsJsonAsync("/auth/login", new { username = "thuthu", password = "wrong" });
                Assert.Equal(HttpStatusCode.Unauthorized, okAttempt.StatusCode);
            }

            var blocked = await rlClient.PostAsJsonAsync("/auth/login", new { username = "thuthu", password = "wrong" });
            Assert.Equal(HttpStatusCode.TooManyRequests, blocked.StatusCode);
            Assert.True(blocked.Headers.Contains("Retry-After"));
            var body = await blocked.Content.ReadAsStringAsync();
            Assert.Contains("message", body);
            Assert.Contains("retryAfterSeconds", body);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            TryDelete(rlDbPath);
            TryDelete($"{rlDbPath}-wal");
            TryDelete($"{rlDbPath}-shm");
        }
    }

    [Fact]
    public async Task EventStream_ReturnsServerSentEventsConnectedHandshake()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var req = new HttpRequestMessage(HttpMethod.Get, "/events/stream");
        using var res = await _client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token);

        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        Assert.Equal("text/event-stream", res.Content.Headers.ContentType?.MediaType);

        await using var stream = await res.Content.ReadAsStreamAsync(cts.Token);
        using var reader = new StreamReader(stream);
        var line1 = await reader.ReadLineAsync(cts.Token);
        var line2 = await reader.ReadLineAsync(cts.Token);

        Assert.Equal("event: connected", line1);
        Assert.StartsWith("data: ", line2);
    }

    [Fact]
    public async Task RootEndpoint_RedirectsBrowsersToSwagger_ReturnsJsonForApiClients_AndServesFaviconNoContent()
    {
        using var noRedirectClient = _factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false
        });

        using var htmlReq = new HttpRequestMessage(HttpMethod.Get, "/");
        htmlReq.Headers.Accept.ParseAdd("text/html,application/xhtml+xml");
        var htmlRes = await noRedirectClient.SendAsync(htmlReq);
        Assert.Equal(HttpStatusCode.Redirect, htmlRes.StatusCode);
        Assert.Equal("/swagger/index.html", htmlRes.Headers.Location?.ToString());

        using var jsonReq = new HttpRequestMessage(HttpMethod.Get, "/");
        jsonReq.Headers.Accept.ParseAdd("application/json");
        var jsonRes = await noRedirectClient.SendAsync(jsonReq);
        Assert.Equal(HttpStatusCode.OK, jsonRes.StatusCode);
        using var doc = JsonDocument.Parse(await jsonRes.Content.ReadAsStringAsync());
        Assert.Equal("Library.API", doc.RootElement.GetProperty("service").GetString());
        Assert.Equal("Running", doc.RootElement.GetProperty("status").GetString());
        Assert.Equal("/swagger", doc.RootElement.GetProperty("links").GetProperty("swagger").GetString());

        var faviconRes = await noRedirectClient.GetAsync("/favicon.ico");
        Assert.Equal(HttpStatusCode.NoContent, faviconRes.StatusCode);
    }

    [Fact]
    public async Task Metrics_ExcludesInfraAndHealthEndpoints_EvenWhenHealthReturns503Degraded()
    {
        // Simulate cold-start / degraded RabbitMQ where /health returns 503 Degraded.
        _publisher.ThrowOnPublish = true;

        for (var i = 0; i < 3; i++)
        {
            var healthRes = await _client.GetAsync("/health");
            Assert.Equal(HttpStatusCode.ServiceUnavailable, healthRes.StatusCode);
        }

        await _client.GetAsync("/favicon.ico");
        await _client.GetAsync("/metrics");
        await _client.GetAsync("/swagger/v1/swagger.json");

        var summaryRes = await _client.GetAsync("/metrics/summary");
        summaryRes.EnsureSuccessStatusCode();
        using var summaryDoc = JsonDocument.Parse(await summaryRes.Content.ReadAsStringAsync());

        Assert.Equal(0, summaryDoc.RootElement.GetProperty("totalRequests").GetInt64());
        Assert.Equal(0, summaryDoc.RootElement.GetProperty("errorRequests").GetInt64());

        // Real API traffic must still be tracked cleanly.
        var booksRes = await _client.GetAsync("/books");
        Assert.Equal(HttpStatusCode.OK, booksRes.StatusCode);

        var summaryAfter = await _client.GetAsync("/metrics/summary");
        using var afterDoc = JsonDocument.Parse(await summaryAfter.Content.ReadAsStringAsync());
        Assert.Equal(1, afterDoc.RootElement.GetProperty("totalRequests").GetInt64());
        Assert.Equal(0, afterDoc.RootElement.GetProperty("errorRequests").GetInt64());
    }

    [Fact]
    public async Task MalformedJsonPayload_Returns400VietnameseProblemDetails()
    {
        using var content = new StringContent("{ bad json", Encoding.UTF8, "application/json");
        var res = await _client.PostAsync("/reservations", content);

        Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
        var body = await res.Content.ReadAsStringAsync();
        Assert.False(string.IsNullOrWhiteSpace(body));
        using var doc = JsonDocument.Parse(body);
        Assert.Equal(400, doc.RootElement.GetProperty("status").GetInt32());
        Assert.True(doc.RootElement.TryGetProperty("message", out var msgProp));
        Assert.False(string.IsNullOrWhiteSpace(msgProp.GetString()));
        Assert.True(doc.RootElement.TryGetProperty("correlationId", out _));

        // Also verify malformed JSON on authenticated Librarian endpoint returns 400 ProblemDetails.
        var token = await LoginAsLibrarianAsync();
        using var authClient = _factory.CreateClient();
        authClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var staffContent = new StringContent("{ bad json", Encoding.UTF8, "application/json");
        var staffRes = await authClient.PostAsync("/users", staffContent);
        Assert.Equal(HttpStatusCode.BadRequest, staffRes.StatusCode);
    }

    [Fact]
    public async Task CancelPendingReservation_WhileRabbitMqDown_CleansUpOutboxPendingCount()
    {
        _publisher.ThrowOnPublish = true;

        var createRes = await _client.PostAsJsonAsync("/reservations", new { bookId = SeedBookId, userId = SeedUserId });
        Assert.Equal(HttpStatusCode.Accepted, createRes.StatusCode);
        using var createdDoc = JsonDocument.Parse(await createRes.Content.ReadAsStringAsync());
        var reservationId = createdDoc.RootElement.GetProperty("id").GetGuid();

        var cancelRes = await _client.PostAsync($"/reservations/{reservationId}/cancel", null);
        Assert.Equal(HttpStatusCode.OK, cancelRes.StatusCode);

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LibraryDbContext>();
        var pendingOutbox = await db.OutboxMessages
            .CountAsync(o => o.AggregateId == reservationId && o.ProcessedAtUtc == null);
        Assert.Equal(0, pendingOutbox);
    }

    [Fact]
    public async Task RateLimiting_PartitionsPerXForwardedForClientIpBehindProxy()
    {
        var rlDbPath = Path.Combine(Path.GetTempPath(), $"library-xff-{Guid.NewGuid():N}.db");
        using var rlFactory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Testing");
            builder.UseSetting("Database:Provider", "Sqlite");
            builder.UseSetting("ConnectionStrings:LibraryDb", $"Data Source={rlDbPath}");
            builder.UseSetting("StaffAuth:Username", "thuthu");
            builder.UseSetting("StaffAuth:Password", "xff-pass-123");
            builder.UseSetting("StaffAuth:SigningKey", "XffRateLimitTest-SigningKey-Min16Chars!");
            builder.UseSetting("RateLimiting:AuthPermitLimit", "1");
            builder.UseSetting("RateLimiting:AuthWindowSeconds", "60");

            builder.ConfigureServices(services =>
            {
                services.RemoveAll<IMessagePublisher>();
                services.AddSingleton<IMessagePublisher>(new TestPublisher());
            });
        });

        try
        {
            using var rlClient = rlFactory.CreateClient();

            // Client IP A exhausts its 1-request permit.
            using var reqA1 = new HttpRequestMessage(HttpMethod.Post, "/auth/login")
            {
                Content = JsonContent.Create(new { username = "thuthu", password = "wrong" })
            };
            reqA1.Headers.Add("X-Forwarded-For", "203.0.113.10");
            Assert.Equal(HttpStatusCode.Unauthorized, (await rlClient.SendAsync(reqA1)).StatusCode);

            using var reqA2 = new HttpRequestMessage(HttpMethod.Post, "/auth/login")
            {
                Content = JsonContent.Create(new { username = "thuthu", password = "wrong" })
            };
            reqA2.Headers.Add("X-Forwarded-For", "203.0.113.10");
            Assert.Equal(HttpStatusCode.TooManyRequests, (await rlClient.SendAsync(reqA2)).StatusCode);

            // Distinct Client IP B behind the same proxy still gets its own independent bucket.
            using var reqB1 = new HttpRequestMessage(HttpMethod.Post, "/auth/login")
            {
                Content = JsonContent.Create(new { username = "thuthu", password = "wrong" })
            };
            reqB1.Headers.Add("X-Forwarded-For", "203.0.113.20");
            Assert.Equal(HttpStatusCode.Unauthorized, (await rlClient.SendAsync(reqB1)).StatusCode);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            TryDelete(rlDbPath);
            TryDelete($"{rlDbPath}-wal");
            TryDelete($"{rlDbPath}-shm");
        }
    }

    [Fact]
    public async Task DashboardSnapshot_ReturnsCombinedPayloadAndSupportsCompression_WithoutCompressingSse()
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, "/dashboard/snapshot");
        req.Headers.AcceptEncoding.ParseAdd("gzip");

        var res = await _client.SendAsync(req);
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        Assert.Contains("gzip", res.Content.Headers.ContentEncoding, StringComparer.OrdinalIgnoreCase);

        await using var compressed = await res.Content.ReadAsStreamAsync();
        await using var decompressed = new System.IO.Compression.GZipStream(compressed, System.IO.Compression.CompressionMode.Decompress);
        using var reader = new StreamReader(decompressed, Encoding.UTF8);
        var json = await reader.ReadToEndAsync();
        using var doc = JsonDocument.Parse(json);

        Assert.Equal("Healthy", doc.RootElement.GetProperty("health").GetProperty("status").GetString());
        Assert.True(doc.RootElement.GetProperty("stats").GetProperty("totalBooks").GetInt32() >= 5);
        Assert.True(doc.RootElement.GetProperty("queues").GetProperty("connected").GetBoolean());
        Assert.True(doc.RootElement.GetProperty("metrics").TryGetProperty("p95LatencyMs", out _));

        // Verify SSE stays uncompressed even when client advertises Accept-Encoding: gzip.
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var sseReq = new HttpRequestMessage(HttpMethod.Get, "/events/stream");
        sseReq.Headers.AcceptEncoding.ParseAdd("gzip");
        using var sseRes = await _client.SendAsync(sseReq, HttpCompletionOption.ResponseHeadersRead, cts.Token);
        Assert.Equal(HttpStatusCode.OK, sseRes.StatusCode);
        Assert.Empty(sseRes.Content.Headers.ContentEncoding);
    }

    [Fact]
    public void RabbitMqPublisher_FastFailsWithinCooldownWindowWhenBrokerUnreachable()
    {
        var unreachableOptions = Options.Create(new RabbitMqOptions
        {
            Host = "127.0.0.1",
            Port = 1,
            ConnectionTimeoutSeconds = 1,
            PublishConfirmTimeoutSeconds = 1
        });

        using var pub = new RabbitMqPublisher(unreachableOptions, NullLogger<RabbitMqPublisher>.Instance);

        // First call triggers failure and enters 3s cooldown + 1.5s negative cache.
        Assert.False(pub.CheckHealth());

        // Subsequent calls within cooldown must fast-fail in memory without blocking on TCP.
        var sw = Stopwatch.StartNew();
        for (var i = 0; i < 10; i++)
        {
            Assert.False(pub.CheckHealth());
            Assert.False(pub.GetQueueMetrics().Connected);
        }
        sw.Stop();

        Assert.True(sw.ElapsedMilliseconds < 200, $"Expected fast-fail cooldown (<200ms), actual: {sw.ElapsedMilliseconds}ms");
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

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch
        {
            // Ignore temp file cleanup errors.
        }
    }

    private sealed class TestPublisher : IMessagePublisher
    {
        public bool ThrowOnPublish { get; set; }
        public int PublishCount { get; private set; }

        public Task PublishAsync<T>(string exchange, string routingKey, T message, string? correlationId = null, int retryCount = 0, CancellationToken ct = default)
        {
            if (ThrowOnPublish) throw new InvalidOperationException("Simulated RabbitMQ failure.");
            PublishCount++;
            return Task.CompletedTask;
        }

        public Task PublishRawAsync(string exchange, string routingKey, string rawPayload, string? correlationId = null, CancellationToken ct = default)
        {
            if (ThrowOnPublish) throw new InvalidOperationException("Simulated RabbitMQ failure.");
            PublishCount++;
            return Task.CompletedTask;
        }

        public Task<DeadLetterReplayResult> ReplayDeadLetterQueueAsync(int maxCount, string correlationId, CancellationToken ct = default) =>
            Task.FromResult(new DeadLetterReplayResult(0, 0));

        public RabbitMqQueueMetrics GetQueueMetrics() =>
            new(!ThrowOnPublish, RabbitMqConstants.ReservationQueueName, 0, ThrowOnPublish ? 0u : 1u, RabbitMqConstants.DeadLetterQueueName, 0);

        public bool CheckHealth() => !ThrowOnPublish;
    }
}
