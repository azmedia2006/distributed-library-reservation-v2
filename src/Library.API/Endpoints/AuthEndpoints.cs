using Library.API.Contracts;
using Library.API.Realtime;
using Library.API.Security;
using Library.Domain;
using Library.Infrastructure;
using Microsoft.AspNetCore.Mvc;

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

        return app;
    }
}
