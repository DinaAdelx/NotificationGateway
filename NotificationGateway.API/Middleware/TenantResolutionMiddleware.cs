using System.Security.Claims;
using Microsoft.EntityFrameworkCore;
using NotificationGateway.API.Authentication;
using NotificationGateway.Application.Abstractions;
using NotificationGateway.Infrastructure.Persistence;

namespace NotificationGateway.API.Middleware;

public class TenantResolutionMiddleware(RequestDelegate next)
{
    private static readonly Guid FallbackTenantId = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid FallbackAppId = Guid.Parse("22222222-2222-2222-2222-222222222222");

    public async Task InvokeAsync(
        HttpContext context,
        NotificationContext notifContext,
        NotificationGatewayDbContext db,
        IPasswordHasher hasher,
        IHostEnvironment? env = null)
    {
        Guid headerTenantId = Guid.Empty;
        Guid headerAppId = Guid.Empty;
        var hasTenantHeader = context.Request.Headers.TryGetValue("X-Tenant-Id", out var tenantVal)
                              && Guid.TryParse(tenantVal, out headerTenantId);
        var hasAppHeader = context.Request.Headers.TryGetValue("X-Application-Id", out var appVal)
                           && Guid.TryParse(appVal, out headerAppId);

        // 1. JWT Bearer Authentication (strictly enforces claim-based tenant isolation — fail-closed)
        if (context.User.Identity?.IsAuthenticated == true)
        {
            var tenantClaim = context.User.FindFirst("tenant_id")?.Value
                           ?? context.User.FindFirst("http://schemas.microsoft.com/ws/2008/06/identity/claims/tenant_id")?.Value;
            var appClaim = context.User.FindFirst("app_id")?.Value
                        ?? context.User.FindFirst("http://schemas.microsoft.com/ws/2008/06/identity/claims/app_id")?.Value;

            if (!Guid.TryParse(tenantClaim, out var claimTenantId) || claimTenantId == Guid.Empty ||
                !Guid.TryParse(appClaim, out var claimAppId) || claimAppId == Guid.Empty)
            {
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                await context.Response.WriteAsJsonAsync(new { message = "JWT token is missing valid tenant_id or app_id claims." });
                return;
            }

            notifContext.TenantId = claimTenantId;
            notifContext.ApplicationId = claimAppId;

            // Prevent cross-tenant header spoofing with descriptive diagnostic message
            if (hasTenantHeader && headerTenantId != notifContext.TenantId)
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                await context.Response.WriteAsJsonAsync(new
                {
                    message = $"Cross-tenant header mismatch is forbidden. Token tenant is '{notifContext.TenantId}', but request header X-Tenant-Id is '{headerTenantId}'."
                });
                return;
            }

            if (hasAppHeader && headerAppId != notifContext.ApplicationId)
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                await context.Response.WriteAsJsonAsync(new
                {
                    message = $"Cross-application header mismatch is forbidden. Token application is '{notifContext.ApplicationId}', but request header X-Application-Id is '{headerAppId}'."
                });
                return;
            }

            notifContext.ClientId = context.User.FindFirst(ClaimTypes.NameIdentifier)?.Value
                                 ?? context.User.FindFirst("sub")?.Value
                                 ?? string.Empty;
            notifContext.IsSystemAdministrator = context.User.IsInRole("Admin")
                                              || context.User.HasClaim(c => (c.Type == ClaimTypes.Role || c.Type == "role") && c.Value == "Admin");
            notifContext.IsApiKeyAuthenticated = false;
            notifContext.UserEmail = context.User.FindFirst(ClaimTypes.Email)?.Value
                                  ?? context.User.FindFirst("email")?.Value;

            await next(context);
            return;
        }

        // 2. Service-to-service X-Api-Key Authentication (validated against ApplicationClients)
        if (context.Request.Headers.TryGetValue("X-Api-Key", out var apiKeyVal) && !string.IsNullOrWhiteSpace(apiKeyVal))
        {
            var rawKey = apiKeyVal.ToString();
            var prefix = rawKey.Length >= 8 ? rawKey[..8] : rawKey;

            var candidates = await db.ApplicationClients
                .AsNoTracking()
                .Where(c => c.IsActive && c.RevokedAt == null && (!hasTenantHeader || c.TenantId == headerTenantId))
                .ToListAsync(context.RequestAborted);

            var matched = candidates.FirstOrDefault(c =>
                (string.IsNullOrEmpty(c.ApiKeyPrefix) || rawKey.StartsWith(c.ApiKeyPrefix, StringComparison.Ordinal))
                && hasher.VerifyPassword(rawKey, c.HashedApiKey));

            if (matched is null)
            {
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                await context.Response.WriteAsJsonAsync(new { message = "Invalid or revoked X-Api-Key." });
                return;
            }

            notifContext.TenantId = matched.TenantId;
            notifContext.ApplicationId = matched.Id;
            notifContext.ClientId = matched.ClientId;
            notifContext.IsApiKeyAuthenticated = true;
            notifContext.Permissions = new[] { "notifications:app", "preferences:manage" };

            var claims = new[]
            {
                new Claim(ClaimTypes.NameIdentifier, matched.Id.ToString()),
                new Claim(ClaimTypes.Name, matched.Name),
                new Claim(ClaimTypes.Role, "Customer"),
                new Claim("tenant_id", matched.TenantId.ToString()),
                new Claim("app_id", matched.Id.ToString())
            };
            context.User = new ClaimsPrincipal(new ClaimsIdentity(claims, "ApiKey"));

            await next(context);
            return;
        }

        // 3. Public Auth routes (/api/v1/auth/login & /register):
        // Default demo tenant/app fallback is ONLY allowed in Development (F-21).
        if (context.Request.Path.StartsWithSegments("/api/v1/auth"))
        {
            if (hasTenantHeader && hasAppHeader)
            {
                // Validate that the requested application belongs to the requested tenant
                var appExists = await db.ApplicationClients
                    .AsNoTracking()
                    .AnyAsync(a => a.Id == headerAppId && a.TenantId == headerTenantId && a.IsActive, context.RequestAborted);
                if (appExists)
                {
                    notifContext.TenantId = headerTenantId;
                    notifContext.ApplicationId = headerAppId;
                }
            }
            else if (env?.IsDevelopment() ?? true)
            {
                notifContext.TenantId = hasTenantHeader ? headerTenantId : FallbackTenantId;
                notifContext.ApplicationId = hasAppHeader ? headerAppId : FallbackAppId;
            }
        }

        await next(context);
    }
}
