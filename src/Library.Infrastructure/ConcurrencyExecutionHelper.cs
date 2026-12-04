using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Library.Infrastructure;

public static class ConcurrencyExecutionHelper
{
    public const int DefaultMaxRetries = 5;

    internal static readonly SemaphoreSlim InMemoryGate = new(1, 1);

    public static async Task<T> ExecuteWithRetryAsync<T>(
        LibraryDbContext db,
        ILogger logger,
        string operationName,
        Func<CancellationToken, Task<T>> operation,
        CancellationToken ct = default,
        int maxRetries = DefaultMaxRetries)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await operation(ct);
            }
            catch (Exception ex) when (attempt <= maxRetries && IsTransientConcurrencyException(ex))
            {
                db.ChangeTracker.Clear();
                var delayMs = (35 * attempt) + Random.Shared.Next(10, 40);
                logger.LogWarning(
                    "Transient concurrency contention in {Operation} (attempt {Attempt}/{MaxRetries}): {Message}. Retrying in {DelayMs}ms.",
                    operationName, attempt, maxRetries, ex.Message, delayMs);
                await Task.Delay(delayMs, ct);
            }
        }
    }

    public static bool IsTransientConcurrencyException(Exception ex)
    {
        for (var current = ex; current is not null; current = current.InnerException)
        {
            if (current is DbUpdateConcurrencyException)
            {
                return true;
            }

            if (current is PostgresException pgEx &&
                pgEx.SqlState is PostgresErrorCodes.SerializationFailure or PostgresErrorCodes.DeadlockDetected)
            {
                return true;
            }

            if (current is SqliteException sqliteEx &&
                sqliteEx.SqliteErrorCode is 5 or 6) // SQLITE_BUSY / SQLITE_LOCKED
            {
                return true;
            }
        }

        return false;
    }
}
