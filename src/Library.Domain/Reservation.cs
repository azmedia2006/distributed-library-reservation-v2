namespace Library.Domain;

public class Reservation
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid BookId { get; set; }
    public Book? Book { get; set; }
    public Guid UserId { get; set; }
    public User? User { get; set; }
    public ReservationStatus Status { get; set; } = ReservationStatus.Pending;
    public string? ReasonMessage { get; set; }
    public string? CorrelationId { get; set; }
    public string? IdempotencyKey { get; set; }
    public bool PublishedToQueue { get; set; }
    public int RenewalCount { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime? ProcessedAt { get; set; }
    public DateTime? HoldExpiresAtUtc { get; set; }
    public DateTime? BorrowedAt { get; set; }
    public DateTime? DueAtUtc { get; set; }
    public DateTime? ReturnedAt { get; set; }
}
