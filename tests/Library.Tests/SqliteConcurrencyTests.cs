using Library.Domain;
using Library.Infrastructure;
using Library.Infrastructure.Persistence;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace Library.Tests;

public sealed class SqliteConcurrencyTests : IDisposable
{
    private readonly string _dbPath;
    private readonly string _connectionString;
    private readonly SqlitePragmaInterceptor _pragmaInterceptor = new();

    public SqliteConcurrencyTests()
    {
        _dbPath = Path.Combine(Path.GetTempPath(), $"library-concurrency-{Guid.NewGuid():N}.db");
        _connectionString = $"Data Source={_dbPath}";
    }

    private LibraryDbContext CreateContext()
    {
        var options = new DbContextOptionsBuilder<LibraryDbContext>()
            .UseSqlite(_connectionString)
            .AddInterceptors(_pragmaInterceptor)
            .Options;
        return new LibraryDbContext(options);
    }

    [Fact]
    public async Task ProcessReservation_TenConcurrentRequestsForSingleCopy_ApprovesExactlyOneAndNeverOverbooks()
    {
        var bookId = Guid.NewGuid();
        var userId = Guid.NewGuid();
        List<Reservation> reservations;

        await using (var setupDb = CreateContext())
        {
            await setupDb.Database.EnsureCreatedAsync();

            setupDb.Books.Add(new Book
            {
                Id = bookId,
                Title = "Building Microservices (Single Copy)",
                Author = "Sam Newman",
                ISBN = "978-1492034025",
                TotalCopies = 1,
                AvailableCopies = 1
            });
            setupDb.Users.Add(new User
            {
                Id = userId,
                FullName = "Concurrency Tester",
                Email = "tester@library.edu.vn"
            });

            reservations = Enumerable.Range(1, 10).Select(i => new Reservation
            {
                Id = Guid.NewGuid(),
                BookId = bookId,
                UserId = userId,
                Status = ReservationStatus.Pending,
                CorrelationId = $"burst-sql-{i}"
            }).ToList();

            setupDb.Reservations.AddRange(reservations);
            await setupDb.SaveChangesAsync();
        }

        // Launch 10 truly concurrent workers using independent DbContext instances against the same SQLite WAL database.
        var startGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var tasks = reservations.Select(r => Task.Run(async () =>
        {
            await startGate.Task;
            await using var db = CreateContext();
            var service = new ReservationService(db, NullLogger<ReservationService>.Instance);
            return await service.ProcessReservationAsync(
                new ReservationRequestedMessage
                {
                    ReservationId = r.Id,
                    BookId = bookId,
                    UserId = userId,
                    RequestedAt = r.CreatedAt,
                    CorrelationId = r.CorrelationId
                },
                r.CorrelationId ?? "burst");
        })).ToArray();

        startGate.SetResult();
        var results = await Task.WhenAll(tasks);

        Assert.Equal(1, results.Count(r => r.Outcome == ReservationProcessOutcome.Approved));
        Assert.Equal(9, results.Count(r => r.Outcome == ReservationProcessOutcome.Rejected));

        await using var verifyDb = CreateContext();
        var finalBook = await verifyDb.Books.AsNoTracking().FirstAsync(b => b.Id == bookId);
        var reservedCount = await verifyDb.Reservations.CountAsync(r => r.BookId == bookId && r.Status == ReservationStatus.Reserved);
        var rejectedCount = await verifyDb.Reservations.CountAsync(r => r.BookId == bookId && r.Status == ReservationStatus.Rejected);

        Assert.Equal(0, finalBook.AvailableCopies);
        Assert.Equal(1, reservedCount);
        Assert.Equal(9, rejectedCount);
    }

    [Fact]
    public async Task CancelVsProcess_ConcurrentRaceOnPendingReservation_NeverLeaksInventory()
    {
        var bookId = Guid.NewGuid();
        var userId = Guid.NewGuid();

        await using (var setupDb = CreateContext())
        {
            await setupDb.Database.EnsureCreatedAsync();
            setupDb.Books.Add(new Book
            {
                Id = bookId,
                Title = "Race Invariant Book",
                Author = "Distributed Author",
                ISBN = "978-0000000001",
                TotalCopies = 5,
                AvailableCopies = 5
            });
            setupDb.Users.Add(new User
            {
                Id = userId,
                FullName = "Race Tester",
                Email = "race@library.edu.vn"
            });
            await setupDb.SaveChangesAsync();
        }

        // Run 10 rounds racing Worker ProcessReservationAsync vs API CancelReservationAsync on the SAME Pending record.
        for (var round = 0; round < 10; round++)
        {
            var reservationId = Guid.NewGuid();
            int copiesBefore;

            await using (var roundDb = CreateContext())
            {
                copiesBefore = await roundDb.Books
                    .Where(b => b.Id == bookId)
                    .Select(b => b.AvailableCopies)
                    .FirstAsync();

                roundDb.Reservations.Add(new Reservation
                {
                    Id = reservationId,
                    BookId = bookId,
                    UserId = userId,
                    Status = ReservationStatus.Pending,
                    CorrelationId = $"race-{round}"
                });
                await roundDb.SaveChangesAsync();
            }

            var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            var workerTask = Task.Run(async () =>
            {
                await gate.Task;
                await using var db = CreateContext();
                var svc = new ReservationService(db, NullLogger<ReservationService>.Instance);
                return await svc.ProcessReservationAsync(
                    new ReservationRequestedMessage
                    {
                        ReservationId = reservationId,
                        BookId = bookId,
                        UserId = userId,
                        RequestedAt = DateTime.UtcNow,
                        CorrelationId = $"race-{round}"
                    },
                    $"race-{round}");
            });

            var cancelTask = Task.Run(async () =>
            {
                await gate.Task;
                await using var db = CreateContext();
                var svc = new ReservationService(db, NullLogger<ReservationService>.Instance);
                return await svc.CancelReservationAsync(reservationId, "Concurrent cancel", $"race-{round}");
            });

            gate.SetResult();
            await Task.WhenAll(workerTask, cancelTask);

            await using var checkDb = CreateContext();
            var finalReservation = await checkDb.Reservations.AsNoTracking().FirstAsync(r => r.Id == reservationId);
            var copiesAfter = await checkDb.Books.Where(b => b.Id == bookId).Select(b => b.AvailableCopies).FirstAsync();

            // Strict inventory conservation invariant:
            // - If final status is Rejected, AvailableCopies MUST equal copiesBefore (zero stock leak).
            // - If final status is Reserved, AvailableCopies MUST equal copiesBefore - 1.
            Assert.NotEqual(ReservationStatus.Pending, finalReservation.Status);
            if (finalReservation.Status == ReservationStatus.Rejected)
            {
                Assert.Equal(copiesBefore, copiesAfter);
            }
            else
            {
                Assert.Equal(ReservationStatus.Reserved, finalReservation.Status);
                Assert.Equal(copiesBefore - 1, copiesAfter);
            }
        }
    }

    [Fact]
    public async Task UpdateStatus_ConcurrentDoubleReturn_RestoresAvailableCopiesExactlyOnce()
    {
        var bookId = Guid.NewGuid();
        var userId = Guid.NewGuid();
        var reservationId = Guid.NewGuid();

        await using (var setupDb = CreateContext())
        {
            await setupDb.Database.EnsureCreatedAsync();
            setupDb.Books.Add(new Book
            {
                Id = bookId,
                Title = "Double Return Guard",
                Author = "Author",
                ISBN = "978-0000000002",
                TotalCopies = 3,
                AvailableCopies = 1
            });
            setupDb.Users.Add(new User
            {
                Id = userId,
                FullName = "Returner",
                Email = "returner@library.edu.vn"
            });
            setupDb.Reservations.Add(new Reservation
            {
                Id = reservationId,
                BookId = bookId,
                UserId = userId,
                Status = ReservationStatus.Borrowed,
                BorrowedAt = DateTime.UtcNow.AddHours(-2)
            });
            await setupDb.SaveChangesAsync();
        }

        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var tasks = Enumerable.Range(1, 2).Select(_ => Task.Run(async () =>
        {
            await gate.Task;
            await using var db = CreateContext();
            var svc = new ReservationService(db, NullLogger<ReservationService>.Instance);
            return await svc.UpdateStatusAsync(reservationId, ReservationStatus.Returned, "double-ret", "thuthu");
        })).ToArray();

        gate.SetResult();
        var results = await Task.WhenAll(tasks);

        Assert.Equal(1, results.Count(r => r.Success));
        Assert.Equal(1, results.Count(r => !r.Success));

        await using var verifyDb = CreateContext();
        var book = await verifyDb.Books.AsNoTracking().FirstAsync(b => b.Id == bookId);
        Assert.Equal(2, book.AvailableCopies);
    }

    [Fact]
    public async Task CancelReservation_ConcurrentDoubleCancelOnReserved_RestoresAvailableCopiesExactlyOnce()
    {
        var bookId = Guid.NewGuid();
        var userId = Guid.NewGuid();
        var reservationId = Guid.NewGuid();

        await using (var setupDb = CreateContext())
        {
            await setupDb.Database.EnsureCreatedAsync();
            setupDb.Books.Add(new Book
            {
                Id = bookId,
                Title = "Double Cancel Guard",
                Author = "Author",
                ISBN = "978-0000000003",
                TotalCopies = 3,
                AvailableCopies = 1
            });
            setupDb.Users.Add(new User
            {
                Id = userId,
                FullName = "Canceller",
                Email = "canceller@library.edu.vn"
            });
            setupDb.Reservations.Add(new Reservation
            {
                Id = reservationId,
                BookId = bookId,
                UserId = userId,
                Status = ReservationStatus.Reserved,
                ProcessedAt = DateTime.UtcNow.AddMinutes(-5)
            });
            await setupDb.SaveChangesAsync();
        }

        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var tasks = Enumerable.Range(1, 2).Select(_ => Task.Run(async () =>
        {
            await gate.Task;
            await using var db = CreateContext();
            var svc = new ReservationService(db, NullLogger<ReservationService>.Instance);
            return await svc.CancelReservationAsync(reservationId, "Concurrent cancel");
        })).ToArray();

        gate.SetResult();
        var results = await Task.WhenAll(tasks);

        Assert.Equal(1, results.Count(r => r.Success));
        Assert.Equal(1, results.Count(r => !r.Success));

        await using var verifyDb = CreateContext();
        var book = await verifyDb.Books.AsNoTracking().FirstAsync(b => b.Id == bookId);
        Assert.Equal(2, book.AvailableCopies);
    }

    [Fact]
    public async Task UpdateBook_AdjustsAvailableCopiesByDeltaAndRejectsBelowCheckedOut()
    {
        var bookId = Guid.NewGuid();
        await using (var setupDb = CreateContext())
        {
            await setupDb.Database.EnsureCreatedAsync();
            setupDb.Books.Add(new Book
            {
                Id = bookId,
                Title = "Inventory Delta Book",
                Author = "Author",
                ISBN = "978-0000000004",
                TotalCopies = 4,
                AvailableCopies = 1 // 3 copies currently checked out
            });
            await setupDb.SaveChangesAsync();
        }

        await using (var db = CreateContext())
        {
            var svc = new BookInventoryService(db, NullLogger<BookInventoryService>.Instance);

            // Reduce below checked-out (3) -> must fail with IsConflict
            var conflict = await svc.UpdateBookAsync(bookId, null, null, null, null, totalCopies: 2, "cid-1", "thuthu");
            Assert.False(conflict.Success);
            Assert.True(conflict.IsConflict);

            // Increase to 6 (+2 delta) -> AvailableCopies should become 3
            var increase = await svc.UpdateBookAsync(bookId, "Updated Title", null, null, null, totalCopies: 6, "cid-2", "thuthu");
            Assert.True(increase.Success);
            Assert.Equal(6, increase.Book?.TotalCopies);
            Assert.Equal(3, increase.Book?.AvailableCopies);
            Assert.Equal("Updated Title", increase.Book?.Title);
        }
    }

    [Fact]
    public async Task SeedData_ConcurrentStartupOnFreshSqlite_IsIdempotentAndSafe()
    {
        var tasks = Enumerable.Range(1, 4).Select(_ => Task.Run(async () =>
        {
            await using var db = CreateContext();
            await LibraryDbContext.SeedDataAsync(db, NullLogger.Instance);
        })).ToArray();

        await Task.WhenAll(tasks);

        await using var verifyDb = CreateContext();
        Assert.Equal(3, await verifyDb.Users.CountAsync());
        Assert.Equal(5, await verifyDb.Books.CountAsync());
    }

    [Fact]
    public async Task ExpireStaleHolds_AtomicallyReleasesExpiredHoldOnceAndKeepsActiveHold()
    {
        var bookId = Guid.NewGuid();
        var userId = Guid.NewGuid();
        var expiredResId = Guid.NewGuid();
        var activeResId = Guid.NewGuid();

        await using (var setupDb = CreateContext())
        {
            await setupDb.Database.EnsureCreatedAsync();
            setupDb.Books.Add(new Book
            {
                Id = bookId,
                Title = "Hold Expiry Book",
                Author = "Policy Author",
                ISBN = "978-0000000005",
                TotalCopies = 2,
                AvailableCopies = 0
            });
            setupDb.Users.Add(new User
            {
                Id = userId,
                FullName = "Hold Tester",
                Email = "hold@library.edu.vn"
            });
            setupDb.Reservations.AddRange(
                new Reservation
                {
                    Id = expiredResId,
                    BookId = bookId,
                    UserId = userId,
                    Status = ReservationStatus.Reserved,
                    CorrelationId = "hold-expired-01",
                    ProcessedAt = DateTime.UtcNow.AddDays(-3),
                    HoldExpiresAtUtc = DateTime.UtcNow.AddMinutes(-10)
                },
                new Reservation
                {
                    Id = activeResId,
                    BookId = bookId,
                    UserId = userId,
                    Status = ReservationStatus.Reserved,
                    CorrelationId = "hold-active-01",
                    ProcessedAt = DateTime.UtcNow.AddHours(-1),
                    HoldExpiresAtUtc = DateTime.UtcNow.AddHours(24)
                });
            await setupDb.SaveChangesAsync();
        }

        // Run two concurrent hold expiry sweeps against the same DB to ensure single restoration.
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sweepTasks = Enumerable.Range(1, 2).Select(_ => Task.Run(async () =>
        {
            await gate.Task;
            await using var db = CreateContext();
            var svc = new ReservationService(db, NullLogger<ReservationService>.Instance);
            return await svc.ExpireStaleHoldsAsync();
        })).ToArray();

        gate.SetResult();
        var releasedCounts = await Task.WhenAll(sweepTasks);
        Assert.Equal(1, releasedCounts.Sum());

        await using var verifyDb = CreateContext();
        var expiredRes = await verifyDb.Reservations.AsNoTracking().FirstAsync(r => r.Id == expiredResId);
        var activeRes = await verifyDb.Reservations.AsNoTracking().FirstAsync(r => r.Id == activeResId);
        var book = await verifyDb.Books.AsNoTracking().FirstAsync(b => b.Id == bookId);
        var holdExpiredAudits = await verifyDb.AuditLogs
            .CountAsync(a => a.ReservationId == expiredResId && a.EventType == "HoldExpired");

        Assert.Equal(ReservationStatus.Rejected, expiredRes.Status);
        Assert.Equal(ReservationStatus.Reserved, activeRes.Status);
        Assert.Equal(1, book.AvailableCopies);
        Assert.Equal(1, holdExpiredAudits);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        TryDeleteFile(_dbPath);
        TryDeleteFile($"{_dbPath}-wal");
        TryDeleteFile($"{_dbPath}-shm");
    }

    private static void TryDeleteFile(string path)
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
}
