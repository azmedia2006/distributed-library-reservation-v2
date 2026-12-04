using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Text.Json.Serialization;
using System.Threading.RateLimiting;
using Library.API.Configuration;
using Library.API.Endpoints;
using Library.API.Health;
using Library.API.Middleware;
using Library.API.Observability;
using Library.API.Realtime;
using Library.API.Security;
using Library.Infrastructure;
using Library.Infrastructure.Options;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.ResponseCompression;
using Microsoft.Extensions.Options;
using Microsoft.OpenApi;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddOptions<StaffAuthOptions>()
    .Bind(builder.Configuration.GetSection(StaffAuthOptions.SectionName))
    .ValidateDataAnnotations()
    .ValidateOnStart();

builder.Services.AddOptions<CorsOptions>()
    .Bind(builder.Configuration.GetSection(CorsOptions.SectionName));

builder.Services.AddOptions<WorkerOptions>()
    .Bind(builder.Configuration.GetSection(WorkerOptions.SectionName))
    .ValidateDataAnnotations()
    .ValidateOnStart();

builder.Services.AddOptions<RateLimitingOptions>()
    .Bind(builder.Configuration.GetSection(RateLimitingOptions.SectionName))
    .ValidateDataAnnotations()
    .ValidateOnStart();

builder.Services.AddLibraryDatabase(builder.Configuration);
builder.Services.AddLibraryMessaging(builder.Configuration);
builder.Services.AddLibraryCoreServices();

builder.Services.AddSingleton<StaffTokenService>();
builder.Services.AddScoped<RequireLibrarianEndpointFilter>();
builder.Services.AddSingleton<LibraryMetrics>();
builder.Services.AddSingleton<LibraryEventBus>();
builder.Services.AddSingleton<DashboardTelemetryService>();
builder.Services.AddHostedService<AuditChangeWatcherService>();

builder.Services.AddResponseCompression(options =>
{
    options.EnableForHttps = true;
    options.Providers.Add<BrotliCompressionProvider>();
    options.Providers.Add<GzipCompressionProvider>();
    // Keep text/event-stream excluded so SSE responses stream unbuffered in real time.
    options.MimeTypes = ResponseCompressionDefaults.MimeTypes.Concat(
    [
        "application/problem+json",
        "text/csv"
    ]);
});
builder.Services.Configure<BrotliCompressionProviderOptions>(options => options.Level = CompressionLevel.Fastest);
builder.Services.Configure<GzipCompressionProviderOptions>(options => options.Level = CompressionLevel.Fastest);

builder.Services.AddProblemDetails();
builder.Services.AddExceptionHandler<ApiExceptionHandler>();
builder.Services.Configure<RouteHandlerOptions>(options => options.ThrowOnBadRequest = true);

builder.Services.ConfigureHttpJsonOptions(options =>
{
    options.SerializerOptions.Converters.Add(new JsonStringEnumConverter());
});

builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;

    options.AddPolicy("auth", httpContext =>
    {
        var rl = httpContext.RequestServices.GetRequiredService<IOptions<RateLimitingOptions>>().Value;
        var key = ResolveClientPartitionKey(httpContext);
        return RateLimitPartition.GetFixedWindowLimiter(key, _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = rl.AuthPermitLimit,
            Window = TimeSpan.FromSeconds(rl.AuthWindowSeconds),
            QueueLimit = 0,
            AutoReplenishment = true
        });
    });

    options.AddPolicy("reservations", httpContext =>
    {
        var rl = httpContext.RequestServices.GetRequiredService<IOptions<RateLimitingOptions>>().Value;
        var key = ResolveClientPartitionKey(httpContext);
        return RateLimitPartition.GetFixedWindowLimiter(key, _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = rl.ReservationsPermitLimit,
            Window = TimeSpan.FromSeconds(rl.ReservationsWindowSeconds),
            QueueLimit = 0,
            AutoReplenishment = true
        });
    });

    options.OnRejected = async (rejectedContext, ct) =>
    {
        var httpContext = rejectedContext.HttpContext;
        var retryAfterSeconds = rejectedContext.Lease.TryGetMetadata(MetadataName.RetryAfter, out var retryAfter)
            ? Math.Max(1, (int)Math.Ceiling(retryAfter.TotalSeconds))
            : 60;

        httpContext.Response.Headers.RetryAfter = retryAfterSeconds.ToString(CultureInfo.InvariantCulture);
        var correlationId = httpContext.Items[CorrelationIdMiddleware.ItemKey]?.ToString()
            ?? Guid.NewGuid().ToString("N");

        var detail = $"Bạn đã gửi quá nhiều yêu cầu trong thời gian ngắn. Vui lòng thử lại sau {retryAfterSeconds} giây.";
        var problem = new ProblemDetails
        {
            Status = StatusCodes.Status429TooManyRequests,
            Title = "Vượt quá giới hạn tần suất yêu cầu (Rate Limit)",
            Detail = detail,
            Instance = httpContext.Request.Path
        };
        problem.Extensions["message"] = detail;
        problem.Extensions["correlationId"] = correlationId;
        problem.Extensions["retryAfterSeconds"] = retryAfterSeconds;

        httpContext.Response.StatusCode = StatusCodes.Status429TooManyRequests;
        httpContext.Response.ContentType = "application/problem+json; charset=utf-8";
        await httpContext.Response.WriteAsJsonAsync(problem, ct);
    };
});

builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen(c =>
{
    c.SwaggerDoc("v1", new OpenApiInfo
    {
        Title = "Hệ thống Thư viện & Đặt mượn sách phân tán — Đề tài 20",
        Version = "v1",
        Description = "ASP.NET Core Minimal API (.NET 10) phục vụ tra cứu sách, đặt mượn bất đồng bộ qua RabbitMQ và Outbox, cập nhật vòng đời 5 trạng thái, xuất CSV, SSE thời gian thực và giám sát hệ thống."
    });

    c.AddSecurityDefinition("Bearer", new OpenApiSecurityScheme
    {
        Type = SecuritySchemeType.Http,
        Scheme = "bearer",
        BearerFormat = "HMAC-Token",
        In = ParameterLocation.Header,
        Name = "Authorization",
        Description = "Nhập Bearer Token nhận từ POST /auth/login (chỉ cần dán chuỗi token)."
    });

    c.AddSecurityRequirement(document => new OpenApiSecurityRequirement
    {
        [new OpenApiSecuritySchemeReference("Bearer", document)] = []
    });
});

builder.Services.AddHealthChecks()
    .AddCheck<DatabaseHealthCheck>("database")
    .AddCheck<RabbitMqHealthCheck>("rabbitmq");

var corsOptions = builder.Configuration.GetSection(CorsOptions.SectionName).Get<CorsOptions>() ?? new CorsOptions();
builder.Services.AddCors(options =>
{
    options.AddDefaultPolicy(policy =>
    {
        if (corsOptions.AllowedOrigins.Length == 0 ||
            corsOptions.AllowedOrigins.Contains("*", StringComparer.Ordinal))
        {
            policy.AllowAnyOrigin().AllowAnyHeader().AllowAnyMethod();
        }
        else
        {
            policy.WithOrigins(corsOptions.AllowedOrigins).AllowAnyHeader().AllowAnyMethod();
        }
    });
});

var app = builder.Build();

await InitializeDatabaseAsync(app);

app.UseMiddleware<ObservabilityAndSecurityMiddleware>();
app.UseMiddleware<CorrelationIdMiddleware>();
app.UseExceptionHandler();
app.UseCors();
app.UseResponseCompression();
app.UseRateLimiter();

app.UseSwagger();
app.UseSwaggerUI();

app.MapAuthEndpoints();
app.MapSystemEndpoints();
app.MapBookEndpoints();
app.MapUserEndpoints();
app.MapReservationEndpoints();

app.Run();

static string ResolveClientPartitionKey(HttpContext httpContext)
{
    var forwardedFor = httpContext.Request.Headers["X-Forwarded-For"].FirstOrDefault();
    if (!string.IsNullOrWhiteSpace(forwardedFor))
    {
        var firstHop = forwardedFor.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .FirstOrDefault();
        if (!string.IsNullOrWhiteSpace(firstHop) && IPAddress.TryParse(firstHop, out var parsedIp))
        {
            return parsedIp.ToString();
        }
    }

    return httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";
}

static async Task InitializeDatabaseAsync(WebApplication app)
{
    const int maxAttempts = 10;
    using var scope = app.Services.CreateScope();
    var db = scope.ServiceProvider.GetRequiredService<LibraryDbContext>();
    var logger = scope.ServiceProvider.GetRequiredService<ILogger<Program>>();

    Exception? lastException = null;
    for (var attempt = 1; attempt <= maxAttempts; attempt++)
    {
        try
        {
            await LibraryDbContext.SeedDataAsync(db, logger);
            logger.LogInformation("Library.API database connected, schema verified, and seed data initialized.");
            return;
        }
        catch (Exception ex)
        {
            lastException = ex;
            logger.LogWarning(
                ex,
                "Waiting for database to become ready (Attempt {Attempt}/{MaxAttempts}): {Message}",
                attempt, maxAttempts, ex.Message);

            if (attempt < maxAttempts)
            {
                await Task.Delay(TimeSpan.FromSeconds(2));
            }
        }
    }

    logger.LogCritical(
        lastException,
        "Database initialization failed after {MaxAttempts} attempts. API starting in degraded mode (/health will return 503 until database recovers).",
        maxAttempts);
}

public partial class Program;
