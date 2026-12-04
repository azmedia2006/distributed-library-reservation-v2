namespace Library.Domain;

public class AuditLog
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid? ReservationId { get; set; }
    public string CorrelationId { get; set; } = string.Empty;
    public string ServiceName { get; set; } = string.Empty;
    public string EventType { get; set; } = string.Empty;
    public string Message { get; set; } = string.Empty;
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}
