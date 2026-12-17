using Library.API.Contracts;
using Library.API.Realtime;
using Library.API.Security;
using Library.Domain;
using Library.Infrastructure;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Library.API.Endpoints;

public static class AuthEndpoints
{
    public static IEndpointRouteBuilder MapAuthEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/auth").WithTags("Authentication");

        group.MapPost("/login", (
            HttpContext ctx,
            [FromBody] StaffLoginRequest req,
            StaffTokenService tokenService) =>
        {
            if (!tokenService.ValidateCredentials(req.Username, req.Password))
            {
                return ApiResponses.Problem(
                    ctx,
                    StatusCodes.Status401Unauthorized,
                    "Đăng nhập thất bại",
                    "Tài khoản hoặc mật khẩu thủ thư không chính xác.");
            }

            var username = tokenService.ConfiguredUsername;
            var token = tokenService.IssueToken(username);
            return Results.Ok(new
            {
                token,
                username,
                displayName = "Thủ thư trực quầy",
                role = "Librarian"
            });
        })
        .RequireRateLimiting("auth")
        .WithName("StaffLogin")
        .WithSummary("Đăng nhập tài khoản Thủ thư và cấp phát Bearer Token (HMAC-SHA256)");

        group.MapGet("/me", (HttpContext ctx, StaffTokenService tokenService) =>
        {
            var auth = tokenService.ValidateRequest(ctx);
            if (!auth.IsValid)
            {
                return Results.Json(new
                {
                    authenticated = false,
                    message = "Phiên đăng nhập thủ thư không hợp lệ hoặc đã hết hạn."
                }, statusCode: StatusCodes.Status401Unauthorized);
            }

            return Results.Ok(new
            {
                authenticated = true,
                username = auth.Username,
                displayName = "Thủ thư trực quầy",
                role = auth.Role ?? "Librarian"
            });
        })
        .WithName("GetCurrentStaff")
        .WithSummary("Kiểm tra hiệu lực Bearer Token Thủ thư hiện tại");

        group.MapPost("/logout", async (
            HttpContext ctx,
            StaffTokenService tokenService,
            LibraryDbContext db,
            LibraryEventBus eventBus,
            CancellationToken ct) =>
        {
            var username = ctx.Items[RequireLibrarianEndpointFilter.StaffUsernameItemKey]?.ToString()
                ?? tokenService.ConfiguredUsername;

            if (!tokenService.RevokeRequest(ctx, out var revokedAtOffset))
            {
                return ApiResponses.Problem(
                    ctx,
                    StatusCodes.Status401Unauthorized,
                    "Phiên đăng nhập không hợp lệ",
                    "Phiên đăng nhập thủ thư không hợp lệ hoặc đã bị thu hồi trước đó.");
            }

            var revokedAtUtc = revokedAtOffset.UtcDateTime;

            db.AuditLogs.Add(new AuditLog
            {
                CorrelationId = ApiResponses.GetCorrelationId(ctx),
                ServiceName = "Library.API",
                EventType = "StaffLoggedOut",
                Message = AuditMessageHelper.ClampMessage(
                    $"Thủ thư '{username}' đã đăng xuất và thu hồi phiên làm việc."),
                CreatedAt = revokedAtUtc
            });

            await db.SaveChangesAsync(ct);
            eventBus.NotifyLocalChange();

            return Results.Ok(new
            {
                message = "Đã đăng xuất và thu hồi phiên làm việc thành công.",
                revokedAtUtc,
                username
            });
        })
        .AddEndpointFilter<RequireLibrarianEndpointFilter>()
        .WithName("StaffLogout")
        .WithSummary("Đăng xuất tài khoản Thủ thư và thu hồi ngay Bearer Token hiện tại");

        group.MapPost("/reader/register", async (
            HttpContext ctx,
            [FromBody] ReaderRegisterRequest req,
            LibraryDbContext db,
            StaffTokenService tokenService,
            LibraryEventBus eventBus,
            CancellationToken ct) =>
        {
            var fullName = req.FullName?.Trim();
            if (string.IsNullOrWhiteSpace(fullName))
            {
                return ApiResponses.Problem(
                    ctx,
                    StatusCodes.Status400BadRequest,
                    "Dữ liệu không hợp lệ",
                    "Họ và tên bạn đọc không được để trống.");
            }
            if (fullName.Length > 150)
            {
                return ApiResponses.Problem(
                    ctx,
                    StatusCodes.Status400BadRequest,
                    "Dữ liệu không hợp lệ",
                    "Họ và tên bạn đọc không được vượt quá 150 ký tự.");
            }

            var email = req.Email?.Trim().ToLowerInvariant() ?? string.Empty;
            if (string.IsNullOrWhiteSpace(email))
            {
                return ApiResponses.Problem(
                    ctx,
                    StatusCodes.Status400BadRequest,
                    "Dữ liệu không hợp lệ",
                    "Email không được để trống.");
            }
            if (email.Length > 150)
            {
                return ApiResponses.Problem(
                    ctx,
                    StatusCodes.Status400BadRequest,
                    "Dữ liệu không hợp lệ",
                    "Email không được vượt quá 150 ký tự.");
            }
            if (!UserEndpoints.IsValidEmail(email))
            {
                return ApiResponses.Problem(
                    ctx,
                    StatusCodes.Status400BadRequest,
                    "Email không hợp lệ",
                    $"Định dạng email '{email}' không hợp lệ.");
            }

            var phoneNumber = req.PhoneNumber?.Trim() ?? string.Empty;
            if (phoneNumber.Length > 30)
            {
                return ApiResponses.Problem(
                    ctx,
                    StatusCodes.Status400BadRequest,
                    "Dữ liệu không hợp lệ",
                    "Số điện thoại không được vượt quá 30 ký tự.");
            }

            var password = req.Password ?? string.Empty;
            if (password.Length < 6)
            {
                return ApiResponses.Problem(
                    ctx,
                    StatusCodes.Status400BadRequest,
                    "Mật khẩu không hợp lệ",
                    "Mật khẩu phải có ít nhất 6 ký tự.");
            }
            if (password.Length > 128)
            {
                return ApiResponses.Problem(
                    ctx,
                    StatusCodes.Status400BadRequest,
                    "Mật khẩu không hợp lệ",
                    "Mật khẩu không được vượt quá 128 ký tự.");
            }

            var emailExists = await db.Users.AsNoTracking().AnyAsync(u => u.Email.ToLower() == email, ct);
            if (emailExists)
            {
                return ApiResponses.Problem(
                    ctx,
                    StatusCodes.Status409Conflict,
                    "Trùng địa chỉ email",
                    $"Email '{email}' đã được đăng ký cho tài khoản bạn đọc khác.");
            }

            var nowUtc = DateTime.UtcNow;
            var user = new User
            {
                Id = Guid.NewGuid(),
                FullName = fullName,
                Email = email,
                PhoneNumber = phoneNumber,
                PasswordHash = PasswordHasherHelper.HashPassword(password),
                CreatedAt = nowUtc
            };

            db.Users.Add(user);
            db.AuditLogs.Add(new AuditLog
            {
                CorrelationId = ApiResponses.GetCorrelationId(ctx),
                ServiceName = "Library.API",
                EventType = "ReaderRegistered",
                Message = AuditMessageHelper.ClampMessage(
                    $"Bạn đọc '{user.FullName}' ({user.Email}) đã đăng ký tài khoản thẻ thư viện."),
                CreatedAt = nowUtc
            });

            try
            {
                await db.SaveChangesAsync(ct);
            }
            catch (DbUpdateException ex) when (UserEndpoints.IsUniqueConstraintViolation(ex))
            {
                return ApiResponses.Problem(
                    ctx,
                    StatusCodes.Status409Conflict,
                    "Trùng địa chỉ email",
                    $"Email '{email}' đã được đăng ký cho tài khoản bạn đọc khác.");
            }

            eventBus.NotifyLocalChange();

            var token = tokenService.IssueReaderToken(user.Id, user.Email, user.FullName, out var expiresAtUtc);
            var response = new ReaderAuthResponse(
                Token: token,
                TokenType: "Bearer",
                ExpiresAtUtc: expiresAtUtc,
                Role: StaffTokenService.ReaderRole,
                User: new ReaderProfileDto(user.Id, user.FullName, user.Email, user.PhoneNumber));

            return Results.Created($"/users/{user.Id}", response);
        })
        .RequireRateLimiting("auth")
        .WithName("ReaderRegister")
        .WithSummary("Đăng ký tài khoản Bạn đọc mới và cấp phát Bearer Token Bạn đọc");

        group.MapPost("/reader/login", async (
            HttpContext ctx,
            [FromBody] ReaderLoginRequest req,
            LibraryDbContext db,
            StaffTokenService tokenService,
            LibraryEventBus eventBus,
            CancellationToken ct) =>
        {
            var email = req.Email?.Trim().ToLowerInvariant() ?? string.Empty;
            var password = req.Password ?? string.Empty;

            if (string.IsNullOrWhiteSpace(email) || string.IsNullOrEmpty(password))
            {
                return ApiResponses.Problem(
                    ctx,
                    StatusCodes.Status401Unauthorized,
                    "Đăng nhập thất bại",
                    "Email hoặc mật khẩu bạn đọc không chính xác.");
            }

            var user = await db.Users
                .AsNoTracking()
                .FirstOrDefaultAsync(u => u.Email.ToLower() == email, ct);

            if (user is null || !PasswordHasherHelper.VerifyPassword(password, user.PasswordHash))
            {
                return ApiResponses.Problem(
                    ctx,
                    StatusCodes.Status401Unauthorized,
                    "Đăng nhập thất bại",
                    "Email hoặc mật khẩu bạn đọc không chính xác.");
            }

            db.AuditLogs.Add(new AuditLog
            {
                CorrelationId = ApiResponses.GetCorrelationId(ctx),
                ServiceName = "Library.API",
                EventType = "ReaderLoggedIn",
                Message = AuditMessageHelper.ClampMessage(
                    $"Bạn đọc '{user.FullName}' ({user.Email}) đã đăng nhập hệ thống."),
                CreatedAt = DateTime.UtcNow
            });

            await db.SaveChangesAsync(ct);
            eventBus.NotifyLocalChange();

            var token = tokenService.IssueReaderToken(user.Id, user.Email, user.FullName, out var expiresAtUtc);
            var response = new ReaderAuthResponse(
                Token: token,
                TokenType: "Bearer",
                ExpiresAtUtc: expiresAtUtc,
                Role: StaffTokenService.ReaderRole,
                User: new ReaderProfileDto(user.Id, user.FullName, user.Email, user.PhoneNumber));

            return Results.Ok(response);
        })
        .RequireRateLimiting("auth")
        .WithName("ReaderLogin")
        .WithSummary("Đăng nhập tài khoản Bạn đọc và cấp phát Bearer Token Bạn đọc");

        group.MapGet("/reader/me", async (
            HttpContext ctx,
            LibraryDbContext db,
            StaffTokenService tokenService,
            CancellationToken ct) =>
        {
            var auth = tokenService.ValidateReaderRequest(ctx.Request);
            if (!auth.IsValid)
            {
                return Results.Json(new
                {
                    authenticated = false,
                    message = auth.ErrorMessage ?? "Phiên đăng nhập bạn đọc không hợp lệ hoặc đã hết hạn."
                }, statusCode: StatusCodes.Status401Unauthorized);
            }

            var user = await db.Users
                .AsNoTracking()
                .FirstOrDefaultAsync(u => u.Id == auth.UserId, ct);

            if (user is null)
            {
                return Results.Json(new
                {
                    authenticated = false,
                    message = "Tài khoản bạn đọc không còn tồn tại."
                }, statusCode: StatusCodes.Status401Unauthorized);
            }

            return Results.Ok(new
            {
                authenticated = true,
                role = StaffTokenService.ReaderRole,
                user = new ReaderProfileDto(user.Id, user.FullName, user.Email, user.PhoneNumber)
            });
        })
        .WithName("GetCurrentReader")
        .WithSummary("Kiểm tra hiệu lực Bearer Token Bạn đọc hiện tại và tải thông tin hồ sơ mới nhất");

        group.MapPost("/reader/logout", async (
            HttpContext ctx,
            StaffTokenService tokenService,
            LibraryDbContext db,
            LibraryEventBus eventBus,
            CancellationToken ct) =>
        {
            var auth = tokenService.ValidateReaderRequest(ctx.Request);
            if (!auth.IsValid || !tokenService.RevokeReaderRequest(ctx.Request, out var revokedAtOffset))
            {
                return ApiResponses.Problem(
                    ctx,
                    StatusCodes.Status401Unauthorized,
                    "Phiên đăng nhập không hợp lệ",
                    "Phiên đăng nhập bạn đọc không hợp lệ hoặc đã bị thu hồi trước đó.");
            }

            var revokedAtUtc = revokedAtOffset.UtcDateTime;

            db.AuditLogs.Add(new AuditLog
            {
                CorrelationId = ApiResponses.GetCorrelationId(ctx),
                ServiceName = "Library.API",
                EventType = "ReaderLoggedOut",
                Message = AuditMessageHelper.ClampMessage(
                    $"Bạn đọc '{auth.FullName}' ({auth.Email}) đã đăng xuất và thu hồi phiên làm việc."),
                CreatedAt = revokedAtUtc
            });

            await db.SaveChangesAsync(ct);
            eventBus.NotifyLocalChange();

            return Results.Ok(new
            {
                message = "Đã đăng xuất tài khoản bạn đọc.",
                revokedAtUtc,
                email = auth.Email
            });
        })
        .WithName("ReaderLogout")
        .WithSummary("Đăng xuất tài khoản Bạn đọc và thu hồi ngay Bearer Token hiện tại");

        return app;
    }
}
