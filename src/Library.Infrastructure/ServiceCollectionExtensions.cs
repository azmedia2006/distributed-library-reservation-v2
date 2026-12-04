using Library.Infrastructure.Options;
using Library.Infrastructure.Persistence;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Library.Infrastructure;

public static class ServiceCollectionExtensions
{
    public static IServiceCollection AddLibraryDatabase(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        services.AddOptions<DatabaseOptions>()
            .Bind(configuration.GetSection(DatabaseOptions.SectionName))
            .ValidateDataAnnotations()
            .ValidateOnStart();

        services.AddSingleton<SqlitePragmaInterceptor>();

        // Resolve DatabaseOptions & connection string lazily from DI so host/test configuration overrides
        // (e.g., WebApplicationFactory.ConfigureAppConfiguration) always take effect cleanly.
        services.AddDbContext<LibraryDbContext>((sp, options) =>
        {
            var cfg = sp.GetRequiredService<IConfiguration>();
            var dbOptions = sp.GetRequiredService<IOptions<DatabaseOptions>>().Value;

            var connectionString = cfg.GetConnectionString("LibraryDb");
            if (string.IsNullOrWhiteSpace(connectionString))
            {
                throw new InvalidOperationException(
                    "Missing required configuration 'ConnectionStrings:LibraryDb'. Configure it via appsettings.json or environment variables.");
            }

            if (dbOptions.IsSqlite)
            {
                EnsureSqliteDirectoryExists(connectionString);
                options.UseSqlite(connectionString)
                       .AddInterceptors(sp.GetRequiredService<SqlitePragmaInterceptor>());
            }
            else if (dbOptions.IsPostgres)
            {
                options.UseNpgsql(connectionString);
            }
            else
            {
                throw new InvalidOperationException(
                    $"Unsupported Database:Provider '{dbOptions.Provider}'. Allowed values: '{DatabaseOptions.PostgresProvider}', '{DatabaseOptions.SqliteProvider}'.");
            }
        });

        return services;
    }

    public static IServiceCollection AddLibraryMessaging(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        services.AddOptions<RabbitMqOptions>()
            .Bind(configuration.GetSection(RabbitMqOptions.SectionName))
            .ValidateDataAnnotations()
            .ValidateOnStart();

        services.AddSingleton<IMessagePublisher, RabbitMqPublisher>();
        return services;
    }

    public static IServiceCollection AddLibraryCoreServices(this IServiceCollection services)
    {
        services.AddScoped<IReservationService, ReservationService>();
        services.AddScoped<IBookInventoryService, BookInventoryService>();
        return services;
    }

    private static void EnsureSqliteDirectoryExists(string connectionString)
    {
        var csb = new SqliteConnectionStringBuilder(connectionString);
        var dataSource = csb.DataSource;
        if (string.IsNullOrWhiteSpace(dataSource) ||
            string.Equals(dataSource, ":memory:", StringComparison.OrdinalIgnoreCase) ||
            csb.Mode == SqliteOpenMode.Memory)
        {
            return;
        }

        var fullPath = Path.GetFullPath(dataSource);
        var directory = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
        }
    }
}
