using System.IO.Compression;
using Library.WebClient.Configuration;
using Library.WebClient.Proxy;
using Microsoft.AspNetCore.ResponseCompression;
using Microsoft.Extensions.Options;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddResponseCompression(options =>
{
    options.EnableForHttps = true;
    // Chỉ nén nội dung REST/tĩnh; tuyệt đối không nén text/event-stream để giữ SSE không đệm.
    options.MimeTypes = ResponseCompressionDefaults.MimeTypes.Concat(["image/svg+xml"]);
});
builder.Services.Configure<BrotliCompressionProviderOptions>(o => o.Level = CompressionLevel.Fastest);
builder.Services.Configure<GzipCompressionProviderOptions>(o => o.Level = CompressionLevel.Fastest);

builder.Services
    .AddOptions<WebClientOptions>()
    .Bind(builder.Configuration)
    .PostConfigure(options =>
    {
        var sectionUrl = builder.Configuration["WebClient:ApiUrl"];
        if (string.IsNullOrWhiteSpace(options.ApiUrl) && !string.IsNullOrWhiteSpace(sectionUrl))
        {
            options.ApiUrl = sectionUrl;
        }

        if (!string.IsNullOrWhiteSpace(options.ApiUrl) &&
            !options.ApiUrl.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
            !options.ApiUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            options.ApiUrl = $"http://{options.ApiUrl}";
        }
    })
    .Validate(
        options => Uri.TryCreate(options.ApiUrl, UriKind.Absolute, out var uri)
                   && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps),
        "Configuration key 'ApiUrl' must be a valid absolute HTTP/HTTPS URI.")
    .Validate(
        options => options.TimeoutSeconds is > 0 and <= 120,
        "Configuration key 'TimeoutSeconds' must be between 1 and 120.")
    .ValidateOnStart();

builder.Services
    .AddHttpClient(ApiProxyService.RestClientName, (sp, client) =>
    {
        var options = sp.GetRequiredService<IOptions<WebClientOptions>>().Value;
        client.BaseAddress = new Uri(options.ApiUrl);
        client.Timeout = TimeSpan.FromSeconds(options.TimeoutSeconds);
    })
    .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
    {
        PooledConnectionLifetime = TimeSpan.FromMinutes(2),
        MaxConnectionsPerServer = 64
    });

builder.Services
    .AddHttpClient(ApiProxyService.StreamClientName, (sp, client) =>
    {
        var options = sp.GetRequiredService<IOptions<WebClientOptions>>().Value;
        client.BaseAddress = new Uri(options.ApiUrl);
        client.Timeout = Timeout.InfiniteTimeSpan;
    })
    .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
    {
        PooledConnectionLifetime = TimeSpan.FromMinutes(10),
        MaxConnectionsPerServer = 64
    });

builder.Services.AddSingleton<ApiProxyService>();

var app = builder.Build();

app.Use(async (context, next) =>
{
    context.Response.Headers["X-Content-Type-Options"] = "nosniff";
    context.Response.Headers["X-Frame-Options"] = "DENY";
    context.Response.Headers["Referrer-Policy"] = "strict-origin-when-cross-origin";
    context.Response.Headers["Permissions-Policy"] = "camera=(), microphone=(), geolocation=()";
    await next();
});

app.UseResponseCompression();
app.UseDefaultFiles();
app.UseStaticFiles(new StaticFileOptions
{
    OnPrepareResponse = ctx =>
    {
        ctx.Context.Response.Headers.CacheControl = "no-cache";
    }
});

app.MapGet("/health", () => Results.Ok(new
{
    service = "Library.WebClient",
    status = "Healthy",
    timestampUtc = DateTime.UtcNow
}));

app.MapGet("/favicon.ico", () => Results.NoContent());

app.MapGet("/login", (HttpContext ctx, IWebHostEnvironment env) =>
{
    ctx.Response.Headers.CacheControl = "no-cache";
    var webRoot = env.WebRootPath ?? Path.Combine(env.ContentRootPath, "wwwroot");
    var loginFile = Path.Combine(webRoot, "login.html");
    return File.Exists(loginFile)
        ? Results.File(loginFile, "text/html; charset=utf-8")
        : Results.NotFound();
});

var api = app.MapGroup("/api");

api.MapGet("/health", (HttpContext ctx, ApiProxyService proxy) =>
    proxy.ForwardGetAsync(ctx, "/health"));

api.MapGet("/dashboard/snapshot", (HttpContext ctx, ApiProxyService proxy) =>
    proxy.ForwardGetAsync(ctx, "/dashboard/snapshot"));

api.MapGet("/stats", (HttpContext ctx, ApiProxyService proxy) =>
    proxy.ForwardGetAsync(ctx, "/stats"));

api.MapGet("/queues", (HttpContext ctx, ApiProxyService proxy) =>
    proxy.ForwardGetAsync(ctx, "/queues"));

api.MapGet("/metrics/summary", (HttpContext ctx, ApiProxyService proxy) =>
    proxy.ForwardGetAsync(ctx, "/metrics/summary"));

api.MapGet("/metrics", (HttpContext ctx, ApiProxyService proxy) =>
    proxy.ForwardGetAsync(ctx, "/metrics"));

api.MapGet("/events/stream", (HttpContext ctx, ApiProxyService proxy) =>
    proxy.ForwardSseAsync(ctx, "/events/stream"));

api.MapPost("/auth/login", (HttpContext ctx, ApiProxyService proxy) =>
    proxy.ForwardBodyAsync(ctx, HttpMethod.Post, "/auth/login"));

api.MapGet("/auth/me", (HttpContext ctx, ApiProxyService proxy) =>
    proxy.ForwardGetAsync(ctx, "/auth/me"));

api.MapPost("/auth/logout", (HttpContext ctx, ApiProxyService proxy) =>
    proxy.ForwardBodyAsync(ctx, HttpMethod.Post, "/auth/logout"));

api.MapPost("/auth/reader/register", (HttpContext ctx, ApiProxyService proxy) =>
    proxy.ForwardBodyAsync(ctx, HttpMethod.Post, "/auth/reader/register"));

api.MapPost("/auth/reader/login", (HttpContext ctx, ApiProxyService proxy) =>
    proxy.ForwardBodyAsync(ctx, HttpMethod.Post, "/auth/reader/login"));

api.MapGet("/auth/reader/me", (HttpContext ctx, ApiProxyService proxy) =>
    proxy.ForwardGetAsync(ctx, "/auth/reader/me"));

api.MapPost("/auth/reader/logout", (HttpContext ctx, ApiProxyService proxy) =>
    proxy.ForwardBodyAsync(ctx, HttpMethod.Post, "/auth/reader/logout"));

api.MapGet("/audit-logs", (HttpContext ctx, ApiProxyService proxy, string? service, string? search, int? limit, int? page, int? pageSize) =>
{
    List<string> qs = [];
    if (!string.IsNullOrWhiteSpace(service)) qs.Add($"service={Uri.EscapeDataString(service)}");
    if (!string.IsNullOrWhiteSpace(search)) qs.Add($"search={Uri.EscapeDataString(search)}");
    if (limit.HasValue) qs.Add($"limit={limit.Value}");
    if (page.HasValue) qs.Add($"page={page.Value}");
    if (pageSize.HasValue) qs.Add($"pageSize={pageSize.Value}");
    var path = qs.Count == 0 ? "/audit-logs" : $"/audit-logs?{string.Join('&', qs)}";
    return proxy.ForwardGetAsync(ctx, path);
});

api.MapGet("/audit-logs/export.csv", (HttpContext ctx, ApiProxyService proxy, int? take, string? service, string? search) =>
{
    List<string> qs = [];
    if (take.HasValue) qs.Add($"take={take.Value}");
    if (!string.IsNullOrWhiteSpace(service)) qs.Add($"service={Uri.EscapeDataString(service)}");
    if (!string.IsNullOrWhiteSpace(search)) qs.Add($"search={Uri.EscapeDataString(search)}");
    var path = qs.Count == 0 ? "/audit-logs/export.csv" : $"/audit-logs/export.csv?{string.Join('&', qs)}";
    return proxy.ForwardGetAsync(ctx, path);
});

api.MapGet("/books", (HttpContext ctx, ApiProxyService proxy, string? search, bool? availableOnly, int? page, int? pageSize) =>
{
    List<string> qs = [];
    if (!string.IsNullOrWhiteSpace(search)) qs.Add($"search={Uri.EscapeDataString(search)}");
    if (availableOnly == true) qs.Add("availableOnly=true");
    if (page.HasValue) qs.Add($"page={page.Value}");
    if (pageSize.HasValue) qs.Add($"pageSize={pageSize.Value}");
    var path = qs.Count == 0 ? "/books" : $"/books?{string.Join('&', qs)}";
    return proxy.ForwardGetAsync(ctx, path);
});

api.MapGet("/books/{id:guid}", (Guid id, HttpContext ctx, ApiProxyService proxy) =>
    proxy.ForwardGetAsync(ctx, $"/books/{id}"));

api.MapPost("/books", (HttpContext ctx, ApiProxyService proxy) =>
    proxy.ForwardBodyAsync(ctx, HttpMethod.Post, "/books"));

api.MapPut("/books/{id:guid}", (Guid id, HttpContext ctx, ApiProxyService proxy) =>
    proxy.ForwardBodyAsync(ctx, HttpMethod.Put, $"/books/{id}"));

api.MapGet("/users", (HttpContext ctx, ApiProxyService proxy) =>
    proxy.ForwardGetAsync(ctx, "/users"));

api.MapPost("/users", (HttpContext ctx, ApiProxyService proxy) =>
    proxy.ForwardBodyAsync(ctx, HttpMethod.Post, "/users"));

api.MapGet("/reservations", (HttpContext ctx, ApiProxyService proxy, string? status, string? search, int? page, int? pageSize) =>
{
    List<string> qs = [];
    if (!string.IsNullOrWhiteSpace(status)) qs.Add($"status={Uri.EscapeDataString(status)}");
    if (!string.IsNullOrWhiteSpace(search)) qs.Add($"search={Uri.EscapeDataString(search)}");
    if (page.HasValue) qs.Add($"page={page.Value}");
    if (pageSize.HasValue) qs.Add($"pageSize={pageSize.Value}");
    var path = qs.Count == 0 ? "/reservations" : $"/reservations?{string.Join('&', qs)}";
    return proxy.ForwardGetAsync(ctx, path);
});

api.MapGet("/reservations/export.csv", (HttpContext ctx, ApiProxyService proxy, string? status, string? search) =>
{
    List<string> qs = [];
    if (!string.IsNullOrWhiteSpace(status)) qs.Add($"status={Uri.EscapeDataString(status)}");
    if (!string.IsNullOrWhiteSpace(search)) qs.Add($"search={Uri.EscapeDataString(search)}");
    var path = qs.Count == 0 ? "/reservations/export.csv" : $"/reservations/export.csv?{string.Join('&', qs)}";
    return proxy.ForwardGetAsync(ctx, path);
});

api.MapGet("/reservations/overdue", (HttpContext ctx, ApiProxyService proxy, int? expiringWithinHours) =>
{
    var path = expiringWithinHours.HasValue
        ? $"/reservations/overdue?expiringWithinHours={expiringWithinHours.Value}"
        : "/reservations/overdue";
    return proxy.ForwardGetAsync(ctx, path);
});

api.MapPost("/reservations", (HttpContext ctx, ApiProxyService proxy) =>
    proxy.ForwardBodyAsync(ctx, HttpMethod.Post, "/reservations"));

api.MapGet("/reservations/{id:guid}", (Guid id, HttpContext ctx, ApiProxyService proxy) =>
    proxy.ForwardGetAsync(ctx, $"/reservations/{id}"));

api.MapGet("/users/{userId:guid}/reservations", (Guid userId, HttpContext ctx, ApiProxyService proxy, bool? activeOnly, string? status) =>
{
    List<string> qs = [];
    if (activeOnly == true) qs.Add("activeOnly=true");
    if (!string.IsNullOrWhiteSpace(status)) qs.Add($"status={Uri.EscapeDataString(status)}");
    var path = qs.Count == 0 ? $"/users/{userId}/reservations" : $"/users/{userId}/reservations?{string.Join('&', qs)}";
    return proxy.ForwardGetAsync(ctx, path);
});

api.MapPut("/reservations/{id:guid}/status", (Guid id, HttpContext ctx, ApiProxyService proxy) =>
    proxy.ForwardBodyAsync(ctx, HttpMethod.Put, $"/reservations/{id}/status"));

api.MapPost("/reservations/{id:guid}/cancel", (Guid id, HttpContext ctx, ApiProxyService proxy) =>
    proxy.ForwardBodyAsync(ctx, HttpMethod.Post, $"/reservations/{id}/cancel"));

api.MapPost("/reservations/{id:guid}/renew", (Guid id, HttpContext ctx, ApiProxyService proxy) =>
    proxy.ForwardBodyAsync(ctx, HttpMethod.Post, $"/reservations/{id}/renew"));

api.MapPost("/diagnostics/republish/{reservationId:guid}", (Guid reservationId, HttpContext ctx, ApiProxyService proxy) =>
    proxy.ForwardBodyAsync(ctx, HttpMethod.Post, $"/diagnostics/republish/{reservationId}"));

api.MapPost("/diagnostics/poison-message", (HttpContext ctx, ApiProxyService proxy) =>
    proxy.ForwardBodyAsync(ctx, HttpMethod.Post, "/diagnostics/poison-message"));

api.MapPost("/diagnostics/replay-dlq", (HttpContext ctx, ApiProxyService proxy, int? maxCount) =>
{
    var path = maxCount.HasValue
        ? $"/diagnostics/replay-dlq?maxCount={maxCount.Value}"
        : "/diagnostics/replay-dlq";
    return proxy.ForwardBodyAsync(ctx, HttpMethod.Post, path);
});

app.MapFallback("/api/{**slug}", (HttpContext ctx) => Results.NotFound(new
{
    status = StatusCodes.Status404NotFound,
    title = "Không tìm thấy endpoint API",
    message = $"Endpoint '{ctx.Request.Path.Value}' không tồn tại trên WebClient proxy."
}));

app.MapFallbackToFile("index.html");

app.Run();
