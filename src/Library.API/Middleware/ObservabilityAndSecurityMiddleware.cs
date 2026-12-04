using System.Diagnostics;
using System.Globalization;
using Library.API.Observability;

namespace Library.API.Middleware;

public sealed class ObservabilityAndSecurityMiddleware(RequestDelegate next, LibraryMetrics metrics)
{
    public const string ResponseTimeHeaderName = "X-Response-Time-Ms";

    private readonly RequestDelegate _next = next;
    private readonly LibraryMetrics _metrics = metrics;

    public async Task InvokeAsync(HttpContext context)
    {
        var startTimestamp = Stopwatch.GetTimestamp();
        var isSseStream = context.Request.Path.StartsWithSegments("/events/stream", StringComparison.OrdinalIgnoreCase);

        ApplySecurityHeaders(context.Response.Headers);

        context.Response.OnStarting(() =>
        {
            ApplySecurityHeaders(context.Response.Headers);
            var elapsedMs = Stopwatch.GetElapsedTime(startTimestamp).TotalMilliseconds;
            context.Response.Headers[ResponseTimeHeaderName] = elapsedMs.ToString("F2", CultureInfo.InvariantCulture);
            return Task.CompletedTask;
        });

        try
        {
            await _next(context);
        }
        finally
        {
            if (!isSseStream)
            {
                var elapsedMs = Stopwatch.GetElapsedTime(startTimestamp).TotalMilliseconds;
                var isError = context.Response.StatusCode >= StatusCodes.Status500InternalServerError;
                _metrics.RecordRequest(elapsedMs, isError);
            }
        }
    }

    private static void ApplySecurityHeaders(IHeaderDictionary headers)
    {
        headers["X-Content-Type-Options"] = "nosniff";
        headers["X-Frame-Options"] = "DENY";
        headers["Referrer-Policy"] = "strict-origin-when-cross-origin";
        headers["Permissions-Policy"] = "camera=(), microphone=(), geolocation=()";
    }
}
