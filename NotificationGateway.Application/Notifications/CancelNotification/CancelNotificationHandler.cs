using MediatR;
using NotificationGateway.Domain.Enums;
using NotificationGateway.Domain.Interfaces;

namespace NotificationGateway.Application.Notifications.CancelNotification;

public record CancelNotificationCommand(
    Guid TenantId,
    Guid ApplicationId,
    Guid NotificationId,
    Guid? RequestingUserId = null,
    bool IsPrivileged = false) : IRequest<bool>;

public class CancelNotificationHandler(
    INotificationRepository repo,
    IDeliveryRepository deliveryRepo,
    IUnitOfWork uow)
    : IRequestHandler<CancelNotificationCommand, bool>
{
    public async Task<bool> Handle(CancelNotificationCommand request, CancellationToken ct)
    {
        var notification = await repo.GetByIdAsync(request.TenantId, request.NotificationId, ct);
        if (notification is null || notification.ApplicationId != request.ApplicationId) return false;

        if (!request.IsPrivileged && (!request.RequestingUserId.HasValue || notification.UserId != request.RequestingUserId.Value))
            return false;

        if (notification.Status is NotificationStatus.Sent or NotificationStatus.Delivered
            or NotificationStatus.Failed or NotificationStatus.DeadLettered or NotificationStatus.Cancelled)
        {
            return false;
        }

        notification.Cancel();
        await repo.UpdateAsync(notification, ct);

        // Cancel any Pending or Retrying deliveries so they don't stay stuck (F-13)
        var deliveries = await deliveryRepo.GetByNotificationAsync(request.TenantId, notification.Id, ct);
        foreach (var d in deliveries)
        {
            if (d.Status is DeliveryStatus.Pending or DeliveryStatus.Retrying)
            {
                d.Cancel();
                await deliveryRepo.UpdateAsync(d, ct);
            }
        }

        await uow.SaveChangesAsync(ct);
        return true;
    }
}
