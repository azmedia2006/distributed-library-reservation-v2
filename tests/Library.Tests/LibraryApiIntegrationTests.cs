using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Library.Domain;
using Library.Infrastructure;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Library.Tests;

public sealed class LibraryApiIntegrationTests : IDisposable
{
    private readonly string _dbPath;
    private readonly FakeMessagePublisher _fakePublisher = new();
    private readonly WebApplicationFactory<Program> _factory;
    private readonly HttpClient _client;

    private static readonly Guid SeedUserId = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid SeedSingleCopyBookId = Guid.Parse("cccccccc-cccc-cccc-cccc-cccccccccccc");

    public LibraryApiIntegrationTests()
    {
        _dbPath = Path.Combine(Path.GetTempPath(), $"library-api-int-{Guid.NewGuid():N}.db");

        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Testing");
            builder.UseSetting("Database:Provider", "Sqlite");
            builder.UseSetting("ConnectionStrings:LibraryDb", $"Data Source={_dbPath}");
            builder.UseSetting("StaffAuth:Username", "thuthu");
            builder.UseSetting("StaffAuth:Password", "test-secret-123");
            builder.UseSetting("StaffAuth:SigningKey", "IntegrationTest-SigningKey-Min16Chars-2026!");
            builder.UseSetting("StaffAuth:TokenLifetimeHours", "12");

            builder.ConfigureServices(services =>
            {
                services.RemoveAll<IMessagePublisher>();
                services.AddSingleton<IMessagePublisher>(_fakePublisher);
            });
        });

        _client = _factory.CreateClient();
    }

    private async Task<string> LoginAsLibrarianAsync()
    {
        var loginRes = await _client.PostAsJsonAsync("/auth/login", new
        {
            username = "thuthu",
            password = "test-secret-123"
        });
        loginRes.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await loginRes.Content.ReadAsStringAsync());
        return doc.RootElement.GetProperty("token").GetString()!;
    }

    [Fact]
    public async Task RequiredSpecEndpoints_WorkEndToEnd()
    {
        // 1. GET /books
        var booksRes = await _client.GetAsync("/books");
        Assert.Equal(HttpStatusCode.OK, booksRes.StatusCode);
        using var booksDoc = JsonDocument.Parse(await booksRes.Content.ReadAsStringAsync());
        Assert.True(booksDoc.RootElement.GetArrayLength() >= 5);

        // 2. GET /books/{id}
        var bookDetailRes = await _client.GetAsync($"/books/{SeedSingleCopyBookId}");
        Assert.Equal(HttpStatusCode.OK, bookDetailRes.StatusCode);
        using var detailDoc = JsonDocument.Parse(await bookDetailRes.Content.ReadAsStringAsync());
        Assert.Equal(1, detailDoc.RootElement.GetProperty("availableCopies").GetInt32());

        // 3. POST /reservations (enqueued via RabbitMQ)
        var createRes = await _client.PostAsJsonAsync("/reservations", new
        {
            bookId = SeedSingleCopyBookId,
            userId = SeedUserId
        });
        Assert.Equal(HttpStatusCode.Accepted, createRes.StatusCode);
        using var createdDoc = JsonDocument.Parse(await createRes.Content.ReadAsStringAsync());
        var reservationId = createdDoc.RootElement.GetProperty("id").GetGuid();
        Assert.Equal("Pending", createdDoc.RootElement.GetProperty("status").GetString());
        Assert.True(createdDoc.RootElement.GetProperty("queued").GetBoolean());
        Assert.Single(_fakePublisher.PublishedMessages);

        // 4. GET /reservations/{id}
        var getRes = await _client.GetAsync($"/reservations/{reservationId}");
        Assert.Equal(HttpStatusCode.OK, getRes.StatusCode);
        using var resDoc = JsonDocument.Parse(await getRes.Content.ReadAsStringAsync());
        Assert.Equal("Pending", resDoc.RootElement.GetProperty("status").GetString());
        Assert.True(resDoc.RootElement.GetProperty("auditTrail").GetArrayLength() >= 1);

        // 5. GET /users/{userId}/reservations
        var userRes = await _client.GetAsync($"/users/{SeedUserId}/reservations?activeOnly=true");
        Assert.Equal(HttpStatusCode.OK, userRes.StatusCode);
        using var userResDoc = JsonDocument.Parse(await userRes.Content.ReadAsStringAsync());
        Assert.Contains(userResDoc.RootElement.EnumerateArray(),
            el => el.GetProperty("id").GetGuid() == reservationId);
    }

    [Fact]
    public async Task CreateReservation_WhenRabbitMqUnavailable_StillAcceptsAndMarksNotQueued()
    {
        _fakePublisher.ThrowOnPublish = true;

        var res = await _client.PostAsJsonAsync("/reservations", new
        {
            bookId = SeedSingleCopyBookId,
            userId = SeedUserId
        });

        Assert.Equal(HttpStatusCode.Accepted, res.StatusCode);
        using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
        Assert.False(doc.RootElement.GetProperty("queued").GetBoolean());
        Assert.Equal("Pending", doc.RootElement.GetProperty("status").GetString());
    }

    [Fact]
    public async Task ProtectedEndpoints_Return401WithoutToken_AndSucceedWithLibrarianToken()
    {
        var unauthCreateBook = await _client.PostAsJsonAsync("/books", new
        {
            title = "Unauthorized Book",
            author = "Nobody",
            isbn = "978-1",
            description = "Test",
            totalCopies = 2
        });
        Assert.Equal(HttpStatusCode.Unauthorized, unauthCreateBook.StatusCode);
        var unauthBody = await unauthCreateBook.Content.ReadAsStringAsync();
        Assert.Contains("message", unauthBody);

        var unauthUpdateBook = await _client.PutAsJsonAsync($"/books/{SeedSingleCopyBookId}", new { totalCopies = 3 });
        Assert.Equal(HttpStatusCode.Unauthorized, unauthUpdateBook.StatusCode);

        var unauthStatus = await _client.PutAsJsonAsync($"/reservations/{Guid.NewGuid()}/status", new { newStatus = "Borrowed" });
        Assert.Equal(HttpStatusCode.Unauthorized, unauthStatus.StatusCode);

        var unauthGetUsers = await _client.GetAsync("/users");
        Assert.Equal(HttpStatusCode.Unauthorized, unauthGetUsers.StatusCode);

        var unauthCreateUser = await _client.PostAsJsonAsync("/users", new
        {
            fullName = "Unauthorized Reader",
            email = "unauth@library.edu.vn",
            phoneNumber = "0900000001"
        });
        Assert.Equal(HttpStatusCode.Unauthorized, unauthCreateUser.StatusCode);

        var unauthAllReservations = await _client.GetAsync("/reservations");
        Assert.Equal(HttpStatusCode.Unauthorized, unauthAllReservations.StatusCode);

        var unauthAuditLogs = await _client.GetAsync("/audit-logs");
        Assert.Equal(HttpStatusCode.Unauthorized, unauthAuditLogs.StatusCode);

        var unauthRepublish = await _client.PostAsync($"/diagnostics/republish/{Guid.NewGuid()}", null);
        Assert.Equal(HttpStatusCode.Unauthorized, unauthRepublish.StatusCode);

        var unauthPoison = await _client.PostAsync("/diagnostics/poison-message", null);
        Assert.Equal(HttpStatusCode.Unauthorized, unauthPoison.StatusCode);

        var unauthReplay = await _client.PostAsync("/diagnostics/replay-dlq", null);
        Assert.Equal(HttpStatusCode.Unauthorized, unauthReplay.StatusCode);

        // Wrong login returns 401
        var badLogin = await _client.PostAsJsonAsync("/auth/login", new { username = "thuthu", password = "wrong" });
        Assert.Equal(HttpStatusCode.Unauthorized, badLogin.StatusCode);

        // Valid login succeeds
        var token = await LoginAsLibrarianAsync();
        using var authClient = _factory.CreateClient();
        authClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        var meRes = await authClient.GetAsync("/auth/me");
        Assert.Equal(HttpStatusCode.OK, meRes.StatusCode);

        var createdBookRes = await authClient.PostAsJsonAsync("/books", new
        {
            title = "Authorized Clean Book",
            author = "Martin Fowler",
            isbn = "978-0134757599",
            description = "Refactoring",
            totalCopies = 3
        });
        Assert.Equal(HttpStatusCode.Created, createdBookRes.StatusCode);

        var createdUserRes = await authClient.PostAsJsonAsync("/users", new
        {
            fullName = "Phạm Minh Đức",
            email = "duc.pham@library.edu.vn",
            phoneNumber = "0911223344"
        });
        Assert.Equal(HttpStatusCode.Created, createdUserRes.StatusCode);
        var createdUserJson = await createdUserRes.Content.ReadAsStringAsync();
        Assert.DoesNotContain("passwordHash", createdUserJson, StringComparison.OrdinalIgnoreCase);

        var allUsersRes = await authClient.GetAsync("/users");
        Assert.Equal(HttpStatusCode.OK, allUsersRes.StatusCode);
        var allUsersJson = await allUsersRes.Content.ReadAsStringAsync();
        Assert.DoesNotContain("passwordHash", allUsersJson, StringComparison.OrdinalIgnoreCase);

        var allReservationsRes = await authClient.GetAsync("/reservations");
        Assert.Equal(HttpStatusCode.OK, allReservationsRes.StatusCode);

        var auditLogsRes = await authClient.GetAsync("/audit-logs?limit=20");
        Assert.Equal(HttpStatusCode.OK, auditLogsRes.StatusCode);
        var auditJson = await auditLogsRes.Content.ReadAsStringAsync();
        Assert.Contains("UserRegistered", auditJson);
        Assert.Contains("thuthu", auditJson);

        var replayRes = await authClient.PostAsync("/diagnostics/replay-dlq?maxCount=5", null);
        Assert.Equal(HttpStatusCode.OK, replayRes.StatusCode);
        using var replayDoc = JsonDocument.Parse(await replayRes.Content.ReadAsStringAsync());
        Assert.Equal(2, replayDoc.RootElement.GetProperty("replayedCount").GetInt32());
    }

    [Fact]
    public async Task HealthEndpoint_Returns200WhenHealthy_And503DegradedWhenRabbitMqDown()
    {
        _fakePublisher.IsHealthy = true;
        var okHealth = await _client.GetAsync("/health");
        Assert.Equal(HttpStatusCode.OK, okHealth.StatusCode);
        using (var okDoc = JsonDocument.Parse(await okHealth.Content.ReadAsStringAsync()))
        {
            Assert.Equal("Healthy", okDoc.RootElement.GetProperty("status").GetString());
            Assert.Equal("Connected", okDoc.RootElement.GetProperty("database").GetString());
            Assert.Equal("Connected", okDoc.RootElement.GetProperty("rabbitmq").GetString());
            Assert.Equal("Sqlite", okDoc.RootElement.GetProperty("databaseProvider").GetString());
            Assert.True(okDoc.RootElement.TryGetProperty("timestampUtc", out _));
        }

        _fakePublisher.IsHealthy = false;
        var degradedHealth = await _client.GetAsync("/health");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, degradedHealth.StatusCode);
        using (var degDoc = JsonDocument.Parse(await degradedHealth.Content.ReadAsStringAsync()))
        {
            Assert.Equal("Degraded", degDoc.RootElement.GetProperty("status").GetString());
            Assert.Equal("Connected", degDoc.RootElement.GetProperty("database").GetString());
            Assert.Equal("Disconnected", degDoc.RootElement.GetProperty("rabbitmq").GetString());
        }
    }

    [Fact]
    public async Task InputValidation_AndCorrelationIdSanitization_EnforcedProperly()
    {
        var token = await LoginAsLibrarianAsync();
        using var authClient = _factory.CreateClient();
        authClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        // TotalCopies <= 0 must return 400 (no silent coercion to 1)
        var badCopies = await authClient.PostAsJsonAsync("/books", new
        {
            title = "Zero Copy Book",
            author = "Author",
            isbn = "123",
            description = "Desc",
            totalCopies = 0
        });
        Assert.Equal(HttpStatusCode.BadRequest, badCopies.StatusCode);

        // Invalid status filter must return 400
        var badStatusAll = await authClient.GetAsync("/reservations?status=InvalidState");
        Assert.Equal(HttpStatusCode.BadRequest, badStatusAll.StatusCode);

        var badStatusUser = await _client.GetAsync($"/users/{SeedUserId}/reservations?status=Bogus");
        Assert.Equal(HttpStatusCode.BadRequest, badStatusUser.StatusCode);

        // Invalid email format must return 400
        var badEmail = await authClient.PostAsJsonAsync("/users", new
        {
            fullName = "Bad Email User",
            email = "not-an-email",
            phoneNumber = "0900000000"
        });
        Assert.Equal(HttpStatusCode.BadRequest, badEmail.StatusCode);

        // Dangerous & overly long X-Correlation-ID must be sanitized and clamped <= 64 chars without 500
        var dangerousHeader = new string('a', 90) + "'\"<script>alert(1)</script>";
        using var req = new HttpRequestMessage(HttpMethod.Post, "/reservations")
        {
            Content = JsonContent.Create(new { bookId = SeedSingleCopyBookId, userId = SeedUserId })
        };
        req.Headers.Add("X-Correlation-ID", dangerousHeader);

        var res = await _client.SendAsync(req);
        Assert.Equal(HttpStatusCode.Accepted, res.StatusCode);

        var returnedCid = res.Headers.GetValues("X-Correlation-ID").Single();
        Assert.True(returnedCid.Length <= 64);
        Assert.DoesNotContain("'", returnedCid);
        Assert.DoesNotContain("<", returnedCid);
        Assert.DoesNotContain(">", returnedCid);
    }

    [Fact]
    public async Task DiagnosticsReplay_WhenRabbitMqDown_Returns503()
    {
        _fakePublisher.ThrowOnPublish = true;
        var token = await LoginAsLibrarianAsync();
        using var authClient = _factory.CreateClient();
        authClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        var poisonRes = await authClient.PostAsync("/diagnostics/poison-message", null);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, poisonRes.StatusCode);

        var replayRes = await authClient.PostAsync("/diagnostics/replay-dlq", null);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, replayRes.StatusCode);
    }

    [Fact]
    public async Task RoleSeparatedAuth_PublicFiveSpecEndpointsWorkWithoutToken_WhileAllElevenAdminEndpointsReturn401()
    {
        // All 5 minimum spec endpoints + public reader & telemetry endpoints must succeed without any token.
        Assert.Equal(HttpStatusCode.OK, (await _client.GetAsync("/books")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await _client.GetAsync($"/books/{SeedSingleCopyBookId}")).StatusCode);

        var createRes = await _client.PostAsJsonAsync("/reservations", new
        {
            bookId = SeedSingleCopyBookId,
            userId = SeedUserId
        });
        Assert.Equal(HttpStatusCode.Accepted, createRes.StatusCode);
        using var createdDoc = JsonDocument.Parse(await createRes.Content.ReadAsStringAsync());
        var reservationId = createdDoc.RootElement.GetProperty("id").GetGuid();

        Assert.Equal(HttpStatusCode.OK, (await _client.GetAsync($"/reservations/{reservationId}")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await _client.GetAsync($"/users/{SeedUserId}/reservations")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await _client.PostAsync($"/reservations/{reservationId}/cancel", null)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await _client.GetAsync("/dashboard/snapshot")).StatusCode);

        // All 12 Librarian management endpoints (including GET /users) must strictly return 401 without Bearer token.
        Assert.Equal(HttpStatusCode.Unauthorized, (await _client.GetAsync("/users")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await _client.PostAsJsonAsync("/books", new { title = "X", totalCopies = 1 })).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await _client.PutAsJsonAsync($"/books/{SeedSingleCopyBookId}", new { totalCopies = 2 })).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await _client.PostAsJsonAsync("/users", new { fullName = "X", email = "x@lib.vn" })).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await _client.GetAsync("/reservations")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await _client.PutAsJsonAsync($"/reservations/{reservationId}/status", new { newStatus = "Borrowed" })).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await _client.GetAsync("/reservations/export.csv")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await _client.GetAsync("/audit-logs")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await _client.GetAsync("/audit-logs/export.csv")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await _client.PostAsync($"/diagnostics/republish/{reservationId}", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await _client.PostAsync("/diagnostics/poison-message", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await _client.PostAsync("/diagnostics/replay-dlq", null)).StatusCode);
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
            // ignore
        }
    }

    private sealed class FakeMessagePublisher : IMessagePublisher
    {
        public bool IsHealthy { get; set; } = true;
        public bool ThrowOnPublish { get; set; }
        public List<(string Exchange, string RoutingKey, object Message, string? CorrelationId)> PublishedMessages { get; } = [];

        public Task PublishAsync<T>(
            string exchange,
            string routingKey,
            T message,
            string? correlationId = null,
            int retryCount = 0,
            CancellationToken ct = default)
        {
            if (ThrowOnPublish)
            {
                throw new InvalidOperationException("Simulated RabbitMQ outage.");
            }

            PublishedMessages.Add((exchange, routingKey, message!, correlationId));
            return Task.CompletedTask;
        }

        public Task PublishRawAsync(
            string exchange,
            string routingKey,
            string rawPayload,
            string? correlationId = null,
            CancellationToken ct = default)
        {
            if (ThrowOnPublish)
            {
                throw new InvalidOperationException("Simulated RabbitMQ outage.");
            }

            PublishedMessages.Add((exchange, routingKey, rawPayload, correlationId));
            return Task.CompletedTask;
        }

        public Task<DeadLetterReplayResult> ReplayDeadLetterQueueAsync(
            int maxCount,
            string correlationId,
            CancellationToken ct = default)
        {
            if (ThrowOnPublish)
            {
                throw new InvalidOperationException("Simulated RabbitMQ outage.");
            }

            return Task.FromResult(new DeadLetterReplayResult(ReplayedCount: Math.Min(maxCount, 2), RemainingDeadLetterMessages: 0));
        }

        public RabbitMqQueueMetrics GetQueueMetrics() =>
            new(IsHealthy, RabbitMqConstants.ReservationQueueName, 0, IsHealthy ? 1u : 0u, RabbitMqConstants.DeadLetterQueueName, 0);

        public bool CheckHealth() => IsHealthy;
    }
}
