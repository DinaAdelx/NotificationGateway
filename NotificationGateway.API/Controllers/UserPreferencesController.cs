using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using NotificationGateway.API.Authentication;
using NotificationGateway.Domain.Entities;
using NotificationGateway.Domain.Enums;
using NotificationGateway.Domain.Interfaces;

namespace NotificationGateway.API.Controllers;

[ApiController]
[Route("api/v1/preferences")]
[Authorize]
public class UserPreferencesController(
    NotificationContext context,
    IUserPreferenceRepository repo,
    IUnitOfWork uow,
    IUserRepository? userRepo = null) : ControllerBase
{
    public record UpsertPreferenceRequest(
        string ExternalUserId,
        string? PreferredLanguage,
        IList<NotificationChannel>? PreferredChannels,
        IList<string>? DisabledNotificationTypes,
        bool QuietHoursEnabled = false,
        TimeOnly? QuietHoursStart = null,
        TimeOnly? QuietHoursEnd = null,
        string? QuietHoursTimezone = "UTC");

    private async Task<bool> CanAccessExternalUserAsync(string externalUserId, CancellationToken ct)
    {
        if (context.IsSystemAdministrator)
            return true;

        if (context.IsApiKeyAuthenticated)
            return context.Permissions.Contains("preferences:manage");

        // Customer JWT: allow accessing their own internal ID, email, or registered ExternalUserId mapping
        if (string.Equals(externalUserId, context.ClientId, StringComparison.OrdinalIgnoreCase)
            || (!string.IsNullOrWhiteSpace(context.UserEmail) && string.Equals(externalUserId, context.UserEmail, StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        if (userRepo is not null && Guid.TryParse(context.ClientId, out var userId))
        {
            var user = await userRepo.GetByIdAsync(context.TenantId, userId, ct);
            if (user is not null)
            {
                if (!string.IsNullOrWhiteSpace(user.ExternalUserId)
                    && string.Equals(externalUserId, user.ExternalUserId, StringComparison.OrdinalIgnoreCase))
                    return true;

                if (string.Equals(externalUserId, user.Email, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
        }

        return false;
    }

    [HttpGet("{externalUserId}")]
    public async Task<IActionResult> Get(string externalUserId, CancellationToken ct)
    {
        if (!await CanAccessExternalUserAsync(externalUserId, ct))
            return Forbid();

        var pref = await repo.GetByExternalUserIdAsync(context.TenantId, context.ApplicationId, externalUserId, ct);
        if (pref is null) return NotFound();
        return Ok(pref);
    }

    [HttpPut]
    public async Task<IActionResult> Upsert([FromBody] UpsertPreferenceRequest request, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.ExternalUserId) || request.ExternalUserId.Length > 200)
            return BadRequest(new { message = "ExternalUserId is required and must be <= 200 characters." });

        if (!await CanAccessExternalUserAsync(request.ExternalUserId, ct))
            return Forbid();

        if (!string.IsNullOrWhiteSpace(request.QuietHoursTimezone))
        {
            try { TimeZoneInfo.FindSystemTimeZoneById(request.QuietHoursTimezone); }
            catch (TimeZoneNotFoundException)
            {
                return BadRequest(new { message = $"Invalid timezone ID '{request.QuietHoursTimezone}'." });
            }
        }

        var pref = await repo.GetByExternalUserIdAsync(context.TenantId, context.ApplicationId, request.ExternalUserId, ct);
        var isNew = pref is null;
        pref ??= UserPreference.Create(context.TenantId, context.ApplicationId, request.ExternalUserId);

        if (!string.IsNullOrWhiteSpace(request.PreferredLanguage))
            pref.SetPreferredLanguage(request.PreferredLanguage);

        pref.PreferredChannels.Clear();
        if (request.PreferredChannels is not null)
        {
            foreach (var ch in request.PreferredChannels)
                pref.PreferredChannels.Add(ch);
        }

        pref.DisabledNotificationTypes.Clear();
        if (request.DisabledNotificationTypes is not null)
        {
            foreach (var t in request.DisabledNotificationTypes)
                pref.DisabledNotificationTypes.Add(t);
        }

        if (request.QuietHoursEnabled && request.QuietHoursStart.HasValue && request.QuietHoursEnd.HasValue)
            pref.SetQuietHours(request.QuietHoursStart.Value, request.QuietHoursEnd.Value, request.QuietHoursTimezone ?? "UTC");
        else
            pref.DisableQuietHours();

        if (isNew) await repo.AddAsync(pref, ct);
        else await repo.UpdateAsync(pref, ct);

        await uow.SaveChangesAsync(ct);
        return Ok(pref);
    }
}
