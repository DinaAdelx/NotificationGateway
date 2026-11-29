using Hangfire;
using Microsoft.Extensions.Logging;
using NotificationGateway.Domain.Enums;
using NotificationGateway.Domain.Interfaces;
using System.Text.Json;

namespace NotificationGateway.Infrastructure.BackgroundJobs;

/// <summary>Polls the outbox, enforces user preferences & scheduling, and enqueues delivery jobs via Hangfire.</summary>
public class OutboxProcessor(
    IOutboxRepository outboxRepo,
    IDeliveryRepository deliveryRepo,
    INotificationRepository notifRepo,
    IUserPreferenceRepository preferenceRepo,
    IUnitOfWork uow,
    IBackgroundJobClient jobClient,
    ILogger<OutboxProcessor> logger)
{
    private static readonly JsonSerializerOptions _jsonOpts = new()
    {
        PropertyNameCaseInsensitive = true,
        Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() }
    };

    [DisableConcurrentExecution(300)]
    public async Task ProcessAsync(CancellationToken ct = default)
    {
        var pending = await outboxRepo.GetPendingAsync(50, ct);
        if (pending.Count > 0)
            logger.LogInformation("OutboxProcessor: processing {Count} pending events", pending.Count);

        foreach (var entry in pending)
        {
            try
            {
                var payload = JsonSerializer.Deserialize<OutboxPayload>(entry.PayloadJson, _jsonOpts);
                if (payload is null) { await outboxRepo.MarkProcessedAsync(entry.Id, ct); continue; }

                var notification = await notifRepo.GetByIdAsync(entry.TenantId, entry.NotificationId, ct);
                if (notification is null) { await outboxRepo.MarkProcessedAsync(entry.Id, ct); continue; }

                // F-13: Do not create or dispatch deliveries if notification was already cancelled
                if (notification.Status == NotificationStatus.Cancelled)
                {
                    await outboxRepo.MarkProcessedAsync(entry.Id, ct);
                    await uow.SaveChangesAsync(ct);
                    continue;
                }

                // Enforce UserPreference opt-out, preferred language, preferred channels & quiet hours
                var extUserId = payload.Recipient?.ExternalUserId;
                var pref = !string.IsNullOrWhiteSpace(extUserId)
                    ? await preferenceRepo.GetByExternalUserIdAsync(entry.TenantId, notification.ApplicationId, extUserId, ct)
                    : null;

                if (pref is not null && pref.DisabledNotificationTypes.Contains(notification.NotificationTypeCode, StringComparer.OrdinalIgnoreCase))
                {
                    logger.LogInformation("Notification {NotificationId} skipped: user {User} disabled type {Type}",
                        notification.Id, extUserId, notification.NotificationTypeCode);
                    notification.Cancel();
                    await notifRepo.UpdateAsync(notification, ct);
                    await outboxRepo.MarkProcessedAsync(entry.Id, ct);
                    await uow.SaveChangesAsync(ct);
                    continue;
                }

                // F-26: Apply user's preferred language if configured
                if (pref is not null && !string.IsNullOrWhiteSpace(pref.PreferredLanguage))
                {
                    notification.SetLanguage(pref.PreferredLanguage);
                    await notifRepo.UpdateAsync(notification, ct);
                }

                // F-27: Treat ScheduledAt and QuietHours as two combined constraints
                var targetUtc = (notification.ScheduledAt.HasValue && notification.ScheduledAt.Value > DateTime.UtcNow)
                    ? notification.ScheduledAt.Value
                    : DateTime.UtcNow;

                if (pref is not null && pref.QuietHoursEnabled && pref.QuietHoursStart.HasValue && pref.QuietHoursEnd.HasValue
                    && notification.Priority != NotificationPriority.Critical)
                {
                    var tz = ResolveTimeZone(pref.QuietHoursTimezone);
                    var localTarget = TimeZoneInfo.ConvertTimeFromUtc(targetUtc, tz);
                    var localTime = TimeOnly.FromDateTime(localTarget);

                    if (IsInQuietHours(localTime, pref.QuietHoursStart.Value, pref.QuietHoursEnd.Value))
                    {
                        var localEnd = localTarget.Date.Add(pref.QuietHoursEnd.Value.ToTimeSpan());
                        if (localEnd <= localTarget) localEnd = localEnd.AddDays(1);
                        targetUtc = TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(localEnd, DateTimeKind.Unspecified), tz);
                    }
                }

                TimeSpan? dispatchDelay = targetUtc > DateTime.UtcNow ? targetUtc - DateTime.UtcNow : null;

                // Deduplicate against already-created deliveries for this notification (idempotent outbox recovery)
                var existingDeliveries = await deliveryRepo.GetByNotificationAsync(entry.TenantId, entry.NotificationId, ct);
                var anyQueued = false;

                foreach (var channel in payload.Channels.Distinct())
                {
                    if (pref is not null && pref.PreferredChannels.Count > 0 && !pref.PreferredChannels.Contains(channel))
                    {
                        logger.LogInformation("Channel {Channel} skipped by user {User} preference", channel, extUserId);
                        continue;
                    }

                    var recipientAddress = channel switch
                    {
                        NotificationChannel.Email => payload.Recipient?.Email ?? string.Empty,
                        NotificationChannel.Sms => payload.Recipient?.Phone ?? string.Empty,
                        NotificationChannel.WhatsApp => payload.Recipient?.Phone ?? string.Empty,
                        NotificationChannel.Voice => payload.Recipient?.Phone ?? string.Empty,
                        NotificationChannel.Push => payload.Recipient?.DeviceToken ?? payload.Recipient?.ExternalUserId ?? string.Empty,
                        NotificationChannel.InApp => payload.Recipient?.ExternalUserId ?? string.Empty,
                        NotificationChannel.SignalR => payload.Recipient?.ExternalUserId ?? string.Empty,
                        NotificationChannel.Webhook => payload.Recipient?.WebhookUrl ?? string.Empty,
                        _ => payload.Recipient?.Email ?? string.Empty
                    };

                    if (string.IsNullOrWhiteSpace(recipientAddress)) continue;

                    var existingDelivery = existingDeliveries.FirstOrDefault(d => d.Channel == channel && d.RecipientAddress == recipientAddress);
                    Domain.Entities.NotificationDelivery delivery;
                    if (existingDelivery is not null)
                    {
                        // F-11: If a prior run crashed after saving Pending delivery but before Hangfire enqueue, recover it now
                        if (existingDelivery.Status != DeliveryStatus.Pending)
                        {
                            logger.LogInformation("Skipping duplicate delivery for Notification {NotifId}, Channel {Channel}", entry.NotificationId, channel);
                            continue;
                        }
                        delivery = existingDelivery;
                    }
                    else
                    {
                        delivery = Domain.Entities.NotificationDelivery.Create(
                            entry.TenantId, entry.NotificationId, channel,
                            recipientAddress, payload.Recipient?.ExternalUserId);

                        await deliveryRepo.AddAsync(delivery, ct);
                        await uow.SaveChangesAsync(ct);
                    }

                    if (dispatchDelay.HasValue && dispatchDelay.Value > TimeSpan.Zero)
                    {
                        delivery.ScheduleRetry(DateTime.UtcNow.Add(dispatchDelay.Value));
                        await deliveryRepo.UpdateAsync(delivery, ct);
                        await uow.SaveChangesAsync(ct);
                        jobClient.Schedule<DeliveryDispatcher>(
                            d => d.DispatchDeliveryAsync(entry.TenantId, delivery.Id, CancellationToken.None),
                            dispatchDelay.Value);
                    }
                    else
                    {
                        // F-05: Persist DispatchQueued before enqueueing; revert to Pending if enqueue fails
                        delivery.MarkDispatchQueued();
                        await deliveryRepo.UpdateAsync(delivery, ct);
                        await uow.SaveChangesAsync(ct);

                        try
                        {
                            jobClient.Enqueue<DeliveryDispatcher>(
                                d => d.DispatchDeliveryAsync(entry.TenantId, delivery.Id, CancellationToken.None));
                        }
                        catch
                        {
                            delivery.ResetToPending();
                            await deliveryRepo.UpdateAsync(delivery, ct);
                            await uow.SaveChangesAsync(ct);
                            throw;
                        }
                    }

                    anyQueued = true;
                }

                if (anyQueued && notification.Status == NotificationStatus.Accepted)
                {
                    notification.MarkQueued();
                    await notifRepo.UpdateAsync(notification, ct);
                }
                else if (!anyQueued && notification.Status == NotificationStatus.Accepted)
                {
                    // F-09: Transition to terminal Suppressed status when all channels are filtered by preferences/missing addresses
                    logger.LogInformation("Notification {NotificationId} suppressed: all requested channels were filtered out.", notification.Id);
                    notification.MarkSuppressed();
                    await notifRepo.UpdateAsync(notification, ct);
                }

                await outboxRepo.MarkProcessedAsync(entry.Id, ct);
                await uow.SaveChangesAsync(ct);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Failed to process outbox entry {Id}", entry.Id);
                entry.IncrementRetry();
                await uow.SaveChangesAsync(ct);
            }
        }

        // F-04 / F-11: Recover any orphaned Pending or due Retrying deliveries whose Hangfire enqueue/schedule failed
        await RecoverOrphanedPendingDeliveriesAsync(ct);
    }

    public async Task RecoverOrphanedPendingDeliveriesAsync(CancellationToken ct = default)
    {
        var now = DateTime.UtcNow;
        var staleDispatchCutoff = now.AddMinutes(-2);
        var staleProcessingCutoff = now.AddMinutes(-5);
        var orphaned = await deliveryRepo.GetPendingForRetryAsync(50, ct);

        foreach (var d in orphaned)
        {
            var shouldRecover = d.Status == DeliveryStatus.Pending
                || (d.Status == DeliveryStatus.Retrying && (d.NextAttemptAt == null || d.NextAttemptAt <= now))
                || (d.Status == DeliveryStatus.DispatchQueued && (d.UpdatedAt == null || d.UpdatedAt <= staleDispatchCutoff))
                || (d.Status == DeliveryStatus.Processing && (d.UpdatedAt == null || d.UpdatedAt <= staleProcessingCutoff));

            if (!shouldRecover) continue;

            // F-05: Persist DispatchQueued before enqueueing; revert on failure
            var prevStatus = d.Status;
            d.MarkDispatchQueued();
            await deliveryRepo.UpdateAsync(d, ct);
            await uow.SaveChangesAsync(ct);

            try
            {
                jobClient.Enqueue<DeliveryDispatcher>(
                    x => x.DispatchDeliveryAsync(d.TenantId, d.Id, CancellationToken.None));
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Failed to re-enqueue orphaned delivery {DeliveryId}", d.Id);
                if (prevStatus == DeliveryStatus.Retrying)
                    d.ScheduleRetry(d.NextAttemptAt ?? now);
                else
                    d.ResetToPending();
                await deliveryRepo.UpdateAsync(d, ct);
                await uow.SaveChangesAsync(ct);
            }
        }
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

    private record OutboxPayload(
        Guid Id,
        IList<NotificationChannel> Channels,
        string Language,
        RecipientPayload? Recipient);

    private record RecipientPayload(string? ExternalUserId, string? Email, string? Phone, string? DeviceToken, string? WebhookUrl);
}
