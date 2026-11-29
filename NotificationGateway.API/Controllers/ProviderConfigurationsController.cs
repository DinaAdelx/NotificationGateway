using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using NotificationGateway.API.Authentication;
using NotificationGateway.Application.Abstractions;
using NotificationGateway.Domain.Entities;
using NotificationGateway.Domain.Enums;
using NotificationGateway.Domain.Interfaces;
using NotificationGateway.Infrastructure.Persistence;

namespace NotificationGateway.API.Controllers;

[ApiController]
[Route("api/v1/provider-configurations")]
[Authorize]
public class ProviderConfigurationsController(
    NotificationContext context,
    IProviderConfigurationRepository repo,
    NotificationGatewayDbContext db,
    ICredentialEncryptor encryptor,
    IUnitOfWork uow) : ControllerBase
{
    public record CreateProviderConfigRequest(
        string ProviderCode,
        NotificationChannel Channel,
        JsonElement Configuration,
        string? EncryptedCredentials,
        bool IsPrimary = false,
        int Priority = 0);

    public record UpsertProviderConfigRequest(
        string ProviderCode,
        NotificationChannel Channel,
        JsonElement Configuration,
        bool IsPrimary = true,
        int Priority = 1);

    public record ProviderConfigSummaryDto(
        Guid Id,
        Guid TenantId,
        Guid ApplicationId,
        Guid? UserId,
        string ProviderCode,
        string Channel,
        bool IsEnabled,
        bool IsPrimary,
        int Priority,
        DateTime CreatedAt,
        DateTime? UpdatedAt,
        bool RequiresReconfiguration = false);

    private static ProviderConfigSummaryDto ToSummary(TenantProviderConfiguration c, bool requiresReconfig = false) => new(
        c.Id, c.TenantId, c.ApplicationId, c.UserId,
        c.ProviderCode, c.Channel.ToString(), c.IsEnabled, c.IsPrimary,
        c.Priority, c.CreatedAt, c.UpdatedAt, requiresReconfig);

    private Guid? CurrentUserId => Guid.TryParse(context.ClientId, out var uid) ? uid : null;

    [HttpGet]
    public async Task<IActionResult> GetAll([FromQuery] NotificationChannel? channel, CancellationToken ct)
    {
        var userId = CurrentUserId;
        if (channel.HasValue)
        {
            var configs = await repo.GetEnabledByChannelAsync(context.TenantId, context.ApplicationId, channel.Value, ct);
            var filtered = context.IsSystemAdministrator
                ? configs
                : (userId.HasValue ? configs.Where(c => c.UserId == userId.Value).ToList() : new List<TenantProviderConfiguration>());

            return Ok(filtered.Select(c => ToSummary(c, HasLegacyOrUnreadableCredentials(c.EncryptedCredentials))));
        }

        var userConfigs = userId.HasValue
            ? await db.TenantProviderConfigurations
                .AsNoTracking()
                .Where(c => c.TenantId == context.TenantId
                         && c.ApplicationId == context.ApplicationId
                         && c.IsEnabled
                         && c.UserId == userId.Value)
                .ToListAsync(ct)
            : new List<TenantProviderConfiguration>();

        var targetChannels = new[]
        {
            (Channel: NotificationChannel.Email, ProviderCode: "SMTP"),
            (Channel: NotificationChannel.Sms, ProviderCode: "SMS"),
            (Channel: NotificationChannel.WhatsApp, ProviderCode: "WHATSAPP"),
            (Channel: NotificationChannel.Webhook, ProviderCode: "WEBHOOK")
        };

        var result = targetChannels.Select(target =>
        {
            var userRow = userConfigs.FirstOrDefault(c => c.Channel == target.Channel);
            var (parsed, requiresReconfig) = DecryptOrParseWithStatus(userRow?.EncryptedCredentials, userRow?.ConfigurationJson);
            return new
            {
                Id = userRow?.Id ?? Guid.Empty,
                ProviderCode = userRow?.ProviderCode ?? target.ProviderCode,
                Channel = target.Channel.ToString(),
                IsEnabled = userRow?.IsEnabled ?? false,
                IsPrimary = userRow?.IsPrimary ?? false,
                IsConfigured = userRow is not null && !requiresReconfig,
                RequiresReconfiguration = requiresReconfig,
                Configuration = parsed,
                UpdatedAt = userRow?.UpdatedAt
            };
        });

        return Ok(result);
    }

    [HttpGet("{id:guid}")]
    public async Task<IActionResult> GetById(Guid id, CancellationToken ct)
    {
        var config = await repo.GetByIdAsync(context.TenantId, context.ApplicationId, id, ct);
        if (config is null) return NotFound();

        if (!context.IsSystemAdministrator && (!CurrentUserId.HasValue || config.UserId != CurrentUserId.Value))
            return Forbid();

        return Ok(ToSummary(config, HasLegacyOrUnreadableCredentials(config.EncryptedCredentials)));
    }

    [HttpPost]
    [Authorize(Roles = "Admin")]
    public async Task<IActionResult> Create([FromBody] CreateProviderConfigRequest request, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.ProviderCode) || request.ProviderCode.Length > 50 || !Enum.IsDefined(request.Channel))
            return BadRequest(new { message = "Valid ProviderCode and Channel are required." });

        var rawJson = request.Configuration.GetRawText();
        var encrypted = !string.IsNullOrWhiteSpace(request.EncryptedCredentials)
            ? request.EncryptedCredentials
            : encryptor.Encrypt(rawJson);

        var config = TenantProviderConfiguration.Create(
            context.TenantId,
            context.ApplicationId,
            request.ProviderCode,
            request.Channel,
            "{}",
            encrypted,
            request.IsPrimary,
            request.Priority);

        await repo.AddAsync(config, ct);
        await uow.SaveChangesAsync(ct);
        return CreatedAtAction(nameof(GetById), new { id = config.Id }, ToSummary(config));
    }

    /// <summary>
    /// Creates or updates the authenticated user's own provider configuration for a channel.
    /// Encrypts credentials at rest using AES-256-GCM (ICredentialEncryptor).
    /// </summary>
    [HttpPut("upsert")]
    [HttpPost("upsert")]
    public async Task<IActionResult> Upsert([FromBody] UpsertProviderConfigRequest request, CancellationToken ct)
    {
        if (context.IsApiKeyAuthenticated && !context.Permissions.Contains("provider-config:write-tenant"))
            return Forbid();

        var userId = CurrentUserId;
        if (!userId.HasValue && !context.IsSystemAdministrator)
            return Forbid();

        if (string.IsNullOrWhiteSpace(request.ProviderCode) || request.ProviderCode.Length > 50 || !Enum.IsDefined(request.Channel))
            return BadRequest(new { message = "Valid ProviderCode and Channel are required." });

        var existing = await db.TenantProviderConfigurations
            .FirstOrDefaultAsync(c =>
                c.TenantId == context.TenantId
                && c.ApplicationId == context.ApplicationId
                && c.UserId == userId
                && c.Channel == request.Channel
                && c.ProviderCode == request.ProviderCode, ct);

        var rawJson = request.Configuration.GetRawText();
        var encrypted = encryptor.Encrypt(rawJson);

        if (existing is not null)
        {
            existing.UpdateConfiguration("{}", request.IsPrimary, request.Priority);
            existing.UpdateCredentials(encrypted);
            await uow.SaveChangesAsync(ct);
            return Ok(new
            {
                existing.Id,
                existing.ProviderCode,
                Channel = existing.Channel.ToString(),
                existing.IsEnabled,
                existing.IsPrimary,
                IsConfigured = true,
                Message = $"Your {existing.Channel} ({existing.ProviderCode}) settings were encrypted and saved."
            });
        }

        var created = TenantProviderConfiguration.Create(
            context.TenantId,
            context.ApplicationId,
            request.ProviderCode,
            request.Channel,
            "{}",
            encrypted,
            request.IsPrimary,
            request.Priority,
            userId);

        await repo.AddAsync(created, ct);
        await uow.SaveChangesAsync(ct);

        return Ok(new
        {
            created.Id,
            created.ProviderCode,
            Channel = created.Channel.ToString(),
            created.IsEnabled,
            created.IsPrimary,
            IsConfigured = true,
            Message = $"Your {created.Channel} ({created.ProviderCode}) settings were encrypted and saved."
        });
    }

    [HttpDelete("{id:guid}")]
    [Authorize(Roles = "Admin")]
    public async Task<IActionResult> Delete(Guid id, CancellationToken ct)
    {
        await repo.DeleteAsync(context.TenantId, context.ApplicationId, id, ct);
        await uow.SaveChangesAsync(ct);
        return NoContent();
    }

    private bool HasLegacyOrUnreadableCredentials(string? encryptedCredentials)
    {
        if (string.IsNullOrWhiteSpace(encryptedCredentials)) return false;
        if (!encryptedCredentials.StartsWith("v1:", StringComparison.Ordinal)) return true;
        try { encryptor.Decrypt(encryptedCredentials); return false; }
        catch { return true; }
    }

    private (JsonElement? Configuration, bool RequiresReconfiguration) DecryptOrParseWithStatus(string? encryptedCredentials, string? dbJson)
    {
        var jsonToParse = dbJson;
        var requiresReconfig = false;
        if (!string.IsNullOrWhiteSpace(encryptedCredentials))
        {
            if (!encryptedCredentials.StartsWith("v1:", StringComparison.Ordinal))
            {
                requiresReconfig = true;
                jsonToParse = null;
            }
            else
            {
                try { jsonToParse = encryptor.Decrypt(encryptedCredentials); }
                catch
                {
                    requiresReconfig = true;
                    jsonToParse = null;
                }
            }
        }

        if (string.IsNullOrWhiteSpace(jsonToParse) || jsonToParse == "{}")
            return (null, requiresReconfig);

        try
        {
            using var doc = JsonDocument.Parse(jsonToParse);
            return (doc.RootElement.Clone(), requiresReconfig);
        }
        catch
        {
            return (null, requiresReconfig);
        }
    }
}
