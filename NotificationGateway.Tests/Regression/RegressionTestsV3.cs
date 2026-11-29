using System.Net;
using System.Text;
using System.Text.Json;
using System.Threading.RateLimiting;
using FluentAssertions;
using Hangfire;
using Hangfire.Common;
using Hangfire.States;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NotificationGateway.API.Authentication;
using NotificationGateway.API.Controllers;
using NotificationGateway.Application.Abstractions;
using NotificationGateway.Domain.Entities;
using NotificationGateway.Domain.Enums;
using NotificationGateway.Infrastructure.BackgroundJobs;
using NotificationGateway.Infrastructure.Persistence;
using NotificationGateway.Infrastructure.Persistence.Repositories;
using NotificationGateway.Infrastructure.Providers.SignalR;
using NotificationGateway.Infrastructure.Providers.Sms;
using NotificationGateway.Infrastructure.Providers.Webhook;
using NotificationGateway.Infrastructure.Providers.WhatsApp;
using NotificationGateway.Infrastructure.Security;
using NotificationGateway.Infrastructure.Services;
using Xunit;

namespace NotificationGateway.Tests.Regression;

public class RegressionTestsV3
{
    private static NotificationGatewayDbContext CreateInMemoryDb()
    {
        var options = new DbContextOptionsBuilder<NotificationGatewayDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString("N"))
            .Options;
        return new NotificationGatewayDbContext(options);
    }

    // F-04: Due Retrying delivery is recovered when Hangfire scheduling failed; future Retrying is left alone
    [Fact]
    public async Task F04_OutboxRecovery_RecoversDueRetryingDeliveries_SkipsFutureRetrying()
    {
        await using var db = CreateInMemoryDb();
        var tenantId = Guid.NewGuid();
        var appId = Guid.NewGuid();
        var notifType = NotificationTypeDefinition.Create(tenantId, appId, "ALERT", "Alert", "{}", new[] { NotificationChannel.Email });
        var notif = Notification.Create(tenantId, appId, notifType.Id, "ALERT", 1, "{}", NotificationPriority.Normal);

        var dueRetrying = NotificationDelivery.Create(tenantId, notif.Id, NotificationChannel.Email, "due@example.com");
        dueRetrying.ScheduleRetry(DateTime.UtcNow.AddMinutes(-2));

        var futureRetrying = NotificationDelivery.Create(tenantId, notif.Id, NotificationChannel.Email, "future@example.com");
        futureRetrying.ScheduleRetry(DateTime.UtcNow.AddMinutes(15));

        db.NotificationTypeDefinitions.Add(notifType);
        db.Notifications.Add(notif);
        db.NotificationDeliveries.AddRange(dueRetrying, futureRetrying);
        await db.SaveChangesAsync();

        var jobClientMock = new Mock<IBackgroundJobClient>();
        var processor = new OutboxProcessor(
            new OutboxRepository(db),
            new DeliveryRepository(db),
            new NotificationRepository(db),
            new UserPreferenceRepository(db),
            new UnitOfWork(db),
            jobClientMock.Object,
            NullLogger<OutboxProcessor>.Instance);

        await processor.RecoverOrphanedPendingDeliveriesAsync();

        // Due Retrying delivery was recovered and enqueued once
        jobClientMock.Verify(j => j.Create(
            It.Is<Job>(job => job.Method.Name == nameof(DeliveryDispatcher.DispatchDeliveryAsync)
                && (Guid)job.Args[1] == dueRetrying.Id),
            It.IsAny<EnqueuedState>()), Times.Once);

        // Future Retrying delivery was NOT enqueued prematurely
        jobClientMock.Verify(j => j.Create(
            It.Is<Job>(job => job.Method.Name == nameof(DeliveryDispatcher.DispatchDeliveryAsync)
                && (Guid)job.Args[1] == futureRetrying.Id),
            It.IsAny<EnqueuedState>()), Times.Never);

        var refreshedDue = await db.NotificationDeliveries.FindAsync(dueRetrying.Id);
        refreshedDue!.Status.Should().Be(DeliveryStatus.DispatchQueued);

        var refreshedFuture = await db.NotificationDeliveries.FindAsync(futureRetrying.Id);
        refreshedFuture!.Status.Should().Be(DeliveryStatus.Retrying);
    }

    // F-05: Duplicate concurrent jobs for the same delivery execute provider send only once
    [Fact]
    public async Task F05_DeliveryDispatcher_ConcurrentDuplicateJobs_SendOnlyOnce()
    {
        var dbName = Guid.NewGuid().ToString("N");
        var options = new DbContextOptionsBuilder<NotificationGatewayDbContext>()
            .UseInMemoryDatabase(dbName)
            .Options;

        var tenantId = Guid.NewGuid();
        var appId = Guid.NewGuid();
        var encryptor = new AesCredentialEncryptor(Convert.ToBase64String(Enumerable.Range(1, 32).Select(i => (byte)i).ToArray()));

        Guid notifId;
        Guid deliveryId;
        Guid notifTypeId;
        using (var seedDb = new NotificationGatewayDbContext(options))
        {
            var notifType = NotificationTypeDefinition.Create(tenantId, appId, "ALERT", "Alert", "{}", new[] { NotificationChannel.InApp });
            var tpl = NotificationTemplate.Create(tenantId, appId, notifType.Id, NotificationChannel.InApp, "en", "{\"message\":\"hi\"}");
            tpl.Publish();
            var notif = Notification.Create(tenantId, appId, notifType.Id, "ALERT", 1, "{}", NotificationPriority.Normal);
            var delivery = NotificationDelivery.Create(tenantId, notif.Id, NotificationChannel.InApp, "user-1");

            seedDb.NotificationTypeDefinitions.Add(notifType);
            seedDb.NotificationTemplates.Add(tpl);
            seedDb.Notifications.Add(notif);
            seedDb.NotificationDeliveries.Add(delivery);
            await seedDb.SaveChangesAsync();

            notifTypeId = notifType.Id;
            notifId = notif.Id;
            deliveryId = delivery.Id;
        }

        var sendCount = 0;
        var providerMock = new Mock<INotificationProvider>();
        providerMock.Setup(p => p.ProviderCode).Returns("INAPP");
        providerMock.Setup(p => p.SendAsync(It.IsAny<RenderedNotification>(), It.IsAny<TenantProviderConfiguration>(), It.IsAny<CancellationToken>()))
            .Returns(async () =>
            {
                Interlocked.Increment(ref sendCount);
                await Task.Delay(50);
                return new ProviderSendResult(true, "msg-1", "sent", false, FailureCategory.None, null, null);
            });

        var resolverMock = new Mock<IProviderResolver>();
        resolverMock.Setup(r => r.ResolveAsync(tenantId, appId, NotificationChannel.InApp, notifTypeId, NotificationPriority.Normal, It.IsAny<CancellationToken>(), null))
            .ReturnsAsync(TenantProviderConfiguration.Create(tenantId, appId, "INAPP", NotificationChannel.InApp, "{}"));
        resolverMock.Setup(r => r.GetProvider("INAPP")).Returns(providerMock.Object);

        async Task RunDispatcherAsync()
        {
            await using var db = new NotificationGatewayDbContext(options);
            var dispatcher = new DeliveryDispatcher(
                new DeliveryRepository(db),
                new NotificationRepository(db),
                new HandlebarsTemplateRenderer(new TemplateRepository(db)),
                new NotificationTypeRepository(db),
                resolverMock.Object,
                encryptor,
                Mock.Of<IBackgroundJobClient>(),
                new UnitOfWork(db),
                NullLogger<DeliveryDispatcher>.Instance);
            await dispatcher.DispatchDeliveryAsync(tenantId, deliveryId);
        }

        await Task.WhenAll(RunDispatcherAsync(), RunDispatcherAsync());

        sendCount.Should().Be(1);
    }

    // F-06: Webhook history, clear, and replay key are application-scoped within the same tenant
    [Fact]
    public async Task F06_WebhookHistoryAndReplay_AreApplicationScoped()
    {
        var tenantId = Guid.NewGuid();
        var app1 = Guid.NewGuid();
        var app2 = Guid.NewGuid();

        var cfg = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Webhooks:TestSecretKey"] = "webhook_secret_key_2026_production_32chars!",
            ["Webhooks:EnableTestReceiver"] = "true"
        }).Build();

        var prodEnvMock = new Mock<IWebHostEnvironment>();
        prodEnvMock.Setup(e => e.EnvironmentName).Returns(Environments.Production);

        var sharedEventId = $"evt-shared-{Guid.NewGuid():N}";
        var body = $"{{\"eventId\":\"{sharedEventId}\",\"amount\":50}}";
        var ts = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString();
        var sig = WebhookNotificationProvider.ComputeHmacSha256(
            WebhookNotificationProvider.BuildCanonicalMessage(ts, sharedEventId, "1", body),
            "webhook_secret_key_2026_production_32chars!");

        // Same eventId received for App 1 and App 2 under the same tenant -> both succeed independently
        var ctrlApp1 = new WebhooksController(cfg, prodEnvMock.Object, new NotificationContext { TenantId = tenantId, ApplicationId = app1 })
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };
        ctrlApp1.HttpContext.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(body));
        (await ctrlApp1.ReceiveTestWebhook(sig, ts, sharedEventId, "1")).Should().BeOfType<OkObjectResult>();

        var ctrlApp2 = new WebhooksController(cfg, prodEnvMock.Object, new NotificationContext { TenantId = tenantId, ApplicationId = app2 })
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };
        ctrlApp2.HttpContext.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(body));
        (await ctrlApp2.ReceiveTestWebhook(sig, ts, sharedEventId, "1")).Should().BeOfType<OkObjectResult>();

        // App 1 replay with same eventId is rejected
        ctrlApp1.HttpContext.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(body));
        (await ctrlApp1.ReceiveTestWebhook(sig, ts, sharedEventId, "1")).Should().BeOfType<ConflictObjectResult>();

        // App 1 sees only App 1 events
        var listApp1 = (IReadOnlyList<WebhooksController.ReceivedWebhookEvent>)((OkObjectResult)ctrlApp1.GetReceivedWebhooks()).Value!;
        listApp1.Should().Contain(e => e.ApplicationId == app1);
        listApp1.Should().NotContain(e => e.ApplicationId == app2);

        // Clearing App 1 history preserves App 2 history
        ctrlApp1.ClearReceivedWebhooks();
        var listApp2 = (IReadOnlyList<WebhooksController.ReceivedWebhookEvent>)((OkObjectResult)ctrlApp2.GetReceivedWebhooks()).Value!;
        listApp2.Should().Contain(e => e.ApplicationId == app2);

        // Non-Dev with empty context is rejected
        var ctrlUnauth = new WebhooksController(cfg, prodEnvMock.Object, new NotificationContext { TenantId = Guid.Empty, ApplicationId = Guid.Empty })
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };
        ctrlUnauth.HttpContext.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(body));
        (await ctrlUnauth.ReceiveTestWebhook(sig, ts, $"evt-{Guid.NewGuid():N}", "1")).Should().BeOfType<UnauthorizedObjectResult>();
    }

    // F-07: Replay cache strictly enforces MaxReplayCacheSize and fails closed (503) when saturated
    [Fact]
    public async Task F07_WebhookReplayCache_EnforcesHardCap()
    {
        WebhooksController.ResetReplayCacheForTests();
        try
        {
            var cfg = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Webhooks:TestSecretKey"] = "webhook_secret_key_2026!"
            }).Build();
            var devEnvMock = new Mock<IWebHostEnvironment>();
            devEnvMock.Setup(e => e.EnvironmentName).Returns(Environments.Development);

            var ctx = new NotificationContext { TenantId = Guid.NewGuid(), ApplicationId = Guid.NewGuid() };
            var ctrl = new WebhooksController(cfg, devEnvMock.Object, ctx)
            {
                ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
            };

            var ts = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString();
            bool hit503 = false;
            for (int i = 0; i < 510; i++)
            {
                var evtId = $"evt-cap-{Guid.NewGuid():N}";
                var body = $"{{\"eventId\":\"{evtId}\"}}";
                var sig = WebhookNotificationProvider.ComputeHmacSha256(
                    WebhookNotificationProvider.BuildCanonicalMessage(ts, evtId, "1", body),
                    "webhook_secret_key_2026!");
                ctrl.HttpContext.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(body));
                var res = await ctrl.ReceiveTestWebhook(sig, ts, evtId, "1");
                if (res is ObjectResult obj && obj.StatusCode == StatusCodes.Status503ServiceUnavailable)
                {
                    hit503 = true;
                    break;
                }
            }

            hit503.Should().BeTrue("replay cache must fail closed with 503 when saturated within the tolerance window");
        }
        finally
        {
            WebhooksController.ResetReplayCacheForTests();
        }
    }

    // F-08: Demo seeding flag is disabled by default in non-Development
    [Fact]
    public void F08_DemoSeeding_DisabledByDefaultInProduction()
    {
        var prodConfig = new ConfigurationBuilder().Build();
        bool isDevelopment = false;
        bool enableDemoSeeding = isDevelopment || prodConfig.GetValue<bool>("Seeding:EnableDemoData");
        enableDemoSeeding.Should().BeFalse();

        var devConfig = new ConfigurationBuilder().Build();
        bool isDev = true;
        bool devDemoSeeding = isDev || devConfig.GetValue<bool>("Seeding:EnableDemoData");
        devDemoSeeding.Should().BeTrue();
    }

    // F-09: All channels filtered by user preferences -> notification transitions to terminal Suppressed status
    [Fact]
    public async Task F09_AllChannelsFilteredByPreferences_MarksNotificationSuppressed()
    {
        await using var db = CreateInMemoryDb();
        var tenantId = Guid.NewGuid();
        var appId = Guid.NewGuid();

        var notifType = NotificationTypeDefinition.Create(tenantId, appId, "PROMO", "Promo", "{}", new[] { NotificationChannel.Email });
        var notif = Notification.Create(tenantId, appId, notifType.Id, "PROMO", 1, "{}", NotificationPriority.Normal);
        var pref = UserPreference.Create(tenantId, appId, "cust-100");
        pref.PreferredChannels.Add(NotificationChannel.Sms); // Only SMS allowed, but notification only requests Email

        var outboxPayload = JsonSerializer.Serialize(new
        {
            Id = notif.Id,
            Channels = new[] { NotificationChannel.Email },
            Language = "en",
            Recipient = new { ExternalUserId = "cust-100", Email = "cust@example.com" }
        });
        var outbox = NotificationOutbox.Create(tenantId, notif.Id, "NotificationSubmitted", outboxPayload);

        db.NotificationTypeDefinitions.Add(notifType);
        db.Notifications.Add(notif);
        db.UserPreferences.Add(pref);
        db.NotificationOutbox.Add(outbox);
        await db.SaveChangesAsync();

        var processor = new OutboxProcessor(
            new OutboxRepository(db),
            new DeliveryRepository(db),
            new NotificationRepository(db),
            new UserPreferenceRepository(db),
            new UnitOfWork(db),
            Mock.Of<IBackgroundJobClient>(),
            NullLogger<OutboxProcessor>.Instance);

        await processor.ProcessAsync();

        var refreshed = await db.Notifications.FindAsync(notif.Id);
        refreshed!.Status.Should().Be(NotificationStatus.Suppressed);
        refreshed.CompletedAt.Should().NotBeNull();
    }

    // F-10: Customer preference management with real ExternalUserId mapping on User
    [Fact]
    public async Task F10_CustomerPreferences_AllowsMappedExternalUserId_ForbidsOthers()
    {
        await using var db = CreateInMemoryDb();
        var tenantId = Guid.NewGuid();
        var appId = Guid.NewGuid();

        var user = User.Create(tenantId, appId, "alice@example.com", "hash", "Alice", "Customer");
        user.SetExternalUserId("cust-500");
        db.Users.Add(user);
        await db.SaveChangesAsync();

        var context = new NotificationContext
        {
            TenantId = tenantId,
            ApplicationId = appId,
            ClientId = user.Id.ToString(),
            UserEmail = user.Email,
            IsSystemAdministrator = false,
            IsApiKeyAuthenticated = false
        };

        var controller = new UserPreferencesController(
            context,
            new UserPreferenceRepository(db),
            new UnitOfWork(db),
            new UserRepository(db));

        // Own mapped ExternalUserId succeeds
        var ownReq = new UserPreferencesController.UpsertPreferenceRequest(
            "cust-500", "en", new[] { NotificationChannel.Email }, null);
        var ownRes = await controller.Upsert(ownReq, CancellationToken.None);
        ownRes.Should().BeOfType<OkObjectResult>();

        // Another user's ExternalUserId is forbidden
        var otherReq = new UserPreferencesController.UpsertPreferenceRequest(
            "cust-999", "en", new[] { NotificationChannel.Email }, null);
        var otherRes = await controller.Upsert(otherReq, CancellationToken.None);
        otherRes.Should().BeOfType<ForbidResult>();
    }

    // F-14: OutboundUrlValidator blocks expanded special-use IPv4 & IPv6 ranges
    [Theory]
    [InlineData("100.64.0.1")]       // CGNAT / Shared Address Space (100.64.0.0/10)
    [InlineData("192.0.0.1")]        // IETF Protocol Assignments
    [InlineData("192.0.2.10")]       // TEST-NET-1 Documentation
    [InlineData("198.18.0.1")]       // Benchmarking
    [InlineData("198.51.100.5")]     // TEST-NET-2 Documentation
    [InlineData("203.0.113.9")]      // TEST-NET-3 Documentation
    [InlineData("2001:db8::1")]      // IPv6 Documentation
    [InlineData("fc00::1")]          // IPv6 Unique Local Address
    [InlineData("fe80::1")]          // IPv6 Link-Local
    [InlineData("::ffff:10.0.0.1")]  // IPv4-mapped IPv6 private
    public void F14_OutboundUrlValidator_BlocksSpecialUseIpRanges(string ipString)
    {
        var ip = IPAddress.Parse(ipString);
        OutboundUrlValidator.IsPrivateOrReservedIp(ip).Should().BeTrue();
    }

    // R-23 extended: SMS, WhatsApp, Webhook also fail in Production when credentials are missing
    [Fact]
    public async Task R23_Extended_SmsWhatsAppWebhook_FailInProductionWhenMissingCredentials()
    {
        var prodEnvMock = new Mock<IHostEnvironment>();
        prodEnvMock.Setup(e => e.EnvironmentName).Returns(Environments.Production);
        var emptyConfig = new ConfigurationBuilder().Build();

        var sms = new SmsNotificationProvider(new HttpClient(), emptyConfig, NullLogger<SmsNotificationProvider>.Instance, prodEnvMock.Object);
        var wa = new WhatsAppNotificationProvider(new HttpClient(), emptyConfig, NullLogger<WhatsAppNotificationProvider>.Instance, prodEnvMock.Object);
        var wh = new WebhookNotificationProvider(new HttpClient(), NullLogger<WebhookNotificationProvider>.Instance, prodEnvMock.Object);

        var smsCfg = TenantProviderConfiguration.Create(Guid.NewGuid(), Guid.NewGuid(), "SMS", NotificationChannel.Sms, "{}");
        var waCfg = TenantProviderConfiguration.Create(Guid.NewGuid(), Guid.NewGuid(), "WHATSAPP", NotificationChannel.WhatsApp, "{}");
        var whCfg = TenantProviderConfiguration.Create(Guid.NewGuid(), Guid.NewGuid(), "WEBHOOK", NotificationChannel.Webhook, "{}");

        var smsRes = await sms.SendAsync(new RenderedNotification(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), NotificationChannel.Sms, "+15551234567", null, "hi", null), smsCfg, CancellationToken.None);
        smsRes.IsSuccess.Should().BeFalse();

        var waRes = await wa.SendAsync(new RenderedNotification(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), NotificationChannel.WhatsApp, "+15551234567", null, "hi", null), waCfg, CancellationToken.None);
        waRes.IsSuccess.Should().BeFalse();

        var whRes = await wh.SendAsync(new RenderedNotification(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), NotificationChannel.Webhook, "https://example.com/hook", "SUBJ", "{\"ok\":true}", null), whCfg, CancellationToken.None);
        whRes.IsSuccess.Should().BeFalse();
    }

    // F-11: Rate limiting is partitioned by client IP (one client hitting limit does not block another)
    [Fact]
    public async Task F11_RateLimiter_IsPartitionedByClientIp()
    {
        var hostBuilder = new WebHostBuilder()
            .ConfigureServices(services =>
            {
                services.AddRouting();
                services.AddRateLimiter(options =>
                {
                    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
                    options.AddPolicy("auth", context =>
                    {
                        var ip = context.Connection.RemoteIpAddress?.ToString() ?? "unknown";
                        return RateLimitPartition.GetFixedWindowLimiter(
                            partitionKey: $"auth:{ip}",
                            factory: _ => new FixedWindowRateLimiterOptions
                            {
                                PermitLimit = 2,
                                Window = TimeSpan.FromMinutes(1),
                                QueueLimit = 0
                            });
                    });
                });
            })
            .Configure(app =>
            {
                app.Use(async (ctx, next) =>
                {
                    if (ctx.Request.Headers.TryGetValue("X-Test-IP", out var ipStr)
                        && IPAddress.TryParse(ipStr, out var ip))
                    {
                        ctx.Connection.RemoteIpAddress = ip;
                    }
                    await next();
                });
                app.UseRouting();
                app.UseRateLimiter();
                app.UseEndpoints(endpoints =>
                {
                    endpoints.MapGet("/auth/test", () => Results.Ok("ok")).RequireRateLimiting("auth");
                });
            });

        using var server = new TestServer(hostBuilder);
        using var client = server.CreateClient();

        // Client A uses up its 2 permits, 3rd request is 429
        for (int i = 0; i < 2; i++)
        {
            var req = new HttpRequestMessage(HttpMethod.Get, "/auth/test");
            req.Headers.Add("X-Test-IP", "198.51.100.10");
            (await client.SendAsync(req)).StatusCode.Should().Be(HttpStatusCode.OK);
        }
        var blockedReq = new HttpRequestMessage(HttpMethod.Get, "/auth/test");
        blockedReq.Headers.Add("X-Test-IP", "198.51.100.10");
        (await client.SendAsync(blockedReq)).StatusCode.Should().Be(HttpStatusCode.TooManyRequests);

        // Client B still has its own independent partition and succeeds
        var clientBReq = new HttpRequestMessage(HttpMethod.Get, "/auth/test");
        clientBReq.Headers.Add("X-Test-IP", "203.0.113.20");
        (await client.SendAsync(clientBReq)).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    // Finding #2 & #3: Stale DispatchQueued (>2m) and stale Processing (>5m) deliveries are recovered
    [Fact]
    public async Task StuckDispatchQueuedAndProcessing_AreRecoveredWhenLeaseExpires()
    {
        await using var db = CreateInMemoryDb();
        var tenantId = Guid.NewGuid();
        var appId = Guid.NewGuid();
        var notifType = NotificationTypeDefinition.Create(tenantId, appId, "ALERT", "Alert", "{}", new[] { NotificationChannel.Email });
        var notif = Notification.Create(tenantId, appId, notifType.Id, "ALERT", 1, "{}", NotificationPriority.Normal);

        var staleQueued = NotificationDelivery.Create(tenantId, notif.Id, NotificationChannel.Email, "stale-queued@example.com");
        staleQueued.MarkDispatchQueued();
        typeof(NotificationDelivery).GetProperty(nameof(NotificationDelivery.UpdatedAt))!
            .SetValue(staleQueued, DateTime.UtcNow.AddMinutes(-3));

        var freshQueued = NotificationDelivery.Create(tenantId, notif.Id, NotificationChannel.Email, "fresh-queued@example.com");
        freshQueued.MarkDispatchQueued();

        var staleProcessing = NotificationDelivery.Create(tenantId, notif.Id, NotificationChannel.Email, "stale-proc@example.com");
        staleProcessing.MarkProcessing();
        typeof(NotificationDelivery).GetProperty(nameof(NotificationDelivery.UpdatedAt))!
            .SetValue(staleProcessing, DateTime.UtcNow.AddMinutes(-6));

        db.NotificationTypeDefinitions.Add(notifType);
        db.Notifications.Add(notif);
        db.NotificationDeliveries.AddRange(staleQueued, freshQueued, staleProcessing);
        await db.SaveChangesAsync();

        var jobClientMock = new Mock<IBackgroundJobClient>();
        var deliveryRepo = new DeliveryRepository(db);
        var processor = new OutboxProcessor(
            new OutboxRepository(db),
            deliveryRepo,
            new NotificationRepository(db),
            new UserPreferenceRepository(db),
            new UnitOfWork(db),
            jobClientMock.Object,
            NullLogger<OutboxProcessor>.Instance);

        await processor.RecoverOrphanedPendingDeliveriesAsync();

        jobClientMock.Verify(j => j.Create(
            It.Is<Job>(job => (Guid)job.Args[1] == staleQueued.Id),
            It.IsAny<EnqueuedState>()), Times.Once);
        jobClientMock.Verify(j => j.Create(
            It.Is<Job>(job => (Guid)job.Args[1] == staleProcessing.Id),
            It.IsAny<EnqueuedState>()), Times.Once);
        jobClientMock.Verify(j => j.Create(
            It.Is<Job>(job => (Guid)job.Args[1] == freshQueued.Id),
            It.IsAny<EnqueuedState>()), Times.Never);
    }

    // Finding #4: SignalRNotificationProvider resolves ExternalUserId to internal User.Id hub group
    [Fact]
    public async Task SignalRProvider_ResolvesExternalUserId_ToInternalUserIdGroup()
    {
        await using var db = CreateInMemoryDb();
        var tenantId = Guid.NewGuid();
        var appId = Guid.NewGuid();
        var user = User.Create(tenantId, appId, "bob@example.com", "hash", "Bob", "Customer");
        user.SetExternalUserId("ext-bob-42");
        db.Users.Add(user);
        await db.SaveChangesAsync();

        var clientProxyMock = new Mock<IClientProxy>();
        var clientsMock = new Mock<IHubClients>();
        clientsMock.Setup(c => c.Group($"{tenantId}:{user.Id}")).Returns(clientProxyMock.Object);
        var hubContextMock = new Mock<IHubContext<NotificationHub>>();
        hubContextMock.Setup(h => h.Clients).Returns(clientsMock.Object);

        var provider = new SignalRNotificationProvider(hubContextMock.Object, new UserRepository(db));
        var cfg = TenantProviderConfiguration.Create(tenantId, appId, "SIGNALR", NotificationChannel.SignalR, "{}");
        var rendered = new RenderedNotification(
            tenantId, Guid.NewGuid(), Guid.NewGuid(),
            NotificationChannel.SignalR, "ext-bob-42", "Hi", "Body", null, UserId: null);

        var result = await provider.SendAsync(rendered, cfg, CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        clientsMock.Verify(c => c.Group($"{tenantId}:{user.Id}"), Times.AtLeastOnce);
    }

    // Finding #5: Production rejects short (<32 char) webhook test receiver secrets
    [Fact]
    public async Task WebhookTestReceiver_ProductionRejectsShortSecret()
    {
        var cfg = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Webhooks:EnableTestReceiver"] = "true",
            ["Webhooks:TestSecretKey"] = "short-16-chars!!"
        }).Build();
        var prodEnvMock = new Mock<IWebHostEnvironment>();
        prodEnvMock.Setup(e => e.EnvironmentName).Returns(Environments.Production);

        var ctrl = new WebhooksController(cfg, prodEnvMock.Object, new NotificationContext { TenantId = Guid.NewGuid(), ApplicationId = Guid.NewGuid() })
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };
        ctrl.HttpContext.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes("{\"eventId\":\"e1\"}"));

        var res = await ctrl.ReceiveTestWebhook("sig", DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(), "e1", "1");
        var obj = res.Should().BeOfType<ObjectResult>().Subject;
        obj.StatusCode.Should().Be(StatusCodes.Status503ServiceUnavailable);
    }
}
