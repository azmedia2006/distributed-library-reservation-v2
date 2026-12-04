using System.Net.Sockets;
using System.Text.Json;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.Sqlite;
using Npgsql;

namespace Library.API.Middleware;

public sealed class ApiExceptionHandler(ILogger<ApiExceptionHandler> logger) : IExceptionHandler
{
    private readonly ILogger<ApiExceptionHandler> _logger = logger;

    public async ValueTask<bool> TryHandleAsync(
        HttpContext httpContext,
        Exception exception,
        CancellationToken cancellationToken)
    {
        var correlationId = httpContext.Items[CorrelationIdMiddleware.ItemKey]?.ToString()
            ?? Guid.NewGuid().ToString("N");

        if (exception is OperationCanceledException && httpContext.RequestAborted.IsCancellationRequested)
        {
            _logger.LogDebug(
                "[CorrelationId: {CorrelationId}] Client cancelled {Method} {Path}",
                correlationId, httpContext.Request.Method, httpContext.Request.Path);

            if (!httpContext.Response.HasStarted)
            {
                httpContext.Response.StatusCode = 499;
            }

            return true;
        }

        int statusCode;
        string title;
        string detail;

        if (IsBadPayloadException(exception))
        {
            statusCode = StatusCodes.Status400BadRequest;
            title = "Dữ liệu yêu cầu không hợp lệ";
            detail = "Định dạng dữ liệu JSON gửi lên không hợp lệ. Vui lòng kiểm tra lại các trường thông tin.";
            _logger.LogWarning(
                "[CorrelationId: {CorrelationId}] Bad request payload: {Message}",
                correlationId, exception.Message);
        }
        else if (IsDatabaseUnavailable(exception))
        {
            statusCode = StatusCodes.Status503ServiceUnavailable;
            title = "Cơ sở dữ liệu tạm thời gián đoạn";
            detail = "Không thể kết nối tới cơ sở dữ liệu vào lúc này. Hệ thống sẽ tự phục hồi ngay khi dịch vụ hoạt động trở lại.";
            _logger.LogError(
                exception,
                "[CorrelationId: {CorrelationId}] Database unavailable during {Method} {Path}",
                correlationId, httpContext.Request.Method, httpContext.Request.Path);
        }
        else
        {
            statusCode = StatusCodes.Status500InternalServerError;
            title = "Lỗi hệ thống nội bộ";
            detail = "Đã xảy ra lỗi ngoài dự kiến khi xử lý yêu cầu. Vui lòng thử lại sau.";
            _logger.LogError(
                exception,
                "[CorrelationId: {CorrelationId}] Unhandled exception during {Method} {Path}",
                correlationId, httpContext.Request.Method, httpContext.Request.Path);
        }

        var problem = new ProblemDetails
        {
            Status = statusCode,
            Title = title,
            Detail = detail,
            Instance = httpContext.Request.Path
        };
        problem.Extensions["message"] = detail;
        problem.Extensions["correlationId"] = correlationId;

        if (!httpContext.Response.HasStarted)
        {
            httpContext.Response.StatusCode = statusCode;
            httpContext.Response.ContentType = "application/problem+json; charset=utf-8";
            await httpContext.Response.WriteAsJsonAsync(problem, cancellationToken);
        }

        return true;
    }

    private static bool IsBadPayloadException(Exception ex)
    {
        for (var current = ex; current is not null; current = current.InnerException)
        {
            if (current is BadHttpRequestException or JsonException)
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsDatabaseUnavailable(Exception ex)
    {
        for (var current = ex; current is not null; current = current.InnerException)
        {
            if (current is NpgsqlException or SqliteException or SocketException or TimeoutException)
            {
                return true;
            }
        }

        return false;
    }
}
