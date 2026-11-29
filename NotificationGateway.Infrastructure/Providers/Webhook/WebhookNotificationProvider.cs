using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using NotificationGateway.Application.Abstractions;
using NotificationGateway.Domain.Entities;
using NotificationGateway.Domain.Enums;
using NotificationGateway.Infrastructure.Security;
using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace NotificationGateway.Infrastructure.Providers.Webhook;

public class WebhookNotificationProvider(
    HttpClient httpClient,
    ILogger<WebhookNotificationProvider> logger,
    IHostEnvironment? env = null) : INotificationProvider
{
    public string ProviderCode => "WEBHOOK";
    public NotificationChannel Channel => NotificationChannel.Webhook;
    public ProviderCapabilities Capabilities => new(SupportsDeliveryReceipt: true, SupportsScheduling: false, SupportsHtml: false);

    public async Task<ProviderSendResult> SendAsync(
        RenderedNotification notification,
        TenantProviderConfiguration configuration,
        CancellationToken cancellationToken)
    {
        var targetUrl = notification.RecipientAddress;
        if (string.IsNullOrWhiteSpace(targetUrl))
            return new ProviderSendResult(false, null, "failed", false, FailureCategory.InvalidRecipient, "MISSING_URL", "Webhook Target URL is required.");

        var allowLocalTest = env?.IsDevelopment() == true && IsLocalTestReceiverUrl(targetUrl);
        var (isSafe, reason) = await ValidateTargetUrlAsync(targetUrl, allowHttpLocalhost: allowLocalTest, cancellationToken);
        if (!isSafe)
        {
            var safePath = Uri.TryCreate(targetUrl, UriKind.Absolute, out var u) ? u.GetLeftPart(UriPartial.Path) : "(invalid)";
            logger.LogWarning("Blocked unsafe webhook URL {Url}: {Reason}", safePath, reason);
            return new ProviderSendResult(false, null, "blocked", false, FailureCategory.InvalidRecipient, "SSRF_BLOCKED", reason);
        }

        try
        {
            var config = !string.IsNullOrWhiteSpace(configuration.ConfigurationJson) && configuration.ConfigurationJson != "{}"
                ? JsonSerializer.Deserialize<WebhookConfig>(configuration.ConfigurationJson, new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
                : null;

            var secretKey = config?.SecretKey ?? string.Empty;
            var eventId = notification.DeliveryId.ToString("N");
            var timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString();
            var attempt = Math.Max(1, notification.AttemptNumber).ToString();

            var payloadObject = new
            {
                eventId,
                eventType = "notification.delivered",
                notificationId = notification.NotificationId,
                deliveryId = notification.DeliveryId,
                tenantId = notification.TenantId,
                channel = "Webhook",
                subject = notification.Subject,
                body = notification.Body,
                metadata = notification.MetadataJson,
                timestamp = DateTime.UtcNow
            };

            var payloadJson = JsonSerializer.Serialize(payloadObject);
            var canonical = BuildCanonicalMessage(timestamp, eventId, attempt, payloadJson);
            var signature = ComputeHmacSha256(canonical, secretKey);

            using var request = new HttpRequestMessage(HttpMethod.Post, targetUrl);
            request.Content = new StringContent(payloadJson, Encoding.UTF8, "application/json");
            request.Headers.Add("X-Hub-Signature-256", signature);
            request.Headers.Add("X-Webhook-Timestamp", timestamp);
            request.Headers.Add("X-Event-ID", eventId);
            request.Headers.Add("X-Delivery-Attempt", attempt);

            var sw = Stopwatch.StartNew();
            var response = await httpClient.SendAsync(request, cancellationToken);
            sw.Stop();

            // Treat redirects as non-success to prevent SSRF redirect bypasses
            if ((int)response.StatusCode >= 300 && (int)response.StatusCode < 400)
                return new ProviderSendResult(false, null, $"HTTP {(int)response.StatusCode}", false, FailureCategory.InvalidRecipient, "REDIRECT_BLOCKED", "Webhook redirects are not allowed.");

            if (response.IsSuccessStatusCode)
            {
                logger.LogInformation("Webhook delivered in {Ms}ms. Status: {StatusCode}", sw.ElapsedMilliseconds, (int)response.StatusCode);
                return new ProviderSendResult(true, $"wh_{eventId}", $"Delivered ({(int)response.StatusCode})", false, FailureCategory.None, null, null);
            }

            bool isRetryable = (int)response.StatusCode >= 500 || (int)response.StatusCode == 429;
            return new ProviderSendResult(false, null, $"HTTP {(int)response.StatusCode}", isRetryable, FailureCategory.ProviderUnavailable, "HTTP_ERROR", $"Status: {(int)response.StatusCode}");
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Webhook HTTP error for delivery {DeliveryId}", notification.DeliveryId);
            return new ProviderSendResult(false, null, "failed", true, FailureCategory.ProviderUnavailable, "NETWORK_ERROR", ex.Message.Length > 200 ? ex.Message[..200] : ex.Message);
        }
    }

    public static bool IsLocalTestReceiverUrl(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri)
        && uri.IsLoopback
        && uri.AbsolutePath.Equals("/api/webhooks/receive-test", StringComparison.OrdinalIgnoreCase);

    public static string BuildCanonicalMessage(string timestamp, string eventId, string attempt, string rawBody) =>
        $"v1.{timestamp}.{eventId}.{attempt}.{rawBody}";

    public static Task<(bool IsSafe, string? Reason)> ValidateTargetUrlAsync(
        string url,
        bool allowHttpLocalhost = false,
        CancellationToken ct = default)
        => OutboundUrlValidator.ValidateTargetUrlAsync(url, allowHttpLocalhost, ct);

    public static bool IsPrivateOrReservedIp(IPAddress ip)
        => OutboundUrlValidator.IsPrivateOrReservedIp(ip);

    public static string ComputeHmacSha256(string payload, string secret)
    {
        var keyBytes = Encoding.UTF8.GetBytes(secret);
        var payloadBytes = Encoding.UTF8.GetBytes(payload);
        using var hmac = new HMACSHA256(keyBytes);
        var hash = hmac.ComputeHash(payloadBytes);
        return "sha256=" + Convert.ToHexString(hash).ToLowerInvariant();
    }

    public record WebhookConfig(string? SecretKey);
}
