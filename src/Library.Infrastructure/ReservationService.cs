using System.Data;
using Library.Domain;
using Library.Infrastructure.Options;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Library.Infrastructure;

public enum ReservationProcessOutcome
{
    Approved,
    Rejected,
    AlreadyProcessed,
    NotFound
}

public record ReservationProcessResult(
    ReservationProcessOutcome Outcome,
    Reservation? Reservation,
    int? AvailableCopies);

public record ReservationStatusUpdateResult(
    bool Success,
    bool NotFound,
    string? ErrorMessage,
    Reservation? Reservation,
    int? AvailableCopies);

public interface IReservationService
{
    Task<ReservationProcessResult> ProcessReservationAsync(
        ReservationRequestedMessage message,
        string correlationId,
        CancellationToken ct = default);

    Task<ReservationStatusUpdateResult> UpdateStatusAsync(
        Guid reservationId,
        ReservationStatus newStatus,
        string? correlationId = null,
        string? actor = null,
        CancellationToken ct = default);

    Task<ReservationStatusUpdateResult> CancelReservationAsync(
        Guid reservationId,
        string? reason = null,
        string? correlationId = null,
        string? actor = null,
        CancellationToken ct = default);

    Task<int> ExpireStaleHoldsAsync(CancellationToken ct = default);
}

public sealed class ReservationService(
    LibraryDbContext db,
    ILogger<ReservationService> logger,
    IOptions<WorkerOptions>? workerOptions = null) : IReservationService
{
    private const string ApprovedReasonMessage =
        "Đã xác nhận giữ sách thành công. Vui lòng đến quầy thư viện để nhận sách trước thời hạn giữ chỗ.";
    private const string OutOfStockReasonMessage =
        "Hết sách khả dụng tại thời điểm xử lý. Yêu cầu đặt mượn đã bị từ chối.";
    private const string MissingBookReasonMessage =
        "Không tìm thấy thông tin sách trong hệ thống.";
    private const string HoldExpiredReasonMessage =
        "Hết thời hạn giữ sách tự động. Phiếu đã được đóng và bản sách đã hoàn trả về kho khả dụng.";
    private const string PendingCancelledDefaultReason =
        "Đơn đặt mượn đang chờ duyệt đã được hủy.";
    private const string ReservedCancelledDefaultReason =
        "Đơn đặt trước đã được hủy và hoàn trả bản sách vào kho khả dụng.";

    private readonly LibraryDbContext _db = db;
    private readonly ILogger<ReservationService> _logger = logger;
    private readonly WorkerOptions _workerOptions = workerOptions?.Value ?? new WorkerOptions();

    public async Task<ReservationProcessResult> ProcessReservationAsync(
        ReservationRequestedMessage message,
        string correlationId,
        CancellationToken ct = default)
    {
        var fallbackCid = AuditMessageHelper.SanitizeCorrelationId(correlationId);

        if (!_db.Database.IsRelational())
        {
            return await ProcessReservationInMemoryAsync(message, fallbackCid, ct);
        }

        return await ConcurrencyExecutionHelper.ExecuteWithRetryAsync(
            _db,
            _logger,
            nameof(ProcessReservationAsync),
            token => ProcessReservationRelationalAsync(message, fallbackCid, token),
            ct);
    }

    public async Task<ReservationStatusUpdateResult> UpdateStatusAsync(
        Guid reservationId,
        ReservationStatus newStatus,
        string? correlationId = null,
        string? actor = null,
        CancellationToken ct = default)
    {
        if (newStatus is not (ReservationStatus.Borrowed or ReservationStatus.Returned))
        {
            var existing = await _db.Reservations
                .AsNoTracking()
                .Include(r => r.Book)
                .FirstOrDefaultAsync(r => r.Id == reservationId, ct);

            if (existing is null)
            {
                return new ReservationStatusUpdateResult(
                    false, true, "Không tìm thấy yêu cầu đặt mượn.", null, null);
            }

            return new ReservationStatusUpdateResult(
                false,
                false,
                "Trạng thái cập nhật hợp lệ là 'Borrowed' (3) hoặc 'Returned' (4).",
                existing,
                existing.Book?.AvailableCopies);
        }

        if (!_db.Database.IsRelational())
        {
            return await UpdateStatusInMemoryAsync(reservationId, newStatus, correlationId, actor, ct);
        }

        return await ConcurrencyExecutionHelper.ExecuteWithRetryAsync(
            _db,
            _logger,
            nameof(UpdateStatusAsync),
            token => UpdateStatusRelationalAsync(reservationId, newStatus, correlationId, actor, token),
            ct);
    }

    public async Task<ReservationStatusUpdateResult> CancelReservationAsync(
        Guid reservationId,
        string? reason = null,
        string? correlationId = null,
        string? actor = null,
        CancellationToken ct = default)
    {
        var customReason = string.IsNullOrWhiteSpace(reason)
            ? null
            : AuditMessageHelper.ClampMessage(reason, 480);

        if (!_db.Database.IsRelational())
        {
            return await CancelReservationInMemoryAsync(reservationId, customReason, correlationId, actor, ct);
        }

        return await ConcurrencyExecutionHelper.ExecuteWithRetryAsync(
            _db,
            _logger,
            nameof(CancelReservationAsync),
            token => CancelReservationRelationalAsync(reservationId, customReason, correlationId, actor, token),
            ct);
    }

    public async Task<int> ExpireStaleHoldsAsync(CancellationToken ct = default)
    {
        var now = DateTime.UtcNow;

        if (!_db.Database.IsRelational())
        {
            return await ExpireStaleHoldsInMemoryAsync(now, ct);
        }

        var expiredCandidates = await _db.Reservations
            .AsNoTracking()
            .Where(r => r.Status == ReservationStatus.Reserved &&
                        r.HoldExpiresAtUtc != null &&
                        r.HoldExpiresAtUtc <= now)
            .OrderBy(r => r.HoldExpiresAtUtc)
            .Take(50)
            .Select(r => new { r.Id, r.BookId, r.CorrelationId })
            .ToListAsync(ct);

        var releasedCount = 0;
        foreach (var candidate in expiredCandidates)
        {
            ct.ThrowIfCancellationRequested();

            var released = await ConcurrencyExecutionHelper.ExecuteWithRetryAsync(
                _db,
                _logger,
                nameof(ExpireStaleHoldsAsync),
                async token =>
                {
                    await using var transaction = await _db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, token);
                    try
                    {
                        var checkTime = DateTime.UtcNow;
                        var affected = await _db.Reservations
                            .Where(r => r.Id == candidate.Id &&
                                        r.Status == ReservationStatus.Reserved &&
                                        r.HoldExpiresAtUtc != null &&
                                        r.HoldExpiresAtUtc <= checkTime)
                            .ExecuteUpdateAsync(s => s
                                .SetProperty(r => r.Status, ReservationStatus.Rejected)
                                .SetProperty(r => r.ProcessedAt, r => r.ProcessedAt ?? checkTime)
                                .SetProperty(r => r.ReasonMessage, HoldExpiredReasonMessage), token);

                        if (affected == 0)
                        {
                            await transaction.RollbackAsync(token);
                            return false;
                        }

                        await _db.Books
                            .Where(b => b.Id == candidate.BookId)
                            .ExecuteUpdateAsync(s => s
                                .SetProperty(
                                    b => b.AvailableCopies,
                                    b => b.AvailableCopies < b.TotalCopies ? b.AvailableCopies + 1 : b.TotalCopies), token);

                        var book = await _db.Books.AsNoTracking().FirstOrDefaultAsync(b => b.Id == candidate.BookId, token);
                        var cid = AuditMessageHelper.SanitizeCorrelationId(candidate.CorrelationId);

                        _db.AuditLogs.Add(new AuditLog
                        {
                            ReservationId = candidate.Id,
                            CorrelationId = cid,
                            ServiceName = "Library.Worker",
                            EventType = "HoldExpired",
                            Message = AuditMessageHelper.ClampMessage(
                                $"Tự động hủy phiếu quá hạn giữ chỗ #{candidate.Id.ToString()[..8]} và hoàn +1 bản '{book?.Title}' vào kho (còn {book?.AvailableCopies}/{book?.TotalCopies}).")
                        });

                        await _db.SaveChangesAsync(token);
                        await transaction.CommitAsync(token);

                        _logger.LogInformation(
                            "[CorrelationId: {CorrelationId}] Expired stale hold for Reservation {ReservationId} and restored Book {BookId} copy ({Available}/{Total}).",
                            cid, candidate.Id, candidate.BookId, book?.AvailableCopies, book?.TotalCopies);

                        return true;
                    }
                    catch
                    {
                        await transaction.RollbackAsync(CancellationToken.None);
                        throw;
                    }
                },
                ct);

            if (released)
            {
                releasedCount++;
            }
        }

        return releasedCount;
    }

    private async Task<ReservationProcessResult> ProcessReservationRelationalAsync(
        ReservationRequestedMessage message,
        string fallbackCid,
        CancellationToken ct)
    {
        await using var transaction = await _db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        try
        {
            var now = DateTime.UtcNow;
            var holdExpiresAt = now.AddHours(_workerOptions.HoldExpiryHours);

            // Lock & claim the Reservation row FIRST (uniform Reservations -> Books lock order prevents deadlocks
            // and acquires SQLite's write lock immediately while honoring PRAGMA busy_timeout).
            var claimed = await _db.Reservations
                .Where(r => r.Id == message.ReservationId && r.Status == ReservationStatus.Pending)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(r => r.Status, ReservationStatus.Reserved)
                    .SetProperty(r => r.ReasonMessage, ApprovedReasonMessage)
                    .SetProperty(r => r.ProcessedAt, now)
                    .SetProperty(r => r.HoldExpiresAtUtc, holdExpiresAt)
                    .SetProperty(
                        r => r.CorrelationId,
                        r => r.CorrelationId == null || r.CorrelationId == "" ? fallbackCid : r.CorrelationId), ct);

            if (claimed == 0)
            {
                var current = await _db.Reservations
                    .AsNoTracking()
                    .Include(r => r.Book)
                    .FirstOrDefaultAsync(r => r.Id == message.ReservationId, ct);

                if (current is null)
                {
                    await transaction.RollbackAsync(ct);
                    _logger.LogWarning(
                        "[CorrelationId: {CorrelationId}] Reservation {ReservationId} not found in database.",
                        fallbackCid, message.ReservationId);
                    return new ReservationProcessResult(ReservationProcessOutcome.NotFound, null, null);
                }

                var effectiveExistingCid = string.IsNullOrWhiteSpace(current.CorrelationId)
                    ? fallbackCid
                    : current.CorrelationId;

                _logger.LogInformation(
                    "[Worker] [IdempotentSkipped] CorrelationId={CorrelationId} ReservationId={ReservationId} BookId={BookId} Status={Status} AvailableCopies={AvailableCopies}",
                    effectiveExistingCid, current.Id, current.BookId, current.Status, current.Book?.AvailableCopies);

                _db.AuditLogs.Add(new AuditLog
                {
                    ReservationId = current.Id,
                    CorrelationId = effectiveExistingCid,
                    ServiceName = "Library.Worker",
                    EventType = "IdempotentSkipped",
                    Message = AuditMessageHelper.ClampMessage(
                        $"Bỏ qua bản tin lặp lại của phiếu #{current.Id.ToString()[..8]} (trạng thái hiện tại: {current.Status}), giữ nguyên tồn kho.")
                });

                await _db.SaveChangesAsync(ct);
                await transaction.CommitAsync(ct);

                return new ReservationProcessResult(
                    ReservationProcessOutcome.AlreadyProcessed,
                    current,
                    current.Book?.AvailableCopies);
            }

            // Reservation is exclusively locked in this transaction. Load authoritative BookId & CorrelationId.
            var lockedInfo = await _db.Reservations
                .AsNoTracking()
                .Where(r => r.Id == message.ReservationId)
                .Select(r => new { r.BookId, r.CorrelationId })
                .FirstAsync(ct);

            var effectiveCid = string.IsNullOrWhiteSpace(lockedInfo.CorrelationId)
                ? fallbackCid
                : lockedInfo.CorrelationId;

            // Atomically decrement Book.AvailableCopies ONLY when AvailableCopies > 0.
            var decremented = await _db.Books
                .Where(b => b.Id == lockedInfo.BookId && b.AvailableCopies > 0)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(b => b.AvailableCopies, b => b.AvailableCopies - 1), ct);

            var book = await _db.Books
                .AsNoTracking()
                .FirstOrDefaultAsync(b => b.Id == lockedInfo.BookId, ct);

            ReservationProcessOutcome outcome;
            if (decremented == 1 && book is not null)
            {
                outcome = ReservationProcessOutcome.Approved;

                _db.AuditLogs.Add(new AuditLog
                {
                    ReservationId = message.ReservationId,
                    CorrelationId = effectiveCid,
                    ServiceName = "Library.Worker",
                    EventType = "WorkerApproved",
                    Message = AuditMessageHelper.ClampMessage(
                        $"Duyệt giữ sách '{book.Title}' cho phiếu #{message.ReservationId.ToString()[..8]} (giữ đến {holdExpiresAt:dd/MM HH:mm} UTC). Tồn kho còn {book.AvailableCopies}/{book.TotalCopies} quyển.")
                });

                _logger.LogInformation(
                    "[Worker] [Approved] CorrelationId={CorrelationId} ReservationId={ReservationId} BookId={BookId} Title='{Title}' Status=Reserved AvailableCopies={AvailableCopies}/{TotalCopies} HoldExpiresAtUtc={HoldExpiresAt:O}",
                    effectiveCid, message.ReservationId, book.Id, book.Title, book.AvailableCopies, book.TotalCopies, holdExpiresAt);
            }
            else
            {
                outcome = ReservationProcessOutcome.Rejected;
                var rejectReason = book is null ? MissingBookReasonMessage : OutOfStockReasonMessage;

                await _db.Reservations
                    .Where(r => r.Id == message.ReservationId)
                    .ExecuteUpdateAsync(s => s
                        .SetProperty(r => r.Status, ReservationStatus.Rejected)
                        .SetProperty(r => r.ReasonMessage, rejectReason)
                        .SetProperty(r => r.ProcessedAt, now)
                        .SetProperty(r => r.HoldExpiresAtUtc, (DateTime?)null), ct);

                var auditMsg = book is null
                    ? $"Từ chối phiếu #{message.ReservationId.ToString()[..8]} do không tìm thấy đầu sách tương ứng."
                    : $"Từ chối phiếu #{message.ReservationId.ToString()[..8]} ('{book.Title}') do hết bản khả dụng (0/{book.TotalCopies}).";

                _db.AuditLogs.Add(new AuditLog
                {
                    ReservationId = message.ReservationId,
                    CorrelationId = effectiveCid,
                    ServiceName = "Library.Worker",
                    EventType = "WorkerRejected",
                    Message = AuditMessageHelper.ClampMessage(auditMsg)
                });

                _logger.LogWarning(
                    "[Worker] [Rejected] CorrelationId={CorrelationId} ReservationId={ReservationId} BookId={BookId} Status=Rejected AvailableCopies={AvailableCopies} Reason={Reason}",
                    effectiveCid, message.ReservationId, lockedInfo.BookId, book?.AvailableCopies ?? 0, book is null ? "BookNotFound" : "OutOfStock");
            }

            await _db.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);

            var finalReservation = await _db.Reservations
                .AsNoTracking()
                .Include(r => r.Book)
                .FirstOrDefaultAsync(r => r.Id == message.ReservationId, ct);

            return new ReservationProcessResult(outcome, finalReservation, book?.AvailableCopies);
        }
        catch
        {
            await transaction.RollbackAsync(CancellationToken.None);
            throw;
        }
    }

    private async Task<ReservationStatusUpdateResult> UpdateStatusRelationalAsync(
        Guid reservationId,
        ReservationStatus newStatus,
        string? correlationId,
        string? actor,
        CancellationToken ct)
    {
        await using var transaction = await _db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        try
        {
            var now = DateTime.UtcNow;
            var expectedCurrentStatus = newStatus == ReservationStatus.Borrowed
                ? ReservationStatus.Reserved
                : ReservationStatus.Borrowed;

            int affected;
            if (newStatus == ReservationStatus.Borrowed)
            {
                var dueAt = now.AddDays(_workerOptions.LoanDurationDays);
                affected = await _db.Reservations
                    .Where(r => r.Id == reservationId && r.Status == ReservationStatus.Reserved)
                    .ExecuteUpdateAsync(s => s
                        .SetProperty(r => r.Status, ReservationStatus.Borrowed)
                        .SetProperty(r => r.BorrowedAt, now)
                        .SetProperty(r => r.DueAtUtc, dueAt)
                        .SetProperty(r => r.ReasonMessage, "Bạn đọc đã nhận sách và đang trong thời gian mượn."), ct);
            }
            else
            {
                affected = await _db.Reservations
                    .Where(r => r.Id == reservationId && r.Status == ReservationStatus.Borrowed)
                    .ExecuteUpdateAsync(s => s
                        .SetProperty(r => r.Status, ReservationStatus.Returned)
                        .SetProperty(r => r.ReturnedAt, now)
                        .SetProperty(r => r.ReasonMessage, "Bạn đọc đã hoàn trả sách về kho thư viện."), ct);
            }

            if (affected == 0)
            {
                await transaction.RollbackAsync(ct);

                var current = await _db.Reservations
                    .AsNoTracking()
                    .Include(r => r.Book)
                    .FirstOrDefaultAsync(r => r.Id == reservationId, ct);

                if (current is null)
                {
                    return new ReservationStatusUpdateResult(
                        false, true, "Không tìm thấy yêu cầu đặt mượn.", null, null);
                }

                var error = expectedCurrentStatus == ReservationStatus.Reserved
                    ? $"Chỉ đơn ở trạng thái 'Reserved' (Đã duyệt giữ sách) mới có thể nhận sách. Trạng thái hiện tại: '{current.Status}'."
                    : $"Chỉ đơn ở trạng thái 'Borrowed' (Đang mượn) mới có thể trả sách. Trạng thái hiện tại: '{current.Status}'.";

                return new ReservationStatusUpdateResult(
                    false, false, error, current, current.Book?.AvailableCopies);
            }

            var updatedReservation = await _db.Reservations
                .AsNoTracking()
                .FirstAsync(r => r.Id == reservationId, ct);

            if (newStatus == ReservationStatus.Returned)
            {
                await _db.Books
                    .Where(b => b.Id == updatedReservation.BookId)
                    .ExecuteUpdateAsync(s => s
                        .SetProperty(
                            b => b.AvailableCopies,
                            b => b.AvailableCopies < b.TotalCopies ? b.AvailableCopies + 1 : b.TotalCopies), ct);
            }

            var book = await _db.Books
                .AsNoTracking()
                .FirstOrDefaultAsync(b => b.Id == updatedReservation.BookId, ct);

            var cid = !string.IsNullOrWhiteSpace(updatedReservation.CorrelationId)
                ? updatedReservation.CorrelationId
                : AuditMessageHelper.SanitizeCorrelationId(correlationId);

            var actorSuffix = string.IsNullOrWhiteSpace(actor) ? string.Empty : $" (Thủ thư: {actor})";
            var eventType = newStatus == ReservationStatus.Borrowed ? "BookBorrowed" : "BookReturned";
            var auditMsg = newStatus == ReservationStatus.Borrowed
                ? $"Bàn giao sách '{book?.Title}' cho phiếu #{reservationId.ToString()[..8]} (Borrowed, hạn trả {updatedReservation.DueAtUtc:dd/MM/yyyy}){actorSuffix}."
                : $"Thu hồi sách '{book?.Title}' từ phiếu #{reservationId.ToString()[..8]}{actorSuffix}. Tồn kho phục hồi lên {book?.AvailableCopies}/{book?.TotalCopies}.";

            _db.AuditLogs.Add(new AuditLog
            {
                ReservationId = reservationId,
                CorrelationId = cid,
                ServiceName = "Library.API",
                EventType = eventType,
                Message = AuditMessageHelper.ClampMessage(auditMsg)
            });

            await _db.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);

            _logger.LogInformation(
                "[CorrelationId: {CorrelationId}] Transitioned Reservation {ReservationId} -> {Status} (Available={Available}/{Total}, Actor={Actor})",
                cid, reservationId, newStatus, book?.AvailableCopies, book?.TotalCopies, actor ?? "system");

            updatedReservation.Book = book;
            return new ReservationStatusUpdateResult(true, false, null, updatedReservation, book?.AvailableCopies);
        }
        catch
        {
            await transaction.RollbackAsync(CancellationToken.None);
            throw;
        }
    }

    private async Task<ReservationStatusUpdateResult> CancelReservationRelationalAsync(
        Guid reservationId,
        string? customReason,
        string? correlationId,
        string? actor,
        CancellationToken ct)
    {
        await using var transaction = await _db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        try
        {
            var now = DateTime.UtcNow;
            var pendingReason = customReason ?? PendingCancelledDefaultReason;
            var reservedReason = customReason ?? ReservedCancelledDefaultReason;

            var cancelledPending = await _db.Reservations
                .Where(r => r.Id == reservationId && r.Status == ReservationStatus.Pending)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(r => r.Status, ReservationStatus.Rejected)
                    .SetProperty(r => r.ProcessedAt, r => r.ProcessedAt ?? now)
                    .SetProperty(r => r.ReasonMessage, pendingReason), ct);

            var wasReserved = false;
            if (cancelledPending == 0)
            {
                var cancelledReserved = await _db.Reservations
                    .Where(r => r.Id == reservationId && r.Status == ReservationStatus.Reserved)
                    .ExecuteUpdateAsync(s => s
                        .SetProperty(r => r.Status, ReservationStatus.Rejected)
                        .SetProperty(r => r.ProcessedAt, r => r.ProcessedAt ?? now)
                        .SetProperty(r => r.ReasonMessage, reservedReason), ct);

                if (cancelledReserved == 0)
                {
                    await transaction.RollbackAsync(ct);

                    var current = await _db.Reservations
                        .AsNoTracking()
                        .Include(r => r.Book)
                        .FirstOrDefaultAsync(r => r.Id == reservationId, ct);

                    if (current is null)
                    {
                        return new ReservationStatusUpdateResult(
                            false, true, "Không tìm thấy yêu cầu đặt mượn.", null, null);
                    }

                    return new ReservationStatusUpdateResult(
                        false,
                        false,
                        $"Chỉ có thể hủy đơn đang 'Pending' hoặc 'Reserved'. Trạng thái hiện tại: '{current.Status}'.",
                        current,
                        current.Book?.AvailableCopies);
                }

                wasReserved = true;
            }

            var updatedReservation = await _db.Reservations
                .AsNoTracking()
                .FirstAsync(r => r.Id == reservationId, ct);

            if (wasReserved)
            {
                await _db.Books
                    .Where(b => b.Id == updatedReservation.BookId)
                    .ExecuteUpdateAsync(s => s
                        .SetProperty(
                            b => b.AvailableCopies,
                            b => b.AvailableCopies < b.TotalCopies ? b.AvailableCopies + 1 : b.TotalCopies), ct);
            }
            else
            {
                // Mark any pending OutboxMessage as processed so cancelled Pending records do not linger in Outbox.
                await _db.OutboxMessages
                    .Where(o => o.AggregateId == reservationId && o.ProcessedAtUtc == null)
                    .ExecuteUpdateAsync(s => s
                        .SetProperty(o => o.ProcessedAtUtc, now)
                        .SetProperty(o => o.LastError, (string?)null), ct);
            }

            var book = await _db.Books
                .AsNoTracking()
                .FirstOrDefaultAsync(b => b.Id == updatedReservation.BookId, ct);

            var cid = !string.IsNullOrWhiteSpace(updatedReservation.CorrelationId)
                ? updatedReservation.CorrelationId
                : AuditMessageHelper.SanitizeCorrelationId(correlationId);

            var actorSuffix = string.IsNullOrWhiteSpace(actor) ? string.Empty : $" (bởi thủ thư '{actor}')";
            var auditMsg = wasReserved
                ? $"Hủy phiếu giữ chỗ #{reservationId.ToString()[..8]}{actorSuffix} và hoàn +1 bản '{book?.Title}' vào kho (còn {book?.AvailableCopies}/{book?.TotalCopies})."
                : $"Hủy phiếu chờ #{reservationId.ToString()[..8]}{actorSuffix} trước khi trừ kho.";

            _db.AuditLogs.Add(new AuditLog
            {
                ReservationId = reservationId,
                CorrelationId = cid,
                ServiceName = "Library.API",
                EventType = "ReservationCancelled",
                Message = AuditMessageHelper.ClampMessage(auditMsg)
            });

            await _db.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);

            _logger.LogInformation(
                "[CorrelationId: {CorrelationId}] Cancelled Reservation {ReservationId} (WasReserved={WasReserved}, Available={Available}/{Total}, Actor={Actor})",
                cid, reservationId, wasReserved, book?.AvailableCopies, book?.TotalCopies, actor ?? "reader");

            updatedReservation.Book = book;
            return new ReservationStatusUpdateResult(true, false, null, updatedReservation, book?.AvailableCopies);
        }
        catch
        {
            await transaction.RollbackAsync(CancellationToken.None);
            throw;
        }
    }

    private async Task<ReservationProcessResult> ProcessReservationInMemoryAsync(
        ReservationRequestedMessage message,
        string fallbackCid,
        CancellationToken ct)
    {
        await ConcurrencyExecutionHelper.InMemoryGate.WaitAsync(ct);
        try
        {
            var reservation = await _db.Reservations
                .Include(r => r.Book)
                .FirstOrDefaultAsync(r => r.Id == message.ReservationId, ct);

            if (reservation is null)
            {
                return new ReservationProcessResult(ReservationProcessOutcome.NotFound, null, null);
            }

            if (string.IsNullOrWhiteSpace(reservation.CorrelationId))
            {
                reservation.CorrelationId = fallbackCid;
            }

            var effectiveCid = reservation.CorrelationId ?? fallbackCid;

            if (reservation.Status != ReservationStatus.Pending)
            {
                _db.AuditLogs.Add(new AuditLog
                {
                    ReservationId = reservation.Id,
                    CorrelationId = effectiveCid,
                    ServiceName = "Library.Worker",
                    EventType = "IdempotentSkipped",
                    Message = AuditMessageHelper.ClampMessage(
                        $"Bỏ qua bản tin lặp lại của phiếu #{reservation.Id.ToString()[..8]} (trạng thái hiện tại: {reservation.Status}), giữ nguyên tồn kho.")
                });

                await _db.SaveChangesAsync(ct);
                return new ReservationProcessResult(
                    ReservationProcessOutcome.AlreadyProcessed,
                    reservation,
                    reservation.Book?.AvailableCopies);
            }

            var book = reservation.Book ?? await _db.Books.FirstOrDefaultAsync(b => b.Id == reservation.BookId, ct);
            if (book is null)
            {
                reservation.Status = ReservationStatus.Rejected;
                reservation.ReasonMessage = MissingBookReasonMessage;
                reservation.ProcessedAt = DateTime.UtcNow;

                _db.AuditLogs.Add(new AuditLog
                {
                    ReservationId = reservation.Id,
                    CorrelationId = effectiveCid,
                    ServiceName = "Library.Worker",
                    EventType = "WorkerRejected",
                    Message = AuditMessageHelper.ClampMessage(
                        $"Từ chối phiếu #{reservation.Id.ToString()[..8]} do không tìm thấy đầu sách tương ứng.")
                });

                await _db.SaveChangesAsync(ct);
                return new ReservationProcessResult(ReservationProcessOutcome.Rejected, reservation, null);
            }

            var now = DateTime.UtcNow;
            ReservationProcessOutcome outcome;
            if (book.AvailableCopies > 0)
            {
                book.AvailableCopies -= 1;
                reservation.Status = ReservationStatus.Reserved;
                reservation.ReasonMessage = ApprovedReasonMessage;
                reservation.ProcessedAt = now;
                reservation.HoldExpiresAtUtc = now.AddHours(_workerOptions.HoldExpiryHours);
                outcome = ReservationProcessOutcome.Approved;

                _db.AuditLogs.Add(new AuditLog
                {
                    ReservationId = reservation.Id,
                    CorrelationId = effectiveCid,
                    ServiceName = "Library.Worker",
                    EventType = "WorkerApproved",
                    Message = AuditMessageHelper.ClampMessage(
                        $"Duyệt giữ sách '{book.Title}' cho phiếu #{reservation.Id.ToString()[..8]}. Tồn kho còn {book.AvailableCopies}/{book.TotalCopies} quyển.")
                });
            }
            else
            {
                reservation.Status = ReservationStatus.Rejected;
                reservation.ReasonMessage = OutOfStockReasonMessage;
                reservation.ProcessedAt = now;
                reservation.HoldExpiresAtUtc = null;
                outcome = ReservationProcessOutcome.Rejected;

                _db.AuditLogs.Add(new AuditLog
                {
                    ReservationId = reservation.Id,
                    CorrelationId = effectiveCid,
                    ServiceName = "Library.Worker",
                    EventType = "WorkerRejected",
                    Message = AuditMessageHelper.ClampMessage(
                        $"Từ chối phiếu #{reservation.Id.ToString()[..8]} ('{book.Title}') do hết bản khả dụng (0/{book.TotalCopies}).")
                });
            }

            await _db.SaveChangesAsync(ct);
            return new ReservationProcessResult(outcome, reservation, book.AvailableCopies);
        }
        finally
        {
            ConcurrencyExecutionHelper.InMemoryGate.Release();
        }
    }

    private async Task<ReservationStatusUpdateResult> UpdateStatusInMemoryAsync(
        Guid reservationId,
        ReservationStatus newStatus,
        string? correlationId,
        string? actor,
        CancellationToken ct)
    {
        await ConcurrencyExecutionHelper.InMemoryGate.WaitAsync(ct);
        try
        {
            var reservation = await _db.Reservations
                .Include(r => r.Book)
                .FirstOrDefaultAsync(r => r.Id == reservationId, ct);

            if (reservation is null)
            {
                return new ReservationStatusUpdateResult(
                    false, true, "Không tìm thấy yêu cầu đặt mượn.", null, null);
            }

            var cid = !string.IsNullOrWhiteSpace(reservation.CorrelationId)
                ? reservation.CorrelationId
                : AuditMessageHelper.SanitizeCorrelationId(correlationId);

            var actorSuffix = string.IsNullOrWhiteSpace(actor) ? string.Empty : $" (Thủ thư: {actor})";

            if (newStatus == ReservationStatus.Borrowed)
            {
                if (reservation.Status != ReservationStatus.Reserved)
                {
                    return new ReservationStatusUpdateResult(
                        false,
                        false,
                        $"Chỉ đơn ở trạng thái 'Reserved' (Đã duyệt giữ sách) mới có thể nhận sách. Trạng thái hiện tại: '{reservation.Status}'.",
                        reservation,
                        reservation.Book?.AvailableCopies);
                }

                var now = DateTime.UtcNow;
                reservation.Status = ReservationStatus.Borrowed;
                reservation.BorrowedAt = now;
                reservation.DueAtUtc = now.AddDays(_workerOptions.LoanDurationDays);
                reservation.ReasonMessage = "Bạn đọc đã nhận sách và đang trong thời gian mượn.";

                _db.AuditLogs.Add(new AuditLog
                {
                    ReservationId = reservation.Id,
                    CorrelationId = cid,
                    ServiceName = "Library.API",
                    EventType = "BookBorrowed",
                    Message = AuditMessageHelper.ClampMessage(
                        $"Bàn giao sách '{reservation.Book?.Title}' cho phiếu #{reservation.Id.ToString()[..8]} (Borrowed){actorSuffix}.")
                });
            }
            else
            {
                if (reservation.Status != ReservationStatus.Borrowed)
                {
                    return new ReservationStatusUpdateResult(
                        false,
                        false,
                        $"Chỉ đơn ở trạng thái 'Borrowed' (Đang mượn) mới có thể trả sách. Trạng thái hiện tại: '{reservation.Status}'.",
                        reservation,
                        reservation.Book?.AvailableCopies);
                }

                reservation.Status = ReservationStatus.Returned;
                reservation.ReturnedAt = DateTime.UtcNow;
                reservation.ReasonMessage = "Bạn đọc đã hoàn trả sách về kho thư viện.";

                if (reservation.Book is not null)
                {
                    reservation.Book.AvailableCopies = Math.Min(
                        reservation.Book.TotalCopies,
                        reservation.Book.AvailableCopies + 1);
                }

                _db.AuditLogs.Add(new AuditLog
                {
                    ReservationId = reservation.Id,
                    CorrelationId = cid,
                    ServiceName = "Library.API",
                    EventType = "BookReturned",
                    Message = AuditMessageHelper.ClampMessage(
                        $"Thu hồi sách '{reservation.Book?.Title}' từ phiếu #{reservation.Id.ToString()[..8]}{actorSuffix}. Tồn kho phục hồi lên {reservation.Book?.AvailableCopies}/{reservation.Book?.TotalCopies}.")
                });
            }

            await _db.SaveChangesAsync(ct);
            return new ReservationStatusUpdateResult(
                true, false, null, reservation, reservation.Book?.AvailableCopies);
        }
        finally
        {
            ConcurrencyExecutionHelper.InMemoryGate.Release();
        }
    }

    private async Task<ReservationStatusUpdateResult> CancelReservationInMemoryAsync(
        Guid reservationId,
        string? customReason,
        string? correlationId,
        string? actor,
        CancellationToken ct)
    {
        await ConcurrencyExecutionHelper.InMemoryGate.WaitAsync(ct);
        try
        {
            var reservation = await _db.Reservations
                .Include(r => r.Book)
                .FirstOrDefaultAsync(r => r.Id == reservationId, ct);

            if (reservation is null)
            {
                return new ReservationStatusUpdateResult(
                    false, true, "Không tìm thấy yêu cầu đặt mượn.", null, null);
            }

            if (reservation.Status is not (ReservationStatus.Pending or ReservationStatus.Reserved))
            {
                return new ReservationStatusUpdateResult(
                    false,
                    false,
                    $"Chỉ có thể hủy đơn đang 'Pending' hoặc 'Reserved'. Trạng thái hiện tại: '{reservation.Status}'.",
                    reservation,
                    reservation.Book?.AvailableCopies);
            }

            var now = DateTime.UtcNow;
            var wasReserved = reservation.Status == ReservationStatus.Reserved;
            reservation.Status = ReservationStatus.Rejected;
            reservation.ProcessedAt ??= now;
            reservation.ReasonMessage = customReason ?? (wasReserved ? ReservedCancelledDefaultReason : PendingCancelledDefaultReason);

            if (wasReserved && reservation.Book is not null)
            {
                reservation.Book.AvailableCopies = Math.Min(
                    reservation.Book.TotalCopies,
                    reservation.Book.AvailableCopies + 1);
            }
            else
            {
                var pendingOutbox = await _db.OutboxMessages
                    .Where(o => o.AggregateId == reservation.Id && o.ProcessedAtUtc == null)
                    .ToListAsync(ct);
                foreach (var item in pendingOutbox)
                {
                    item.ProcessedAtUtc = now;
                    item.LastError = null;
                }
            }

            var cid = !string.IsNullOrWhiteSpace(reservation.CorrelationId)
                ? reservation.CorrelationId
                : AuditMessageHelper.SanitizeCorrelationId(correlationId);

            var actorSuffix = string.IsNullOrWhiteSpace(actor) ? string.Empty : $" (bởi thủ thư '{actor}')";
            _db.AuditLogs.Add(new AuditLog
            {
                ReservationId = reservation.Id,
                CorrelationId = cid,
                ServiceName = "Library.API",
                EventType = "ReservationCancelled",
                Message = AuditMessageHelper.ClampMessage(wasReserved
                    ? $"Hủy phiếu giữ chỗ #{reservation.Id.ToString()[..8]}{actorSuffix} và hoàn +1 bản '{reservation.Book?.Title}' vào kho."
                    : $"Hủy phiếu chờ #{reservation.Id.ToString()[..8]}{actorSuffix} trước khi trừ kho.")
            });

            await _db.SaveChangesAsync(ct);
            return new ReservationStatusUpdateResult(
                true, false, null, reservation, reservation.Book?.AvailableCopies);
        }
        finally
        {
            ConcurrencyExecutionHelper.InMemoryGate.Release();
        }
    }

    private async Task<int> ExpireStaleHoldsInMemoryAsync(DateTime now, CancellationToken ct)
    {
        await ConcurrencyExecutionHelper.InMemoryGate.WaitAsync(ct);
        try
        {
            var expired = await _db.Reservations
                .Include(r => r.Book)
                .Where(r => r.Status == ReservationStatus.Reserved &&
                            r.HoldExpiresAtUtc != null &&
                            r.HoldExpiresAtUtc <= now)
                .Take(50)
                .ToListAsync(ct);

            foreach (var r in expired)
            {
                r.Status = ReservationStatus.Rejected;
                r.ProcessedAt ??= now;
                r.ReasonMessage = HoldExpiredReasonMessage;

                if (r.Book is not null)
                {
                    r.Book.AvailableCopies = Math.Min(r.Book.TotalCopies, r.Book.AvailableCopies + 1);
                }

                _db.AuditLogs.Add(new AuditLog
                {
                    ReservationId = r.Id,
                    CorrelationId = AuditMessageHelper.SanitizeCorrelationId(r.CorrelationId),
                    ServiceName = "Library.Worker",
                    EventType = "HoldExpired",
                    Message = AuditMessageHelper.ClampMessage(
                        $"Tự động hủy phiếu quá hạn giữ chỗ #{r.Id.ToString()[..8]} và hoàn +1 bản '{r.Book?.Title}' vào kho.")
                });
            }

            if (expired.Count > 0)
            {
                await _db.SaveChangesAsync(ct);
            }

            return expired.Count;
        }
        finally
        {
            ConcurrencyExecutionHelper.InMemoryGate.Release();
        }
    }
}
