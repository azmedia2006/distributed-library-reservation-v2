using Library.Domain;

namespace Library.API.Contracts;

public record StaffLoginRequest(string Username, string Password);
public record ReaderRegisterRequest(string FullName, string Email, string? PhoneNumber, string Password);
public record ReaderLoginRequest(string Email, string Password);
public record ReaderProfileDto(Guid Id, string FullName, string Email, string PhoneNumber);
public record ReaderAuthResponse(string Token, string TokenType, DateTime ExpiresAtUtc, string Role, ReaderProfileDto User);
public record CreateReservationRequest(Guid BookId, Guid UserId);
public record UpdateReservationStatusRequest(ReservationStatus NewStatus);
public record CancelReservationRequest(string? Reason);
public record RenewReservationRequest(int? ExtraDays);
public record CreateBookRequest(string Title, string? Author, string? ISBN, string? Description, int TotalCopies);
public record UpdateBookRequest(string? Title, string? Author, string? ISBN, string? Description, int? TotalCopies);
public record CreateUserRequest(string FullName, string? Email, string? PhoneNumber, string? Password = null);
public record ReplayDeadLetterRequest(int? MaxCount);
