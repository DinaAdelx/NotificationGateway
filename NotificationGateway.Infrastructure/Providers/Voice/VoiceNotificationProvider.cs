using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using NotificationGateway.Application.Abstractions;
using NotificationGateway.Domain.Entities;
using NotificationGateway.Domain.Enums;
using NotificationGateway.Infrastructure.Security;
using System.Text;
using System.Text.Json;

namespace NotificationGateway.Infrastructure.Providers.Voice;

public class VoiceNotificationProvider(
    HttpClient httpClient,
    ILogger<VoiceNotificationProvider> logger,
    IConfiguration? configuration = null,
    IHostEnvironment? env = null) : INotificationProvider
{
    public string ProviderCode => "VOICE";
    public NotificationChannel Channel => NotificationChannel.Voice;
    public ProviderCapabilities Capabilities => new(SupportsDeliveryReceipt: true, SupportsScheduling: false, SupportsHtml: false);

    public async Task<ProviderSendResult> SendAsync(
        RenderedNotification notification,
        TenantProviderConfiguration providerConfig,
        CancellationToken cancellationToken)
    {
        try
        {
            var cfg = !string.IsNullOrWhiteSpace(providerConfig.ConfigurationJson) && providerConfig.ConfigurationJson != "{}"
                ? JsonSerializer.Deserialize<VoiceConfig>(providerConfig.ConfigurationJson, new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
                : null;

            if (cfg is not null && !string.IsNullOrWhiteSpace(cfg.GatewayUrl) && !string.IsNullOrWhiteSpace(cfg.ApiKey))
            {
                var (isSafe, reason) = await OutboundUrlValidator.ValidateTargetUrlAsync(cfg.GatewayUrl, allowLocalTestDestination: false, cancellationToken);
                if (!isSafe)
                    return new ProviderSendResult(false, null, "blocked", false, FailureCategory.InvalidRecipient, "SSRF_BLOCKED", reason);

                var payload = new { to = notification.RecipientAddress, text = notification.Body, from = cfg.CallerId ?? "NotifGate" };
                using var req = new HttpRequestMessage(HttpMethod.Post, cfg.GatewayUrl);
                req.Headers.Add("Authorization", $"Bearer {cfg.ApiKey}");
                req.Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");

                var resp = await httpClient.SendAsync(req, cancellationToken);
                if ((int)resp.StatusCode >= 300 && (int)resp.StatusCode < 400)
                    return new ProviderSendResult(false, null, $"HTTP {(int)resp.StatusCode}", false, FailureCategory.InvalidRecipient, "REDIRECT_BLOCKED", "Gateway redirects are not allowed.");

                var body = await resp.Content.ReadAsStringAsync(cancellationToken);

                if (resp.IsSuccessStatusCode)
                    return new ProviderSendResult(true, $"call_{Guid.NewGuid():N}", "initiated", false, FailureCategory.None, null, null);

                return new ProviderSendResult(false, null, "failed", true, FailureCategory.ProviderUnavailable, "VOICE_ERROR", body);
            }

            var allowSimulation = env == null || env.IsDevelopment() || (configuration?.GetValue<bool>("Providers:AllowSimulation") ?? false);
            if (!allowSimulation)
            {
                logger.LogError("[Voice] Credentials missing in non-Development environment.");
                return new ProviderSendResult(false, null, "unconfigured", false,
                    FailureCategory.InvalidCredentials, "PROVIDER_NOT_CONFIGURED",
                    "Voice provider credentials are not configured.");
            }

            logger.LogInformation("[Voice Simulated] To: {Phone} | TTS: {Body}",
                notification.RecipientAddress, notification.Body);
            return new ProviderSendResult(true, $"call.sim_{Guid.NewGuid():N}", "simulated", false, FailureCategory.None, null, null, IsSimulated: true);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Voice dispatch failed for delivery {DeliveryId}", notification.DeliveryId);
            return new ProviderSendResult(false, null, "failed", true, FailureCategory.ProviderUnavailable, "VOICE_ERROR", ex.Message);
        }
    }

    public record VoiceConfig(string? GatewayUrl, string? ApiKey, string? CallerId);
}
