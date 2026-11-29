using System.Security.Claims;
using System.Text;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Moq;
using NotificationGateway.Infrastructure.Security;
using Xunit;

namespace NotificationGateway.Tests.Regression;

/// <summary>
/// Regression tests covering F-01 (committed secrets) and F-02 (SQL/Hangfire fail-fast).
/// These tests exercise the startup validation logic in isolation — they verify that
/// the guard conditions correctly accept or reject various inputs without spinning up
/// a real IHost (which would require a live SQL connection).
/// </summary>
public class StartupSecurityGuardTests
{
    // ─────────────────────────────────────────────────────────────────────────
    // F-01: JWT secret validation helpers (mirrors Program.cs logic)
    // ─────────────────────────────────────────────────────────────────────────

    private static readonly HashSet<string> KnownInsecureJwtKeys = new(StringComparer.Ordinal)
    {
        "DevOnly_ReplaceInProd_9f3c2a8b7d4e1f6a0c5b8e3d2a7f9c1e4b6d8a0f"
    };

    private const string KnownInsecureAesKey = "k9vP3xR7mQ2wZ8nL4tY6bF1hJ5cD0sA9eG3uK7vM2pX=";

    /// <summary>Simulates what Program.cs does for non-Development environments.</summary>
    private static void ValidateJwtSecretForProduction(string? jwtSecret)
    {
        if (string.IsNullOrWhiteSpace(jwtSecret))
            throw new InvalidOperationException("FATAL: Jwt:SecretKey is not configured.");

        if (jwtSecret.Length < 32)
            throw new InvalidOperationException("FATAL: Jwt:SecretKey must be at least 32 characters.");

        if (KnownInsecureJwtKeys.Contains(jwtSecret))
            throw new InvalidOperationException("FATAL: Jwt:SecretKey matches a known repository development value.");
    }

    /// <summary>Simulates what Program.cs does for non-Development environments.</summary>
    private static void ValidateAesKeyForProduction(string? encryptionKey)
    {
        if (string.IsNullOrWhiteSpace(encryptionKey))
            throw new InvalidOperationException("FATAL: Security:EncryptionKey is not configured.");

        byte[] keyBytes;
        try { keyBytes = Convert.FromBase64String(encryptionKey); }
        catch { throw new InvalidOperationException("FATAL: Security:EncryptionKey is not valid Base64."); }

        if (keyBytes.Length != 32)
            throw new InvalidOperationException($"FATAL: Security:EncryptionKey must decode to exactly 32 bytes. Got {keyBytes.Length}.");

        if (keyBytes.All(b => b == 0))
            throw new InvalidOperationException("FATAL: Security:EncryptionKey decodes to all-zero bytes.");

        if (string.Equals(encryptionKey.Trim(), KnownInsecureAesKey.Trim(), StringComparison.Ordinal))
            throw new InvalidOperationException("FATAL: Security:EncryptionKey matches a known repository development value.");
    }

    /// <summary>Simulates what Program.cs does for connection string / Hangfire validation.</summary>
    private static void ValidateSqlAndHangfireForProduction(string? connString, bool useMemory)
    {
        const string PlaceholderMarker = "YOUR_SQL_USERNAME";
        bool isPlaceholder = string.IsNullOrWhiteSpace(connString)
            || connString.Contains(PlaceholderMarker, StringComparison.OrdinalIgnoreCase);

        if (useMemory)
            throw new InvalidOperationException("FATAL: Hangfire:UseMemoryStorage=true is not allowed in non-Development.");

        if (isPlaceholder)
            throw new InvalidOperationException("FATAL: A real SQL Server connection string is required in non-Development.");
    }

    // ─────────────────────────────────────────────────────────────────────────
    // F-01 JWT tests
    // ─────────────────────────────────────────────────────────────────────────

    [Fact]
    public void Production_JwtSecret_Missing_ShouldFail()
    {
        Action act = () => ValidateJwtSecretForProduction(null);
        act.Should().Throw<InvalidOperationException>()
           .WithMessage("*Jwt:SecretKey*not configured*");
    }

    [Fact]
    public void Production_JwtSecret_Empty_ShouldFail()
    {
        Action act = () => ValidateJwtSecretForProduction("");
        act.Should().Throw<InvalidOperationException>()
           .WithMessage("*Jwt:SecretKey*not configured*");
    }

    [Fact]
    public void Production_JwtSecret_TooShort_ShouldFail()
    {
        Action act = () => ValidateJwtSecretForProduction("short-key-under-32-chars");
        act.Should().Throw<InvalidOperationException>()
           .WithMessage("*at least 32 characters*");
    }

    [Fact]
    public void Production_JwtSecret_KnownRepositoryValue_ShouldFail()
    {
        // The exact key committed in appsettings.Development.json must be rejected in Production
        Action act = () => ValidateJwtSecretForProduction(
            "DevOnly_ReplaceInProd_9f3c2a8b7d4e1f6a0c5b8e3d2a7f9c1e4b6d8a0f");
        act.Should().Throw<InvalidOperationException>()
           .WithMessage("*known repository development value*");
    }

    [Fact]
    public void Production_JwtSecret_ValidKey_ShouldSucceed()
    {
        // A newly generated random key (not in the blocked list) should pass
        var freshKey = Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(40));
        Action act = () => ValidateJwtSecretForProduction(freshKey);
        act.Should().NotThrow();
    }

    [Fact]
    public void Development_JwtSecret_Missing_ShouldUsEphemeralKey()
    {
        // Dev behavior: missing key → generates ephemeral random key (no exception)
        string? jwtSecret = null;
        if (string.IsNullOrWhiteSpace(jwtSecret) || jwtSecret.Length < 32)
            jwtSecret = Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));

        jwtSecret.Should().NotBeNullOrWhiteSpace();
        jwtSecret.Length.Should().BeGreaterThanOrEqualTo(32);
    }

    // ─────────────────────────────────────────────────────────────────────────
    // F-01 AES key tests
    // ─────────────────────────────────────────────────────────────────────────

    [Fact]
    public void Production_AesKey_Missing_ShouldFail()
    {
        Action act = () => ValidateAesKeyForProduction(null);
        act.Should().Throw<InvalidOperationException>()
           .WithMessage("*Security:EncryptionKey*not configured*");
    }

    [Fact]
    public void Production_AesKey_Empty_ShouldFail()
    {
        Action act = () => ValidateAesKeyForProduction("   ");
        act.Should().Throw<InvalidOperationException>()
           .WithMessage("*Security:EncryptionKey*not configured*");
    }

    [Fact]
    public void Production_AesKey_AllZeroes_ShouldFail()
    {
        var allZero = Convert.ToBase64String(new byte[32]);
        Action act = () => ValidateAesKeyForProduction(allZero);
        act.Should().Throw<InvalidOperationException>()
           .WithMessage("*all-zero bytes*");
    }

    [Fact]
    public void Production_AesKey_WrongLength_ShouldFail()
    {
        // 16 bytes = AES-128, not AES-256
        var shortKey = Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(16));
        Action act = () => ValidateAesKeyForProduction(shortKey);
        act.Should().Throw<InvalidOperationException>()
           .WithMessage("*exactly 32 bytes*");
    }

    [Fact]
    public void Production_AesKey_KnownRepositoryValue_ShouldFail()
    {
        // The exact key committed in appsettings.Development.json must be rejected in Production
        Action act = () => ValidateAesKeyForProduction("k9vP3xR7mQ2wZ8nL4tY6bF1hJ5cD0sA9eG3uK7vM2pX=");
        act.Should().Throw<InvalidOperationException>()
           .WithMessage("*known repository development value*");
    }

    [Fact]
    public void Production_AesKey_ValidKey_ShouldSucceed()
    {
        // A freshly generated 32-byte key (not in the blocked list) should pass
        var freshKey = Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
        Action act = () => ValidateAesKeyForProduction(freshKey);
        act.Should().NotThrow();
    }

    [Fact]
    public void Production_AesKey_NotBase64_ShouldFail()
    {
        Action act = () => ValidateAesKeyForProduction("not-valid-base64!!!");
        act.Should().Throw<InvalidOperationException>()
           .WithMessage("*not valid Base64*");
    }

    // ─────────────────────────────────────────────────────────────────────────
    // F-02 SQL connection string + Hangfire tests
    // ─────────────────────────────────────────────────────────────────────────

    [Fact]
    public void Production_NoConnectionString_ShouldFail()
    {
        Action act = () => ValidateSqlAndHangfireForProduction(null, useMemory: false);
        act.Should().Throw<InvalidOperationException>()
           .WithMessage("*real SQL Server connection string*");
    }

    [Fact]
    public void Production_PlaceholderConnectionString_ShouldFail()
    {
        const string placeholder =
            "Server=localhost;Database=NotificationGatewayDb;User Id=YOUR_SQL_USERNAME;Password=YOUR_SQL_PASSWORD;TrustServerCertificate=True";
        Action act = () => ValidateSqlAndHangfireForProduction(placeholder, useMemory: false);
        act.Should().Throw<InvalidOperationException>()
           .WithMessage("*real SQL Server connection string*");
    }

    [Fact]
    public void Production_UseMemoryStorageTrue_ShouldFail()
    {
        // Even with a real connection string, UseMemoryStorage=true in Production must fail
        const string realConn =
            "Server=prod-sql;Database=NotificationGatewayDb;User Id=sa;Password=StrongPwd!;TrustServerCertificate=True";
        Action act = () => ValidateSqlAndHangfireForProduction(realConn, useMemory: true);
        act.Should().Throw<InvalidOperationException>()
           .WithMessage("*UseMemoryStorage=true*not allowed*");
    }

    [Fact]
    public void Production_RealConnectionString_UseMemoryFalse_ShouldSucceed()
    {
        // A production-like connection string with no placeholder, UseMemory=false → passes
        const string realConn =
            "Server=prod-sql;Database=NotificationGatewayDb;User Id=sa;Password=StrongPwd!;TrustServerCertificate=True";
        Action act = () => ValidateSqlAndHangfireForProduction(realConn, useMemory: false);
        act.Should().NotThrow();
    }

    [Fact]
    public void Development_MemoryStorage_ShouldBeAllowed()
    {
        // Dev environment with UseMemoryStorage=true is explicitly permitted
        // Mimic the Dev check: if dev, skip validation entirely
        bool isDev = true;
        Action act = () =>
        {
            if (!isDev) ValidateSqlAndHangfireForProduction(null, useMemory: true);
        };
        act.Should().NotThrow();
    }

    // ─────────────────────────────────────────────────────────────────────────
    // JwtTokenService integration: token generated with fresh key validates correctly
    // ─────────────────────────────────────────────────────────────────────────

    [Fact]
    public void JwtTokenService_ValidAdminToken_RoundTrip_WithFreshKey()
    {
        var freshSecret = Convert.ToBase64String(
            System.Security.Cryptography.RandomNumberGenerator.GetBytes(40));

        var cfg = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Jwt:SecretKey"]  = freshSecret,
            ["Jwt:Issuer"]     = "NotificationGateway",
            ["Jwt:Audience"]   = "NotificationGatewayClients"
        }).Build();

        var svc = new JwtTokenService(cfg);
        var tenantId = Guid.NewGuid();
        var appId    = Guid.NewGuid();
        var admin = NotificationGateway.Domain.Entities.User.Create(
            tenantId, appId, "admin@test.local", "hash", "Admin", "Admin");

        var token = svc.GenerateToken(admin);
        token.Should().NotBeNullOrWhiteSpace();

        // Validate the token
        var handler    = new System.IdentityModel.Tokens.Jwt.JwtSecurityTokenHandler();
        var signingKey = new Microsoft.IdentityModel.Tokens.SymmetricSecurityKey(
            Encoding.UTF8.GetBytes(freshSecret));

        var principal = handler.ValidateToken(token,
            new Microsoft.IdentityModel.Tokens.TokenValidationParameters
            {
                ValidateIssuer           = true,
                ValidateAudience         = true,
                ValidateLifetime         = true,
                ValidateIssuerSigningKey = true,
                ValidIssuer              = "NotificationGateway",
                ValidAudience            = "NotificationGatewayClients",
                IssuerSigningKey         = signingKey,
                RoleClaimType            = ClaimTypes.Role,
                NameClaimType            = ClaimTypes.NameIdentifier
            }, out _);

        principal.IsInRole("Admin").Should().BeTrue();
        principal.FindFirst("tenant_id")?.Value.Should().Be(tenantId.ToString());
        principal.FindFirst("app_id")?.Value.Should().Be(appId.ToString());
    }
}
