using System.Net.Http.Headers;
using System.Text;
using Microsoft.AspNetCore.Http.Features;

namespace Library.WebClient.Proxy;

public sealed class ApiProxyService(IHttpClientFactory httpClientFactory, ILogger<ApiProxyService> logger)
{
    public const string RestClientName = "LibraryApiRest";
    public const string StreamClientName = "LibraryApiStream";

    private const int MaxProxyBodyBytes = 1024 * 1024;

    private static readonly string[] ForwardedRequestHeaders =
    [
        "X-Correlation-ID",
        "Authorization",
        "Accept",
        "Idempotency-Key",
        "Last-Event-ID"
    ];

    private static readonly string[] ForwardedResponseHeaders =
    [
        "X-Correlation-ID",
        "Idempotency-Replayed",
        "X-Response-Time-Ms",
        "X-Total-Count",
        "Retry-After"
    ];

    public Task<IResult> ForwardGetAsync(HttpContext ctx, string upstreamPath) =>
        SendAsync(ctx, HttpMethod.Get, upstreamPath, includeBody: false);

    public Task<IResult> ForwardBodyAsync(HttpContext ctx, HttpMethod method, string upstreamPath) =>
        SendAsync(ctx, method, upstreamPath, includeBody: true);

    // Dùng HttpClient riêng có Timeout vô hạn và tắt response buffering để chuyển tiếp SSE từng chunk.
    public async Task ForwardSseAsync(HttpContext ctx, string upstreamPath)
    {
        var ct = ctx.RequestAborted;
        var client = httpClientFactory.CreateClient(StreamClientName);

        try
        {
            using var upstreamRequest = new HttpRequestMessage(HttpMethod.Get, upstreamPath);
            CopyRequestHeaders(ctx, upstreamRequest);
            upstreamRequest.Headers.Accept.Clear();
            upstreamRequest.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));

            using var upstreamResponse = await client.SendAsync(
                upstreamRequest,
                HttpCompletionOption.ResponseHeadersRead,
                ct);

            ctx.Response.StatusCode = (int)upstreamResponse.StatusCode;
            CopyResponseHeaders(upstreamResponse, ctx.Response);

            if (!upstreamResponse.IsSuccessStatusCode)
            {
                var errPayload = await upstreamResponse.Content.ReadAsByteArrayAsync(ct);
                if (errPayload.Length > 0)
                {
                    ctx.Response.ContentType = upstreamResponse.Content.Headers.ContentType?.ToString()
                        ?? "application/json; charset=utf-8";
                    await ctx.Response.Body.WriteAsync(errPayload, ct);
                }
                return;
            }

            ctx.Features.Get<IHttpResponseBodyFeature>()?.DisableBuffering();
            ctx.Response.ContentType = "text/event-stream; charset=utf-8";
            ctx.Response.Headers.CacheControl = "no-cache";
            ctx.Response.Headers["X-Accel-Buffering"] = "no";
            await ctx.Response.Body.FlushAsync(ct);

            await using var upstreamStream = await upstreamResponse.Content.ReadAsStreamAsync(ct);
            var buffer = new byte[4096];
            while (!ct.IsCancellationRequested)
            {
                var bytesRead = await upstreamStream.ReadAsync(buffer.AsMemory(0, buffer.Length), ct);
                if (bytesRead == 0)
                {
                    break;
                }

                await ctx.Response.Body.WriteAsync(buffer.AsMemory(0, bytesRead), ct);
                await ctx.Response.Body.FlushAsync(ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Trình duyệt đóng kết nối SSE.
        }
        catch (HttpRequestException) when (ct.IsCancellationRequested)
        {
            // Trình duyệt hủy kết nối trong lúc chờ upstream SSE.
        }
        catch (IOException) when (ct.IsCancellationRequested)
        {
            // Trình duyệt đóng luồng SSE bình thường.
        }
        catch (HttpRequestException ex)
        {
            logger.LogWarning(ex, "SSE upstream connection failed for {Path}", upstreamPath);
            if (!ctx.Response.HasStarted && !ct.IsCancellationRequested)
            {
                ctx.Response.StatusCode = StatusCodes.Status502BadGateway;
                ctx.Response.ContentType = "application/json; charset=utf-8";
                await ctx.Response.WriteAsJsonAsync(
                    new { message = "Không thể kết nối luồng sự kiện trực tiếp từ Library API." },
                    CancellationToken.None);
            }
        }
        catch (IOException ex)
        {
            logger.LogDebug(ex, "SSE upstream stream closed for {Path}", upstreamPath);
        }
    }

    private async Task<IResult> SendAsync(
        HttpContext ctx,
        HttpMethod method,
        string upstreamPath,
        bool includeBody)
    {
        var ct = ctx.RequestAborted;
        var client = httpClientFactory.CreateClient(RestClientName);

        try
        {
            using var upstreamRequest = new HttpRequestMessage(method, upstreamPath);
            CopyRequestHeaders(ctx, upstreamRequest);

            if (includeBody)
            {
                var (bodyBytes, exceededLimit) = await ReadBoundedBodyAsync(ctx.Request.Body, MaxProxyBodyBytes, ct);
                if (exceededLimit)
                {
                    return Results.Json(
                        new { message = "Nội dung yêu cầu vượt quá giới hạn cho phép (1 MB)." },
                        statusCode: StatusCodes.Status413PayloadTooLarge);
                }

                if (bodyBytes.Length == 0)
                {
                    upstreamRequest.Content = new StringContent("{}", Encoding.UTF8, "application/json");
                }
                else
                {
                    var content = new ByteArrayContent(bodyBytes);
                    content.Headers.ContentType =
                        MediaTypeHeaderValue.TryParse(ctx.Request.ContentType, out var parsedContentType)
                            ? parsedContentType
                            : new MediaTypeHeaderValue("application/json") { CharSet = "utf-8" };
                    upstreamRequest.Content = content;
                }
            }

            using var upstreamResponse = await client.SendAsync(
                upstreamRequest,
                HttpCompletionOption.ResponseHeadersRead,
                ct);

            var payload = await upstreamResponse.Content.ReadAsByteArrayAsync(ct);
            var contentType = upstreamResponse.Content.Headers.ContentType?.ToString();
            var capturedHeaders = ExtractResponseHeaders(upstreamResponse);

            return new UpstreamProxyResult(
                (int)upstreamResponse.StatusCode,
                contentType,
                payload,
                capturedHeaders);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return Results.StatusCode(StatusCodes.Status499ClientClosedRequest);
        }
        catch (HttpRequestException) when (ct.IsCancellationRequested)
        {
            return Results.StatusCode(StatusCodes.Status499ClientClosedRequest);
        }
        catch (IOException) when (ct.IsCancellationRequested)
        {
            return Results.StatusCode(StatusCodes.Status499ClientClosedRequest);
        }
        catch (TaskCanceledException ex)
        {
            logger.LogWarning(ex, "Upstream Library API timed out for {Method} {Path}", method, upstreamPath);
            return Results.Json(
                new { message = "Library API phản hồi quá thời gian chờ. Vui lòng thử lại." },
                statusCode: StatusCodes.Status504GatewayTimeout);
        }
        catch (HttpRequestException ex)
        {
            logger.LogWarning(ex, "Unable to reach upstream Library API for {Method} {Path}", method, upstreamPath);
            return Results.Json(
                new { message = "Không thể kết nối tới Library API. Vui lòng kiểm tra dịch vụ đang chạy." },
                statusCode: StatusCodes.Status502BadGateway);
        }
    }

    private static async Task<(byte[] Bytes, bool ExceededLimit)> ReadBoundedBodyAsync(
        Stream body,
        int maxBytes,
        CancellationToken ct)
    {
        using var ms = new MemoryStream();
        var buffer = new byte[16 * 1024];
        while (true)
        {
            var read = await body.ReadAsync(buffer.AsMemory(0, buffer.Length), ct);
            if (read == 0)
            {
                return (ms.ToArray(), false);
            }

            if (ms.Length + read > maxBytes)
            {
                return ([], true);
            }

            ms.Write(buffer, 0, read);
        }
    }

    private static void CopyRequestHeaders(HttpContext ctx, HttpRequestMessage upstreamRequest)
    {
        foreach (var headerName in ForwardedRequestHeaders)
        {
            if (ctx.Request.Headers.TryGetValue(headerName, out var values) && !string.IsNullOrWhiteSpace(values))
            {
                upstreamRequest.Headers.TryAddWithoutValidation(headerName, values.ToString());
            }
        }

        // Chuyển tiếp IP thực của trình duyệt qua X-Forwarded-For để Rate Limiter trên API phân biệt từng client.
        var remoteIp = ctx.Connection.RemoteIpAddress;
        if (remoteIp is not null)
        {
            var ipText = remoteIp.IsIPv4MappedToIPv6
                ? remoteIp.MapToIPv4().ToString()
                : remoteIp.ToString();

            var existing = ctx.Request.Headers["X-Forwarded-For"].ToString();
            var forwarded = string.IsNullOrWhiteSpace(existing) ? ipText : $"{existing}, {ipText}";
            upstreamRequest.Headers.TryAddWithoutValidation("X-Forwarded-For", forwarded);
        }
    }

    private static Dictionary<string, string> ExtractResponseHeaders(HttpResponseMessage upstreamResponse)
    {
        Dictionary<string, string> headers = new(StringComparer.OrdinalIgnoreCase);

        foreach (var headerName in ForwardedResponseHeaders)
        {
            if (upstreamResponse.Headers.TryGetValues(headerName, out var values))
            {
                var value = string.Join(", ", values);
                if (!string.IsNullOrWhiteSpace(value))
                {
                    headers[headerName] = value;
                }
            }
        }

        // Content-Disposition nằm trong Content.Headers nên cần đọc riêng để giữ đúng tên file CSV khi tải về.
        if (upstreamResponse.Content.Headers.TryGetValues("Content-Disposition", out var dispValues))
        {
            var disp = string.Join(", ", dispValues);
            if (!string.IsNullOrWhiteSpace(disp))
            {
                headers["Content-Disposition"] = disp;
            }
        }

        return headers;
    }

    private static void CopyResponseHeaders(HttpResponseMessage upstreamResponse, HttpResponse targetResponse)
    {
        foreach (var (key, value) in ExtractResponseHeaders(upstreamResponse))
        {
            targetResponse.Headers[key] = value;
        }
    }

    private sealed class UpstreamProxyResult(
        int statusCode,
        string? contentType,
        byte[] payload,
        Dictionary<string, string> responseHeaders) : IResult
    {
        public async Task ExecuteAsync(HttpContext httpContext)
        {
            httpContext.Response.StatusCode = statusCode;

            foreach (var (key, value) in responseHeaders)
            {
                httpContext.Response.Headers[key] = value;
            }

            if (payload.Length > 0)
            {
                if (!string.IsNullOrWhiteSpace(contentType))
                {
                    httpContext.Response.ContentType = contentType;
                }

                try
                {
                    await httpContext.Response.Body.WriteAsync(payload, httpContext.RequestAborted);
                }
                catch (OperationCanceledException) when (httpContext.RequestAborted.IsCancellationRequested)
                {
                    // Trình duyệt ngắt kết nối trước khi nhận xong phản hồi.
                }
            }
        }
    }
}
