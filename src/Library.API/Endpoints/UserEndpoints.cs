using System.Net.Mail;
using Library.API.Contracts;
using Library.API.Realtime;
using Library.API.Security;
using Library.Domain;
using Library.Infrastructure;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Library.API.Endpoints;

public static class UserEndpoints
{
    public static IEndpointRouteBuilder MapUserEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/users").WithTags("Users");

        group.MapGet("/", async (LibraryDbContext db, CancellationToken ct) =>
        {
            var users = await db.Users.AsNoTracking().OrderBy(u => u.FullName).ToListAsync(ct);
            return Results.Ok(users);
        })
        .AddEndpointFilter<RequireLibrarianEndpointFilter>()
        .WithName("GetUsers")
        .WithSummary("Tra cứu danh sách bạn đọc đã đăng ký thẻ thư viện (yêu cầu quyền Thủ thư)");

        group.MapPost("/", async (
            HttpContext ctx,
            [FromBody] CreateUserRequest req,
            LibraryDbContext db,
            LibraryEventBus eventBus,
            CancellationToken ct) =>
        {
            var fullName = req.FullName?.Trim();
            if (string.IsNullOrWhiteSpace(fullName))
            {
                return ApiResponses.Problem(ctx, StatusCodes.Status400BadRequest, "Dữ liệu không hợp lệ", "Họ và tên bạn đọc không được để trống.");
            }
            if (fullName.Length > 150)
            {
                return ApiResponses.Problem(ctx, StatusCodes.Status400BadRequest, "Dữ liệu không hợp lệ", "Họ và tên bạn đọc không được vượt quá 150 ký tự.");
            }

            var email = req.Email?.Trim().ToLowerInvariant() ?? string.Empty;
            if (email.Length > 150)
            {
                return ApiResponses.Problem(ctx, StatusCodes.Status400BadRequest, "Dữ liệu không hợp lệ", "Email không được vượt quá 150 ký tự.");
            }
            if (!string.IsNullOrEmpty(email) && !IsValidEmail(email))
            {
                return ApiResponses.Problem(ctx, StatusCodes.Status400BadRequest, "Email không hợp lệ", $"Định dạng email '{email}' không hợp lệ.");
            }

            var phoneNumber = req.PhoneNumber?.Trim() ?? string.Empty;
            if (phoneNumber.Length > 30)
            {
                return ApiResponses.Problem(ctx, StatusCodes.Status400BadRequest, "Dữ liệu không hợp lệ", "Số điện thoại không được vượt quá 30 ký tự.");
            }

            string effectivePassword;
            if (string.IsNullOrEmpty(req.Password))
            {
                effectivePassword = PasswordHasherHelper.DefaultDemoPassword;
            }
            else
            {
                if (req.Password.Length < 6)
                {
                    return ApiResponses.Problem(ctx, StatusCodes.Status400BadRequest, "Dữ liệu không hợp lệ", "Mật khẩu bạn đọc phải có ít nhất 6 ký tự.");
                }

                if (req.Password.Length > 128)
                {
                    return ApiResponses.Problem(ctx, StatusCodes.Status400BadRequest, "Dữ liệu không hợp lệ", "Mật khẩu bạn đọc không được vượt quá 128 ký tự.");
                }

                effectivePassword = req.Password;
            }

            if (!string.IsNullOrEmpty(email))
            {
                var emailExists = await db.Users.AnyAsync(u => u.Email.ToLower() == email, ct);
                if (emailExists)
                {
                    return ApiResponses.Problem(
                        ctx,
                        StatusCodes.Status409Conflict,
                        "Trùng địa chỉ email",
                        $"Email '{email}' đã được đăng ký cho bạn đọc khác.");
                }
            }

            var user = new User
            {
                Id = Guid.NewGuid(),
                FullName = fullName,
                Email = email,
                PhoneNumber = phoneNumber,
                PasswordHash = PasswordHasherHelper.HashPassword(effectivePassword),
                CreatedAt = DateTime.UtcNow
            };

            var staffName = ctx.Items[RequireLibrarianEndpointFilter.StaffUsernameItemKey]?.ToString();

            db.Users.Add(user);
            db.AuditLogs.Add(new AuditLog
            {
                CorrelationId = ApiResponses.GetCorrelationId(ctx),
                ServiceName = "Library.API",
                EventType = "UserRegistered",
                Message = AuditMessageHelper.ClampMessage(
                    $"Đăng ký thẻ bạn đọc mới cho '{user.FullName}' bởi thủ thư '{staffName}'.")
            });

            try
            {
                await db.SaveChangesAsync(ct);
            }
            catch (DbUpdateException ex) when (IsUniqueConstraintViolation(ex))
            {
                return ApiResponses.Problem(
                    ctx,
                    StatusCodes.Status409Conflict,
                    "Trùng địa chỉ email",
                    $"Email '{email}' đã được đăng ký cho bạn đọc khác.");
            }

            eventBus.NotifyLocalChange();
            return Results.Created($"/users/{user.Id}", user);
        })
        .AddEndpointFilter<RequireLibrarianEndpointFilter>()
        .WithName("CreateUser")
        .WithSummary("Đăng ký thẻ bạn đọc mới (yêu cầu quyền Thủ thư)");

        group.MapGet("/{userId:guid}/reservations", async (
            Guid userId,
            [FromQuery] bool? activeOnly,
            [FromQuery] string? status,
            HttpContext ctx,
            LibraryDbContext db,
            CancellationToken ct) =>
        {
            ReservationStatus? parsedStatus = null;
            if (!string.IsNullOrWhiteSpace(status))
            {
                if (!Enum.TryParse<ReservationStatus>(status.Trim(), ignoreCase: true, out var statusVal) ||
                    !Enum.IsDefined(statusVal))
                {
                    return ApiResponses.Problem(
                        ctx,
                        StatusCodes.Status400BadRequest,
                        "Trạng thái lọc không hợp lệ",
                        $"Trạng thái '{status}' không hợp lệ. Các giá trị cho phép: Pending, Reserved, Rejected, Borrowed, Returned.");
                }

                parsedStatus = statusVal;
            }

            var userExists = await db.Users.AsNoTracking().AnyAsync(u => u.Id == userId, ct);
            if (!userExists)
            {
                return ApiResponses.Problem(
                    ctx,
                    StatusCodes.Status404NotFound,
                    "Không tìm thấy bạn đọc",
                    $"Không tìm thấy bạn đọc có ID {userId}.");
            }

            var query = db.Reservations
                .AsNoTracking()
                .Include(r => r.Book)
                .Where(r => r.UserId == userId);

            if (activeOnly == true)
            {
                query = query.Where(r =>
                    r.Status == ReservationStatus.Pending ||
                    r.Status == ReservationStatus.Reserved ||
                    r.Status == ReservationStatus.Borrowed);
            }
            else if (parsedStatus.HasValue)
            {
                query = query.Where(r => r.Status == parsedStatus.Value);
            }

            var now = DateTime.UtcNow;
            var list = await query
                .OrderByDescending(r => r.CreatedAt)
                .Select(r => new
                {
                    r.Id,
                    r.BookId,
                    BookTitle = r.Book != null ? r.Book.Title : string.Empty,
                    BookAuthor = r.Book != null ? r.Book.Author : string.Empty,
                    r.UserId,
                    Status = r.Status.ToString(),
                    r.ReasonMessage,
                    r.CorrelationId,
                    r.IdempotencyKey,
                    r.CreatedAt,
                    r.ProcessedAt,
                    r.HoldExpiresAtUtc,
                    r.BorrowedAt,
                    r.DueAtUtc,
                    r.ReturnedAt,
                    IsOverdue = r.Status == ReservationStatus.Borrowed && r.DueAtUtc.HasValue && r.DueAtUtc.Value < now
                })
                .ToListAsync(ct);

            return Results.Ok(list);
        })
        .WithName("GetUserReservations")
        .WithSummary("Tra cứu danh sách sách đang đặt/mượn hoặc toàn bộ lịch sử của một bạn đọc");

        return app;
    }

    internal static bool IsValidEmail(string email)
    {
        if (!MailAddress.TryCreate(email, out var address) ||
            !string.Equals(address.Address, email, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var atIndex = email.LastIndexOf('@');
        return atIndex > 0 && email[(atIndex + 1)..].Contains('.');
    }

    internal static bool IsUniqueConstraintViolation(DbUpdateException ex)
    {
        for (var current = ex.InnerException; current is not null; current = current.InnerException)
        {
            if (current is PostgresException pgEx && pgEx.SqlState == PostgresErrorCodes.UniqueViolation)
            {
                return true;
            }

            if (current is SqliteException sqliteEx && sqliteEx.SqliteErrorCode == 19)
            {
                return true;
            }
        }

        return false;
    }
}
