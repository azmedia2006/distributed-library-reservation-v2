using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Library.Domain;
using Library.Infrastructure;
using Library.Infrastructure.Persistence;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;

namespace Library.Tests;

public sealed class LoanLifecycleTests : IDisposable
{
    private readonly string _dbPath;
    private readonly StubMessagePublisher _stubPublisher = new();
    private readonly WebApplicationFactory<Program> _factory;
    private readonly HttpClient _client;

    private static readonly Guid SeedUserId = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid SeedBookId = Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa");

    public LoanLifecycleTests()
    {
        _dbPath = Path.Combine(Path.GetTempPath(), $"library-loan-lifecycle-{Guid.NewGuid():N}.db");

        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Testing");
            builder.UseSetting("Database:Provider", "Sqlite");
            builder.UseSetting("ConnectionStrings:LibraryDb", $"Data Source={_dbPath}");
            builder.UseSetting("StaffAuth:Username", "thuthu");
            builder.UseSetting("StaffAuth:Password", "loan-secret-123");
            builder.UseSetting("StaffAuth:SigningKey", "LoanLifecycleTest-SigningKey-Min16Chars!");
            builder.UseSetting("StaffAuth:TokenLifetimeHours", "12");
            builder.UseSetting("RateLimiting:AuthPermitLimit", "50");
            builder.UseSetting("RateLimiting:ReservationsPermitLimit", "200");

            builder.ConfigureServices(services =>
            {
                services.RemoveAll<IMessagePublisher>();
                services.AddSingleton<IMessagePublisher>(_stubPublisher);
            });
        });

        _client = _factory.CreateClient();
    }

    private async Task<HttpClient> CreateLibrarianClientAsync()
    {
        var loginRes = await _client.PostAsJsonAsync("/auth/login", new
        {
            username = "thuthu",
            password = "loan-secret-123"
        });
        loginRes.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await loginRes.Content.ReadAsStringAsync());
        var token = doc.RootElement.GetProperty("token").GetString()!;

        var authClient = _factory.CreateClient();
        authClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return authClient;
    }

    private async Task<Reservation> SeedReservationAsync(
        ReservationStatus status,
        DateTime? dueAtUtc = null,
        DateTime? holdExpiresAtUtc = null,
        int renewalCount = 0)
    {
        var now = DateTime.UtcNow;
        var reservation = new Reservation
        {
            Id = Guid.NewGuid(),
            BookId = SeedBookId,
            UserId = SeedUserId,
            Status = status,
            CorrelationId = $"loan-test-{Guid.NewGuid():N}"[..20],
            CreatedAt = now.AddDays(-2),
            ProcessedAt = status == ReservationStatus.Pending ? null : now.AddDays(-2),
            HoldExpiresAtUtc = holdExpiresAtUtc,
            BorrowedAt = status is ReservationStatus.Borrowed or ReservationStatus.Returned ? now.AddDays(-1) : null,
            DueAtUtc = dueAtUtc,
            ReturnedAt = status == ReservationStatus.Returned ? now.AddHours(-1) : null,
            RenewalCount = renewalCount
        };

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LibraryDbContext>();
        db.Reservations.Add(reservation);
        await db.SaveChangesAsync();
        return reservation;
    }

    [Fact]
    public async Task RenewReservation_BorrowedExtendsDueDateUpToTwice_AndRejectsThirdAttemptWith400()
    {
        var initialDue = DateTime.UtcNow.AddDays(5);
        var reservation = await SeedReservationAsync(ReservationStatus.Borrowed, dueAtUtc: initialDue);

        using var authClient = await CreateLibrarianClientAsync();

        // 1st renewal: +7 days
        var firstRes = await authClient.PostAsJsonAsync($"/reservations/{reservation.Id}/renew", new { extraDays = 7 });
        Assert.Equal(HttpStatusCode.OK, firstRes.StatusCode);
        using (var doc1 = JsonDocument.Parse(await firstRes.Content.ReadAsStringAsync()))
        {
            Assert.Equal(reservation.Id, doc1.RootElement.GetProperty("id").GetGuid());
            Assert.Equal("Borrowed", doc1.RootElement.GetProperty("status").GetString());
            Assert.Equal(1, doc1.RootElement.GetProperty("renewalCount").GetInt32());
            Assert.Equal(2, doc1.RootElement.GetProperty("maxRenewals").GetInt32());
            Assert.False(string.IsNullOrWhiteSpace(doc1.RootElement.GetProperty("message").GetString()));
            var due1 = doc1.RootElement.GetProperty("dueAtUtc").GetDateTime().ToUniversalTime();
            Assert.True(Math.Abs((due1 - initialDue.AddDays(7)).TotalSeconds) < 5);
        }

        // 2nd renewal: +10 days
        var secondRes = await authClient.PostAsJsonAsync($"/reservations/{reservation.Id}/renew", new { extraDays = 10 });
        Assert.Equal(HttpStatusCode.OK, secondRes.StatusCode);
        using (var doc2 = JsonDocument.Parse(await secondRes.Content.ReadAsStringAsync()))
        {
            Assert.Equal(2, doc2.RootElement.GetProperty("renewalCount").GetInt32());
            Assert.Equal(2, doc2.RootElement.GetProperty("maxRenewals").GetInt32());
            var due2 = doc2.RootElement.GetProperty("dueAtUtc").GetDateTime().ToUniversalTime();
            Assert.True(Math.Abs((due2 - initialDue.AddDays(17)).TotalSeconds) < 5);
        }

        // 3rd renewal must be rejected with 400 ProblemDetails
        var thirdRes = await authClient.PostAsJsonAsync($"/reservations/{reservation.Id}/renew", new { extraDays = 7 });
        Assert.Equal(HttpStatusCode.BadRequest, thirdRes.StatusCode);
        using (var doc3 = JsonDocument.Parse(await thirdRes.Content.ReadAsStringAsync()))
        {
            Assert.Equal(400, doc3.RootElement.GetProperty("status").GetInt32());
            Assert.False(string.IsNullOrWhiteSpace(doc3.RootElement.GetProperty("message").GetString()));
        }

        // Verify GET /reservations/{id} and GET /reservations expose renewalCount = 2 and audit trail entries
        var detailRes = await _client.GetAsync($"/reservations/{reservation.Id}");
        Assert.Equal(HttpStatusCode.OK, detailRes.StatusCode);
        using (var detailDoc = JsonDocument.Parse(await detailRes.Content.ReadAsStringAsync()))
        {
            Assert.Equal(2, detailDoc.RootElement.GetProperty("renewalCount").GetInt32());
            var loanRenewedAudits = detailDoc.RootElement.GetProperty("auditTrail")
                .EnumerateArray()
                .Count(a => a.GetProperty("eventType").GetString() == "LoanRenewed" &&
                            a.GetProperty("serviceName").GetString() == "Library.API");
            Assert.Equal(2, loanRenewedAudits);
        }

        var listRes = await authClient.GetAsync("/reservations");
        Assert.Equal(HttpStatusCode.OK, listRes.StatusCode);
        using (var listDoc = JsonDocument.Parse(await listRes.Content.ReadAsStringAsync()))
        {
            var matched = listDoc.RootElement.EnumerateArray()
                .First(el => el.GetProperty("id").GetGuid() == reservation.Id);
            Assert.Equal(2, matched.GetProperty("renewalCount").GetInt32());
        }

        // Invalid extraDays bounds -> 400; missing reservation -> 404
        Assert.Equal(
            HttpStatusCode.BadRequest,
            (await authClient.PostAsJsonAsync($"/reservations/{reservation.Id}/renew", new { extraDays = 0 })).StatusCode);
        Assert.Equal(
            HttpStatusCode.BadRequest,
            (await authClient.PostAsJsonAsync($"/reservations/{reservation.Id}/renew", new { extraDays = 15 })).StatusCode);
        Assert.Equal(
            HttpStatusCode.NotFound,
            (await authClient.PostAsJsonAsync($"/reservations/{Guid.NewGuid()}/renew", new { extraDays = 7 })).StatusCode);
    }

    [Fact]
    public async Task RenewReservation_RejectsNonBorrowedStatesAndOverdueLoansWith400()
    {
        var futureDue = DateTime.UtcNow.AddDays(7);
        var pastDue = DateTime.UtcNow.AddHours(-3);

        var pending = await SeedReservationAsync(ReservationStatus.Pending);
        var reserved = await SeedReservationAsync(ReservationStatus.Reserved, holdExpiresAtUtc: DateTime.UtcNow.AddHours(12));
        var rejected = await SeedReservationAsync(ReservationStatus.Rejected);
        var returned = await SeedReservationAsync(ReservationStatus.Returned, dueAtUtc: futureDue);
        var overdueBorrowed = await SeedReservationAsync(ReservationStatus.Borrowed, dueAtUtc: pastDue);

        using var authClient = await CreateLibrarianClientAsync();

        foreach (var candidate in new[] { pending, reserved, rejected, returned, overdueBorrowed })
        {
            var res = await authClient.PostAsJsonAsync($"/reservations/{candidate.Id}/renew", new { extraDays = 7 });
            Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
            using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
            Assert.Equal(400, doc.RootElement.GetProperty("status").GetInt32());
            Assert.False(string.IsNullOrWhiteSpace(doc.RootElement.GetProperty("message").GetString()));
        }

        // Confirm none of their renewal counts incremented
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LibraryDbContext>();
        var ids = new[] { pending.Id, reserved.Id, rejected.Id, returned.Id, overdueBorrowed.Id };
        var counts = await db.Reservations
            .AsNoTracking()
            .Where(r => ids.Contains(r.Id))
            .Select(r => r.RenewalCount)
            .ToListAsync();
        Assert.All(counts, c => Assert.Equal(0, c));
    }

    [Fact]
    public async Task RenewReservation_RequiresLibrarianAuth_AndSupportsEmptyBodyDefaultSevenDays()
    {
        var initialDue = DateTime.UtcNow.AddDays(4);
        var reservation = await SeedReservationAsync(ReservationStatus.Borrowed, dueAtUtc: initialDue);

        // Unauthenticated -> 401
        var unauthRes = await _client.PostAsync($"/reservations/{reservation.Id}/renew", null);
        Assert.Equal(HttpStatusCode.Unauthorized, unauthRes.StatusCode);

        using var authClient = await CreateLibrarianClientAsync();

        // Empty body (no content) -> defaults to 7 days
        var emptyBodyRes = await authClient.PostAsync($"/reservations/{reservation.Id}/renew", null);
        Assert.Equal(HttpStatusCode.OK, emptyBodyRes.StatusCode);
        using (var doc1 = JsonDocument.Parse(await emptyBodyRes.Content.ReadAsStringAsync()))
        {
            Assert.Equal(1, doc1.RootElement.GetProperty("renewalCount").GetInt32());
            Assert.Equal(2, doc1.RootElement.GetProperty("maxRenewals").GetInt32());
            var due1 = doc1.RootElement.GetProperty("dueAtUtc").GetDateTime().ToUniversalTime();
            Assert.True(Math.Abs((due1 - initialDue.AddDays(7)).TotalSeconds) < 5);
        }

        // Empty JSON object "{}" -> also defaults to 7 days
        using var emptyJson = new StringContent("{}", Encoding.UTF8, "application/json");
        var emptyJsonRes = await authClient.PostAsync($"/reservations/{reservation.Id}/renew", emptyJson);
        Assert.Equal(HttpStatusCode.OK, emptyJsonRes.StatusCode);
        using (var doc2 = JsonDocument.Parse(await emptyJsonRes.Content.ReadAsStringAsync()))
        {
            Assert.Equal(2, doc2.RootElement.GetProperty("renewalCount").GetInt32());
            var due2 = doc2.RootElement.GetProperty("dueAtUtc").GetDateTime().ToUniversalTime();
            Assert.True(Math.Abs((due2 - initialDue.AddDays(14)).TotalSeconds) < 5);
        }
    }

    [Fact]
    public async Task RenewReservation_ConcurrentRace_NeverExceedsMaxRenewalsAndNeverLosesUpdates()
    {
        var raceDbPath = Path.Combine(Path.GetTempPath(), $"library-renew-race-{Guid.NewGuid():N}.db");
        var connString = $"Data Source={raceDbPath}";
        var pragmaInterceptor = new SqlitePragmaInterceptor();

        LibraryDbContext CreateContext()
        {
            var opts = new DbContextOptionsBuilder<LibraryDbContext>()
                .UseSqlite(connString)
                .AddInterceptors(pragmaInterceptor)
                .Options;
            return new LibraryDbContext(opts);
        }

        var bookId = Guid.NewGuid();
        var userId = Guid.NewGuid();
        var reservationId = Guid.NewGuid();
        var initialDue = DateTime.UtcNow.AddDays(10);

        try
        {
            await using (var setupDb = CreateContext())
            {
                await setupDb.Database.EnsureCreatedAsync();
                setupDb.Books.Add(new Book
                {
                    Id = bookId,
                    Title = "Concurrent Renewal Guard",
                    Author = "Distributed Author",
                    ISBN = "978-0000000099",
                    TotalCopies = 2,
                    AvailableCopies = 1
                });
                setupDb.Users.Add(new User
                {
                    Id = userId,
                    FullName = "Renewal Racer",
                    Email = "racer@library.edu.vn"
                });
                setupDb.Reservations.Add(new Reservation
                {
                    Id = reservationId,
                    BookId = bookId,
                    UserId = userId,
                    Status = ReservationStatus.Borrowed,
                    BorrowedAt = DateTime.UtcNow.AddDays(-1),
                    DueAtUtc = initialDue,
                    RenewalCount = 0,
                    CorrelationId = "renew-race-01"
                });
                await setupDb.SaveChangesAsync();
            }

            // Fire 6 simultaneous renewals against the SAME Borrowed reservation
            var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var tasks = Enumerable.Range(1, 6).Select(i => Task.Run(async () =>
            {
                await gate.Task;
                await using var db = CreateContext();
                var svc = new ReservationService(db, NullLogger<ReservationService>.Instance);
                return await svc.RenewReservationAsync(reservationId, 7, $"thuthu-{i}", $"race-cid-{i}");
            })).ToArray();

            gate.SetResult();
            var results = await Task.WhenAll(tasks);

            Assert.Equal(2, results.Count(r => r.Outcome == ReservationRenewalOutcome.Success));
            Assert.Equal(4, results.Count(r => r.Outcome == ReservationRenewalOutcome.BusinessRuleViolation));

            await using var verifyDb = CreateContext();
            var finalRes = await verifyDb.Reservations.AsNoTracking().FirstAsync(r => r.Id == reservationId);
            var renewalAudits = await verifyDb.AuditLogs
                .CountAsync(a => a.ReservationId == reservationId && a.EventType == "LoanRenewed");

            Assert.Equal(2, finalRes.RenewalCount);
            Assert.NotNull(finalRes.DueAtUtc);
            var finalDueUtc = DateTime.SpecifyKind(finalRes.DueAtUtc.Value, DateTimeKind.Utc);
            Assert.True(Math.Abs((finalDueUtc - initialDue.AddDays(14)).TotalSeconds) < 5);
            Assert.Equal(2, renewalAudits);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            TryDelete(raceDbPath);
            TryDelete($"{raceDbPath}-wal");
            TryDelete($"{raceDbPath}-shm");
        }
    }

    [Fact]
    public async Task GetOverdueReservations_RequiresAuth_ValidatesQuery_AndDetectsOverdueAndExpiringHolds()
    {
        // Unauthenticated -> 401
        var unauthRes = await _client.GetAsync("/reservations/overdue");
        Assert.Equal(HttpStatusCode.Unauthorized, unauthRes.StatusCode);

        var now = DateTime.UtcNow;
        var overdueLoan = await SeedReservationAsync(
            ReservationStatus.Borrowed,
            dueAtUtc: now.AddHours(-5),
            renewalCount: 1);
        var activeLoan = await SeedReservationAsync(
            ReservationStatus.Borrowed,
            dueAtUtc: now.AddDays(4));
        var returnedPastDue = await SeedReservationAsync(
            ReservationStatus.Returned,
            dueAtUtc: now.AddDays(-3));
        var expiringSoonHold = await SeedReservationAsync(
            ReservationStatus.Reserved,
            holdExpiresAtUtc: now.AddHours(3));
        var expiringLaterHold = await SeedReservationAsync(
            ReservationStatus.Reserved,
            holdExpiresAtUtc: now.AddHours(18));
        var alreadyExpiredHold = await SeedReservationAsync(
            ReservationStatus.Reserved,
            holdExpiresAtUtc: now.AddHours(-2));

        using var authClient = await CreateLibrarianClientAsync();

        // Invalid expiringWithinHours -> 400
        Assert.Equal(HttpStatusCode.BadRequest, (await authClient.GetAsync("/reservations/overdue?expiringWithinHours=0")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await authClient.GetAsync("/reservations/overdue?expiringWithinHours=49")).StatusCode);

        // Default window (6 hours)
        var defaultRes = await authClient.GetAsync("/reservations/overdue");
        Assert.Equal(HttpStatusCode.OK, defaultRes.StatusCode);
        using (var doc = JsonDocument.Parse(await defaultRes.Content.ReadAsStringAsync()))
        {
            Assert.True(doc.RootElement.TryGetProperty("generatedAtUtc", out _));
            Assert.Equal(1, doc.RootElement.GetProperty("overdueCount").GetInt32());
            Assert.Equal(1, doc.RootElement.GetProperty("expiringSoonCount").GetInt32());

            var overdueList = doc.RootElement.GetProperty("overdueReservations").EnumerateArray().ToList();
            Assert.Single(overdueList);
            var od = overdueList[0];
            Assert.Equal(overdueLoan.Id, od.GetProperty("id").GetGuid());
            Assert.Equal(SeedBookId, od.GetProperty("bookId").GetGuid());
            Assert.False(string.IsNullOrWhiteSpace(od.GetProperty("bookTitle").GetString()));
            Assert.Equal(SeedUserId, od.GetProperty("userId").GetGuid());
            Assert.False(string.IsNullOrWhiteSpace(od.GetProperty("userName").GetString()));
            Assert.Equal("Borrowed", od.GetProperty("status").GetString());
            Assert.Equal(1, od.GetProperty("renewalCount").GetInt32());
            Assert.True(od.GetProperty("hoursOverdue").GetDouble() >= 4.9);

            var expiringList = doc.RootElement.GetProperty("expiringSoonHolds").EnumerateArray().ToList();
            Assert.Single(expiringList);
            var eh = expiringList[0];
            Assert.Equal(expiringSoonHold.Id, eh.GetProperty("id").GetGuid());
            Assert.Equal(SeedBookId, eh.GetProperty("bookId").GetGuid());
            Assert.False(string.IsNullOrWhiteSpace(eh.GetProperty("bookTitle").GetString()));
            Assert.Equal(SeedUserId, eh.GetProperty("userId").GetGuid());
            Assert.False(string.IsNullOrWhiteSpace(eh.GetProperty("userName").GetString()));
            Assert.Equal("Reserved", eh.GetProperty("status").GetString());
            var remaining = eh.GetProperty("hoursRemaining").GetDouble();
            Assert.True(remaining > 2.5 && remaining <= 3.1);

            // Non-overdue, returned, later-expiring, and already-expired records must be excluded
            Assert.DoesNotContain(overdueList, el => el.GetProperty("id").GetGuid() == activeLoan.Id);
            Assert.DoesNotContain(overdueList, el => el.GetProperty("id").GetGuid() == returnedPastDue.Id);
            Assert.DoesNotContain(expiringList, el => el.GetProperty("id").GetGuid() == expiringLaterHold.Id);
            Assert.DoesNotContain(expiringList, el => el.GetProperty("id").GetGuid() == alreadyExpiredHold.Id);
        }

        // Expanded window (24 hours) should now include expiringLaterHold too
        var expandedRes = await authClient.GetAsync("/reservations/overdue?expiringWithinHours=24");
        Assert.Equal(HttpStatusCode.OK, expandedRes.StatusCode);
        using (var expandedDoc = JsonDocument.Parse(await expandedRes.Content.ReadAsStringAsync()))
        {
            Assert.Equal(2, expandedDoc.RootElement.GetProperty("expiringSoonCount").GetInt32());
            var expiringIds = expandedDoc.RootElement.GetProperty("expiringSoonHolds")
                .EnumerateArray()
                .Select(el => el.GetProperty("id").GetGuid())
                .ToList();
            Assert.Contains(expiringSoonHold.Id, expiringIds);
            Assert.Contains(expiringLaterHold.Id, expiringIds);
        }
    }

    [Fact]
    public async Task SeedData_ExistingSqliteWithoutRenewalCountColumn_SafelyAddsColumn()
    {
        var legacyDbPath = Path.Combine(Path.GetTempPath(), $"library-legacy-schema-{Guid.NewGuid():N}.db");
        var connString = $"Data Source={legacyDbPath}";

        try
        {
            // Create a legacy SQLite database without the RenewalCount column on Reservations
            await using (var conn = new SqliteConnection(connString))
            {
                await conn.OpenAsync();
                await using var cmd = conn.CreateCommand();
                cmd.CommandText = """
                    CREATE TABLE "Books" (
                        "Id" TEXT NOT NULL CONSTRAINT "PK_Books" PRIMARY KEY,
                        "Title" TEXT NOT NULL,
                        "Author" TEXT NOT NULL,
                        "ISBN" TEXT NOT NULL,
                        "Description" TEXT NULL,
                        "TotalCopies" INTEGER NOT NULL,
                        "AvailableCopies" INTEGER NOT NULL,
                        "CreatedAt" TEXT NOT NULL
                    );
                    CREATE TABLE "Users" (
                        "Id" TEXT NOT NULL CONSTRAINT "PK_Users" PRIMARY KEY,
                        "FullName" TEXT NOT NULL,
                        "Email" TEXT NOT NULL,
                        "PhoneNumber" TEXT NOT NULL,
                        "CreatedAt" TEXT NOT NULL
                    );
                    CREATE TABLE "Reservations" (
                        "Id" TEXT NOT NULL CONSTRAINT "PK_Reservations" PRIMARY KEY,
                        "BookId" TEXT NOT NULL,
                        "UserId" TEXT NOT NULL,
                        "Status" INTEGER NOT NULL,
                        "ReasonMessage" TEXT NULL,
                        "CorrelationId" TEXT NULL,
                        "IdempotencyKey" TEXT NULL,
                        "PublishedToQueue" INTEGER NOT NULL DEFAULT 0,
                        "CreatedAt" TEXT NOT NULL,
                        "ProcessedAt" TEXT NULL,
                        "HoldExpiresAtUtc" TEXT NULL,
                        "BorrowedAt" TEXT NULL,
                        "DueAtUtc" TEXT NULL,
                        "ReturnedAt" TEXT NULL
                    );
                    CREATE TABLE "AuditLogs" (
                        "Id" TEXT NOT NULL CONSTRAINT "PK_AuditLogs" PRIMARY KEY,
                        "ReservationId" TEXT NULL,
                        "CorrelationId" TEXT NOT NULL,
                        "ServiceName" TEXT NOT NULL,
                        "EventType" TEXT NOT NULL,
                        "Message" TEXT NOT NULL,
                        "CreatedAt" TEXT NOT NULL
                    );
                    CREATE TABLE "OutboxMessages" (
                        "Id" TEXT NOT NULL CONSTRAINT "PK_OutboxMessages" PRIMARY KEY,
                        "AggregateId" TEXT NOT NULL,
                        "EventType" TEXT NOT NULL,
                        "Payload" TEXT NOT NULL,
                        "CorrelationId" TEXT NOT NULL,
                        "CreatedAtUtc" TEXT NOT NULL,
                        "ProcessedAtUtc" TEXT NULL,
                        "RetryCount" INTEGER NOT NULL,
                        "LastError" TEXT NULL
                    );
                    """;
                await cmd.ExecuteNonQueryAsync();
            }

            var options = new DbContextOptionsBuilder<LibraryDbContext>()
                .UseSqlite(connString)
                .AddInterceptors(new SqlitePragmaInterceptor())
                .Options;

            await using var db = new LibraryDbContext(options);
            await LibraryDbContext.SeedDataAsync(db, NullLogger.Instance);

            var book = await db.Books.AsNoTracking().FirstAsync();
            var user = await db.Users.AsNoTracking().FirstAsync();

            var res = new Reservation
            {
                Id = Guid.NewGuid(),
                BookId = book.Id,
                UserId = user.Id,
                Status = ReservationStatus.Borrowed,
                DueAtUtc = DateTime.UtcNow.AddDays(7)
            };
            db.Reservations.Add(res);
            await db.SaveChangesAsync();

            var loaded = await db.Reservations.AsNoTracking().FirstAsync(r => r.Id == res.Id);
            Assert.Equal(0, loaded.RenewalCount);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            TryDelete(legacyDbPath);
            TryDelete($"{legacyDbPath}-wal");
            TryDelete($"{legacyDbPath}-shm");
        }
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

    private sealed class StubMessagePublisher : IMessagePublisher
    {
        public Task PublishAsync<T>(
            string exchange,
            string routingKey,
            T message,
            string? correlationId = null,
            int retryCount = 0,
            CancellationToken ct = default) => Task.CompletedTask;

        public Task PublishRawAsync(
            string exchange,
            string routingKey,
            string rawPayload,
            string? correlationId = null,
            CancellationToken ct = default) => Task.CompletedTask;

        public Task<DeadLetterReplayResult> ReplayDeadLetterQueueAsync(
            int maxCount,
            string correlationId,
            CancellationToken ct = default) => Task.FromResult(new DeadLetterReplayResult(0, 0));

        public RabbitMqQueueMetrics GetQueueMetrics() =>
            new(true, RabbitMqConstants.ReservationQueueName, 0, 1u, RabbitMqConstants.DeadLetterQueueName, 0);

        public bool CheckHealth() => true;
    }
}
