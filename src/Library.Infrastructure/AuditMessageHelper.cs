using System.Text;

namespace Library.Infrastructure;

public static class AuditMessageHelper
{
    public const int DefaultMaxAuditMessageLength = 580;
    public const int MaxCorrelationIdLength = 64;
    public const int MaxIdempotencyKeyLength = 64;

    public static string ClampMessage(string? message, int maxLength = DefaultMaxAuditMessageLength)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            return string.Empty;
        }

        var trimmed = message.Trim();
        if (trimmed.Length <= maxLength)
        {
            return trimmed;
        }

        return maxLength > 3
            ? string.Concat(trimmed.AsSpan(0, maxLength - 3), "...")
            : trimmed[..maxLength];
    }

    public static string SanitizeCorrelationId(string? raw, int maxLength = MaxCorrelationIdLength)
    {
        var sanitized = SanitizeToken(raw, maxLength);
        return sanitized ?? Guid.NewGuid().ToString("N");
    }

    public static string? SanitizeIdempotencyKey(string? raw, int maxLength = MaxIdempotencyKeyLength) =>
        SanitizeToken(raw, maxLength);

    private static string? SanitizeToken(string? raw, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        var sb = new StringBuilder(Math.Min(raw.Length, maxLength));
        foreach (var ch in raw.Trim())
        {
            if (IsAllowedTokenChar(ch))
            {
                sb.Append(ch);
                if (sb.Length >= maxLength)
                {
                    break;
                }
            }
        }

        return sb.Length > 0 ? sb.ToString() : null;
    }

    private static bool IsAllowedTokenChar(char ch) =>
        (ch >= 'a' && ch <= 'z') ||
        (ch >= 'A' && ch <= 'Z') ||
        (ch >= '0' && ch <= '9') ||
        ch is '.' or '_' or ':' or '-';
}
