using MediatR;
using NotificationGateway.Domain.Enums;
using NotificationGateway.Domain.Interfaces;
using NotificationGateway.Application.Abstractions;
using System.Text.Json;

namespace NotificationGateway.Application.Notifications.SubmitNotification;

public record SubmitNotificationCommand(
    Guid TenantId,
    Guid ApplicationId,
    string Type,
    RecipientDto Recipient,
    IList<NotificationChannel> Channels,
    string Language,
    NotificationPriority Priority,
    JsonElement Payload,
    string? IdempotencyKey,
    string? CorrelationId,
    JsonElement? Metadata,
    DateTime? ScheduledAt,
    Guid? UserId = null) : IRequest<SubmitNotificationResult>;

public record RecipientDto(
    string? ExternalUserId,
    string? Email,
    string? Phone,
    string? DeviceToken,
    string? WebhookUrl = null);

public record SubmitNotificationResult(
    Guid NotificationId,
    string Status,
    DateTime AcceptedAt,
    string StatusUrl,
    bool IsDuplicate = false);

public class SubmitNotificationHandler(
    INotificationTypeRepository typeRepo,
    INotificationRepository notificationRepo,
    IOutboxRepository outboxRepo,
    IUnitOfWork uow,
    IPayloadValidator payloadValidator)
    : IRequestHandler<SubmitNotificationCommand, SubmitNotificationResult>
{
    public async Task<SubmitNotificationResult> Handle(SubmitNotificationCommand request, CancellationToken ct)
    {
        if (request.IdempotencyKey is { Length: > 256 })
            throw new ArgumentException("Idempotency-Key cannot exceed 256 characters.");

        if (request.Channels is null || request.Channels.Count == 0)
            throw new ArgumentException("At least one notification channel is required.");

        foreach (var ch in request.Channels)
        {
            if (!Enum.IsDefined(ch))
                throw new ArgumentException($"Invalid notification channel '{ch}'.");
        }

        var distinctChannels = request.Channels.Distinct().ToList();

        // 1. Check idempotency
        if (request.IdempotencyKey is not null)
        {
            var existing = await notificationRepo.GetByIdempotencyKeyAsync(
                request.TenantId, request.ApplicationId, request.IdempotencyKey, ct);
            if (existing is not null)
                return new SubmitNotificationResult(
                    existing.Id, existing.Status.ToString(), existing.CreatedAt,
                    $"/api/v1/notifications/{existing.Id}", IsDuplicate: true);
        }

        // 2. Resolve notification type & enforce AllowedChannels (F-14)
        var notifType = await typeRepo.GetByCodeAsync(request.TenantId, request.ApplicationId, request.Type, ct)
            ?? throw new InvalidOperationException($"Notification type '{request.Type}' not found or inactive.");

        if (!notifType.IsActive)
            throw new InvalidOperationException($"Notification type '{request.Type}' is inactive.");

        foreach (var ch in distinctChannels)
        {
            if (!notifType.AllowedChannels.Contains(ch))
                throw new ArgumentException($"Channel '{ch}' is not allowed for notification type '{notifType.Code}'.");

            ValidateRecipientForChannel(ch, request.Recipient);
        }

        // 3. Validate payload
        var payloadJson = request.Payload.GetRawText();
        if (payloadJson.Length > 262_144)
            throw new ArgumentException("Payload exceeds maximum allowed size (256 KB).");

        var validation = await payloadValidator.ValidateAsync(notifType.PayloadSchemaJson, payloadJson, ct);
        if (!validation.IsValid)
            throw new ArgumentException($"Payload validation failed: {string.Join("; ", validation.Errors)}");

        // 4. Create notification
        var notification = Domain.Entities.Notification.Create(
            request.TenantId, request.ApplicationId,
            notifType.Id, notifType.Code, notifType.SchemaVersion,
            payloadJson, request.Priority,
            request.IdempotencyKey, request.CorrelationId,
            request.Metadata?.GetRawText(), request.ScheduledAt, request.UserId,
            request.Language);

        await notificationRepo.AddAsync(notification, ct);

        // 5. Outbox entry (same transaction)
        var outbox = Domain.Entities.NotificationOutbox.Create(
            request.TenantId, notification.Id,
            "NotificationAccepted",
            JsonSerializer.Serialize(new { notification.Id, Channels = distinctChannels, request.Language, request.Recipient }));
            

        await outboxRepo.AddAsync(outbox, ct);

        try
        {
            await uow.SaveChangesAsync(ct);
        }
        catch (Exception ex) when (request.IdempotencyKey is not null && IsUniqueConstraintViolation(ex))
        {
            // Concurrency race on IdempotencyKey (F-34): reload and return the winner's notification
            var existing = await notificationRepo.GetByIdempotencyKeyAsync(
                request.TenantId, request.ApplicationId, request.IdempotencyKey, ct);
            if (existing is not null)
                return new SubmitNotificationResult(
                    existing.Id, existing.Status.ToString(), existing.CreatedAt,
                    $"/api/v1/notifications/{existing.Id}", IsDuplicate: true);

            throw;
        }

        return new SubmitNotificationResult(
            notification.Id, notification.Status.ToString(),
            notification.CreatedAt, $"/api/v1/notifications/{notification.Id}");
    }

    private static void ValidateRecipientForChannel(NotificationChannel channel, RecipientDto recipient)
    {
        if (recipient is null)
            throw new ArgumentException("Recipient is required.");

        switch (channel)
        {
            case NotificationChannel.Email when string.IsNullOrWhiteSpace(recipient.Email):
                throw new ArgumentException("Recipient.Email is required for Email channel.");
            case NotificationChannel.Sms or NotificationChannel.WhatsApp or NotificationChannel.Voice when string.IsNullOrWhiteSpace(recipient.Phone):
                throw new ArgumentException($"Recipient.Phone is required for {channel} channel.");
            case NotificationChannel.Webhook when string.IsNullOrWhiteSpace(recipient.WebhookUrl):
                throw new ArgumentException("Recipient.WebhookUrl is required for Webhook channel.");
            case NotificationChannel.Push when string.IsNullOrWhiteSpace(recipient.DeviceToken) && string.IsNullOrWhiteSpace(recipient.ExternalUserId):
                throw new ArgumentException("Recipient.DeviceToken or ExternalUserId is required for Push channel.");
            case NotificationChannel.SignalR or NotificationChannel.InApp when string.IsNullOrWhiteSpace(recipient.ExternalUserId):
                throw new ArgumentException($"Recipient.ExternalUserId is required for {channel} channel.");
        }
    }

    private static bool IsUniqueConstraintViolation(Exception ex)
    {
        var cur = ex;
        while (cur is not null)
        {
            var msg = cur.Message;
            if (msg.Contains("unique", StringComparison.OrdinalIgnoreCase)
                || msg.Contains("duplicate", StringComparison.OrdinalIgnoreCase)
                || msg.Contains("2601", StringComparison.Ordinal)
                || msg.Contains("2627", StringComparison.Ordinal))
                return true;
            cur = cur.InnerException;
        }
        return false;
    }
}
