using Library.API.Middleware;

namespace Library.API.Contracts;

public static class ApiResponses
{
    public static string GetCorrelationId(HttpContext context) =>
        context.Items[CorrelationIdMiddleware.ItemKey]?.ToString() ?? Guid.NewGuid().ToString("N");

    public static IResult Problem(
        HttpContext context,
        int statusCode,
        string title,
        string message)
    {
        var correlationId = GetCorrelationId(context);
        return Results.Problem(
            title: title,
            detail: message,
            statusCode: statusCode,
            instance: context.Request.Path,
            extensions: new Dictionary<string, object?>
            {
                ["message"] = message,
                ["correlationId"] = correlationId
            });
    }
}

public record RenewReservationResponse(
    Guid Id,
    string Status,
    DateTime? DueAtUtc,
    int RenewalCount,
    int MaxRenewals,
    string Message);

public record OverdueReservationItem(
    Guid Id,
    Guid BookId,
    string BookTitle,
    Guid UserId,
    string UserName,
    string Status,
    DateTime DueAtUtc,
    int RenewalCount,
    double HoursOverdue);

public record ExpiringHoldItem(
    Guid Id,
    Guid BookId,
    string BookTitle,
    Guid UserId,
    string UserName,
    string Status,
    DateTime HoldExpiresAtUtc,
    double HoursRemaining);

public record OverdueSummaryResponse(
    DateTime GeneratedAtUtc,
    int OverdueCount,
    int ExpiringSoonCount,
    IReadOnlyList<OverdueReservationItem> OverdueReservations,
    IReadOnlyList<ExpiringHoldItem> ExpiringSoonHolds);
