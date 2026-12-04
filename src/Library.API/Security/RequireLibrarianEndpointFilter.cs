using Library.API.Contracts;

namespace Library.API.Security;

public sealed class RequireLibrarianEndpointFilter(StaffTokenService tokenService) : IEndpointFilter
{
    public const string StaffUsernameItemKey = "StaffUsername";

    private readonly StaffTokenService _tokenService = tokenService;

    public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var httpContext = context.HttpContext;
        var auth = _tokenService.ValidateRequest(httpContext);
        if (!auth.IsValid)
        {
            return ApiResponses.Problem(
                httpContext,
                StatusCodes.Status401Unauthorized,
                "Yêu cầu xác thực Thủ thư",
                "Thao tác này yêu cầu đăng nhập tài khoản Thủ thư (Authorization: Bearer <token> hợp lệ).");
        }

        httpContext.Items[StaffUsernameItemKey] = auth.Username;
        return await next(context);
    }
}
