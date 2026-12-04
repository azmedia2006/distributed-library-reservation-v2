using Library.Infrastructure;
using Library.Infrastructure.Options;
using Library.Worker;

var builder = Host.CreateApplicationBuilder(args);

builder.Services.AddOptions<WorkerOptions>()
    .Bind(builder.Configuration.GetSection(WorkerOptions.SectionName))
    .ValidateDataAnnotations()
    .ValidateOnStart();

builder.Services.AddLibraryDatabase(builder.Configuration);
builder.Services.AddLibraryMessaging(builder.Configuration);
builder.Services.AddLibraryCoreServices();
builder.Services.AddHostedService<Worker>();

var host = builder.Build();

await InitializeWorkerDatabaseAsync(host);

host.Run();

static async Task InitializeWorkerDatabaseAsync(IHost host)
{
    const int maxAttempts = 10;
    using var scope = host.Services.CreateScope();
    var db = scope.ServiceProvider.GetRequiredService<LibraryDbContext>();
    var logger = scope.ServiceProvider.GetRequiredService<ILogger<Program>>();

    Exception? lastException = null;
    for (var attempt = 1; attempt <= maxAttempts; attempt++)
    {
        try
        {
            await LibraryDbContext.SeedDataAsync(db, logger);
            logger.LogInformation("Library.Worker verified database connection and schema.");
            return;
        }
        catch (Exception ex)
        {
            lastException = ex;
            logger.LogWarning(
                ex,
                "Worker waiting for database (Attempt {Attempt}/{MaxAttempts}): {Message}",
                attempt, maxAttempts, ex.Message);

            if (attempt < maxAttempts)
            {
                await Task.Delay(TimeSpan.FromSeconds(2));
            }
        }
    }

    logger.LogCritical(
        lastException,
        "Worker could not initialize database after {MaxAttempts} attempts; continuing so background recovery can retry when database recovers.",
        maxAttempts);
}
