using System.Data;
using Library.Domain;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Library.Infrastructure;

public class LibraryDbContext(DbContextOptions<LibraryDbContext> options) : DbContext(options)
{
    private const long PostgresSeedAdvisoryLockId = 74839201;
    private static readonly SemaphoreSlim InProcessSeedLock = new(1, 1);

    public DbSet<Book> Books => Set<Book>();
    public DbSet<User> Users => Set<User>();
    public DbSet<Reservation> Reservations => Set<Reservation>();
    public DbSet<AuditLog> AuditLogs => Set<AuditLog>();
    public DbSet<OutboxMessage> OutboxMessages => Set<OutboxMessage>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);

        modelBuilder.Entity<Book>(entity =>
        {
            entity.ToTable("Books", table =>
            {
                table.HasCheckConstraint("CK_Books_TotalCopies_NonNegative", "\"TotalCopies\" >= 0");
                table.HasCheckConstraint("CK_Books_AvailableCopies_NonNegative", "\"AvailableCopies\" >= 0");
                table.HasCheckConstraint("CK_Books_AvailableCopies_Lte_Total", "\"AvailableCopies\" <= \"TotalCopies\"");
            });

            entity.HasKey(b => b.Id);
            entity.Property(b => b.Title).IsRequired().HasMaxLength(250);
            entity.Property(b => b.Author).IsRequired().HasMaxLength(150);
            entity.Property(b => b.ISBN).IsRequired().HasMaxLength(50);
            entity.Property(b => b.Description).HasMaxLength(2000);
            entity.HasIndex(b => b.ISBN);
        });

        modelBuilder.Entity<User>(entity =>
        {
            entity.HasKey(u => u.Id);
            entity.Property(u => u.FullName).IsRequired().HasMaxLength(150);
            entity.Property(u => u.Email).IsRequired().HasMaxLength(150);
            entity.Property(u => u.PhoneNumber).HasMaxLength(30);
            entity.Property(u => u.PasswordHash).HasMaxLength(256).HasDefaultValue(string.Empty);
            entity.HasIndex(u => u.Email)
                  .IsUnique()
                  .HasFilter("\"Email\" <> ''");
        });

        modelBuilder.Entity<Reservation>(entity =>
        {
            entity.ToTable("Reservations", table =>
            {
                table.HasCheckConstraint("CK_Reservations_RenewalCount_NonNegative", "\"RenewalCount\" >= 0");
            });

            entity.HasKey(r => r.Id);
            entity.Property(r => r.CorrelationId).HasMaxLength(100);
            entity.Property(r => r.IdempotencyKey).HasMaxLength(64);
            entity.Property(r => r.ReasonMessage).HasMaxLength(500);
            entity.Property(r => r.PublishedToQueue).HasDefaultValue(false);
            entity.Property(r => r.RenewalCount).HasDefaultValue(0);
            entity.HasIndex(r => new { r.UserId, r.Status });
            entity.HasIndex(r => new { r.Status, r.CreatedAt });
            entity.HasIndex(r => new { r.Status, r.HoldExpiresAtUtc });
            entity.HasIndex(r => new { r.Status, r.DueAtUtc });
            entity.HasIndex(r => r.IdempotencyKey)
                  .IsUnique()
                  .HasFilter("\"IdempotencyKey\" IS NOT NULL AND \"IdempotencyKey\" <> ''");

            entity.HasOne(r => r.Book)
                  .WithMany()
                  .HasForeignKey(r => r.BookId)
                  .OnDelete(DeleteBehavior.Restrict);

            entity.HasOne(r => r.User)
                  .WithMany()
                  .HasForeignKey(r => r.UserId)
                  .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<AuditLog>(entity =>
        {
            entity.HasKey(a => a.Id);
            entity.Property(a => a.CorrelationId).HasMaxLength(100);
            entity.Property(a => a.ServiceName).IsRequired().HasMaxLength(80);
            entity.Property(a => a.EventType).IsRequired().HasMaxLength(80);
            entity.Property(a => a.Message).IsRequired().HasMaxLength(600);
            entity.HasIndex(a => a.CreatedAt);
            entity.HasIndex(a => a.CorrelationId);
            entity.HasIndex(a => a.ReservationId);
        });

        modelBuilder.Entity<OutboxMessage>(entity =>
        {
            entity.HasKey(o => o.Id);
            entity.Property(o => o.EventType).IsRequired().HasMaxLength(100);
            entity.Property(o => o.Payload).IsRequired();
            entity.Property(o => o.CorrelationId).HasMaxLength(100);
            entity.Property(o => o.LastError).HasMaxLength(500);
            entity.HasIndex(o => new { o.ProcessedAtUtc, o.CreatedAtUtc });
            entity.HasIndex(o => o.AggregateId);
        });
    }

    public static async Task SeedDataAsync(
        LibraryDbContext context,
        ILogger? logger = null,
        CancellationToken ct = default)
    {
        await InProcessSeedLock.WaitAsync(ct);
        try
        {
            if (context.Database.IsNpgsql())
            {
                await SeedPostgresAsync(context, logger, ct);
            }
            else if (context.Database.IsSqlite())
            {
                await SeedSqliteAsync(context, logger, ct);
            }
            else
            {
                await context.Database.EnsureCreatedAsync(ct);
                await InsertSeedEntitiesIdempotentlyAsync(context, ct);
            }
        }
        finally
        {
            InProcessSeedLock.Release();
        }
    }

    private static async Task SeedPostgresAsync(
        LibraryDbContext context,
        ILogger? logger,
        CancellationToken ct)
    {
        var lockAcquired = false;
        await context.Database.OpenConnectionAsync(ct);
        try
        {
            await context.Database.ExecuteSqlRawAsync(
                $"SELECT pg_advisory_lock({PostgresSeedAdvisoryLockId});", ct);
            lockAcquired = true;

            await context.Database.EnsureCreatedAsync(ct);
            await ApplyPostgresSchemaUpgradesAsync(context, ct);

            await using var transaction = await context.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
            await InsertSeedEntitiesIdempotentlyAsync(context, ct);
            await transaction.CommitAsync(ct);

            logger?.LogInformation("PostgreSQL schema verified and seed data initialized.");
        }
        finally
        {
            if (lockAcquired)
            {
                try
                {
                    await context.Database.ExecuteSqlRawAsync(
                        $"SELECT pg_advisory_unlock({PostgresSeedAdvisoryLockId});", CancellationToken.None);
                }
                catch (Exception ex)
                {
                    logger?.LogWarning("Could not release PostgreSQL seed advisory lock: {Message}", ex.Message);
                }
            }

            await context.Database.CloseConnectionAsync();
        }
    }

    private static async Task ApplyPostgresSchemaUpgradesAsync(LibraryDbContext context, CancellationToken ct)
    {
        await context.Database.ExecuteSqlRawAsync(
            """ALTER TABLE "Reservations" ADD COLUMN IF NOT EXISTS "CorrelationId" character varying(100);""", ct);

        await context.Database.ExecuteSqlRawAsync(
            """ALTER TABLE "Reservations" ADD COLUMN IF NOT EXISTS "IdempotencyKey" character varying(64);""", ct);

        await context.Database.ExecuteSqlRawAsync(
            """ALTER TABLE "Reservations" ADD COLUMN IF NOT EXISTS "PublishedToQueue" boolean NOT NULL DEFAULT false;""", ct);

        await context.Database.ExecuteSqlRawAsync(
            """ALTER TABLE "Reservations" ADD COLUMN IF NOT EXISTS "HoldExpiresAtUtc" timestamp with time zone;""", ct);

        await context.Database.ExecuteSqlRawAsync(
            """ALTER TABLE "Reservations" ADD COLUMN IF NOT EXISTS "DueAtUtc" timestamp with time zone;""", ct);

        await context.Database.ExecuteSqlRawAsync(
            """ALTER TABLE "Reservations" ADD COLUMN IF NOT EXISTS "RenewalCount" integer NOT NULL DEFAULT 0;""", ct);

        await context.Database.ExecuteSqlRawAsync(
            """CREATE UNIQUE INDEX IF NOT EXISTS "IX_Reservations_IdempotencyKey" ON "Reservations" ("IdempotencyKey") WHERE "IdempotencyKey" IS NOT NULL AND "IdempotencyKey" <> '';""", ct);

        await context.Database.ExecuteSqlRawAsync(
            """CREATE INDEX IF NOT EXISTS "IX_Reservations_Status_HoldExpiresAtUtc" ON "Reservations" ("Status", "HoldExpiresAtUtc");""", ct);

        await context.Database.ExecuteSqlRawAsync(
            """CREATE INDEX IF NOT EXISTS "IX_Reservations_Status_DueAtUtc" ON "Reservations" ("Status", "DueAtUtc");""", ct);

        await context.Database.ExecuteSqlRawAsync(
            """
            CREATE TABLE IF NOT EXISTS "AuditLogs" (
                "Id" uuid NOT NULL PRIMARY KEY,
                "ReservationId" uuid NULL,
                "CorrelationId" character varying(100) NOT NULL DEFAULT '',
                "ServiceName" character varying(80) NOT NULL,
                "EventType" character varying(80) NOT NULL,
                "Message" character varying(600) NOT NULL,
                "CreatedAt" timestamp with time zone NOT NULL
            );
            """, ct);

        await context.Database.ExecuteSqlRawAsync(
            """CREATE INDEX IF NOT EXISTS "IX_AuditLogs_CreatedAt" ON "AuditLogs" ("CreatedAt");""", ct);

        await context.Database.ExecuteSqlRawAsync(
            """CREATE INDEX IF NOT EXISTS "IX_AuditLogs_CorrelationId" ON "AuditLogs" ("CorrelationId");""", ct);

        await context.Database.ExecuteSqlRawAsync(
            """CREATE INDEX IF NOT EXISTS "IX_AuditLogs_ReservationId" ON "AuditLogs" ("ReservationId");""", ct);

        await context.Database.ExecuteSqlRawAsync(
            """
            CREATE TABLE IF NOT EXISTS "OutboxMessages" (
                "Id" uuid NOT NULL PRIMARY KEY,
                "AggregateId" uuid NOT NULL,
                "EventType" character varying(100) NOT NULL,
                "Payload" text NOT NULL,
                "CorrelationId" character varying(100) NOT NULL DEFAULT '',
                "CreatedAtUtc" timestamp with time zone NOT NULL,
                "ProcessedAtUtc" timestamp with time zone NULL,
                "RetryCount" integer NOT NULL DEFAULT 0,
                "LastError" character varying(500) NULL
            );
            """, ct);

        await context.Database.ExecuteSqlRawAsync(
            """CREATE INDEX IF NOT EXISTS "IX_OutboxMessages_ProcessedAtUtc_CreatedAtUtc" ON "OutboxMessages" ("ProcessedAtUtc", "CreatedAtUtc");""", ct);

        await context.Database.ExecuteSqlRawAsync(
            """CREATE INDEX IF NOT EXISTS "IX_OutboxMessages_AggregateId" ON "OutboxMessages" ("AggregateId");""", ct);

        await context.Database.ExecuteSqlRawAsync(
            """ALTER TABLE "Users" ADD COLUMN IF NOT EXISTS "PasswordHash" character varying(256) NOT NULL DEFAULT '';""", ct);

        await context.Database.ExecuteSqlRawAsync(
            """CREATE UNIQUE INDEX IF NOT EXISTS "IX_Users_Email" ON "Users" ("Email") WHERE "Email" <> '';""", ct);

        await context.Database.ExecuteSqlRawAsync(
            """
            DO $$
            BEGIN
                ALTER TABLE "Books" ADD CONSTRAINT "CK_Books_TotalCopies_NonNegative" CHECK ("TotalCopies" >= 0);
            EXCEPTION WHEN duplicate_object THEN NULL;
            END $$;
            DO $$
            BEGIN
                ALTER TABLE "Books" ADD CONSTRAINT "CK_Books_AvailableCopies_NonNegative" CHECK ("AvailableCopies" >= 0);
            EXCEPTION WHEN duplicate_object THEN NULL;
            END $$;
            DO $$
            BEGIN
                ALTER TABLE "Books" ADD CONSTRAINT "CK_Books_AvailableCopies_Lte_Total" CHECK ("AvailableCopies" <= "TotalCopies");
            EXCEPTION WHEN duplicate_object THEN NULL;
            END $$;
            DO $$
            BEGIN
                ALTER TABLE "Reservations" ADD CONSTRAINT "CK_Reservations_RenewalCount_NonNegative" CHECK ("RenewalCount" >= 0);
            EXCEPTION WHEN duplicate_object THEN NULL;
            END $$;
            """, ct);
    }

    private static async Task SeedSqliteAsync(
        LibraryDbContext context,
        ILogger? logger,
        CancellationToken ct)
    {
        const int maxAttempts = 6;
        for (var attempt = 1; attempt <= maxAttempts; attempt++)
        {
            var connection = context.Database.GetDbConnection();
            var openedByUs = false;
            try
            {
                // Open read-write first so SqlitePragmaInterceptor switches any legacy non-WAL DB file
                // to WAL mode before EnsureCreatedAsync's Mode=ReadOnly existence probe runs.
                if (connection.State != ConnectionState.Open)
                {
                    await context.Database.OpenConnectionAsync(ct);
                    openedByUs = true;
                }

                await context.Database.EnsureCreatedAsync(ct);
                await ApplySqliteSchemaUpgradesAsync(context, ct);

                await using var transaction = await context.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
                await InsertSeedEntitiesIdempotentlyAsync(context, ct);
                await transaction.CommitAsync(ct);

                logger?.LogInformation("SQLite schema verified (WAL + busy_timeout) and seed data initialized.");
                return;
            }
            catch (Exception ex) when (attempt < maxAttempts && IsTransientSqliteInitError(ex))
            {
                context.ChangeTracker.Clear();
                logger?.LogWarning(
                    "SQLite initialization contention (attempt {Attempt}/{MaxAttempts}): {Message}",
                    attempt, maxAttempts, ex.Message);
                await Task.Delay(100 * attempt, ct);
            }
            finally
            {
                if (openedByUs && connection.State == ConnectionState.Open)
                {
                    await context.Database.CloseConnectionAsync();
                }
            }
        }
    }

    private static async Task ApplySqliteSchemaUpgradesAsync(LibraryDbContext context, CancellationToken ct)
    {
        var connection = context.Database.GetDbConnection();
        var shouldClose = connection.State != ConnectionState.Open;
        if (shouldClose)
        {
            await context.Database.OpenConnectionAsync(ct);
        }

        try
        {
            var hasRenewalCount = false;
            await using (var cmd = connection.CreateCommand())
            {
                cmd.CommandText = """PRAGMA table_info("Reservations");""";
                await using var reader = await cmd.ExecuteReaderAsync(ct);
                while (await reader.ReadAsync(ct))
                {
                    if (string.Equals(reader.GetString(1), "RenewalCount", StringComparison.OrdinalIgnoreCase))
                    {
                        hasRenewalCount = true;
                        break;
                    }
                }
            }

            if (!hasRenewalCount)
            {
                try
                {
                    await context.Database.ExecuteSqlRawAsync(
                        """ALTER TABLE "Reservations" ADD COLUMN "RenewalCount" INTEGER NOT NULL DEFAULT 0 CHECK ("RenewalCount" >= 0);""",
                        ct);
                }
                catch (SqliteException ex) when (ex.Message.Contains("duplicate column", StringComparison.OrdinalIgnoreCase))
                {
                    // Another instance added the column concurrently; safe to ignore.
                }
            }

            await context.Database.ExecuteSqlRawAsync(
                """CREATE INDEX IF NOT EXISTS "IX_Reservations_Status_DueAtUtc" ON "Reservations" ("Status", "DueAtUtc");""",
                ct);

            var hasPasswordHash = false;
            await using (var cmd = connection.CreateCommand())
            {
                cmd.CommandText = """PRAGMA table_info("Users");""";
                await using var reader = await cmd.ExecuteReaderAsync(ct);
                while (await reader.ReadAsync(ct))
                {
                    if (string.Equals(reader.GetString(1), "PasswordHash", StringComparison.OrdinalIgnoreCase))
                    {
                        hasPasswordHash = true;
                        break;
                    }
                }
            }

            if (!hasPasswordHash)
            {
                try
                {
                    await context.Database.ExecuteSqlRawAsync(
                        """ALTER TABLE "Users" ADD COLUMN "PasswordHash" TEXT NOT NULL DEFAULT '';""",
                        ct);
                }
                catch (SqliteException ex) when (ex.Message.Contains("duplicate column", StringComparison.OrdinalIgnoreCase))
                {
                    // Another instance added the column concurrently; safe to ignore.
                }
            }
        }
        finally
        {
            if (shouldClose)
            {
                await context.Database.CloseConnectionAsync();
            }
        }
    }

    private static bool IsTransientSqliteInitError(Exception ex)
    {
        for (var current = ex; current is not null; current = current.InnerException)
        {
            if (current is SqliteException sqliteEx &&
                sqliteEx.SqliteErrorCode is 1 or 5 or 6 or 19)
            {
                return true;
            }
        }

        return false;
    }

    private static async Task InsertSeedEntitiesIdempotentlyAsync(LibraryDbContext context, CancellationToken ct)
    {
        if (!await context.Users.AnyAsync(ct))
        {
            var seedUsers = GetSeedUsers();
            var existingUserIds = await context.Users
                .AsNoTracking()
                .Select(u => u.Id)
                .ToHashSetAsync(ct);

            var missingUsers = seedUsers.Where(u => !existingUserIds.Contains(u.Id)).ToList();
            if (missingUsers.Count > 0)
            {
                await context.Users.AddRangeAsync(missingUsers, ct);
            }
        }
        else
        {
            var usersMissingPassword = await context.Users
                .Where(u => string.IsNullOrEmpty(u.PasswordHash))
                .ToListAsync(ct);

            foreach (var user in usersMissingPassword)
            {
                user.PasswordHash = PasswordHasherHelper.HashPassword(PasswordHasherHelper.DefaultDemoPassword);
            }
        }

        if (!await context.Books.AnyAsync(ct))
        {
            var seedBooks = GetSeedBooks();
            var existingBookIds = await context.Books
                .AsNoTracking()
                .Select(b => b.Id)
                .ToHashSetAsync(ct);

            var missingBooks = seedBooks.Where(b => !existingBookIds.Contains(b.Id)).ToList();
            if (missingBooks.Count > 0)
            {
                await context.Books.AddRangeAsync(missingBooks, ct);
            }
        }

        await context.SaveChangesAsync(ct);
    }

    private static List<User> GetSeedUsers() =>
    [
        new User
        {
            Id = Guid.Parse("11111111-1111-1111-1111-111111111111"),
            FullName = "Nguyễn Văn An",
            Email = "an.nguyen@library.edu.vn",
            PhoneNumber = "0901234567",
            PasswordHash = PasswordHasherHelper.HashPassword(PasswordHasherHelper.DefaultDemoPassword)
        },
        new User
        {
            Id = Guid.Parse("22222222-2222-2222-2222-222222222222"),
            FullName = "Trần Thị Bình",
            Email = "binh.tran@library.edu.vn",
            PhoneNumber = "0912345678",
            PasswordHash = PasswordHasherHelper.HashPassword(PasswordHasherHelper.DefaultDemoPassword)
        },
        new User
        {
            Id = Guid.Parse("33333333-3333-3333-3333-333333333333"),
            FullName = "Lê Hoàng Cường",
            Email = "cuong.le@library.edu.vn",
            PhoneNumber = "0987654321",
            PasswordHash = PasswordHasherHelper.HashPassword(PasswordHasherHelper.DefaultDemoPassword)
        }
    ];

    private static List<Book> GetSeedBooks() =>
    [
        new Book
        {
            Id = Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa"),
            Title = "Designing Data-Intensive Applications",
            Author = "Martin Kleppmann",
            ISBN = "978-1449373320",
            Description = "Kiến trúc cốt lõi của các hệ thống phân tán tin cậy, mở rộng cao và dễ bảo trì.",
            TotalCopies = 3,
            AvailableCopies = 3
        },
        new Book
        {
            Id = Guid.Parse("bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb"),
            Title = "Distributed Systems: Principles and Paradigms",
            Author = "Andrew S. Tanenbaum, Maarten van Steen",
            ISBN = "978-1543057386",
            Description = "Giáo trình nền tảng về nguyên lý, đồng thuận phân tán, giao tiếp tiến trình và chịu lỗi.",
            TotalCopies = 2,
            AvailableCopies = 2
        },
        new Book
        {
            Id = Guid.Parse("cccccccc-cccc-cccc-cccc-cccccccccccc"),
            Title = "Building Microservices: Designing Fine-Grained Systems",
            Author = "Sam Newman",
            ISBN = "978-1492034025",
            Description = "Thiết kế kiến trúc dịch vụ phân tán và giao tiếp bất đồng bộ qua hàng đợi thông điệp (chỉ còn 1 bản — phù hợp kiểm thử tranh chấp đặt mượn).",
            TotalCopies = 1,
            AvailableCopies = 1
        },
        new Book
        {
            Id = Guid.Parse("dddddddd-dddd-dddd-dddd-dddddddddddd"),
            Title = "Clean Architecture: A Craftsman's Guide",
            Author = "Robert C. Martin",
            ISBN = "978-0134494166",
            Description = "Nguyên tắc thiết kế kiến trúc phần mềm phân tầng độc lập hạ tầng.",
            TotalCopies = 4,
            AvailableCopies = 4
        },
        new Book
        {
            Id = Guid.Parse("eeeeeeee-eeee-eeee-eeee-eeeeeeeeeeee"),
            Title = "Enterprise Integration Patterns",
            Author = "Gregor Hohpe, Bobby Woolf",
            ISBN = "978-0321200686",
            Description = "Các mẫu tích hợp thông điệp chuẩn: Message Queue, Correlation Identifier, Dead Letter Channel và Idempotent Receiver.",
            TotalCopies = 2,
            AvailableCopies = 2
        }
    ];
}
