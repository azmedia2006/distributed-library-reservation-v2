namespace Library.Domain;

public class ReservationRequestedMessage
{
    public Guid ReservationId { get; set; }
    public Guid BookId { get; set; }
    public Guid UserId { get; set; }
    public DateTime RequestedAt { get; set; }
    public string? CorrelationId { get; set; }
}
