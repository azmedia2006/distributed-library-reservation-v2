using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Library.API.Configuration;
using Microsoft.Extensions.Options;

namespace Library.API.Security;

public readonly record struct StaffAuthResult(bool IsValid, string? Username, string? Role);

public readonly record struct ReaderAuthResult(
    bool IsValid,
    Guid UserId,
    string Email,
    string FullName,
    string? ErrorMessage);

public sealed class StaffTokenService(IOptions<StaffAuthOptions> options, TimeProvider? timeProvider = null)
{
    public const string LibrarianRole = "Librarian";
    public const string ReaderRole = "Reader";

    private readonly StaffAuthOptions _options = options.Value;
    private readonly byte[] _signingKeyBytes = Encoding.UTF8.GetBytes(options.Value.SigningKey);
    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;
    private readonly ConcurrentDictionary<string, DateTimeOffset> _revokedTokens = new(StringComparer.Ordinal);

    public string ConfiguredUsername => _options.Username;

    public int RevokedTokenCount => _revokedTokens.Count;

    public bool ValidateCredentials(string? username, string? password)
    {
        if (string.IsNullOrWhiteSpace(username) || string.IsNullOrEmpty(password))
        {
            return false;
        }

        var usernameMatches = string.Equals(
            username.Trim(),
            _options.Username,
            StringComparison.OrdinalIgnoreCase);

        var expectedPassHash = SHA256.HashData(Encoding.UTF8.GetBytes(_options.Password));
        var providedPassHash = SHA256.HashData(Encoding.UTF8.GetBytes(password));
        var passwordMatches = CryptographicOperations.FixedTimeEquals(expectedPassHash, providedPassHash);

        return usernameMatches && passwordMatches;
    }

    public string IssueToken(string username)
    {
        PruneExpiredRevocations();

        var now = _timeProvider.GetUtcNow();
        var expUnix = now.AddHours(_options.TokenLifetimeHours).ToUnixTimeSeconds();
        var payload = JsonSerializer.Serialize(new
        {
            jti = Guid.NewGuid().ToString("N"),
            sub = username,
            role = LibrarianRole,
            iat = now.ToUnixTimeSeconds(),
            exp = expUnix
        });

        var payloadPart = Base64UrlEncode(Encoding.UTF8.GetBytes(payload));
        var signatureBytes = HMACSHA256.HashData(_signingKeyBytes, Encoding.UTF8.GetBytes(payloadPart));
        var signaturePart = Base64UrlEncode(signatureBytes);
        return $"{payloadPart}.{signaturePart}";
    }

    public string IssueReaderToken(Guid userId, string email, string fullName) =>
        IssueReaderToken(userId, email, fullName, out _);

    public string IssueReaderToken(Guid userId, string email, string fullName, out DateTime expiresAtUtc)
    {
        PruneExpiredRevocations();

        var now = _timeProvider.GetUtcNow();
        var expUnix = now.AddHours(_options.TokenLifetimeHours).ToUnixTimeSeconds();
        expiresAtUtc = DateTimeOffset.FromUnixTimeSeconds(expUnix).UtcDateTime;

        var payload = JsonSerializer.Serialize(new
        {
            jti = Guid.NewGuid().ToString("N"),
            uid = userId.ToString("D"),
            sub = email,
            name = fullName,
            role = ReaderRole,
            iat = now.ToUnixTimeSeconds(),
            exp = expUnix
        });

        var payloadPart = Base64UrlEncode(Encoding.UTF8.GetBytes(payload));
        var signatureBytes = HMACSHA256.HashData(_signingKeyBytes, Encoding.UTF8.GetBytes(payloadPart));
        var signaturePart = Base64UrlEncode(signatureBytes);
        return $"{payloadPart}.{signaturePart}";
    }

    public StaffAuthResult ValidateRequest(HttpContext context) =>
        ValidateToken(ExtractBearerToken(context.Request));

    public StaffAuthResult ValidateToken(string? token)
    {
        PruneExpiredRevocations();

        if (!TryParseActiveToken(token, out var parsed) ||
            !string.Equals(parsed.Role, LibrarianRole, StringComparison.Ordinal) ||
            _revokedTokens.ContainsKey(parsed.TokenId))
        {
            return new StaffAuthResult(false, null, null);
        }

        return new StaffAuthResult(true, parsed.Subject, parsed.Role);
    }

    public ReaderAuthResult ValidateReaderRequest(HttpRequest request) =>
        ValidateReaderToken(ExtractBearerToken(request));

    public ReaderAuthResult ValidateReaderToken(string? token)
    {
        PruneExpiredRevocations();

        if (string.IsNullOrWhiteSpace(token))
        {
            return new ReaderAuthResult(false, Guid.Empty, string.Empty, string.Empty, "Thiếu Bearer Token bạn đọc.");
        }

        if (!TryParseActiveToken(token, out var parsed))
        {
            return new ReaderAuthResult(false, Guid.Empty, string.Empty, string.Empty, "Phiên đăng nhập bạn đọc không hợp lệ hoặc đã hết hạn.");
        }

        if (_revokedTokens.ContainsKey(parsed.TokenId))
        {
            return new ReaderAuthResult(false, Guid.Empty, string.Empty, string.Empty, "Phiên đăng nhập bạn đọc đã bị thu hồi.");
        }

        if (!string.Equals(parsed.Role, ReaderRole, StringComparison.Ordinal) ||
            !parsed.UserId.HasValue ||
            parsed.UserId.Value == Guid.Empty)
        {
            return new ReaderAuthResult(false, Guid.Empty, string.Empty, string.Empty, "Token không thuộc quyền bạn đọc.");
        }

        return new ReaderAuthResult(true, parsed.UserId.Value, parsed.Subject, parsed.FullName ?? string.Empty, null);
    }

    public bool RevokeRequest(HttpContext context) =>
        RevokeRequest(context, out _);

    public bool RevokeRequest(HttpContext context, out DateTimeOffset revokedAtUtc) =>
        RevokeToken(ExtractBearerToken(context.Request), out revokedAtUtc);

    public bool RevokeToken(string? token) =>
        RevokeToken(token, out _);

    public bool RevokeToken(string? token, out DateTimeOffset revokedAtUtc)
    {
        PruneExpiredRevocations();

        if (!TryParseActiveToken(token, out var parsed) ||
            !string.Equals(parsed.Role, LibrarianRole, StringComparison.Ordinal) ||
            !_revokedTokens.TryAdd(parsed.TokenId, parsed.ExpiresAtUtc))
        {
            revokedAtUtc = default;
            return false;
        }

        revokedAtUtc = _timeProvider.GetUtcNow();
        return true;
    }

    public bool RevokeReaderRequest(HttpRequest request) =>
        RevokeReaderRequest(request, out _);

    public bool RevokeReaderRequest(HttpRequest request, out DateTimeOffset revokedAtUtc) =>
        RevokeReaderToken(ExtractBearerToken(request), out revokedAtUtc);

    public bool RevokeReaderToken(string? token) =>
        RevokeReaderToken(token, out _);

    public bool RevokeReaderToken(string? token, out DateTimeOffset revokedAtUtc)
    {
        PruneExpiredRevocations();

        if (!TryParseActiveToken(token, out var parsed) ||
            !string.Equals(parsed.Role, ReaderRole, StringComparison.Ordinal) ||
            !parsed.UserId.HasValue ||
            parsed.UserId.Value == Guid.Empty ||
            !_revokedTokens.TryAdd(parsed.TokenId, parsed.ExpiresAtUtc))
        {
            revokedAtUtc = default;
            return false;
        }

        revokedAtUtc = _timeProvider.GetUtcNow();
        return true;
    }

    public int PruneExpiredRevocations()
    {
        if (_revokedTokens.IsEmpty)
        {
            return 0;
        }

        var nowUnix = _timeProvider.GetUtcNow().ToUnixTimeSeconds();
        var removedCount = 0;

        foreach (var entry in _revokedTokens)
        {
            if (nowUnix >= entry.Value.ToUnixTimeSeconds() &&
                _revokedTokens.TryRemove(entry))
            {
                removedCount++;
            }
        }

        return removedCount;
    }

    private bool TryParseActiveToken(string? token, out ParsedToken parsed)
    {
        parsed = default;

        if (string.IsNullOrWhiteSpace(token))
        {
            return false;
        }

        var parts = token.Trim().Split('.');
        if (parts.Length != 2 || string.IsNullOrWhiteSpace(parts[0]) || string.IsNullOrWhiteSpace(parts[1]))
        {
            return false;
        }

        var expectedSig = Base64UrlEncode(HMACSHA256.HashData(_signingKeyBytes, Encoding.UTF8.GetBytes(parts[0])));
        if (!CryptographicOperations.FixedTimeEquals(
                Encoding.UTF8.GetBytes(parts[1]),
                Encoding.UTF8.GetBytes(expectedSig)))
        {
            return false;
        }

        try
        {
            var payloadBytes = Base64UrlDecode(parts[0]);
            using var doc = JsonDocument.Parse(payloadBytes);
            var root = doc.RootElement;

            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("exp", out var expProp) ||
                expProp.ValueKind != JsonValueKind.Number ||
                !expProp.TryGetInt64(out var expUnix) ||
                _timeProvider.GetUtcNow().ToUnixTimeSeconds() >= expUnix)
            {
                return false;
            }

            var jti = root.TryGetProperty("jti", out var jtiProp) && jtiProp.ValueKind == JsonValueKind.String
                ? jtiProp.GetString()
                : null;
            var sub = root.TryGetProperty("sub", out var subProp) && subProp.ValueKind == JsonValueKind.String
                ? subProp.GetString()
                : null;
            var role = root.TryGetProperty("role", out var roleProp) && roleProp.ValueKind == JsonValueKind.String
                ? roleProp.GetString()
                : null;

            if (string.IsNullOrWhiteSpace(jti) || string.IsNullOrWhiteSpace(sub) || string.IsNullOrWhiteSpace(role))
            {
                return false;
            }

            Guid? userId = null;
            if (root.TryGetProperty("uid", out var uidProp) &&
                uidProp.ValueKind == JsonValueKind.String &&
                Guid.TryParse(uidProp.GetString(), out var parsedUid))
            {
                userId = parsedUid;
            }

            var fullName = root.TryGetProperty("name", out var nameProp) && nameProp.ValueKind == JsonValueKind.String
                ? nameProp.GetString()
                : null;

            parsed = new ParsedToken(jti, sub, role, userId, fullName, DateTimeOffset.FromUnixTimeSeconds(expUnix));
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static string? ExtractBearerToken(HttpRequest request)
    {
        var authHeader = request.Headers.Authorization.FirstOrDefault();
        if (string.IsNullOrWhiteSpace(authHeader) ||
            !authHeader.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var token = authHeader["Bearer ".Length..].Trim();
        return string.IsNullOrWhiteSpace(token) ? null : token;
    }

    private static string Base64UrlEncode(byte[] bytes) =>
        Convert.ToBase64String(bytes)
            .TrimEnd('=')
            .Replace('+', '-')
            .Replace('/', '_');

    private static byte[] Base64UrlDecode(string input)
    {
        var base64 = input.Replace('-', '+').Replace('_', '/');
        var padding = base64.Length % 4;
        if (padding == 2)
        {
            base64 += "==";
        }
        else if (padding == 3)
        {
            base64 += "=";
        }
        else if (padding == 1)
        {
            throw new FormatException("Invalid Base64Url token payload.");
        }

        return Convert.FromBase64String(base64);
    }

    private readonly record struct ParsedToken(
        string TokenId,
        string Subject,
        string Role,
        Guid? UserId,
        string? FullName,
        DateTimeOffset ExpiresAtUtc);
}
