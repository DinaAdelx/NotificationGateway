using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;
using NotificationGateway.Application.Abstractions;
using NotificationGateway.Domain.Entities;
using NotificationGateway.Domain.Enums;
using NotificationGateway.Domain.Interfaces;

namespace NotificationGateway.Infrastructure.Providers.SignalR;

[Authorize]
public class NotificationHub : Hub
{
    public override async Task OnConnectedAsync()
    {
        // Derive tenant and user identity strictly from validated JWT claims
        var tenantId = Context.User?.FindFirst("tenant_id")?.Value;
        var userId = Context.User?.FindFirst(ClaimTypes.NameIdentifier)?.Value;

        if (string.IsNullOrWhiteSpace(tenantId) || string.IsNullOrWhiteSpace(userId))
        {
            Context.Abort();
            return;
        }

        await Groups.AddToGroupAsync(Context.ConnectionId, $"{tenantId}:{userId}");
        await base.OnConnectedAsync();
    }

    public async Task AcknowledgeNotification(string notificationId)
    {
        var tenantId = Context.User?.FindFirst("tenant_id")?.Value;
        var userId = Context.User?.FindFirst(ClaimTypes.NameIdentifier)?.Value;
        if (!string.IsNullOrWhiteSpace(tenantId) && !string.IsNullOrWhiteSpace(userId))
        {
            await Clients.Group($"{tenantId}:{userId}").SendAsync("OnNotificationAcknowledged", notificationId);
        }
    }
}

public class SignalRNotificationProvider(
    IHubContext<NotificationHub> hubContext,
    IUserRepository? userRepo = null) : INotificationProvider
{
    public string ProviderCode => "SIGNALR";
    public NotificationChannel Channel => NotificationChannel.SignalR;
    public ProviderCapabilities Capabilities => new(false, false, false);

    public async Task<ProviderSendResult> SendAsync(
        RenderedNotification notification,
        TenantProviderConfiguration configuration,
        CancellationToken cancellationToken)
    {
        try
        {
            var eventPayload = new
            {
                id = notification.DeliveryId.ToString(),
                notificationId = notification.NotificationId.ToString(),
                deliveryId = notification.DeliveryId.ToString(),
                title = notification.Subject ?? "Gateway Notification",
                subject = notification.Subject ?? "Gateway Notification",
                message = notification.Body,
                body = notification.Body,
                channel = "SignalR",
                recipientAddress = notification.RecipientAddress,
                timestamp = DateTime.UtcNow,
                type = 1,
                category = "Gateway",
                isRead = false,
                metadata = notification.MetadataJson
            };

            // Deliver ONLY to the tenant-scoped user group (never global Clients.All).
            // When UserId is present (JWT-submitted notification), target the authenticated UserId
            // so a caller cannot spoof RecipientAddress to target another user's group (F-10).
            // Otherwise resolve external recipient ID / email to the internal User.Id used by NotificationHub.
            string targetIdentity;
            if (notification.UserId.HasValue)
            {
                targetIdentity = notification.UserId.Value.ToString();
            }
            else if (userRepo is not null && !string.IsNullOrWhiteSpace(notification.RecipientAddress))
            {
                var resolvedUser = await userRepo.ResolveByIdentifierAsync(notification.TenantId, notification.RecipientAddress, cancellationToken);
                targetIdentity = resolvedUser is not null ? resolvedUser.Id.ToString() : notification.RecipientAddress;
            }
            else
            {
                targetIdentity = notification.RecipientAddress;
            }
            var group = $"{notification.TenantId}:{targetIdentity}";
            await hubContext.Clients.Group(group).SendAsync("OnNotificationReceived", eventPayload, cancellationToken);
            await hubContext.Clients.Group(group).SendAsync("ReceiveNotification", eventPayload, cancellationToken);

            return new ProviderSendResult(
                true,
                $"signalr-{notification.DeliveryId}",
                "Delivered",
                false,
                FailureCategory.None,
                null,
                null);
        }
        catch (Exception ex)
        {
            return new ProviderSendResult(
                false,
                null,
                "Failed",
                true,
                FailureCategory.ProviderUnavailable,
                "SIGNALR_ERROR",
                ex.Message);
        }
    }
}
