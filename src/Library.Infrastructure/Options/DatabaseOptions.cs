using System.ComponentModel.DataAnnotations;

namespace Library.Infrastructure.Options;

public sealed class DatabaseOptions : IValidatableObject
{
    public const string SectionName = "Database";
    public const string PostgresProvider = "Postgres";
    public const string SqliteProvider = "Sqlite";

    [Required]
    public string Provider { get; set; } = PostgresProvider;

    public bool IsSqlite => string.Equals(Provider.Trim(), SqliteProvider, StringComparison.OrdinalIgnoreCase);
    public bool IsPostgres => string.Equals(Provider.Trim(), PostgresProvider, StringComparison.OrdinalIgnoreCase);

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (!IsPostgres && !IsSqlite)
        {
            yield return new ValidationResult(
                $"Database:Provider '{Provider}' is not supported. Allowed values: '{PostgresProvider}', '{SqliteProvider}'.",
                [nameof(Provider)]);
        }
    }
}
