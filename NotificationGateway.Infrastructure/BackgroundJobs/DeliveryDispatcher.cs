using Hangfire;
using Microsoft.Extensions.Logging;
using NotificationGateway.Application.Abstractions;
using NotificationGateway.Domain.Entities;
using NotificationGateway.Domain.Enums;
using NotificationGateway.Domain.Interfaces;
using NotificationGateway.Infrastructure.Services;

namespace NotificationGateway.Infrastructure.BackgroundJobs;

public class DeliveryDispatcher(
    IDeliveryRepository deliveryRepo,
    INotificationRepository notificationRepo,
    ITemplateRenderer templateRenderer,
    INotificationTypeRepository typeRepo,
    IProviderResolver providerResolver,
    ICredentialEncryptor credentialEncryptor,
    IBackgroundJobClient jobClient,
    IUnitOfWork uow,
    ILogger<DeliveryDispatcher> logger,
    IUserPreferenceRepository? preferenceRepo = null)
{
    [AutomaticRetry(Attempts = 0)] // Retry & failover managed internally
    public async Task DispatchDeliveryAsync(Guid tenantId, Guid deliveryId, CancellationToken ct = default)
    {
        var delivery = await deliveryRepo.GetByIdAsync(tenantId, deliveryId, ct);
        if (delivery is null)
        {
            logger.LogWarning("Delivery {DeliveryId} not found for tenant {TenantId}", deliveryId, tenantId);
            return;
        }

        if (delivery.Status is DeliveryStatus.Cancelled or DeliveryStatus.Sent or DeliveryStatus.Delivered
            or DeliveryStatus.Simulated or DeliveryStatus.Failed or DeliveryStatus.DeadLettered or DeliveryStatus.Processing)
            return;

        // F-05: Atomically claim this delivery so concurrent duplicate jobs cannot execute twice
        var claimed = await deliveryRepo.TryClaimForProcessingAsync(tenantId, deliveryId, ct);
        if (!claimed)
        {
            logger.LogInformation("Delivery {DeliveryId} already claimed or in non-claimable state; skipping duplicate execution.", deliveryId);
            return;
        }

        // Reload delivery state if needed after claim
        delivery = await deliveryRepo.GetByIdAsync(tenantId, deliveryId, ct) ?? delivery;

        var notification = await notificationRepo.GetByIdAsync(tenantId, delivery.NotificationId, ct);
        if (notification is null) return;

        // F-13: Mark pending/retrying delivery as Cancelled when parent notification is cancelled
        if (notification.Status == NotificationStatus.Cancelled)
        {
            delivery.Cancel();
            await deliveryRepo.UpdateAsync(delivery, ct);
            await uow.SaveChangesAsync(ct);
            return;
        }

        // F-27: Re-evaluate quiet hours at actual dispatch time
        if (preferenceRepo is not null && !string.IsNullOrWhiteSpace(delivery.RecipientExternalUserId)
            && notification.Priority != NotificationPriority.Critical)
        {
            var pref = await preferenceRepo.GetByExternalUserIdAsync(tenantId, notification.ApplicationId, delivery.RecipientExternalUserId, ct);
            if (pref is not null && pref.QuietHoursEnabled && pref.QuietHoursStart.HasValue && pref.QuietHoursEnd.HasValue)
            {
                var tz = ResolveTimeZone(pref.QuietHoursTimezone);
                var localNow = TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, tz);
                var localTime = TimeOnly.FromDateTime(localNow);
                if (IsInQuietHours(localTime, pref.QuietHoursStart.Value, pref.QuietHoursEnd.Value))
                {
                    var localEnd = localNow.Date.Add(pref.QuietHoursEnd.Value.ToTimeSpan());
                    if (localEnd <= localNow) localEnd = localEnd.AddDays(1);
                    var utcEnd = TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(localEnd, DateTimeKind.Unspecified), tz);
                    var qhDelay = utcEnd - DateTime.UtcNow;
                    if (qhDelay > TimeSpan.Zero)
                    {
                        delivery.ScheduleRetry(utcEnd);
                        await deliveryRepo.UpdateAsync(delivery, ct);
                        await uow.SaveChangesAsync(ct);
                        jobClient.Schedule<DeliveryDispatcher>(
                            d => d.DispatchDeliveryAsync(tenantId, deliveryId, CancellationToken.None),
                            qhDelay);
                        return;
                    }
                }
            }
        }

        var notifType = await typeRepo.GetByIdAsync(tenantId, notification.NotificationTypeDefinitionId, ct);
        if (notifType is null) return;

        // 1. Resolve primary provider (per-user saved settings first, then tenant routing/default)
        var providerConfig = await providerResolver.ResolveAsync(
            tenantId, notification.ApplicationId, delivery.Channel,
            notification.NotificationTypeDefinitionId, notification.Priority, ct, notification.UserId);

        if (providerConfig is null)
        {
            logger.LogWarning("No provider found for channel {Channel} in tenant {TenantId}", delivery.Channel, tenantId);
            delivery.MarkFailed();
            await deliveryRepo.UpdateAsync(delivery, ct);
            await UpdateAggregateNotificationStatusAsync(tenantId, notification, ct);
            await uow.SaveChangesAsync(ct);
            return;
        }

        var provider = providerResolver.GetProvider(providerConfig.ProviderCode);
        if (provider is null)
        {
            logger.LogError("Provider implementation not registered for code {Code}", providerConfig.ProviderCode);
            delivery.MarkFailed();
            await deliveryRepo.UpdateAsync(delivery, ct);
            await UpdateAggregateNotificationStatusAsync(tenantId, notification, ct);
            await uow.SaveChangesAsync(ct);
            return;
        }

        // 2. Render template using the notification's requested/preferred Language
        var language = string.IsNullOrWhiteSpace(notification.Language) ? "en" : notification.Language;
        var rendered = await templateRenderer.RenderAsync(
            tenantId, notification.ApplicationId,
            notification.NotificationTypeDefinitionId,
            delivery.Channel, language,
            notification.PayloadJson, ct);

        if (rendered is null)
        {
            logger.LogWarning("No active template for delivery {DeliveryId}", deliveryId);
            delivery.MarkFailed();
            await deliveryRepo.UpdateAsync(delivery, ct);
            await UpdateAggregateNotificationStatusAsync(tenantId, notification, ct);
            await uow.SaveChangesAsync(ct);
            return;
        }

        var renderedNotif = new RenderedNotification(
            tenantId, notification.Id, delivery.Id,
            delivery.Channel, delivery.RecipientAddress,
            rendered.Subject, rendered.Body, notification.MetadataJson,
            AttemptNumber: delivery.AttemptCount + 1,
            UserId: notification.UserId);

        // 3. Execute primary attempt (with decrypted credentials)
        delivery.MarkProcessing();
        notification.MarkProcessing();
        var (decryptedConfig, decryptError) = DecryptConfig(providerConfig);
        ProviderSendResult result;
        if (decryptError is not null)
        {
            result = new ProviderSendResult(false, null, "configuration_error", false, FailureCategory.InvalidCredentials, "LEGACY_OR_INVALID_CREDENTIALS", decryptError);
        }
        else
        {
            result = await ExecuteAttemptAsync(tenantId, delivery, provider, decryptedConfig, renderedNotif, ct);
        }

        // 4. Secondary-provider failover if primary failed
        if (!result.IsSuccess)
        {
            var fallbacks = await providerResolver.ResolveFallbacksAsync(
                tenantId, notification.ApplicationId, delivery.Channel, providerConfig.ProviderCode, ct,
                notification.NotificationTypeDefinitionId, notification.UserId);

            foreach (var fbConfig in fallbacks)
            {
                var fbProvider = providerResolver.GetProvider(fbConfig.ProviderCode);
                if (fbProvider is null) continue;

                var (fbDecrypted, fbErr) = DecryptConfig(fbConfig);
                if (fbErr is not null) continue;

                logger.LogWarning("Primary provider {Primary} failed for delivery {DeliveryId}; failing over to {Fallback}",
                    providerConfig.ProviderCode, deliveryId, fbConfig.ProviderCode);

                var fbNotif = renderedNotif with { AttemptNumber = delivery.AttemptCount + 1 };
                result = await ExecuteAttemptAsync(tenantId, delivery, fbProvider, fbDecrypted, fbNotif, ct);
                if (result.IsSuccess) break;
            }
        }

        // 5. Finalize or schedule real Hangfire delayed retry
        if (result.IsSuccess)
        {
            if (result.IsSimulated)
                delivery.MarkSimulated();
            else
                delivery.MarkSent();
        }
        else
        {
            const int MaxAttempts = 5;
            if (result.IsRetryable && delivery.AttemptCount < MaxAttempts)
            {
                var delay = GetRetryDelay(delivery.AttemptCount);
                delivery.ScheduleRetry(DateTime.UtcNow.Add(delay));
                await deliveryRepo.UpdateAsync(delivery, ct);
                await UpdateAggregateNotificationStatusAsync(tenantId, notification, ct);
                await uow.SaveChangesAsync(ct);

                jobClient.Schedule<DeliveryDispatcher>(
                    d => d.DispatchDeliveryAsync(tenantId, deliveryId, CancellationToken.None),
                    delay);

                logger.LogInformation("Delivery {DeliveryId} scheduled for Hangfire retry #{Attempt} in {Delay}",
                    deliveryId, delivery.AttemptCount, delay);
                return;
            }

            delivery.MarkDeadLettered();
            logger.LogWarning("Delivery {DeliveryId} dead-lettered after {Attempts} attempt(s)", deliveryId, delivery.AttemptCount);
        }

        await deliveryRepo.UpdateAsync(delivery, ct);
        await UpdateAggregateNotificationStatusAsync(tenantId, notification, ct);
        await uow.SaveChangesAsync(ct);
    }

    private async Task UpdateAggregateNotificationStatusAsync(Guid tenantId, Notification notification, CancellationToken ct)
    {
        var allDeliveries = await deliveryRepo.GetByNotificationAsync(tenantId, notification.Id, ct);
        if (allDeliveries.Count == 0) return;

        if (notification.Status == NotificationStatus.Cancelled) return;

        if (allDeliveries.Any(d => d.Status == DeliveryStatus.Processing))
            notification.MarkProcessing();
        else if (allDeliveries.Any(d => d.Status is DeliveryStatus.Pending or DeliveryStatus.DispatchQueued or DeliveryStatus.Retrying))
            notification.MarkRetrying();
        else if (allDeliveries.Any(d => d.Status is DeliveryStatus.Sent or DeliveryStatus.Delivered or DeliveryStatus.Simulated))
            notification.MarkSent();
        else if (allDeliveries.All(d => d.Status == DeliveryStatus.Cancelled))
            notification.Cancel();
        else if (allDeliveries.Any(d => d.Status == DeliveryStatus.DeadLettered))
            notification.MarkDeadLettered();
        else
            notification.MarkFailed();

        await notificationRepo.UpdateAsync(notification, ct);
    }

    private static TimeZoneInfo ResolveTimeZone(string? tzId)
    {
        if (string.IsNullOrWhiteSpace(tzId)) return TimeZoneInfo.Utc;
        try { return TimeZoneInfo.FindSystemTimeZoneById(tzId); }
        catch { return TimeZoneInfo.Utc; }
    }

    private static bool IsInQuietHours(TimeOnly now, TimeOnly start, TimeOnly end)
        => start <= end
            ? now >= start && now <= end
            : now >= start || now <= end;

    private async Task<ProviderSendResult> ExecuteAttemptAsync(
        Guid tenantId,
        NotificationDelivery delivery,
        INotificationProvider provider,
        TenantProviderConfiguration effectiveConfig,
        RenderedNotification renderedNotif,
        CancellationToken ct)
    {
        delivery.RecordAttempt();
        var attempt = DeliveryAttempt.Create(tenantId, delivery.Id, delivery.AttemptCount, provider.ProviderCode);
        await deliveryRepo.AddAttemptAsync(attempt, ct);

        var result = await provider.SendAsync(renderedNotif, effectiveConfig, ct);
        if (result.IsSuccess)
            attempt.MarkSuccess(result.ProviderMessageId);
        else
            attempt.MarkFailure(result.FailureCategory, result.ErrorCode, result.SafeErrorMessage, result.IsRetryable);

        return result;
    }

    private (TenantProviderConfiguration Config, string? Error) DecryptConfig(TenantProviderConfiguration source)
    {
        if (string.IsNullOrWhiteSpace(source.EncryptedCredentials))
            return (source, null);

        if (!source.EncryptedCredentials.StartsWith("v1:", StringComparison.Ordinal))
        {
            logger.LogError("Provider {Code} has legacy non-GCM credentials that must be re-entered.", source.ProviderCode);
            return (source, "Legacy AES-CBC credentials must be rotated/re-entered.");
        }

        try
        {
            var decryptedJson = credentialEncryptor.Decrypt(source.EncryptedCredentials);
            var cfg = TenantProviderConfiguration.Create(
                source.TenantId, source.ApplicationId, source.ProviderCode,
                source.Channel, decryptedJson, source.EncryptedCredentials,
                source.IsPrimary, source.Priority, source.UserId);
            return (cfg, null);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to decrypt credentials for provider {Code}", source.ProviderCode);
            return (source, "Provider credentials failed decryption and must be re-entered.");
        }
    }

    private static TimeSpan GetRetryDelay(int attemptCount) => attemptCount switch
    {
        1 => TimeSpan.FromSeconds(30),
        2 => TimeSpan.FromMinutes(2),
        3 => TimeSpan.FromMinutes(10),
        4 => TimeSpan.FromMinutes(30),
        _ => TimeSpan.FromHours(1)
    };
}
