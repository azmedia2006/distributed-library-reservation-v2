using System.ComponentModel.DataAnnotations;

namespace Library.API.Configuration;

public sealed class RateLimitingOptions
{
    public const string SectionName = "RateLimiting";

    [Range(1, 10000)]
    public int AuthPermitLimit { get; set; } = 15;

    [Range(1, 3600)]
    public int AuthWindowSeconds { get; set; } = 60;

    [Range(1, 100000)]
    public int ReservationsPermitLimit { get; set; } = 120;

    [Range(1, 3600)]
    public int ReservationsWindowSeconds { get; set; } = 60;
}
