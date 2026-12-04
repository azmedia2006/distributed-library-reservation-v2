using System.ComponentModel.DataAnnotations;

namespace Library.Infrastructure.Options;

public sealed class WorkerOptions
{
    public const string SectionName = "Worker";

    [Range(1, 300)]
    public int StalePendingThresholdSeconds { get; set; } = 15;

    [Range(1, 300)]
    public int RecoveryPollIntervalSeconds { get; set; } = 5;

    [Range(1, 60)]
    public int FallbackPollIntervalSeconds { get; set; } = 3;

    [Range(1, 60)]
    public int RabbitMqReconnectIntervalSeconds { get; set; } = 5;

    [Range(1, 100)]
    public int RecoveryBatchSize { get; set; } = 20;

    [Range(1, 720)]
    public int HoldExpiryHours { get; set; } = 48;

    [Range(1, 365)]
    public int LoanDurationDays { get; set; } = 14;

    [Range(1, 20)]
    public int OutboxMaxRetries { get; set; } = 5;

    [Range(5, 3600)]
    public int HoldExpirySweepIntervalSeconds { get; set; } = 30;
}
