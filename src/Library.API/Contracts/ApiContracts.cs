using Library.Domain;

namespace Library.API.Contracts;

public record StaffLoginRequest(string Username, string Password);
public record CreateReservationRequest(Guid BookId, Guid UserId);
public record UpdateReservationStatusRequest(ReservationStatus NewStatus);
public record CancelReservationRequest(string? Reason);
public record RenewReservationRequest(int? ExtraDays);
public record CreateBookRequest(string Title, string? Author, string? ISBN, string? Description, int TotalCopies);
public record UpdateBookRequest(string? Title, string? Author, string? ISBN, string? Description, int? TotalCopies);
public record CreateUserRequest(string FullName, string? Email, string? PhoneNumber);
public record ReplayDeadLetterRequest(int? MaxCount);
