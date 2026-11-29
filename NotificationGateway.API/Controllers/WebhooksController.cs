using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace NotificationGateway.API.Controllers;

[ApiController]
[Route("api/[controller]")]
public class WebhooksController(IConfiguration configuration, IWebHostEnvironment env) : ControllerBase
{
    private const int MaxStoredEvents = 100;
    private const int MaxReplayCacheSize = 500;
    private static readonly TimeSpan ReplayTolerance = TimeSpan.FromMinutes(5);

    private static readonly ConcurrentQueue<ReceivedWebhookEvent> _receivedEvents = new();
    private static readonly ConcurrentDictionary<string, DateTime> _seenEventIds = new();

    public record ReceivedWebhookEvent(
        string Id,
        string EventId,
        string? SignatureHeader,
        bool IsSignatureValid,
        string? TimestampHeader,
        string? Attempt,
        DateTime ReceivedAt,
        object? Payload);

    /// <summary>
    /// Test webhook receiver (Development-only unless explicitly enabled) with strict HMAC-SHA256,
    /// timestamp freshness, and replay-protection enforcement.
    /// </summary>
    [HttpPost("receive-test")]
    [RequestSizeLimit(65_536)]
    public async Task<IActionResult> ReceiveTestWebhook(
        [FromHeader(Name = "X-Hub-Signature-256")] string? signature,
        [FromHeader(Name = "X-Webhook-Timestamp")] string? timestampHeader,
        [FromHeader(Name = "X-Event-ID")] string? eventId,
        [FromHeader(Name = "X-Delivery-Attempt")] string? attempt)
    {
        if (!env.IsDevelopment() && !configuration.GetValue<bool>("Webhooks:EnableTestReceiver"))
            return NotFound();

        using var reader = new StreamReader(Request.Body);
        var rawBody = await reader.ReadToEndAsync();

        if (string.IsNullOrWhiteSpace(rawBody))
            return BadRequest(new { error = "Request body is empty" });

        // 1. Validate timestamp freshness (+/- 5 minutes)
        if (!long.TryParse(timestampHeader, out var unixTs))
            return Unauthorized(new { error = "Missing or invalid X-Webhook-Timestamp header." });

        var msgTime = DateTimeOffset.FromUnixTimeSeconds(unixTs);
        if (Math.Abs((DateTimeOffset.UtcNow - msgTime).TotalSeconds) > ReplayTolerance.TotalSeconds)
            return Unauthorized(new { error = "Webhook timestamp outside replay tolerance window." });

        // 2. Reject missing or invalid HMAC-SHA256 signature
        var secretKey = configuration["Webhooks:TestSecretKey"] ?? "whsec_default_gateway_secret_2026!";
        if (string.IsNullOrWhiteSpace(signature))
            return Unauthorized(new { error = "Missing X-Hub-Signature-256 header." });

        var expectedSignature = "sha256=" + Convert.ToHexString(
            new HMACSHA256(Encoding.UTF8.GetBytes(secretKey)).ComputeHash(Encoding.UTF8.GetBytes(rawBody))
        ).ToLowerInvariant();

        var sigBytes = Encoding.UTF8.GetBytes(signature);
        var expBytes = Encoding.UTF8.GetBytes(expectedSignature);
        if (sigBytes.Length != expBytes.Length || !CryptographicOperations.FixedTimeEquals(sigBytes, expBytes))
            return Unauthorized(new { error = "Invalid webhook signature." });

        // 3. Replay protection on X-Event-ID
        if (string.IsNullOrWhiteSpace(eventId))
            return BadRequest(new { error = "Missing X-Event-ID header." });

        if (!_seenEventIds.TryAdd(eventId, DateTime.UtcNow))
            return Conflict(new { error = "Duplicate webhook event ID (replay rejected)." });

        if (_seenEventIds.Count > MaxReplayCacheSize)
        {
            var cutoff = DateTime.UtcNow - ReplayTolerance;
            foreach (var kv in _seenEventIds)
            {
                if (kv.Value < cutoff) _seenEventIds.TryRemove(kv.Key, out _);
            }
        }

        object? parsedPayload;
        try { parsedPayload = JsonSerializer.Deserialize<JsonElement>(rawBody); }
        catch { parsedPayload = rawBody; }

        var entry = new ReceivedWebhookEvent(
            Id: Guid.NewGuid().ToString("N"),
            EventId: eventId,
            SignatureHeader: signature,
            IsSignatureValid: true,
            TimestampHeader: timestampHeader,
            Attempt: attempt ?? "1",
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
        var items = _receivedEvents
            .OrderByDescending(e => e.ReceivedAt)
            .Take(safeLimit)
            .ToList();

        return Ok(items);
    }

    [HttpPost("clear")]
    [Authorize(Roles = "Admin")]
    public IActionResult ClearReceivedWebhooks()
    {
        while (_receivedEvents.TryDequeue(out _)) { }
        _seenEventIds.Clear();
        return Ok(new { message = "Received webhook history cleared." });
    }
}
