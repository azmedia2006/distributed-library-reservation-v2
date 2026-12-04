using System.Data;
using Library.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Library.Infrastructure;

public record BookUpdateResult(
    bool Success,
    bool NotFound,
    bool IsConflict,
    string? ErrorMessage,
    Book? Book);

public interface IBookInventoryService
{
    Task<BookUpdateResult> UpdateBookAsync(
        Guid bookId,
        string? title,
        string? author,
        string? isbn,
        string? description,
        int? totalCopies,
        string? correlationId = null,
        string? actor = null,
        CancellationToken ct = default);
}

public sealed class BookInventoryService(
    LibraryDbContext db,
    ILogger<BookInventoryService> logger) : IBookInventoryService
{
    private readonly LibraryDbContext _db = db;
    private readonly ILogger<BookInventoryService> _logger = logger;

    public async Task<BookUpdateResult> UpdateBookAsync(
        Guid bookId,
        string? title,
        string? author,
        string? isbn,
        string? description,
        int? totalCopies,
        string? correlationId = null,
        string? actor = null,
        CancellationToken ct = default)
    {
        var cid = AuditMessageHelper.SanitizeCorrelationId(correlationId);
        var normalizedTitle = !string.IsNullOrWhiteSpace(title) ? title.Trim() : null;
        var normalizedAuthor = author is not null
            ? (string.IsNullOrWhiteSpace(author) ? "Chưa rõ" : author.Trim())
            : null;
        var normalizedIsbn = isbn?.Trim();
        var normalizedDescription = description?.Trim();

        if (!_db.Database.IsRelational())
        {
            return await UpdateBookInMemoryAsync(
                bookId, normalizedTitle, normalizedAuthor, normalizedIsbn, normalizedDescription, totalCopies, cid, actor, ct);
        }

        return await ConcurrencyExecutionHelper.ExecuteWithRetryAsync(
            _db,
            _logger,
            nameof(UpdateBookAsync),
            async token =>
            {
                await using var transaction = await _db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, token);
                try
                {
                    int affected;
                    if (totalCopies.HasValue)
                    {
                        var newTotal = totalCopies.Value;
                        affected = await _db.Books
                            .Where(b => b.Id == bookId && (b.TotalCopies - b.AvailableCopies) <= newTotal)
                            .ExecuteUpdateAsync(s => s
                                .SetProperty(b => b.Title, b => normalizedTitle != null ? normalizedTitle : b.Title)
                                .SetProperty(b => b.Author, b => normalizedAuthor != null ? normalizedAuthor : b.Author)
                                .SetProperty(b => b.ISBN, b => normalizedIsbn != null ? normalizedIsbn : b.ISBN)
                                .SetProperty(b => b.Description, b => normalizedDescription != null ? normalizedDescription : b.Description)
                                .SetProperty(b => b.AvailableCopies, b => b.AvailableCopies + (newTotal - b.TotalCopies))
                                .SetProperty(b => b.TotalCopies, newTotal), token);
                    }
                    else
                    {
                        affected = await _db.Books
                            .Where(b => b.Id == bookId)
                            .ExecuteUpdateAsync(s => s
                                .SetProperty(b => b.Title, b => normalizedTitle != null ? normalizedTitle : b.Title)
                                .SetProperty(b => b.Author, b => normalizedAuthor != null ? normalizedAuthor : b.Author)
                                .SetProperty(b => b.ISBN, b => normalizedIsbn != null ? normalizedIsbn : b.ISBN)
                                .SetProperty(b => b.Description, b => normalizedDescription != null ? normalizedDescription : b.Description), token);
                    }

                    var book = await _db.Books.AsNoTracking().FirstOrDefaultAsync(b => b.Id == bookId, token);
                    if (book is null)
                    {
                        await transaction.RollbackAsync(token);
                        return new BookUpdateResult(false, true, false, $"Không tìm thấy sách có ID {bookId}", null);
                    }

                    if (affected == 0 && totalCopies.HasValue)
                    {
                        await transaction.RollbackAsync(token);
                        var checkedOut = Math.Max(0, book.TotalCopies - book.AvailableCopies);
                        return new BookUpdateResult(
                            false,
                            false,
                            true,
                            $"Tổng số bản mới ({totalCopies.Value}) không thể nhỏ hơn số bản đang được giữ/mượn ({checkedOut}).",
                            book);
                    }

                    var actorSuffix = string.IsNullOrWhiteSpace(actor) ? string.Empty : $" bởi thủ thư '{actor}'";
                    _db.AuditLogs.Add(new AuditLog
                    {
                        CorrelationId = cid,
                        ServiceName = "Library.API",
                        EventType = "BookUpdated",
                        Message = AuditMessageHelper.ClampMessage(
                            $"Cập nhật đầu sách '{book.Title}'{actorSuffix}: khả dụng {book.AvailableCopies}/{book.TotalCopies} quyển.")
                    });

                    await _db.SaveChangesAsync(token);
                    await transaction.CommitAsync(token);

                    _logger.LogInformation(
                        "[CorrelationId: {CorrelationId}] Updated Book {BookId} ('{Title}'): Available={Available}/{Total} by {Actor}",
                        cid, book.Id, book.Title, book.AvailableCopies, book.TotalCopies, actor ?? "system");

                    return new BookUpdateResult(true, false, false, null, book);
                }
                catch
                {
                    await transaction.RollbackAsync(CancellationToken.None);
                    throw;
                }
            },
            ct);
    }

    private async Task<BookUpdateResult> UpdateBookInMemoryAsync(
        Guid bookId,
        string? normalizedTitle,
        string? normalizedAuthor,
        string? normalizedIsbn,
        string? normalizedDescription,
        int? totalCopies,
        string cid,
        string? actor,
        CancellationToken ct)
    {
        await ConcurrencyExecutionHelper.InMemoryGate.WaitAsync(ct);
        try
        {
            var book = await _db.Books.FirstOrDefaultAsync(b => b.Id == bookId, ct);
            if (book is null)
            {
                return new BookUpdateResult(false, true, false, $"Không tìm thấy sách có ID {bookId}", null);
            }

            if (totalCopies.HasValue)
            {
                var delta = totalCopies.Value - book.TotalCopies;
                if (book.AvailableCopies + delta < 0)
                {
                    var checkedOut = Math.Max(0, book.TotalCopies - book.AvailableCopies);
                    return new BookUpdateResult(
                        false,
                        false,
                        true,
                        $"Tổng số bản mới ({totalCopies.Value}) không thể nhỏ hơn số bản đang được giữ/mượn ({checkedOut}).",
                        book);
                }

                book.TotalCopies = totalCopies.Value;
                book.AvailableCopies += delta;
            }

            if (normalizedTitle is not null) book.Title = normalizedTitle;
            if (normalizedAuthor is not null) book.Author = normalizedAuthor;
            if (normalizedIsbn is not null) book.ISBN = normalizedIsbn;
            if (normalizedDescription is not null) book.Description = normalizedDescription;

            var actorSuffix = string.IsNullOrWhiteSpace(actor) ? string.Empty : $" bởi thủ thư '{actor}'";
            _db.AuditLogs.Add(new AuditLog
            {
                CorrelationId = cid,
                ServiceName = "Library.API",
                EventType = "BookUpdated",
                Message = AuditMessageHelper.ClampMessage(
                    $"Cập nhật đầu sách '{book.Title}'{actorSuffix}: khả dụng {book.AvailableCopies}/{book.TotalCopies} quyển.")
            });

            await _db.SaveChangesAsync(ct);
            return new BookUpdateResult(true, false, false, null, book);
        }
        finally
        {
            ConcurrencyExecutionHelper.InMemoryGate.Release();
        }
    }
}
