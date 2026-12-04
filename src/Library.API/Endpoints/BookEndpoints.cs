using Library.API.Contracts;
using Library.API.Realtime;
using Library.API.Security;
using Library.Domain;
using Library.Infrastructure;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Library.API.Endpoints;

public static class BookEndpoints
{
    public static IEndpointRouteBuilder MapBookEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/books").WithTags("Books");

        group.MapGet("/", async (
            HttpContext ctx,
            [FromQuery] string? search,
            [FromQuery] bool? availableOnly,
            [FromQuery] int? page,
            [FromQuery] int? pageSize,
            LibraryDbContext db,
            CancellationToken ct) =>
        {
            if (page.HasValue && page.Value < 1)
            {
                return ApiResponses.Problem(ctx, StatusCodes.Status400BadRequest, "Tham số phân trang không hợp lệ", "Tham số 'page' phải lớn hơn hoặc bằng 1.");
            }
            if (pageSize.HasValue && pageSize.Value < 1)
            {
                return ApiResponses.Problem(ctx, StatusCodes.Status400BadRequest, "Tham số phân trang không hợp lệ", "Tham số 'pageSize' phải lớn hơn hoặc bằng 1.");
            }

            var query = db.Books.AsNoTracking().AsQueryable();

            if (!string.IsNullOrWhiteSpace(search))
            {
                var keyword = search.Trim().ToLower();
                query = query.Where(b =>
                    b.Title.ToLower().Contains(keyword) ||
                    b.Author.ToLower().Contains(keyword) ||
                    b.ISBN.ToLower().Contains(keyword));
            }

            if (availableOnly == true)
            {
                query = query.Where(b => b.AvailableCopies > 0);
            }

            var totalCount = await query.CountAsync(ct);
            ctx.Response.Headers["X-Total-Count"] = totalCount.ToString();

            var ordered = query.OrderBy(b => b.Title).AsQueryable();
            if (page.HasValue || pageSize.HasValue)
            {
                var resolvedPage = page ?? 1;
                var resolvedSize = Math.Clamp(pageSize ?? 20, 1, 200);
                ordered = ordered.Skip((resolvedPage - 1) * resolvedSize).Take(resolvedSize);
            }

            var books = await ordered.ToListAsync(ct);
            return Results.Ok(books);
        })
        .WithName("GetBooks")
        .WithSummary("Tra cứu danh sách đầu sách, lọc từ khóa, bản khả dụng và hỗ trợ phân trang");

        group.MapGet("/{id:guid}", async (Guid id, HttpContext ctx, LibraryDbContext db, CancellationToken ct) =>
        {
            var book = await db.Books.AsNoTracking().FirstOrDefaultAsync(b => b.Id == id, ct);
            if (book is null)
            {
                return ApiResponses.Problem(
                    ctx,
                    StatusCodes.Status404NotFound,
                    "Không tìm thấy sách",
                    $"Không tìm thấy sách có ID {id}.");
            }

            var activeCounts = await db.Reservations
                .AsNoTracking()
                .Where(r => r.BookId == id &&
                            (r.Status == ReservationStatus.Pending ||
                             r.Status == ReservationStatus.Reserved ||
                             r.Status == ReservationStatus.Borrowed))
                .GroupBy(r => r.Status)
                .Select(g => new { Status = g.Key, Count = g.Count() })
                .ToDictionaryAsync(x => x.Status, x => x.Count, ct);

            var activeHolders = await db.Reservations
                .AsNoTracking()
                .Include(r => r.User)
                .Where(r => r.BookId == id &&
                            (r.Status == ReservationStatus.Reserved ||
                             r.Status == ReservationStatus.Borrowed ||
                             r.Status == ReservationStatus.Pending))
                .OrderByDescending(r => r.CreatedAt)
                .Take(6)
                .Select(r => new
                {
                    r.Id,
                    UserName = r.User != null ? r.User.FullName : "Bạn đọc",
                    Status = r.Status.ToString(),
                    r.CreatedAt,
                    r.HoldExpiresAtUtc,
                    r.DueAtUtc
                })
                .ToListAsync(ct);

            return Results.Ok(new
            {
                book.Id,
                book.Title,
                book.Author,
                book.ISBN,
                book.Description,
                book.TotalCopies,
                book.AvailableCopies,
                book.CreatedAt,
                pendingCount = activeCounts.GetValueOrDefault(ReservationStatus.Pending),
                reservedCount = activeCounts.GetValueOrDefault(ReservationStatus.Reserved),
                borrowedCount = activeCounts.GetValueOrDefault(ReservationStatus.Borrowed),
                activeHolders
            });
        })
        .WithName("GetBookById")
        .WithSummary("Tra cứu chi tiết đầu sách, số bản khả dụng và danh sách phiếu đang giữ/mượn");

        group.MapPost("/", async (
            HttpContext ctx,
            [FromBody] CreateBookRequest req,
            LibraryDbContext db,
            LibraryEventBus eventBus,
            CancellationToken ct) =>
        {
            var title = req.Title?.Trim();
            if (string.IsNullOrWhiteSpace(title))
            {
                return ApiResponses.Problem(ctx, StatusCodes.Status400BadRequest, "Dữ liệu không hợp lệ", "Tiêu đề sách không được để trống.");
            }
            if (title.Length > 250)
            {
                return ApiResponses.Problem(ctx, StatusCodes.Status400BadRequest, "Dữ liệu không hợp lệ", "Tiêu đề sách không được vượt quá 250 ký tự.");
            }
            if (req.TotalCopies < 1)
            {
                return ApiResponses.Problem(ctx, StatusCodes.Status400BadRequest, "Dữ liệu không hợp lệ", "Tổng số bản sách (TotalCopies) phải lớn hơn hoặc bằng 1.");
            }

            var author = string.IsNullOrWhiteSpace(req.Author) ? "Chưa rõ" : req.Author.Trim();
            var isbn = req.ISBN?.Trim() ?? string.Empty;
            var description = req.Description?.Trim() ?? string.Empty;

            if (author.Length > 150)
            {
                return ApiResponses.Problem(ctx, StatusCodes.Status400BadRequest, "Dữ liệu không hợp lệ", "Tên tác giả không được vượt quá 150 ký tự.");
            }
            if (isbn.Length > 50)
            {
                return ApiResponses.Problem(ctx, StatusCodes.Status400BadRequest, "Dữ liệu không hợp lệ", "Mã ISBN không được vượt quá 50 ký tự.");
            }
            if (description.Length > 2000)
            {
                return ApiResponses.Problem(ctx, StatusCodes.Status400BadRequest, "Dữ liệu không hợp lệ", "Mô tả sách không được vượt quá 2000 ký tự.");
            }

            var book = new Book
            {
                Id = Guid.NewGuid(),
                Title = title,
                Author = author,
                ISBN = isbn,
                Description = description,
                TotalCopies = req.TotalCopies,
                AvailableCopies = req.TotalCopies,
                CreatedAt = DateTime.UtcNow
            };

            var staffName = ctx.Items[RequireLibrarianEndpointFilter.StaffUsernameItemKey]?.ToString();
            var cid = ApiResponses.GetCorrelationId(ctx);

            db.Books.Add(book);
            db.AuditLogs.Add(new AuditLog
            {
                CorrelationId = cid,
                ServiceName = "Library.API",
                EventType = "BookCreated",
                Message = AuditMessageHelper.ClampMessage(
                    $"Nhập mới đầu sách '{book.Title}' ({book.TotalCopies} quyển) bởi thủ thư '{staffName}'.")
            });

            await db.SaveChangesAsync(ct);
            eventBus.NotifyLocalChange();
            return Results.Created($"/books/{book.Id}", book);
        })
        .AddEndpointFilter<RequireLibrarianEndpointFilter>()
        .WithName("CreateBook")
        .WithSummary("Nhập mới đầu sách vào kho thư viện (yêu cầu quyền Thủ thư)");

        group.MapPut("/{id:guid}", async (
            Guid id,
            HttpContext ctx,
            [FromBody] UpdateBookRequest req,
            IBookInventoryService bookInventoryService,
            LibraryEventBus eventBus,
            CancellationToken ct) =>
        {
            if (req.Title is not null && string.IsNullOrWhiteSpace(req.Title))
            {
                return ApiResponses.Problem(ctx, StatusCodes.Status400BadRequest, "Dữ liệu không hợp lệ", "Tiêu đề sách không được để trống.");
            }
            if (req.Title?.Trim().Length > 250)
            {
                return ApiResponses.Problem(ctx, StatusCodes.Status400BadRequest, "Dữ liệu không hợp lệ", "Tiêu đề sách không được vượt quá 250 ký tự.");
            }
            if (req.Author?.Trim().Length > 150)
            {
                return ApiResponses.Problem(ctx, StatusCodes.Status400BadRequest, "Dữ liệu không hợp lệ", "Tên tác giả không được vượt quá 150 ký tự.");
            }
            if (req.ISBN?.Trim().Length > 50)
            {
                return ApiResponses.Problem(ctx, StatusCodes.Status400BadRequest, "Dữ liệu không hợp lệ", "Mã ISBN không được vượt quá 50 ký tự.");
            }
            if (req.Description?.Trim().Length > 2000)
            {
                return ApiResponses.Problem(ctx, StatusCodes.Status400BadRequest, "Dữ liệu không hợp lệ", "Mô tả sách không được vượt quá 2000 ký tự.");
            }
            if (req.TotalCopies.HasValue && req.TotalCopies.Value < 1)
            {
                return ApiResponses.Problem(ctx, StatusCodes.Status400BadRequest, "Dữ liệu không hợp lệ", "Tổng số bản sách (TotalCopies) phải lớn hơn hoặc bằng 1.");
            }

            var staffName = ctx.Items[RequireLibrarianEndpointFilter.StaffUsernameItemKey]?.ToString();
            var cid = ApiResponses.GetCorrelationId(ctx);

            var result = await bookInventoryService.UpdateBookAsync(
                id,
                req.Title,
                req.Author,
                req.ISBN,
                req.Description,
                req.TotalCopies,
                cid,
                staffName,
                ct);

            if (result.NotFound)
            {
                return ApiResponses.Problem(
                    ctx,
                    StatusCodes.Status404NotFound,
                    "Không tìm thấy sách",
                    result.ErrorMessage ?? $"Không tìm thấy sách có ID {id}.");
            }

            if (result.IsConflict)
            {
                return ApiResponses.Problem(
                    ctx,
                    StatusCodes.Status409Conflict,
                    "Xung đột số lượng bản sách",
                    result.ErrorMessage ?? "Không thể giảm tổng số bản nhỏ hơn số bản đang được giữ/mượn.");
            }

            eventBus.NotifyLocalChange();
            return Results.Ok(result.Book);
        })
        .AddEndpointFilter<RequireLibrarianEndpointFilter>()
        .WithName("UpdateBook")
        .WithSummary("Cập nhật thông tin đầu sách và điều chỉnh tồn kho nguyên tử (yêu cầu quyền Thủ thư)");

        return app;
    }
}
