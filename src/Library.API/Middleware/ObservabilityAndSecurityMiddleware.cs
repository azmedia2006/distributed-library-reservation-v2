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
        var excludedFromMetrics = IsExcludedFromMetrics(context.Request.Path);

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
            if (!excludedFromMetrics)
            {
                var elapsedMs = Stopwatch.GetElapsedTime(startTimestamp).TotalMilliseconds;
                var statusCode = context.Response.StatusCode;
                var isClientAborted = context.RequestAborted.IsCancellationRequested || statusCode == 499;
                var isError = !isClientAborted && statusCode >= StatusCodes.Status500InternalServerError;
                _metrics.RecordRequest(elapsedMs, isError, statusCode);
            }
        }
    }

    // Exclude infrastructure probes, docs, favicon, and long-lived SSE streams from API request/error/latency KPIs.
    private static bool IsExcludedFromMetrics(PathString path) =>
        path == "/" ||
        path.StartsWithSegments("/health", StringComparison.OrdinalIgnoreCase) ||
        path.StartsWithSegments("/metrics", StringComparison.OrdinalIgnoreCase) ||
        path.StartsWithSegments("/favicon.ico", StringComparison.OrdinalIgnoreCase) ||
        path.StartsWithSegments("/swagger", StringComparison.OrdinalIgnoreCase) ||
        path.StartsWithSegments("/events/stream", StringComparison.OrdinalIgnoreCase);

    private static void ApplySecurityHeaders(IHeaderDictionary headers)
    {
        headers["X-Content-Type-Options"] = "nosniff";
        headers["X-Frame-Options"] = "DENY";
        headers["Referrer-Policy"] = "strict-origin-when-cross-origin";
        headers["Permissions-Policy"] = "camera=(), microphone=(), geolocation=()";
    }
}
