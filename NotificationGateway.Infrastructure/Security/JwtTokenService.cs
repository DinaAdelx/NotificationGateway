using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Text;
using Microsoft.Extensions.Configuration;
using Microsoft.IdentityModel.Tokens;
using NotificationGateway.Application.Abstractions;
using NotificationGateway.Domain.Entities;

namespace NotificationGateway.Infrastructure.Security;

public class JwtTokenService(IConfiguration config, string? overrideSecretKey = null) : IJwtTokenService
{
    public string GenerateToken(User user)
    {
        var secretKey = !string.IsNullOrWhiteSpace(overrideSecretKey)
            ? overrideSecretKey
            : config["Jwt:SecretKey"];
        if (string.IsNullOrWhiteSpace(secretKey) || secretKey.Length < 32)
            throw new InvalidOperationException("Jwt:SecretKey must be configured with at least 32 characters.");

        var issuer = config["Jwt:Issuer"] ?? "NotificationGateway";
        var audience = config["Jwt:Audience"] ?? "NotificationGatewayClients";
        var expiryMinutes = int.TryParse(config["Jwt:ExpiryMinutes"], out var mins) && mins > 0 ? mins : 60;
        var key = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(secretKey));
        var creds = new SigningCredentials(key, SecurityAlgorithms.HmacSha256);

        var claims = new List<Claim>
        {
            new(ClaimTypes.NameIdentifier, user.Id.ToString()),
            new("sub", user.Id.ToString()),
            new(ClaimTypes.Email, user.Email),
            new("email", user.Email),
            new(ClaimTypes.Name, user.FullName),
            new(ClaimTypes.Role, user.Role),
            new("role", user.Role),
            new("tenant_id", user.TenantId.ToString()),
            new("app_id", user.ApplicationId.ToString())
        };

        var token = new JwtSecurityToken(
            issuer: issuer,
            audience: audience,
            claims: claims,
            expires: DateTime.UtcNow.AddMinutes(expiryMinutes),
            signingCredentials: creds);

        return new JwtSecurityTokenHandler().WriteToken(token);
    }
}
