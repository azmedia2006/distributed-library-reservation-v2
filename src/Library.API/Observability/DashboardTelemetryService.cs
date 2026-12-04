using Library.API.Realtime;
using Library.Domain;
using Library.Infrastructure;
using Library.Infrastructure.Options;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;

namespace Library.API.Observability;

public sealed record HealthPayloadDto(
    string Status,
    string Database,
    string Rabbitmq,
    string DatabaseProvider,
    DateTime TimestampUtc);

public sealed record OutboxSummaryDto(
    int Pending,
    int Failed,
    int ProcessedLast24h);

public sealed record QueueMetricsPayloadDto(
    bool Connected,
    string ExchangeName,
    string MainQueueName,
    uint MainQueueMessages,
    uint MainQueueConsumers,
    string DeadLetterExchangeName,
    string DeadLetterQueueName,
    uint DeadLetterMessages,
    int MaxRetryCount,
    OutboxSummaryDto Outbox,
    DateTime TimestampUtc);

public sealed record StatsPayloadDto(
    int TotalBooks,
    int TotalCopies,
    int AvailableCopies,
    int BorrowedCopies,
    int TotalUsers,
    int TotalReservations,
    int PendingReservations,
    int ReservedReservations,
    int BorrowedReservations,
    int ReturnedReservations,
    int RejectedReservations,
    int OverdueLoans,
    int OutboxPending,
    int OutboxFailed,
    double ApprovalRatePercent,
    double InventoryUtilizationPercent);

public sealed record DashboardSnapshotDto(
    HealthPayloadDto Health,
    StatsPayloadDto Stats,
    QueueMetricsPayloadDto Queues,
    MetricsSummaryDto Metrics,
    DateTime TimestampUtc);

public sealed class DashboardTelemetryService(
    IMessagePublisher publisher,
    LibraryMetrics metrics,
    LibraryEventBus eventBus,
    IOptions<DatabaseOptions> dbOptions,
    IOptions<RabbitMqOptions> mqOptions,
    IOptions<WorkerOptions> workerOptions)
{
    private static readonly TimeSpan MicroCacheTtl = TimeSpan.FromSeconds(1);

    private readonly IMessagePublisher _publisher = publisher;
    private readonly LibraryMetrics _metrics = metrics;
    private readonly LibraryEventBus _eventBus = eventBus;
    private readonly DatabaseOptions _dbOptions = dbOptions.Value;
    private readonly RabbitMqOptions _mqOptions = mqOptions.Value;
    private readonly WorkerOptions _workerOptions = workerOptions.Value;

    private readonly Lock _cacheLock = new();
    private OutboxSummaryDto? _cachedOutbox;
    private long _cachedOutboxVersion;
    private DateTimeOffset _cachedOutboxExpiresAtUtc = DateTimeOffset.MinValue;

    private StatsPayloadDto? _cachedStats;
    private long _cachedStatsVersion;
    private DateTimeOffset _cachedStatsExpiresAtUtc = DateTimeOffset.MinValue;

    public async Task<(HealthPayloadDto Payload, HealthStatus OverallStatus)> GetHealthAsync(
        HealthCheckService healthCheckService,
        CancellationToken ct)
    {
        var report = await healthCheckService.CheckHealthAsync(ct);

        var dbEntry = report.Entries.TryGetValue("database", out var dbVal)
            ? dbVal.Status
            : HealthStatus.Unhealthy;
        var mqEntry = report.Entries.TryGetValue("rabbitmq", out var mqVal)
            ? mqVal.Status
            : HealthStatus.Degraded;

        var statusText = report.Status switch
        {
            HealthStatus.Healthy => "Healthy",
            HealthStatus.Degraded => "Degraded",
            _ => "Unhealthy"
        };

        var payload = new HealthPayloadDto(
            Status: statusText,
            Database: dbEntry == HealthStatus.Healthy ? "Connected" : "Disconnected",
            Rabbitmq: mqEntry == HealthStatus.Healthy ? "Connected" : "Disconnected",
            DatabaseProvider: _dbOptions.IsSqlite
                ? DatabaseOptions.SqliteProvider
                : DatabaseOptions.PostgresProvider,
            TimestampUtc: DateTime.UtcNow);

        return (payload, report.Status);
    }

    public async Task<OutboxSummaryDto> GetOutboxSummaryAsync(LibraryDbContext db, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        var version = _eventBus.ChangeVersion;

        lock (_cacheLock)
        {
            if (_cachedOutbox is not null &&
                _cachedOutboxVersion == version &&
                now < _cachedOutboxExpiresAtUtc)
            {
                return _cachedOutbox;
            }
        }

        var maxRetries = _workerOptions.OutboxMaxRetries;
        var since24h = DateTime.UtcNow.AddHours(-24);

        var agg = await db.OutboxMessages
            .AsNoTracking()
            .Where(o => o.ProcessedAtUtc == null || o.ProcessedAtUtc >= since24h)
            .GroupBy(_ => 1)
            .OrderBy(g => g.Key)
            .Select(g => new
            {
                Pending = g.Sum(o => o.ProcessedAtUtc == null && o.RetryCount < maxRetries ? 1 : 0),
                Failed = g.Sum(o => o.ProcessedAtUtc == null && o.RetryCount >= maxRetries ? 1 : 0),
                ProcessedLast24h = g.Sum(o => o.ProcessedAtUtc != null && o.ProcessedAtUtc >= since24h ? 1 : 0)
            })
            .FirstOrDefaultAsync(ct);

        var summary = new OutboxSummaryDto(
            Pending: agg?.Pending ?? 0,
            Failed: agg?.Failed ?? 0,
            ProcessedLast24h: agg?.ProcessedLast24h ?? 0);

        lock (_cacheLock)
        {
            _cachedOutbox = summary;
            _cachedOutboxVersion = version;
            _cachedOutboxExpiresAtUtc = DateTimeOffset.UtcNow + MicroCacheTtl;
        }

        return summary;
    }

    public async Task<QueueMetricsPayloadDto> GetQueuesAsync(LibraryDbContext db, CancellationToken ct)
    {
        var mq = _publisher.GetQueueMetrics();
        var outbox = await GetOutboxSummaryAsync(db, ct);

        return new QueueMetricsPayloadDto(
            Connected: mq.Connected,
            ExchangeName: RabbitMqConstants.ExchangeName,
            MainQueueName: mq.MainQueueName,
            MainQueueMessages: mq.MainQueueMessages,
            MainQueueConsumers: mq.MainQueueConsumers,
            DeadLetterExchangeName: RabbitMqConstants.DeadLetterExchangeName,
            DeadLetterQueueName: mq.DeadLetterQueueName,
            DeadLetterMessages: mq.DeadLetterMessages,
            MaxRetryCount: _mqOptions.MaxRetryCount,
            Outbox: outbox,
            TimestampUtc: DateTime.UtcNow);
    }

    public async Task<StatsPayloadDto> GetStatsAsync(LibraryDbContext db, CancellationToken ct)
    {
        var nowOffset = DateTimeOffset.UtcNow;
        var version = _eventBus.ChangeVersion;

        lock (_cacheLock)
        {
            if (_cachedStats is not null &&
                _cachedStatsVersion == version &&
                nowOffset < _cachedStatsExpiresAtUtc)
            {
                return _cachedStats;
            }
        }

        var now = DateTime.UtcNow;

        var bookStats = await db.Books
            .AsNoTracking()
            .GroupBy(_ => 1)
            .OrderBy(g => g.Key)
            .Select(g => new
            {
                TotalBooks = g.Count(),
                TotalCopies = g.Sum(b => b.TotalCopies),
                AvailableCopies = g.Sum(b => b.AvailableCopies)
            })
            .FirstOrDefaultAsync(ct);

        var totalUsers = await db.Users.AsNoTracking().CountAsync(ct);

        var statusCounts = await db.Reservations
            .AsNoTracking()
            .GroupBy(r => r.Status)
            .Select(g => new { Status = g.Key, Count = g.Count() })
            .ToDictionaryAsync(x => x.Status, x => x.Count, ct);

        var overdueLoans = await db.Reservations
            .AsNoTracking()
            .CountAsync(r => r.Status == ReservationStatus.Borrowed && r.DueAtUtc != null && r.DueAtUtc < now, ct);

        var outbox = await GetOutboxSummaryAsync(db, ct);

        var totalBooks = bookStats?.TotalBooks ?? 0;
        var totalCopies = bookStats?.TotalCopies ?? 0;
        var availableCopies = bookStats?.AvailableCopies ?? 0;
        var borrowedCopies = Math.Max(0, totalCopies - availableCopies);
        var pending = statusCounts.GetValueOrDefault(ReservationStatus.Pending);
        var reserved = statusCounts.GetValueOrDefault(ReservationStatus.Reserved);
        var borrowed = statusCounts.GetValueOrDefault(ReservationStatus.Borrowed);
        var returned = statusCounts.GetValueOrDefault(ReservationStatus.Returned);
        var rejected = statusCounts.GetValueOrDefault(ReservationStatus.Rejected);

        var processedTotal = reserved + borrowed + returned + rejected;
        var approvalRatePercent = processedTotal == 0
            ? 100.0
            : Math.Round((reserved + borrowed + returned) * 100.0 / processedTotal, 1);

        var inventoryUtilizationPercent = totalCopies == 0
            ? 0.0
            : Math.Round(borrowedCopies * 100.0 / totalCopies, 1);

        var payload = new StatsPayloadDto(
            TotalBooks: totalBooks,
            TotalCopies: totalCopies,
            AvailableCopies: availableCopies,
            BorrowedCopies: borrowedCopies,
            TotalUsers: totalUsers,
            TotalReservations: pending + reserved + borrowed + returned + rejected,
            PendingReservations: pending,
            ReservedReservations: reserved,
            BorrowedReservations: borrowed,
            ReturnedReservations: returned,
            RejectedReservations: rejected,
            OverdueLoans: overdueLoans,
            OutboxPending: outbox.Pending,
            OutboxFailed: outbox.Failed,
            ApprovalRatePercent: approvalRatePercent,
            InventoryUtilizationPercent: inventoryUtilizationPercent);

        lock (_cacheLock)
        {
            _cachedStats = payload;
            _cachedStatsVersion = version;
            _cachedStatsExpiresAtUtc = DateTimeOffset.UtcNow + MicroCacheTtl;
        }

        return payload;
    }

    public async Task<DashboardSnapshotDto> GetDashboardSnapshotAsync(
        HealthCheckService healthCheckService,
        LibraryDbContext db,
        CancellationToken ct)
    {
        var (health, _) = await GetHealthAsync(healthCheckService, ct);
        var stats = await GetStatsAsync(db, ct);
        var queues = await GetQueuesAsync(db, ct);
        var metricsSummary = _metrics.GetSummary(queues.Outbox.Pending, queues.Outbox.Failed);

        return new DashboardSnapshotDto(
            Health: health,
            Stats: stats,
            Queues: queues,
            Metrics: metricsSummary,
            TimestampUtc: DateTime.UtcNow);
    }
}
