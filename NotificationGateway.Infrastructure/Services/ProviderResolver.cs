using NotificationGateway.Application.Abstractions;
using NotificationGateway.Domain.Entities;
using NotificationGateway.Domain.Enums;
using NotificationGateway.Domain.Interfaces;

namespace NotificationGateway.Infrastructure.Services;

/// <summary>DI-registry-based provider resolver. Providers register themselves at startup.</summary>
public class ProviderResolver(
    IEnumerable<INotificationProvider> providers,
    IProviderConfigurationRepository configRepo,
    IRoutingRepository routingRepo) : IProviderResolver
{
    private readonly Dictionary<string, INotificationProvider> _providers =
        providers.ToDictionary(p => p.ProviderCode, StringComparer.OrdinalIgnoreCase);

    public async Task<TenantProviderConfiguration?> ResolveAsync(
        Guid tenantId, Guid applicationId,
        NotificationChannel channel, Guid? notificationTypeId,
        NotificationPriority priority, CancellationToken ct,
        Guid? userId = null)
    {
        var configs = await configRepo.GetEnabledByChannelAsync(tenantId, applicationId, channel, ct);

        // 1. Per-user saved provider settings take highest priority
        if (userId.HasValue)
        {
            var userConfig = configs.FirstOrDefault(c => c.UserId == userId.Value);
            if (userConfig is not null) return userConfig;
        }

        // 2. Tenant-wide routing rules & configurations ONLY (UserId == null)
        // Never fall back to another user's credentials (F-04).
        var tenantConfigs = configs.Where(c => c.UserId == null).ToList();
        var rules = await routingRepo.GetActiveRulesAsync(tenantId, applicationId, channel, notificationTypeId, ct);
        // Prefer exact priority match before wildcard priority (F-29)
        var rule = rules.FirstOrDefault(r => r.Priority == priority)
                ?? rules.FirstOrDefault(r => r.Priority == null);

        string? primaryCode = rule?.PrimaryProviderCode;

        if (primaryCode is not null)
        {
            var match = tenantConfigs.FirstOrDefault(c => c.ProviderCode.Equals(primaryCode, StringComparison.OrdinalIgnoreCase));
            if (match != null) return match;
        }

        var selected = tenantConfigs.FirstOrDefault(c => c.IsPrimary) ?? tenantConfigs.FirstOrDefault();
        if (selected != null) return selected;

        // Only SignalR and InApp are built-in channels that require no external credentials.
        // External channels return null when unconfigured so they fail closed in Production (F-15).
        if (channel is NotificationChannel.SignalR or NotificationChannel.InApp)
        {
            var builtInCode = channel == NotificationChannel.SignalR ? "SIGNALR" : "INAPP";
            return TenantProviderConfiguration.Create(tenantId, applicationId, builtInCode, channel, "{}", null, true, 0);
        }

        return null;
    }

    public async Task<IReadOnlyList<TenantProviderConfiguration>> ResolveFallbacksAsync(
        Guid tenantId, Guid applicationId,
        NotificationChannel channel, string primaryProviderCode, CancellationToken ct = default,
        Guid? notificationTypeId = null, Guid? userId = null)
    {
        var rules = await routingRepo.GetActiveRulesAsync(tenantId, applicationId, channel, notificationTypeId, ct);
        var rule = rules.FirstOrDefault(r => r.PrimaryProviderCode.Equals(primaryProviderCode, StringComparison.OrdinalIgnoreCase));
        if (rule is null || rule.FallbackProviderCodes.Count == 0) return [];

        var configs = await configRepo.GetEnabledByChannelAsync(tenantId, applicationId, channel, ct);
        // Only allow the current user's own config or tenant-wide (UserId == null) configs (F-04)
        var allowedConfigs = configs
            .Where(c => (userId.HasValue && c.UserId == userId.Value) || c.UserId == null)
            .ToList();

        var result = new List<TenantProviderConfiguration>();
        foreach (var code in rule.FallbackProviderCodes)
        {
            var match = (userId.HasValue
                ? allowedConfigs.FirstOrDefault(c => c.UserId == userId.Value && c.ProviderCode.Equals(code, StringComparison.OrdinalIgnoreCase))
                : null)
                ?? allowedConfigs.FirstOrDefault(c => c.UserId == null && c.ProviderCode.Equals(code, StringComparison.OrdinalIgnoreCase));

            if (match is not null)
                result.Add(match);
        }
        return result;
    }

    public INotificationProvider? GetProvider(string providerCode)
        => _providers.TryGetValue(providerCode, out var p) ? p : null;
}
