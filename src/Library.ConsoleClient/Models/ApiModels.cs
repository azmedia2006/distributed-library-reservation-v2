using System.Text.Json.Serialization;

namespace Library.ConsoleClient.Models;

public sealed record BookDto(
    Guid Id,
    string Title,
    string Author,
    string? ISBN,
    int TotalCopies,
    int AvailableCopies,
    string? Description);

public sealed record BookDetailDto(
    Guid Id,
    string Title,
    string Author,
    string? ISBN,
    int TotalCopies,
    int AvailableCopies,
    string? Description,
    int PendingCount,
    int ReservedCount,
    int BorrowedCount);

public sealed record UserDto(
    Guid Id,
    string FullName,
    string? Email,
    string? PhoneNumber);

public sealed record AcceptedReservationDto(
    Guid Id,
    string Status,
    string? CorrelationId,
    string? IdempotencyKey,
    bool? IdempotencyReplayed,
    bool? Queued,
    string? Message);

public sealed record AuditEntryDto(
    Guid Id,
    Guid? ReservationId,
    string? CorrelationId,
    string ServiceName,
    string EventType,
    string Message,
    DateTime CreatedAt);

public sealed record ReservationDetailDto(
    Guid Id,
    Guid BookId,
    string? BookTitle,
    Guid UserId,
    string? UserName,
    string Status,
    string? ReasonMessage,
    string? CorrelationId,
    string? IdempotencyKey,
    DateTime CreatedAt,
    DateTime? ProcessedAt,
    DateTime? BorrowedAt,
    DateTime? ReturnedAt,
    DateTime? HoldExpiresAtUtc,
    DateTime? DueAtUtc,
    bool IsOverdue,
    List<AuditEntryDto>? AuditTrail);

public sealed record StaffLoginResponse(
    string Token,
    string Username,
    string? DisplayName,
    string? Role);

public sealed record HealthResponseDto(
    string? Status,
    string? Database,
    [property: JsonPropertyName("rabbitmq")] string? RabbitMqLower,
    [property: JsonPropertyName("rabbitMq")] string? RabbitMqCamel,
    string? DatabaseProvider,
    DateTime? TimestampUtc,
    DateTime? Timestamp)
{
    public string RabbitMqStatus => RabbitMqLower ?? RabbitMqCamel ?? "Unknown";
    public DateTime? ResolvedTimestamp => TimestampUtc ?? Timestamp;
}

public sealed record StatsResponseDto(
    int TotalBooks,
    int TotalCopies,
    int AvailableCopies,
    int BorrowedCopies,
    int TotalUsers,
    int TotalReservations,
    int PendingReservations,
    int ReservedReservations,
    int BorrowedReservations,
    int ReturnedReservations,
    int RejectedReservations,
    int OutboxPending,
    int OutboxFailed,
    int OverdueLoans,
    double ApprovalRatePercent,
    double InventoryUtilizationPercent);

public sealed record OutboxMetricsDto(
    int Pending,
    int Failed,
    int ProcessedLast24h);

public sealed record QueueMetricsResponseDto(
    bool Connected,
    string? ExchangeName,
    string? MainQueueName,
    uint MainQueueMessages,
    uint MainQueueConsumers,
    string? DeadLetterQueueName,
    uint DeadLetterMessages,
    int MaxRetryCount,
    OutboxMetricsDto? Outbox);

public sealed record MetricsSummaryResponseDto(
    double UptimeSeconds,
    long TotalRequests,
    long ErrorRequests,
    double AverageLatencyMs,
    double P95LatencyMs,
    int ActiveSseConnections,
    long ReservationsCreated,
    long IdempotencyReplays,
    long RabbitmqPublishSucceeded,
    long RabbitmqPublishFailed,
    int OutboxPending,
    int OutboxFailed,
    DateTime? TimestampUtc);

public sealed record ReplayDlqResponseDto(
    int ReplayedCount,
    uint RemainingDeadLetterMessages,
    string? DeadLetterQueue,
    string? CorrelationId,
    string? Message);
