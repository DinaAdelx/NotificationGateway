using Microsoft.Extensions.Logging;
using NotificationGateway.Application.Abstractions;
using NotificationGateway.Domain.Entities;
using NotificationGateway.Domain.Enums;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace NotificationGateway.Infrastructure.Providers.Webhook;

public class WebhookNotificationProvider(HttpClient httpClient, ILogger<WebhookNotificationProvider> logger) : INotificationProvider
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

        var (isSafe, reason) = await ValidateTargetUrlAsync(targetUrl, allowHttpLocalhost: false, cancellationToken);
        if (!isSafe)
        {
            logger.LogWarning("Blocked unsafe webhook URL {Url}: {Reason}", targetUrl, reason);
            return new ProviderSendResult(false, null, "blocked", false, FailureCategory.InvalidRecipient, "SSRF_BLOCKED", reason);
        }

        try
        {
            var config = !string.IsNullOrWhiteSpace(configuration.ConfigurationJson) && configuration.ConfigurationJson != "{}"
                ? JsonSerializer.Deserialize<WebhookConfig>(configuration.ConfigurationJson, new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
                : null;

            var secretKey = config?.SecretKey ?? string.Empty;
            var eventId = notification.NotificationId.ToString("N");
            var timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString();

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
            var signature = ComputeHmacSha256(payloadJson, secretKey);

            using var request = new HttpRequestMessage(HttpMethod.Post, targetUrl);
            request.Content = new StringContent(payloadJson, Encoding.UTF8, "application/json");
            request.Headers.Add("X-Hub-Signature-256", signature);
            request.Headers.Add("X-Webhook-Timestamp", timestamp);
            request.Headers.Add("X-Event-ID", eventId);
            request.Headers.Add("X-Delivery-Attempt", "1");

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

    public static async Task<(bool IsSafe, string? Reason)> ValidateTargetUrlAsync(
        string url,
        bool allowHttpLocalhost = false,
        CancellationToken ct = default)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
            return (false, "Invalid webhook URL.");

        if (uri.Scheme != Uri.UriSchemeHttps && !(allowHttpLocalhost && uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback))
            return (false, "Only HTTPS webhook URLs are allowed.");

        if (IPAddress.TryParse(uri.Host, out var literalIp))
        {
            if (IsPrivateOrReservedIp(literalIp))
                return (false, $"Destination IP '{literalIp}' is blocked (private/loopback/link-local).");
            return (true, null);
        }

        if (uri.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase))
            return (false, "Localhost webhook destinations are blocked.");

        try
        {
            var addresses = await Dns.GetHostAddressesAsync(uri.Host, ct);
            if (addresses.Length == 0)
                return (false, "Unable to resolve webhook host.");

            foreach (var ip in addresses)
            {
                if (IsPrivateOrReservedIp(ip))
                    return (false, $"Resolved IP '{ip}' is blocked (private/loopback/link-local).");
            }
        }
        catch (SocketException)
        {
            return (false, "Failed to resolve webhook hostname.");
        }

        return (true, null);
    }

    public static bool IsPrivateOrReservedIp(IPAddress ip)
    {
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();

        if (IPAddress.IsLoopback(ip) || ip.Equals(IPAddress.Any) || ip.Equals(IPAddress.IPv6Any) || ip.Equals(IPAddress.IPv6None))
            return true;

        var bytes = ip.GetAddressBytes();
        if (ip.AddressFamily == AddressFamily.InterNetwork)
        {
            return bytes[0] == 10                                      // 10.0.0.0/8
                || (bytes[0] == 172 && bytes[1] >= 16 && bytes[1] <= 31) // 172.16.0.0/12
                || (bytes[0] == 192 && bytes[1] == 168)                 // 192.168.0.0/16
                || (bytes[0] == 169 && bytes[1] == 254)                 // 169.254.0.0/16 (link-local / cloud metadata)
                || bytes[0] == 127                                      // 127.0.0.0/8
                || bytes[0] == 0                                        // 0.0.0.0/8
                || (bytes[0] >= 224);                                   // Multicast & reserved
        }

        if (ip.AddressFamily == AddressFamily.InterNetworkV6)
        {
            return ip.IsIPv6LinkLocal
                || ip.IsIPv6Multicast
                || ip.IsIPv6SiteLocal
                || (bytes[0] & 0xFE) == 0xFC; // fc00::/7 Unique Local Address
        }

        return false;
    }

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
