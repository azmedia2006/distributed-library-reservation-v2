using System.ComponentModel.DataAnnotations;

namespace Library.API.Configuration;

public sealed class StaffAuthOptions
{
    public const string SectionName = "StaffAuth";

    [Required]
    public string Username { get; set; } = string.Empty;

    [Required]
    public string Password { get; set; } = string.Empty;

    [Required]
    [MinLength(16)]
    public string SigningKey { get; set; } = string.Empty;

    [Range(1, 168)]
    public int TokenLifetimeHours { get; set; } = 12;
}
