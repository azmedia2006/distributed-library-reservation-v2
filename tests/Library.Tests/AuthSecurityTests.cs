using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Library.API.Configuration;
using Library.API.Security;
using Library.Infrastructure;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace Library.Tests;

public sealed class StaffTokenServiceTests
{
    private const string SigningKey = "UnitTest-SigningKey-Min16Chars-2026!";

    private static StaffTokenService CreateService(TimeProvider timeProvider, int tokenLifetimeHours = 2)
    {
        var options = Options.Create(new StaffAuthOptions
        {
            Username = "thuthu",
            Password = "unit-test-password",
            SigningKey = SigningKey,
            TokenLifetimeHours = tokenLifetimeHours
        });

        return new StaffTokenService(options, timeProvider);
    }

    [Fact]
    public void IssueToken_AssignsUniqueJti_AndRevokingOneTokenLeavesSiblingTokenValid()
    {
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 6, 1, 8, 0, 0, TimeSpan.Zero));
        var service = CreateService(clock);

        var tokenA = service.IssueToken("thuthu");
        var tokenB = service.IssueToken("thuthu");

        Assert.NotEqual(tokenA, tokenB);
        var jtiA = ReadPayloadClaim(tokenA, "jti");
        var jtiB = ReadPayloadClaim(tokenB, "jti");
        Assert.False(string.IsNullOrWhiteSpace(jtiA));
        Assert.False(string.IsNullOrWhiteSpace(jtiB));
        Assert.NotEqual(jtiA, jtiB);

        Assert.True(service.ValidateToken(tokenA).IsValid);
        Assert.True(service.ValidateToken(tokenB).IsValid);

        Assert.True(service.RevokeToken(tokenA, out var revokedAtUtc));
        Assert.Equal(clock.GetUtcNow(), revokedAtUtc);
        Assert.Equal(1, service.RevokedTokenCount);

        var revokedResult = service.ValidateToken(tokenA);
        Assert.False(revokedResult.IsValid);
        Assert.Null(revokedResult.Username);

        var siblingResult = service.ValidateToken(tokenB);
        Assert.True(siblingResult.IsValid);
        Assert.Equal("thuthu", siblingResult.Username);
        Assert.Equal("Librarian", siblingResult.Role);

        // Re-revoking an already revoked token returns false and does not duplicate entries.
        Assert.False(service.RevokeToken(tokenA));
        Assert.Equal(1, service.RevokedTokenCount);
    }

    [Fact]
    public void RevokeToken_RejectsInvalidTamperedExpiredAndLegacyTokensWithoutJti()
    {
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 6, 1, 8, 0, 0, TimeSpan.Zero));
        var service = CreateService(clock, tokenLifetimeHours: 1);

        Assert.False(service.RevokeToken(null));
        Assert.False(service.RevokeToken(string.Empty));
        Assert.False(service.RevokeToken("not-a-valid-token"));

        var validToken = service.IssueToken("thuthu");
        var tamperedToken = validToken[..^1] + (validToken[^1] == 'A' ? 'B' : 'A');
        Assert.False(service.RevokeToken(tamperedToken));
        Assert.Equal(0, service.RevokedTokenCount);

        // Construct a signed token without a jti claim.
        var legacyPayload = JsonSerializer.Serialize(new
        {
            sub = "thuthu",
            role = "Librarian",
            iat = clock.GetUtcNow().ToUnixTimeSeconds(),
            exp = clock.GetUtcNow().AddHours(1).ToUnixTimeSeconds()
        });
        var payloadPart = Base64UrlEncode(Encoding.UTF8.GetBytes(legacyPayload));
        var sigPart = Base64UrlEncode(HMACSHA256.HashData(Encoding.UTF8.GetBytes(SigningKey), Encoding.UTF8.GetBytes(payloadPart)));
        var legacyToken = $"{payloadPart}.{sigPart}";

        Assert.False(service.ValidateToken(legacyToken).IsValid);
        Assert.False(service.RevokeToken(legacyToken));
        Assert.Equal(0, service.RevokedTokenCount);

        // Advance past expiration; expired token cannot be validated or revoked.
        clock.Advance(TimeSpan.FromHours(1));
        Assert.False(service.ValidateToken(validToken).IsValid);
        Assert.False(service.RevokeToken(validToken));
        Assert.Equal(0, service.RevokedTokenCount);
    }

    [Fact]
    public void PruneExpiredRevocations_AutomaticallyRemovesExpiredEntries_WhileRetainingUnexpiredOnes()
    {
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 6, 1, 8, 0, 0, TimeSpan.Zero));
        var service = CreateService(clock, tokenLifetimeHours: 1);

        // tokenA expires at 09:00 UTC.
        var tokenA = service.IssueToken("thuthu");
        Assert.True(service.RevokeToken(tokenA));
        Assert.Equal(1, service.RevokedTokenCount);

        // Advance 30 minutes to 08:30 UTC; tokenB expires at 09:30 UTC.
        clock.Advance(TimeSpan.FromMinutes(30));
        var tokenB = service.IssueToken("thuthu");
        Assert.True(service.RevokeToken(tokenB));
        Assert.Equal(2, service.RevokedTokenCount);

        // Advance 30 minutes to 09:00 UTC; tokenA is now expired, tokenB still has 30 minutes left.
        clock.Advance(TimeSpan.FromMinutes(30));

        // Automatic pruning runs during ValidateToken; tokenA entry is pruned while tokenB stays revoked.
        Assert.False(service.ValidateToken(tokenB).IsValid);
        Assert.Equal(1, service.RevokedTokenCount);
        Assert.False(service.ValidateToken(tokenA).IsValid);

        // Advance 30 minutes to 09:30 UTC; tokenB is now also expired.
        clock.Advance(TimeSpan.FromMinutes(30));

        // Automatic pruning runs during IssueToken and clears the remaining expired entry.
        var freshToken = service.IssueToken("thuthu");
        Assert.Equal(0, service.RevokedTokenCount);
        Assert.True(service.ValidateToken(freshToken).IsValid);
        Assert.Equal(0, service.PruneExpiredRevocations());
    }

    [Fact]
    public void RevokeRequest_ExtractsBearerTokenFromHttpContextAndRevokesImmediately()
    {
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 6, 1, 10, 15, 0, TimeSpan.Zero));
        var service = CreateService(clock);
        var token = service.IssueToken("thuthu");

        var httpContext = new DefaultHttpContext();
        httpContext.Request.Headers.Authorization = $"Bearer {token}";

        Assert.True(service.ValidateRequest(httpContext).IsValid);
        Assert.True(service.RevokeRequest(httpContext, out var revokedAtUtc));
        Assert.Equal(clock.GetUtcNow(), revokedAtUtc);

        Assert.False(service.ValidateRequest(httpContext).IsValid);
        Assert.False(service.RevokeRequest(httpContext));
    }

    [Fact]
    public void ReaderAndLibrarianTokens_AreStrictlyRoleIsolated_AndShareRevocationStore()
    {
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 6, 1, 10, 30, 0, TimeSpan.Zero));
        var service = CreateService(clock, tokenLifetimeHours: 4);

        var userId = Guid.NewGuid();
        var readerToken = service.IssueReaderToken(userId, "reader@library.edu.vn", "Bạn Đọc Kiểm Thử", out var expiresAtUtc);
        var librarianToken = service.IssueToken("thuthu");

        Assert.Equal(clock.GetUtcNow().AddHours(4).UtcDateTime, expiresAtUtc);
        Assert.Equal("Reader", ReadPayloadClaim(readerToken, "role"));
        Assert.Equal(userId.ToString("D"), ReadPayloadClaim(readerToken, "uid"));
        Assert.Equal("reader@library.edu.vn", ReadPayloadClaim(readerToken, "sub"));
        Assert.Equal("Bạn Đọc Kiểm Thử", ReadPayloadClaim(readerToken, "name"));
        Assert.False(string.IsNullOrWhiteSpace(ReadPayloadClaim(readerToken, "jti")));

        // Reader token passes reader validation and fails librarian validation/revocation.
        var readerAuth = service.ValidateReaderToken(readerToken);
        Assert.True(readerAuth.IsValid);
        Assert.Equal(userId, readerAuth.UserId);
        Assert.Equal("reader@library.edu.vn", readerAuth.Email);
        Assert.Equal("Bạn Đọc Kiểm Thử", readerAuth.FullName);
        Assert.Null(readerAuth.ErrorMessage);

        Assert.False(service.ValidateToken(readerToken).IsValid);
        Assert.False(service.RevokeToken(readerToken));

        // Librarian token passes librarian validation and fails reader validation/revocation.
        Assert.True(service.ValidateToken(librarianToken).IsValid);
        Assert.False(service.ValidateReaderToken(librarianToken).IsValid);
        Assert.False(service.RevokeReaderToken(librarianToken));

        // Revoking Reader token via HttpRequest invalidates only the Reader token.
        var readerContext = new DefaultHttpContext();
        readerContext.Request.Headers.Authorization = $"Bearer {readerToken}";
        Assert.True(service.ValidateReaderRequest(readerContext.Request).IsValid);
        Assert.True(service.RevokeReaderRequest(readerContext.Request, out var revokedAtUtc));
        Assert.Equal(clock.GetUtcNow(), revokedAtUtc);

        Assert.False(service.ValidateReaderRequest(readerContext.Request).IsValid);
        Assert.False(service.RevokeReaderRequest(readerContext.Request));
        Assert.True(service.ValidateToken(librarianToken).IsValid);
    }

    [Fact]
    public void PasswordHasherHelper_HashesWithPbkdf2Sha256Format_AndVerifiesCorrectly()
    {
        var hashA = PasswordHasherHelper.HashPassword("Secret#123");
        var hashB = PasswordHasherHelper.HashPassword("Secret#123");

        Assert.NotEqual(hashA, hashB);

        var parts = hashA.Split('$');
        Assert.Equal(4, parts.Length);
        Assert.Equal("pbkdf2-sha256", parts[0]);
        Assert.Equal("100000", parts[1]);
        Assert.Equal(16, Convert.FromBase64String(parts[2]).Length);
        Assert.Equal(32, Convert.FromBase64String(parts[3]).Length);

        Assert.True(PasswordHasherHelper.VerifyPassword("Secret#123", hashA));
        Assert.True(PasswordHasherHelper.VerifyPassword("Secret#123", hashB));
        Assert.False(PasswordHasherHelper.VerifyPassword("Wrong#123", hashA));
        Assert.False(PasswordHasherHelper.VerifyPassword("", hashA));
        Assert.False(PasswordHasherHelper.VerifyPassword("Secret#123", ""));
        Assert.False(PasswordHasherHelper.VerifyPassword("Secret#123", "invalid-hash"));
        Assert.False(PasswordHasherHelper.VerifyPassword("Secret#123", $"md5$100000${parts[2]}${parts[3]}"));
    }

    private static string? ReadPayloadClaim(string token, string propertyName)
    {
        var payloadPart = token.Split('.')[0];
        var base64 = payloadPart.Replace('-', '+').Replace('_', '/');
        var padding = base64.Length % 4;
        if (padding == 2)
        {
            base64 += "==";
        }
        else if (padding == 3)
        {
            base64 += "=";
        }

        using var doc = JsonDocument.Parse(Convert.FromBase64String(base64));
        return doc.RootElement.TryGetProperty(propertyName, out var prop) ? prop.GetString() : null;
    }

    private static string Base64UrlEncode(byte[] bytes) =>
        Convert.ToBase64String(bytes)
            .TrimEnd('=')
            .Replace('+', '-')
            .Replace('/', '_');

    private sealed class ManualTimeProvider(DateTimeOffset startUtc) : TimeProvider
    {
        private DateTimeOffset _utcNow = startUtc;

        public override DateTimeOffset GetUtcNow() => _utcNow;

        public void Advance(TimeSpan delta) => _utcNow = _utcNow.Add(delta);
    }
}

public sealed class AuthSecurityTests : IDisposable
{
    private readonly string _dbPath;
    private readonly FakeMessagePublisher _fakePublisher = new();
    private readonly WebApplicationFactory<Program> _factory;
    private readonly HttpClient _client;

    public AuthSecurityTests()
    {
        _dbPath = Path.Combine(Path.GetTempPath(), $"library-auth-sec-{Guid.NewGuid():N}.db");

        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Testing");
            builder.UseSetting("Database:Provider", "Sqlite");
            builder.UseSetting("ConnectionStrings:LibraryDb", $"Data Source={_dbPath}");
            builder.UseSetting("StaffAuth:Username", "thuthu");
            builder.UseSetting("StaffAuth:Password", "test-secret-123");
            builder.UseSetting("StaffAuth:SigningKey", "AuthSecurityTest-SigningKey-Min16Chars-2026!");
            builder.UseSetting("StaffAuth:TokenLifetimeHours", "12");

            builder.ConfigureServices(services =>
            {
                services.RemoveAll<IMessagePublisher>();
                services.AddSingleton<IMessagePublisher>(_fakePublisher);
            });
        });

        _client = _factory.CreateClient();
    }

    private async Task<string> LoginAsLibrarianAsync()
    {
        var loginRes = await _client.PostAsJsonAsync("/auth/login", new
        {
            username = "thuthu",
            password = "test-secret-123"
        });
        loginRes.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await loginRes.Content.ReadAsStringAsync());
        return doc.RootElement.GetProperty("token").GetString()!;
    }

    [Fact]
    public async Task Login_Me_Logout_RevokesTokenImmediately_BlocksProtectedEndpoints_AndLogsAudit()
    {
        var token = await LoginAsLibrarianAsync();

        using var authClient = _factory.CreateClient();
        authClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        // 1. Token is valid on GET /auth/me before logout.
        var meBefore = await authClient.GetAsync("/auth/me");
        Assert.Equal(HttpStatusCode.OK, meBefore.StatusCode);
        using (var meDoc = JsonDocument.Parse(await meBefore.Content.ReadAsStringAsync()))
        {
            Assert.True(meDoc.RootElement.GetProperty("authenticated").GetBoolean());
            Assert.Equal("thuthu", meDoc.RootElement.GetProperty("username").GetString());
        }

        // 2. POST /auth/logout returns 200 OK with expected JSON contract.
        var beforeLogoutUtc = DateTime.UtcNow.AddSeconds(-2);
        var logoutRes = await authClient.PostAsync("/auth/logout", null);
        var afterLogoutUtc = DateTime.UtcNow.AddSeconds(2);

        Assert.Equal(HttpStatusCode.OK, logoutRes.StatusCode);
        using (var logoutDoc = JsonDocument.Parse(await logoutRes.Content.ReadAsStringAsync()))
        {
            Assert.Equal(
                "Đã đăng xuất và thu hồi phiên làm việc thành công.",
                logoutDoc.RootElement.GetProperty("message").GetString());
            Assert.Equal("thuthu", logoutDoc.RootElement.GetProperty("username").GetString());

            var revokedAtUtc = logoutDoc.RootElement.GetProperty("revokedAtUtc").GetDateTime().ToUniversalTime();
            Assert.InRange(revokedAtUtc, beforeLogoutUtc, afterLogoutUtc);
        }

        // 3. Revoked token is immediately rejected on GET /auth/me.
        var meAfter = await authClient.GetAsync("/auth/me");
        Assert.Equal(HttpStatusCode.Unauthorized, meAfter.StatusCode);

        // 4. Revoked token is immediately rejected on protected librarian endpoints.
        var reservationsRes = await authClient.GetAsync("/reservations");
        Assert.Equal(HttpStatusCode.Unauthorized, reservationsRes.StatusCode);

        var auditResWithRevoked = await authClient.GetAsync("/audit-logs");
        Assert.Equal(HttpStatusCode.Unauthorized, auditResWithRevoked.StatusCode);

        var createBookWithRevoked = await authClient.PostAsJsonAsync("/books", new
        {
            title = "Blocked After Logout",
            author = "Tester",
            isbn = "978-0000000001",
            description = "Should fail with 401",
            totalCopies = 1
        });
        Assert.Equal(HttpStatusCode.Unauthorized, createBookWithRevoked.StatusCode);

        // 5. Re-logging in works and confirms AuditLog entry was persisted for the logout event.
        var freshToken = await LoginAsLibrarianAsync();
        using var freshClient = _factory.CreateClient();
        freshClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", freshToken);

        var auditLogsRes = await freshClient.GetAsync("/audit-logs?limit=20");
        Assert.Equal(HttpStatusCode.OK, auditLogsRes.StatusCode);

        using var auditDoc = JsonDocument.Parse(await auditLogsRes.Content.ReadAsStringAsync());
        Assert.Contains(auditDoc.RootElement.EnumerateArray(), entry =>
            string.Equals(entry.GetProperty("serviceName").GetString(), "Library.API", StringComparison.Ordinal) &&
            (entry.GetProperty("message").GetString()?.Contains("đăng xuất", StringComparison.OrdinalIgnoreCase) ?? false) &&
            (entry.GetProperty("message").GetString()?.Contains("thuthu", StringComparison.OrdinalIgnoreCase) ?? false));
    }

    [Fact]
    public async Task Logout_WithMissingInvalidOrAlreadyRevokedToken_Returns401()
    {
        // Missing token -> 401
        var missingRes = await _client.PostAsync("/auth/logout", null);
        Assert.Equal(HttpStatusCode.Unauthorized, missingRes.StatusCode);

        // Malformed / invalid token -> 401
        using var badClient = _factory.CreateClient();
        badClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "invalid.token");
        var invalidRes = await badClient.PostAsync("/auth/logout", null);
        Assert.Equal(HttpStatusCode.Unauthorized, invalidRes.StatusCode);

        // Valid login -> first logout succeeds -> second logout with same token returns 401
        var token = await LoginAsLibrarianAsync();
        using var authClient = _factory.CreateClient();
        authClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        var firstLogout = await authClient.PostAsync("/auth/logout", null);
        Assert.Equal(HttpStatusCode.OK, firstLogout.StatusCode);

        var secondLogout = await authClient.PostAsync("/auth/logout", null);
        Assert.Equal(HttpStatusCode.Unauthorized, secondLogout.StatusCode);
    }

    [Fact]
    public async Task Logout_RevokesOnlyCurrentToken_LeavingOtherActiveLibrarianSessionsValid()
    {
        var token1 = await LoginAsLibrarianAsync();
        var token2 = await LoginAsLibrarianAsync();
        Assert.NotEqual(token1, token2);

        using var client1 = _factory.CreateClient();
        client1.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token1);

        using var client2 = _factory.CreateClient();
        client2.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token2);

        var logout1 = await client1.PostAsync("/auth/logout", null);
        Assert.Equal(HttpStatusCode.OK, logout1.StatusCode);

        Assert.Equal(HttpStatusCode.Unauthorized, (await client1.GetAsync("/auth/me")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client2.GetAsync("/auth/me")).StatusCode);
    }

    [Fact]
    public async Task ReaderAuth_FullLifecycle_PrivacyIsolation_AndLogoutRevocation()
    {
        // 1. Anonymous visitor cannot dump GET /users
        var anonUsersRes = await _client.GetAsync("/users");
        Assert.Equal(HttpStatusCode.Unauthorized, anonUsersRes.StatusCode);

        // 2. Weak password rejected with 400
        var weakPwdRes = await _client.PostAsJsonAsync("/auth/reader/register", new
        {
            fullName = "Nguyễn Thanh Tâm",
            email = "tam.nguyen@library.edu.vn",
            phoneNumber = "0905551234",
            password = "123"
        });
        Assert.Equal(HttpStatusCode.BadRequest, weakPwdRes.StatusCode);

        // 3. Register new reader -> 201 Created with Bearer token & profile (no passwordHash)
        var registerRes = await _client.PostAsJsonAsync("/auth/reader/register", new
        {
            fullName = "Nguyễn Thanh Tâm",
            email = "Tam.Nguyen@Library.Edu.Vn",
            phoneNumber = "0905551234",
            password = "reader-password-2026"
        });
        Assert.Equal(HttpStatusCode.Created, registerRes.StatusCode);
        var registerBody = await registerRes.Content.ReadAsStringAsync();
        Assert.DoesNotContain("passwordHash", registerBody, StringComparison.OrdinalIgnoreCase);

        Guid registeredUserId;
        string registeredToken;
        using (var regDoc = JsonDocument.Parse(registerBody))
        {
            var root = regDoc.RootElement;
            registeredToken = root.GetProperty("token").GetString()!;
            Assert.False(string.IsNullOrWhiteSpace(registeredToken));
            Assert.Equal("Bearer", root.GetProperty("tokenType").GetString());
            Assert.Equal("Reader", root.GetProperty("role").GetString());
            Assert.True(root.GetProperty("expiresAtUtc").GetDateTime().ToUniversalTime() > DateTime.UtcNow);

            var userEl = root.GetProperty("user");
            registeredUserId = userEl.GetProperty("id").GetGuid();
            Assert.NotEqual(Guid.Empty, registeredUserId);
            Assert.Equal("Nguyễn Thanh Tâm", userEl.GetProperty("fullName").GetString());
            Assert.Equal("tam.nguyen@library.edu.vn", userEl.GetProperty("email").GetString());
            Assert.Equal("0905551234", userEl.GetProperty("phoneNumber").GetString());
        }

        // 4. GET /auth/reader/me succeeds with Reader token
        using var readerClient = _factory.CreateClient();
        readerClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", registeredToken);

        var meRes = await readerClient.GetAsync("/auth/reader/me");
        Assert.Equal(HttpStatusCode.OK, meRes.StatusCode);
        using (var meDoc = JsonDocument.Parse(await meRes.Content.ReadAsStringAsync()))
        {
            Assert.True(meDoc.RootElement.GetProperty("authenticated").GetBoolean());
            Assert.Equal("Reader", meDoc.RootElement.GetProperty("role").GetString());
            var userEl = meDoc.RootElement.GetProperty("user");
            Assert.Equal(registeredUserId, userEl.GetProperty("id").GetGuid());
            Assert.Equal("tam.nguyen@library.edu.vn", userEl.GetProperty("email").GetString());
        }

        // 5. Duplicate email register returns 409 Conflict
        var dupRegisterRes = await _client.PostAsJsonAsync("/auth/reader/register", new
        {
            fullName = "Trùng Email",
            email = "TAM.NGUYEN@library.edu.vn",
            phoneNumber = "0909999999",
            password = "another-password"
        });
        Assert.Equal(HttpStatusCode.Conflict, dupRegisterRes.StatusCode);

        // 6. Wrong password login returns 401 Unauthorized
        var badLoginRes = await _client.PostAsJsonAsync("/auth/reader/login", new
        {
            email = "tam.nguyen@library.edu.vn",
            password = "wrong-password"
        });
        Assert.Equal(HttpStatusCode.Unauthorized, badLoginRes.StatusCode);
        var badLoginBody = await badLoginRes.Content.ReadAsStringAsync();
        Assert.Contains("Email hoặc mật khẩu bạn đọc không chính xác.", badLoginBody);

        // 7. Correct login (case-insensitive email) returns 200 OK
        var goodLoginRes = await _client.PostAsJsonAsync("/auth/reader/login", new
        {
            email = "  TAM.NGUYEN@library.edu.vn ",
            password = "reader-password-2026"
        });
        Assert.Equal(HttpStatusCode.OK, goodLoginRes.StatusCode);
        string loginToken;
        using (var loginDoc = JsonDocument.Parse(await goodLoginRes.Content.ReadAsStringAsync()))
        {
            loginToken = loginDoc.RootElement.GetProperty("token").GetString()!;
            Assert.False(string.IsNullOrWhiteSpace(loginToken));
            Assert.Equal("Bearer", loginDoc.RootElement.GetProperty("tokenType").GetString());
            Assert.Equal("Reader", loginDoc.RootElement.GetProperty("role").GetString());
            Assert.Equal(registeredUserId, loginDoc.RootElement.GetProperty("user").GetProperty("id").GetGuid());
        }

        // 8. Seeded demo user can log in with default demo password "123456"
        var demoLoginRes = await _client.PostAsJsonAsync("/auth/reader/login", new
        {
            email = "an.nguyen@library.edu.vn",
            password = PasswordHasherHelper.DefaultDemoPassword
        });
        Assert.Equal(HttpStatusCode.OK, demoLoginRes.StatusCode);

        // 9. Reader token is strictly rejected (401) on Librarian endpoints
        using var loggedInReaderClient = _factory.CreateClient();
        loggedInReaderClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", loginToken);

        Assert.Equal(HttpStatusCode.Unauthorized, (await loggedInReaderClient.GetAsync("/users")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await loggedInReaderClient.GetAsync("/reservations")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await loggedInReaderClient.PostAsJsonAsync("/books", new
        {
            title = "Reader Cannot Create Book",
            author = "Tester",
            isbn = "978-9999999999",
            description = "Forbidden for reader",
            totalCopies = 1
        })).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await loggedInReaderClient.GetAsync("/auth/me")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await loggedInReaderClient.PostAsync("/auth/logout", null)).StatusCode);

        // 10. Librarian token succeeds on GET /users without exposing passwordHash, and is rejected on Reader endpoints
        var librarianToken = await LoginAsLibrarianAsync();
        using var staffClient = _factory.CreateClient();
        staffClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", librarianToken);

        var staffUsersRes = await staffClient.GetAsync("/users");
        Assert.Equal(HttpStatusCode.OK, staffUsersRes.StatusCode);
        var staffUsersBody = await staffUsersRes.Content.ReadAsStringAsync();
        Assert.DoesNotContain("passwordHash", staffUsersBody, StringComparison.OrdinalIgnoreCase);
        using (var usersDoc = JsonDocument.Parse(staffUsersBody))
        {
            Assert.True(usersDoc.RootElement.GetArrayLength() >= 4);
            foreach (var userEl in usersDoc.RootElement.EnumerateArray())
            {
                Assert.False(userEl.TryGetProperty("passwordHash", out _));
                Assert.False(userEl.TryGetProperty("PasswordHash", out _));
            }
        }

        Assert.Equal(HttpStatusCode.Unauthorized, (await staffClient.GetAsync("/auth/reader/me")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await staffClient.PostAsync("/auth/reader/logout", null)).StatusCode);

        // 11. POST /auth/reader/logout revokes Reader token immediately
        var beforeLogoutUtc = DateTime.UtcNow.AddSeconds(-2);
        var readerLogoutRes = await loggedInReaderClient.PostAsync("/auth/reader/logout", null);
        var afterLogoutUtc = DateTime.UtcNow.AddSeconds(2);
        Assert.Equal(HttpStatusCode.OK, readerLogoutRes.StatusCode);

        using (var logoutDoc = JsonDocument.Parse(await readerLogoutRes.Content.ReadAsStringAsync()))
        {
            Assert.Equal("Đã đăng xuất tài khoản bạn đọc.", logoutDoc.RootElement.GetProperty("message").GetString());
            Assert.Equal("tam.nguyen@library.edu.vn", logoutDoc.RootElement.GetProperty("email").GetString());
            var revokedAtUtc = logoutDoc.RootElement.GetProperty("revokedAtUtc").GetDateTime().ToUniversalTime();
            Assert.InRange(revokedAtUtc, beforeLogoutUtc, afterLogoutUtc);
        }

        // 12. Revoked Reader token immediately fails GET /auth/reader/me and second logout
        Assert.Equal(HttpStatusCode.Unauthorized, (await loggedInReaderClient.GetAsync("/auth/reader/me")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await loggedInReaderClient.PostAsync("/auth/reader/logout", null)).StatusCode);

        // 13. Verify AuditLog captured ReaderRegistered, ReaderLoggedIn, ReaderLoggedOut
        var auditRes = await staffClient.GetAsync("/audit-logs?limit=30");
        Assert.Equal(HttpStatusCode.OK, auditRes.StatusCode);
        using var auditDoc = JsonDocument.Parse(await auditRes.Content.ReadAsStringAsync());
        var events = auditDoc.RootElement.EnumerateArray()
            .Select(e => e.GetProperty("eventType").GetString())
            .ToHashSet(StringComparer.Ordinal);
        Assert.Contains("ReaderRegistered", events);
        Assert.Contains("ReaderLoggedIn", events);
        Assert.Contains("ReaderLoggedOut", events);
    }

    [Fact]
    public async Task SeedDataAsync_UpgradesLegacySqliteUsersTableWithoutPasswordHash_AndBackfillsDemoPassword()
    {
        var legacyDbPath = Path.Combine(Path.GetTempPath(), $"library-legacy-pwd-{Guid.NewGuid():N}.db");
        var legacyConnStr = $"Data Source={legacyDbPath}";

        try
        {
            await using (var rawConn = new SqliteConnection(legacyConnStr))
            {
                await rawConn.OpenAsync();
                await using var cmd = rawConn.CreateCommand();
                cmd.CommandText = """
                    CREATE TABLE "Users" (
                        "Id" TEXT NOT NULL CONSTRAINT "PK_Users" PRIMARY KEY,
                        "FullName" TEXT NOT NULL,
                        "Email" TEXT NOT NULL,
                        "PhoneNumber" TEXT NOT NULL,
                        "CreatedAt" TEXT NOT NULL
                    );
                    CREATE TABLE "Books" (
                        "Id" TEXT NOT NULL CONSTRAINT "PK_Books" PRIMARY KEY,
                        "Title" TEXT NOT NULL,
                        "Author" TEXT NOT NULL,
                        "ISBN" TEXT NOT NULL,
                        "Description" TEXT NOT NULL,
                        "TotalCopies" INTEGER NOT NULL,
                        "AvailableCopies" INTEGER NOT NULL,
                        "CreatedAt" TEXT NOT NULL
                    );
                    CREATE TABLE "Reservations" (
                        "Id" TEXT NOT NULL CONSTRAINT "PK_Reservations" PRIMARY KEY,
                        "BookId" TEXT NOT NULL,
                        "UserId" TEXT NOT NULL,
                        "Status" INTEGER NOT NULL,
                        "ReasonMessage" TEXT NULL,
                        "CorrelationId" TEXT NOT NULL,
                        "IdempotencyKey" TEXT NULL,
                        "PublishedToQueue" INTEGER NOT NULL DEFAULT 0,
                        "CreatedAt" TEXT NOT NULL,
                        "ProcessedAt" TEXT NULL,
                        "HoldExpiresAtUtc" TEXT NULL,
                        "BorrowedAt" TEXT NULL,
                        "DueAtUtc" TEXT NULL,
                        "ReturnedAt" TEXT NULL,
                        "RenewalCount" INTEGER NOT NULL DEFAULT 0
                    );
                    INSERT INTO "Users" ("Id", "FullName", "Email", "PhoneNumber", "CreatedAt")
                    VALUES
                        ('11111111-1111-1111-1111-111111111111', 'Nguyễn Văn An', 'an.nguyen@library.edu.vn', '0901234567', '2026-01-01 00:00:00'),
                        ('99999999-9999-9999-9999-999999999999', 'Bạn Đọc Cũ', 'legacy.reader@library.edu.vn', '0909000111', '2026-01-02 00:00:00');
                    """;
                await cmd.ExecuteNonQueryAsync();
            }

            var options = new DbContextOptionsBuilder<LibraryDbContext>()
                .UseSqlite(legacyConnStr)
                .Options;

            await using (var db = new LibraryDbContext(options))
            {
                await LibraryDbContext.SeedDataAsync(db);
            }

            await using (var verifyDb = new LibraryDbContext(options))
            {
                var users = await verifyDb.Users.AsNoTracking().ToListAsync();
                Assert.Equal(2, users.Count);

                foreach (var user in users)
                {
                    Assert.StartsWith("pbkdf2-sha256$100000$", user.PasswordHash, StringComparison.Ordinal);
                    Assert.True(PasswordHasherHelper.VerifyPassword(PasswordHasherHelper.DefaultDemoPassword, user.PasswordHash));
                    Assert.False(PasswordHasherHelper.VerifyPassword("wrong-pass", user.PasswordHash));
                }
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            TryDelete(legacyDbPath);
            TryDelete($"{legacyDbPath}-wal");
            TryDelete($"{legacyDbPath}-shm");
        }
    }

    public void Dispose()
    {
        _client.Dispose();
        _factory.Dispose();
        SqliteConnection.ClearAllPools();
        TryDelete(_dbPath);
        TryDelete($"{_dbPath}-wal");
        TryDelete($"{_dbPath}-shm");
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
            // ignore cleanup failures on temp files
        }
    }

    private sealed class FakeMessagePublisher : IMessagePublisher
    {
        public Task PublishAsync<T>(
            string exchange,
            string routingKey,
            T message,
            string? correlationId = null,
            int retryCount = 0,
            CancellationToken ct = default) =>
            Task.CompletedTask;

        public Task PublishRawAsync(
            string exchange,
            string routingKey,
            string rawPayload,
            string? correlationId = null,
            CancellationToken ct = default) =>
            Task.CompletedTask;

        public Task<DeadLetterReplayResult> ReplayDeadLetterQueueAsync(
            int maxCount,
            string correlationId,
            CancellationToken ct = default) =>
            Task.FromResult(new DeadLetterReplayResult(0, 0));

        public RabbitMqQueueMetrics GetQueueMetrics() =>
            new(true, RabbitMqConstants.ReservationQueueName, 0, 1u, RabbitMqConstants.DeadLetterQueueName, 0);

        public bool CheckHealth() => true;
    }
}
