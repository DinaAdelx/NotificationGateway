namespace NotificationGateway.Domain.Enums;

public enum DeliveryStatus
{
    Pending,
    DispatchQueued,
    Processing,
    Sent,
    Simulated,
    Delivered,
    Failed,
    Retrying,
    Cancelled,
    DeadLettered,
    Unknown
}
