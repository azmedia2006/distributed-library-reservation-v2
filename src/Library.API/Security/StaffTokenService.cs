using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Library.API.Configuration;
using Microsoft.Extensions.Options;

namespace Library.API.Security;

public readonly record struct StaffAuthResult(bool IsValid, string? Username, string? Role);

public sealed class StaffTokenService(IOptions<StaffAuthOptions> options)
{
    private readonly StaffAuthOptions _options = options.Value;
    private readonly byte[] _signingKeyBytes = Encoding.UTF8.GetBytes(options.Value.SigningKey);

    public string ConfiguredUsername => _options.Username;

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
        var now = DateTimeOffset.UtcNow;
        var expUnix = now.AddHours(_options.TokenLifetimeHours).ToUnixTimeSeconds();
        var payload = JsonSerializer.Serialize(new
        {
            sub = username,
            role = "Librarian",
            iat = now.ToUnixTimeSeconds(),
            exp = expUnix
        });

        var payloadPart = Base64UrlEncode(Encoding.UTF8.GetBytes(payload));
        var signatureBytes = HMACSHA256.HashData(_signingKeyBytes, Encoding.UTF8.GetBytes(payloadPart));
        var signaturePart = Base64UrlEncode(signatureBytes);
        return $"{payloadPart}.{signaturePart}";
    }

    public StaffAuthResult ValidateRequest(HttpContext context)
    {
        var authHeader = context.Request.Headers.Authorization.FirstOrDefault();
        if (string.IsNullOrWhiteSpace(authHeader) ||
            !authHeader.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
        {
            return new StaffAuthResult(false, null, null);
        }

        var token = authHeader["Bearer ".Length..].Trim();
        var parts = token.Split('.');
        if (parts.Length != 2 || string.IsNullOrWhiteSpace(parts[0]) || string.IsNullOrWhiteSpace(parts[1]))
        {
            return new StaffAuthResult(false, null, null);
        }

        var expectedSig = Base64UrlEncode(HMACSHA256.HashData(_signingKeyBytes, Encoding.UTF8.GetBytes(parts[0])));
        if (!CryptographicOperations.FixedTimeEquals(
                Encoding.UTF8.GetBytes(parts[1]),
                Encoding.UTF8.GetBytes(expectedSig)))
        {
            return new StaffAuthResult(false, null, null);
        }

        try
        {
            var payloadBytes = Base64UrlDecode(parts[0]);
            using var doc = JsonDocument.Parse(payloadBytes);
            var root = doc.RootElement;

            if (!root.TryGetProperty("exp", out var expProp) ||
                DateTimeOffset.UtcNow.ToUnixTimeSeconds() > expProp.GetInt64())
            {
                return new StaffAuthResult(false, null, null);
            }

            var sub = root.TryGetProperty("sub", out var subProp) ? subProp.GetString() : null;
            var role = root.TryGetProperty("role", out var roleProp) ? roleProp.GetString() : "Librarian";

            return string.IsNullOrWhiteSpace(sub)
                ? new StaffAuthResult(false, null, null)
                : new StaffAuthResult(true, sub, role);
        }
        catch
        {
            return new StaffAuthResult(false, null, null);
        }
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
        if (padding == 2) base64 += "==";
        else if (padding == 3) base64 += "=";
        else if (padding == 1) throw new FormatException("Invalid Base64Url token payload.");
        return Convert.FromBase64String(base64);
    }
}
