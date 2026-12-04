using Library.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace Library.API.Realtime;

public sealed class AuditChangeWatcherService(
    IServiceProvider serviceProvider,
    LibraryEventBus eventBus,
    ILogger<AuditChangeWatcherService> logger) : BackgroundService
{
    private const int MaxTrackedAuditIds = 256;

    private readonly IServiceProvider _serviceProvider = serviceProvider;
    private readonly LibraryEventBus _eventBus = eventBus;
    private readonly ILogger<AuditChangeWatcherService> _logger = logger;

    private readonly HashSet<Guid> _seenIds = [];
    private readonly Queue<Guid> _seenOrder = new();
    private DateTime? _cursorUtc;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (_eventBus.SubscriberCount == 0)
                {
                    _cursorUtc = null;
                    await _eventBus.WaitForSignalAsync(TimeSpan.FromSeconds(5), stoppingToken);
                    continue;
                }

                await PollNewAuditEventsAsync(stoppingToken);
                await _eventBus.WaitForSignalAsync(TimeSpan.FromSeconds(2), stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogDebug("AuditChangeWatcherService transient warning: {Message}", ex.Message);
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(2), stoppingToken);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
            }
        }
    }

    private async Task PollNewAuditEventsAsync(CancellationToken ct)
    {
        using var scope = _serviceProvider.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LibraryDbContext>();

        if (_cursorUtc is null)
        {
            // Anchor cursor to latest audit event so new subscribers only receive live changes going forward.
            var recent = await db.AuditLogs
                .AsNoTracking()
                .OrderByDescending(a => a.CreatedAt)
                .Take(20)
                .Select(a => new { a.Id, a.CreatedAt })
                .ToListAsync(ct);

            foreach (var item in recent)
            {
                RememberSeen(item.Id);
            }

            _cursorUtc = recent.Count > 0 ? recent[0].CreatedAt : DateTime.UtcNow;
            return;
        }

        // Fast index-only check (IX_AuditLogs_CreatedAt LIMIT 1) avoids loading full rows when idle.
        var latestId = await db.AuditLogs
            .AsNoTracking()
            .OrderByDescending(a => a.CreatedAt)
            .Select(a => a.Id)
            .FirstOrDefaultAsync(ct);

        if (latestId == Guid.Empty || _seenIds.Contains(latestId))
        {
            return;
        }

        var lookback = _cursorUtc.Value.AddSeconds(-1);
        var newLogs = await db.AuditLogs
            .AsNoTracking()
            .Where(a => a.CreatedAt >= lookback)
            .OrderBy(a => a.CreatedAt)
            .Take(50)
            .ToListAsync(ct);

        foreach (var log in newLogs)
        {
            if (!_seenIds.Contains(log.Id))
            {
                RememberSeen(log.Id);
                _eventBus.Publish(new LibraryRealtimeEvent(
                    Type: "library-update",
                    ServiceName: log.ServiceName,
                    EventType: log.EventType,
                    ReservationId: log.ReservationId,
                    CorrelationId: log.CorrelationId,
                    Message: log.Message,
                    TimestampUtc: log.CreatedAt));
            }

            if (log.CreatedAt > _cursorUtc.Value)
            {
                _cursorUtc = log.CreatedAt;
            }
        }
    }

    private void RememberSeen(Guid id)
    {
        if (_seenIds.Add(id))
        {
            _seenOrder.Enqueue(id);
            while (_seenOrder.Count > MaxTrackedAuditIds)
            {
                var oldest = _seenOrder.Dequeue();
                _seenIds.Remove(oldest);
            }
        }
    }
}
