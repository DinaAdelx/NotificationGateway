using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Caching.Distributed;
using NotificationGateway.API.Authentication;
using NotificationGateway.Infrastructure.Providers.Webhook;

namespace NotificationGateway.API.Controllers;

[ApiController]
[Route("api/[controller]")]
public class WebhooksController(
    IConfiguration configuration,
    IWebHostEnvironment env,
    NotificationContext? context = null,
    IDistributedCache? distributedCache = null) : ControllerBase
{
    private const int MaxStoredEvents = 100;
    private const int MaxReplayCacheSize = 500;
    private static readonly TimeSpan ReplayTolerance = TimeSpan.FromMinutes(5);

    private static readonly ConcurrentQueue<ReceivedWebhookEvent> _receivedEvents = new();
    private static readonly ConcurrentDictionary<string, DateTime> _seenEventIds = new();

    internal static void ResetReplayCacheForTests() => _seenEventIds.Clear();

    public record ReceivedWebhookEvent(
        string Id,
        Guid TenantId,
        Guid ApplicationId,
        string EventId,
        string? SignatureHeader,
        bool IsSignatureValid,
        string? TimestampHeader,
        string? Attempt,
        DateTime ReceivedAt,
        object? Payload);

    /// <summary>
    /// Test webhook receiver (Development-only unless explicitly enabled) with strict HMAC-SHA256
    /// over canonical message (timestamp, eventId, attempt, body), timestamp freshness, and tenant-scoped replay protection.
    /// </summary>
    [HttpPost("receive-test")]
    [EnableRateLimiting("webhook")]
    [RequestSizeLimit(65_536)]
    public async Task<IActionResult> ReceiveTestWebhook(
        [FromHeader(Name = "X-Hub-Signature-256")] string? signature,
        [FromHeader(Name = "X-Webhook-Timestamp")] string? timestampHeader,
        [FromHeader(Name = "X-Event-ID")] string? eventId,
        [FromHeader(Name = "X-Delivery-Attempt")] string? attempt)
    {
        if (!env.IsDevelopment() && !configuration.GetValue<bool>("Webhooks:EnableTestReceiver"))
            return NotFound();

        var secretKey = configuration["Webhooks:TestSecretKey"];
        if (string.IsNullOrWhiteSpace(secretKey) && env.IsDevelopment())
            secretKey = "whsec_development_secret_key_2026!";

        var minSecretLength = env.IsDevelopment() ? 8 : 32;
        if (string.IsNullOrWhiteSpace(secretKey) || secretKey.Length < minSecretLength)
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new { error = $"Webhook test receiver secret is not configured or shorter than {minSecretLength} characters." });

        using var reader = new StreamReader(Request.Body);
        var rawBody = await reader.ReadToEndAsync();

        if (string.IsNullOrWhiteSpace(rawBody))
            return BadRequest(new { error = "Request body is empty" });

        // 1. Validate timestamp freshness (+/- 5 minutes) and numeric range (F-07)
        if (!long.TryParse(timestampHeader, out var unixTs) || unixTs < 0 || unixTs > 253402300799)
            return Unauthorized(new { error = "Missing or invalid X-Webhook-Timestamp header." });

        var msgTime = DateTimeOffset.FromUnixTimeSeconds(unixTs);
        if (Math.Abs((DateTimeOffset.UtcNow - msgTime).TotalSeconds) > ReplayTolerance.TotalSeconds)
            return Unauthorized(new { error = "Webhook timestamp outside replay tolerance window." });

        if (string.IsNullOrWhiteSpace(eventId))
            return BadRequest(new { error = "Missing X-Event-ID header." });

        // 2. Verify HMAC-SHA256 over canonical message binding timestamp, eventId, attempt, and body (F-07)
        if (string.IsNullOrWhiteSpace(signature))
            return Unauthorized(new { error = "Missing X-Hub-Signature-256 header." });

        var attemptValue = string.IsNullOrWhiteSpace(attempt) ? "1" : attempt;
        var canonical = WebhookNotificationProvider.BuildCanonicalMessage(timestampHeader!, eventId, attemptValue, rawBody);
        var expectedSignature = "sha256=" + Convert.ToHexString(
            new HMACSHA256(Encoding.UTF8.GetBytes(secretKey)).ComputeHash(Encoding.UTF8.GetBytes(canonical))
        ).ToLowerInvariant();

        var sigBytes = Encoding.UTF8.GetBytes(signature);
        var expBytes = Encoding.UTF8.GetBytes(expectedSignature);
        if (sigBytes.Length != expBytes.Length || !CryptographicOperations.FixedTimeEquals(sigBytes, expBytes))
            return Unauthorized(new { error = "Invalid webhook signature." });

        // 3. Parse payload, verify body eventId matches header X-Event-ID, and extract tenantId (F-07, F-08)
        JsonElement parsedPayload;
        try
        {
            parsedPayload = JsonSerializer.Deserialize<JsonElement>(rawBody);
        }
        catch
        {
            return BadRequest(new { error = "Invalid JSON payload." });
        }

        if (parsedPayload.ValueKind == JsonValueKind.Object
            && parsedPayload.TryGetProperty("eventId", out var bodyEventIdProp)
            && !string.Equals(bodyEventIdProp.GetString(), eventId, StringComparison.Ordinal))
        {
            return Unauthorized(new { error = "Body eventId does not match signed X-Event-ID header." });
        }

        var eventTenantId = context?.TenantId ?? Guid.Empty;
        var eventAppId = context?.ApplicationId ?? Guid.Empty;

        if (!env.IsDevelopment() && (eventTenantId == Guid.Empty || eventAppId == Guid.Empty))
        {
            return Unauthorized(new { error = "Authenticated tenant and application context are required." });
        }

        if (env.IsDevelopment())
        {
            if (eventTenantId == Guid.Empty
                && parsedPayload.ValueKind == JsonValueKind.Object
                && parsedPayload.TryGetProperty("tenantId", out var tenantProp)
                && Guid.TryParse(tenantProp.GetString(), out var bodyTenantId))
            {
                eventTenantId = bodyTenantId;
            }
            if (eventTenantId == Guid.Empty
                && Request.Headers.TryGetValue("X-Tenant-Id", out var th)
                && Guid.TryParse(th, out var headerTenantId))
            {
                eventTenantId = headerTenantId;
            }
        }

        // F-07: Enforce hard maximum size on replay cache (evict expired entries first, then fail closed)
        if (_seenEventIds.Count >= MaxReplayCacheSize)
        {
            var cutoff = DateTime.UtcNow - ReplayTolerance;
            foreach (var kv in _seenEventIds)
            {
                if (kv.Value < cutoff) _seenEventIds.TryRemove(kv.Key, out _);
            }
            if (_seenEventIds.Count >= MaxReplayCacheSize)
            {
                return StatusCode(StatusCodes.Status503ServiceUnavailable, new { error = "Webhook replay cache capacity reached." });
            }
        }

        // F-06: Scope replay key by tenant, application, and event ID
        var replayKey = $"{eventTenantId}:{eventAppId}:{eventId}";

        // Check distributed cache first when configured (multi-instance replay protection)
        if (distributedCache is not null)
        {
            var existing = await distributedCache.GetStringAsync($"wh-replay:{replayKey}");
            if (existing is not null)
                return Conflict(new { error = "Duplicate webhook event ID (replay rejected)." });
        }

        if (!_seenEventIds.TryAdd(replayKey, DateTime.UtcNow))
            return Conflict(new { error = "Duplicate webhook event ID (replay rejected)." });

        if (_seenEventIds.Count > MaxReplayCacheSize)
        {
            _seenEventIds.TryRemove(replayKey, out _);
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new { error = "Webhook replay cache capacity reached." });
        }

        if (distributedCache is not null)
        {
            await distributedCache.SetStringAsync(
                $"wh-replay:{replayKey}",
                "1",
                new DistributedCacheEntryOptions { AbsoluteExpirationRelativeToNow = ReplayTolerance });
        }

        var entry = new ReceivedWebhookEvent(
            Id: Guid.NewGuid().ToString("N"),
            TenantId: eventTenantId,
            ApplicationId: eventAppId,
            EventId: eventId,
            SignatureHeader: signature,
            IsSignatureValid: true,
            TimestampHeader: timestampHeader,
            Attempt: attemptValue,
            ReceivedAt: DateTime.UtcNow,
            Payload: parsedPayload);

        _receivedEvents.Enqueue(entry);
        while (_receivedEvents.Count > MaxStoredEvents && _receivedEvents.TryDequeue(out _)) { }

        return Ok(new
        {
            status = "accepted",
            message = "Webhook received and verified successfully.",
            receivedAt = DateTime.UtcNow,
            eventId,
            signatureValid = true
        });
    }

    [HttpGet("received")]
    [Authorize(Roles = "Admin")]
    public IActionResult GetReceivedWebhooks([FromQuery] int limit = 50)
    {
        var safeLimit = Math.Clamp(limit, 1, MaxStoredEvents);
        var currentTenantId = context?.TenantId ?? Guid.Empty;
        var currentAppId = context?.ApplicationId ?? Guid.Empty;
        var items = _receivedEvents
            .Where(e => e.TenantId == currentTenantId && e.ApplicationId == currentAppId)
            .OrderByDescending(e => e.ReceivedAt)
            .Take(safeLimit)
            .ToList();

        return Ok(items);
    }

    [HttpPost("clear")]
    [Authorize(Roles = "Admin")]
    public IActionResult ClearReceivedWebhooks()
    {
        // Only clear events belonging to the authenticated tenant and application; keep replay protection intact (F-06, F-07)
        var currentTenantId = context?.TenantId ?? Guid.Empty;
        var currentAppId = context?.ApplicationId ?? Guid.Empty;
        var remaining = new List<ReceivedWebhookEvent>();
        while (_receivedEvents.TryDequeue(out var ev))
        {
            if (ev.TenantId != currentTenantId || ev.ApplicationId != currentAppId)
                remaining.Add(ev);
        }
        foreach (var ev in remaining)
            _receivedEvents.Enqueue(ev);

        return Ok(new { message = "Received webhook history cleared for current tenant and application." });
    }
}
