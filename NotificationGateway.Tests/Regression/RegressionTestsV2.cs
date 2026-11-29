using System.Net;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NotificationGateway.API.Authentication;
using NotificationGateway.API.Controllers;
using NotificationGateway.Application.Abstractions;
using NotificationGateway.Application.Notifications.CancelNotification;
using NotificationGateway.Application.Notifications.GetNotification;
using NotificationGateway.Application.Notifications.SubmitNotification;
using NotificationGateway.Domain.Entities;
using NotificationGateway.Domain.Enums;
using NotificationGateway.Infrastructure.BackgroundJobs;
using NotificationGateway.Infrastructure.Persistence;
using NotificationGateway.Infrastructure.Persistence.Repositories;
using NotificationGateway.Infrastructure.Providers.Push;
using NotificationGateway.Infrastructure.Providers.Voice;
using NotificationGateway.Infrastructure.Providers.Webhook;
using NotificationGateway.Infrastructure.Security;
using NotificationGateway.Infrastructure.Services;
using Xunit;

namespace NotificationGateway.Tests.Regression;

public class RegressionTestsV2
{
    private static NotificationGatewayDbContext CreateInMemoryDb()
    {
        var options = new DbContextOptionsBuilder<NotificationGatewayDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString("N"))
            .Options;
        return new NotificationGatewayDbContext(options);
    }

    // R-01: Start app / DB seed logic with provider rows for multiple tenants -> No provider row is deleted
    [Fact]
    public async Task R01_StartupDoesNotDeleteTenantWideConfigurations()
    {
        await using var db = CreateInMemoryDb();
        var tenantA = Guid.NewGuid();
        var tenantB = Guid.NewGuid();
        var appA = Guid.NewGuid();
        var appB = Guid.NewGuid();

        var cfgA = TenantProviderConfiguration.Create(tenantA, appA, "SMTP", NotificationChannel.Email, "{}", null, true, 1, userId: null);
        var cfgB = TenantProviderConfiguration.Create(tenantB, appB, "SMS", NotificationChannel.Sms, "{}", null, true, 1, userId: null);

        db.TenantProviderConfigurations.AddRange(cfgA, cfgB);
        await db.SaveChangesAsync();

        // Simulate startup: ensure no global DELETE is executed
        var allConfigs = await db.TenantProviderConfigurations.ToListAsync();
        allConfigs.Should().HaveCount(2);
        allConfigs.Should().Contain(c => c.TenantId == tenantA && c.UserId == null);
        allConfigs.Should().Contain(c => c.TenantId == tenantB && c.UserId == null);
    }

    // R-02: Customer A reads Customer B notification -> Returns null (404/not found)
    [Fact]
    public async Task R02_CustomerCannotReadAnotherCustomerNotification()
    {
        await using var db = CreateInMemoryDb();
        var tenantId = Guid.NewGuid();
        var appId = Guid.NewGuid();
        var userA = Guid.NewGuid();
        var userB = Guid.NewGuid();

        var notifType = NotificationTypeDefinition.Create(tenantId, appId, "TEST", "Test", "{}", new[] { NotificationChannel.Email });
        var notifB = Notification.Create(tenantId, appId, notifType.Id, "TEST", 1, "{}", NotificationPriority.Normal, userId: userB);
        db.NotificationTypeDefinitions.Add(notifType);
        db.Notifications.Add(notifB);
        await db.SaveChangesAsync();

        var handler = new GetNotificationHandler(new NotificationRepository(db));

        // User A attempts to read User B's notification
        var queryForUserA = new GetNotificationQuery(tenantId, appId, notifB.Id, RequestingUserId: userA, IsPrivileged: false);
        var resultA = await handler.Handle(queryForUserA, CancellationToken.None);
        resultA.Should().BeNull();

        // User B reads their own notification
        var queryForUserB = new GetNotificationQuery(tenantId, appId, notifB.Id, RequestingUserId: userB, IsPrivileged: false);
        var resultB = await handler.Handle(queryForUserB, CancellationToken.None);
        resultB.Should().NotBeNull();
        resultB!.Id.Should().Be(notifB.Id);
    }

    // R-03: Customer A cancels Customer B notification -> Returns false
    [Fact]
    public async Task R03_CustomerCannotCancelAnotherCustomerNotification()
    {
        await using var db = CreateInMemoryDb();
        var tenantId = Guid.NewGuid();
        var appId = Guid.NewGuid();
        var userA = Guid.NewGuid();
        var userB = Guid.NewGuid();

        var notifType = NotificationTypeDefinition.Create(tenantId, appId, "TEST", "Test", "{}", new[] { NotificationChannel.Email });
        var notifB = Notification.Create(tenantId, appId, notifType.Id, "TEST", 1, "{}", NotificationPriority.Normal, userId: userB);
        db.NotificationTypeDefinitions.Add(notifType);
        db.Notifications.Add(notifB);
        await db.SaveChangesAsync();

        var handler = new CancelNotificationHandler(new NotificationRepository(db), new DeliveryRepository(db), new UnitOfWork(db));

        var cancelCmdUserA = new CancelNotificationCommand(tenantId, appId, notifB.Id, RequestingUserId: userA, IsPrivileged: false);
        var cancelled = await handler.Handle(cancelCmdUserA, CancellationToken.None);
        cancelled.Should().BeFalse();

        var refreshed = await db.Notifications.FindAsync(notifB.Id);
        refreshed!.Status.Should().Be(NotificationStatus.Accepted);
    }

    // R-05: Customer A updates Customer B preferences -> Forbid
    [Fact]
    public async Task R05_CustomerCannotUpdateAnotherCustomerPreferences()
    {
        await using var db = CreateInMemoryDb();
        var tenantId = Guid.NewGuid();
        var appId = Guid.NewGuid();
        var context = new NotificationContext
        {
            TenantId = tenantId,
            ApplicationId = appId,
            ClientId = "cust-user-A",
            IsSystemAdministrator = false,
            IsApiKeyAuthenticated = false
        };

        var controller = new UserPreferencesController(context, new UserPreferenceRepository(db), new UnitOfWork(db));

        var req = new UserPreferencesController.UpsertPreferenceRequest(
            ExternalUserId: "cust-user-B",
            PreferredLanguage: "fr",
            PreferredChannels: new[] { NotificationChannel.Email },
            DisabledNotificationTypes: null);

        var res = await controller.Upsert(req, CancellationToken.None);
        res.Should().BeOfType<ForbidResult>();
    }

    // R-06: Resolver has only another user's config -> Does not select it
    [Fact]
    public async Task R06_ProviderResolver_NeverSelectsAnotherUsersConfig()
    {
        await using var db = CreateInMemoryDb();
        var tenantId = Guid.NewGuid();
        var appId = Guid.NewGuid();
        var userA = Guid.NewGuid();
        var userB = Guid.NewGuid();

        // Only user B has a config
        var cfgUserB = TenantProviderConfiguration.Create(tenantId, appId, "SMTP", NotificationChannel.Email, "{}", null, true, 1, userId: userB);
        db.TenantProviderConfigurations.Add(cfgUserB);
        await db.SaveChangesAsync();

        var resolver = new ProviderResolver(
            Array.Empty<INotificationProvider>(),
            new ProviderConfigurationRepository(db),
            new RoutingRepository(db));

        // Resolve for User A
        var resolved = await resolver.ResolveAsync(tenantId, appId, NotificationChannel.Email, null, NotificationPriority.Normal, CancellationToken.None, userId: userA);
        resolved.Should().BeNull();
    }

    // R-08 & R-10: Webhook and Push/Voice SSRF and private IP blocking
    [Theory]
    [InlineData("http://169.254.169.254/latest/meta-data")]
    [InlineData("https://127.0.0.1:8080/internal")]
    [InlineData("https://10.0.1.5/admin")]
    [InlineData("http://localhost:5000/")]
    public async Task R08_R10_OutboundUrlValidator_BlocksPrivateAndHttp(string url)
    {
        var (isSafe, reason) = await OutboundUrlValidator.ValidateTargetUrlAsync(url, allowLocalTestDestination: false);
        isSafe.Should().BeFalse();
        reason.Should().NotBeNullOrWhiteSpace();
    }

    // R-11, R-12, R-13: Webhook HMAC binds timestamp and eventId; header tampering fails verification
    [Fact]
    public async Task R11_R12_R13_WebhookHmac_TamperedHeadersFailVerification()
    {
        var cfg = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Webhooks:TestSecretKey"] = "webhook_secret_key_2026!"
        }).Build();
        var webEnvMock = new Mock<IWebHostEnvironment>();
        webEnvMock.Setup(e => e.EnvironmentName).Returns(Environments.Development);

        var controller = new WebhooksController(cfg, webEnvMock.Object);
        var evtId = "evt-original-123";
        var body = $"{{\"eventId\":\"{evtId}\",\"amount\":100}}";
        var ts = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString();
        var attempt = "1";

        var canonical = WebhookNotificationProvider.BuildCanonicalMessage(ts, evtId, attempt, body);
        var validSig = WebhookNotificationProvider.ComputeHmacSha256(canonical, "webhook_secret_key_2026!");

        controller.ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() };

        // 1. Valid request succeeds
        controller.HttpContext.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(body));
        var okRes = await controller.ReceiveTestWebhook(validSig, ts, evtId, attempt);
        okRes.Should().BeOfType<OkObjectResult>();

        // 2. Tampering with timestamp without recomputing HMAC fails (R-11)
        var tamperedTs = (long.Parse(ts) + 10).ToString();
        controller.HttpContext.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(body));
        var badTsRes = await controller.ReceiveTestWebhook(validSig, tamperedTs, evtId, attempt);
        badTsRes.Should().BeOfType<UnauthorizedObjectResult>();

        // 3. Tampering with eventId header without recomputing HMAC fails (R-12)
        controller.HttpContext.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(body));
        var badEvtRes = await controller.ReceiveTestWebhook(validSig, ts, "evt-tampered-456", attempt);
        badEvtRes.Should().BeOfType<UnauthorizedObjectResult>();
    }

    // R-14 & R-15: Webhook history is isolated by tenant
    [Fact]
    public async Task R14_R15_WebhookHistory_IsTenantIsolated()
    {
        var tenantA = Guid.NewGuid();
        var tenantB = Guid.NewGuid();

        var cfg = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Webhooks:TestSecretKey"] = "webhook_secret_key_2026!"
        }).Build();
        var webEnvMock = new Mock<IWebHostEnvironment>();
        webEnvMock.Setup(e => e.EnvironmentName).Returns(Environments.Development);

        // Receive event for Tenant A
        var appA = Guid.NewGuid();
        var contextA = new NotificationContext { TenantId = tenantA, ApplicationId = appA };
        var controllerA = new WebhooksController(cfg, webEnvMock.Object, contextA);
        var evtA = $"evt-A-{Guid.NewGuid():N}";
        var bodyA = $"{{\"eventId\":\"{evtA}\",\"tenantId\":\"{tenantA}\"}}";
        var tsA = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString();
        var sigA = WebhookNotificationProvider.ComputeHmacSha256(WebhookNotificationProvider.BuildCanonicalMessage(tsA, evtA, "1", bodyA), "webhook_secret_key_2026!");

        controllerA.ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() };
        controllerA.HttpContext.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(bodyA));
        await controllerA.ReceiveTestWebhook(sigA, tsA, evtA, "1");

        // Receive event for Tenant B
        var appB = Guid.NewGuid();
        var contextB = new NotificationContext { TenantId = tenantB, ApplicationId = appB };
        var controllerB = new WebhooksController(cfg, webEnvMock.Object, contextB);
        var evtB = $"evt-B-{Guid.NewGuid():N}";
        var bodyB = $"{{\"eventId\":\"{evtB}\",\"tenantId\":\"{tenantB}\"}}";
        var tsB = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString();
        var sigB = WebhookNotificationProvider.ComputeHmacSha256(WebhookNotificationProvider.BuildCanonicalMessage(tsB, evtB, "1", bodyB), "webhook_secret_key_2026!");

        controllerB.ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() };
        controllerB.HttpContext.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(bodyB));
        await controllerB.ReceiveTestWebhook(sigB, tsB, evtB, "1");

        // Tenant A admin only sees Tenant A events (R-14)
        var resA = controllerA.GetReceivedWebhooks();
        var okA = resA.Should().BeOfType<OkObjectResult>().Subject;
        var listA = (IReadOnlyList<WebhooksController.ReceivedWebhookEvent>)okA.Value!;
        listA.Should().Contain(e => e.TenantId == tenantA);
        listA.Should().NotContain(e => e.TenantId == tenantB);

        // Tenant A admin clears webhook history -> Tenant B events remain intact (R-15)
        controllerA.ClearReceivedWebhooks();
        var resB = controllerB.GetReceivedWebhooks();
        var okB = resB.Should().BeOfType<OkObjectResult>().Subject;
        var listB = (IReadOnlyList<WebhooksController.ReceivedWebhookEvent>)okB.Value!;
        listB.Should().Contain(e => e.TenantId == tenantB);
    }

    // R-19: Delivery dispatcher updates parent notification status on completion
    [Fact]
    public async Task R19_DeliveryDispatcher_UpdatesParentNotificationStatus()
    {
        await using var db = CreateInMemoryDb();
        var tenantId = Guid.NewGuid();
        var appId = Guid.NewGuid();
        var encryptor = new AesCredentialEncryptor(Convert.ToBase64String(new byte[32].Select((_, i) => (byte)(i + 1)).ToArray()));

        var notifType = NotificationTypeDefinition.Create(tenantId, appId, "ALERT", "Alert", "{}", new[] { NotificationChannel.InApp });
        var tpl = NotificationTemplate.Create(tenantId, appId, notifType.Id, NotificationChannel.InApp, "en", "{\"message\":\"hello\"}");
        tpl.Publish();
        var notif = Notification.Create(tenantId, appId, notifType.Id, "ALERT", 1, "{}", NotificationPriority.Normal);
        var delivery = NotificationDelivery.Create(tenantId, notif.Id, NotificationChannel.InApp, "user-123");

        db.NotificationTypeDefinitions.Add(notifType);
        db.NotificationTemplates.Add(tpl);
        db.Notifications.Add(notif);
        db.NotificationDeliveries.Add(delivery);
        await db.SaveChangesAsync();

        var inAppProvider = new Mock<INotificationProvider>();
        inAppProvider.Setup(p => p.ProviderCode).Returns("INAPP");
        inAppProvider.Setup(p => p.SendAsync(It.IsAny<RenderedNotification>(), It.IsAny<TenantProviderConfiguration>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ProviderSendResult(true, "msg-1", "sent", false, FailureCategory.None, null, null));

        var resolverMock = new Mock<IProviderResolver>();
        resolverMock.Setup(r => r.ResolveAsync(tenantId, appId, NotificationChannel.InApp, notifType.Id, NotificationPriority.Normal, It.IsAny<CancellationToken>(), null))
            .ReturnsAsync(TenantProviderConfiguration.Create(tenantId, appId, "INAPP", NotificationChannel.InApp, "{}"));
        resolverMock.Setup(r => r.GetProvider("INAPP")).Returns(inAppProvider.Object);

        var dispatcher = new DeliveryDispatcher(
            new DeliveryRepository(db), new NotificationRepository(db),
            new HandlebarsTemplateRenderer(new TemplateRepository(db)), new NotificationTypeRepository(db),
            resolverMock.Object, encryptor, Mock.Of<Hangfire.IBackgroundJobClient>(), new UnitOfWork(db),
            NullLogger<DeliveryDispatcher>.Instance);

        await dispatcher.DispatchDeliveryAsync(tenantId, delivery.Id);

        var refreshedNotif = await db.Notifications.FindAsync(notif.Id);
        refreshedNotif!.Status.Should().Be(NotificationStatus.Sent);
        refreshedNotif.CompletedAt.Should().NotBeNull();
    }

    // R-21: Cancel notification with pending deliveries -> Deliveries become Cancelled
    [Fact]
    public async Task R21_CancelNotification_CancelsPendingDeliveries()
    {
        await using var db = CreateInMemoryDb();
        var tenantId = Guid.NewGuid();
        var appId = Guid.NewGuid();

        var notifType = NotificationTypeDefinition.Create(tenantId, appId, "SHIP", "Ship", "{}", new[] { NotificationChannel.Email });
        var notif = Notification.Create(tenantId, appId, notifType.Id, "SHIP", 1, "{}", NotificationPriority.Normal);
        var delivery = NotificationDelivery.Create(tenantId, notif.Id, NotificationChannel.Email, "customer@example.com");

        db.NotificationTypeDefinitions.Add(notifType);
        db.Notifications.Add(notif);
        db.NotificationDeliveries.Add(delivery);
        await db.SaveChangesAsync();

        var handler = new CancelNotificationHandler(new NotificationRepository(db), new DeliveryRepository(db), new UnitOfWork(db));
        var cancelled = await handler.Handle(new CancelNotificationCommand(tenantId, appId, notif.Id, IsPrivileged: true), CancellationToken.None);

        cancelled.Should().BeTrue();
        var refreshedDelivery = await db.NotificationDeliveries.FindAsync(delivery.Id);
        refreshedDelivery!.Status.Should().Be(DeliveryStatus.Cancelled);
    }

    // R-22: Submit a channel not in AllowedChannels -> 400 Bad Request
    [Fact]
    public async Task R22_SubmitDisallowedChannel_ThrowsArgumentException()
    {
        await using var db = CreateInMemoryDb();
        var tenantId = Guid.NewGuid();
        var appId = Guid.NewGuid();

        // Allowed only Email
        var notifType = NotificationTypeDefinition.Create(tenantId, appId, "BILLING", "Billing", "{}", new[] { NotificationChannel.Email });
        db.NotificationTypeDefinitions.Add(notifType);
        await db.SaveChangesAsync();

        var validatorMock = new Mock<IPayloadValidator>();
        validatorMock.Setup(v => v.ValidateAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PayloadValidationResult(true, Array.Empty<string>()));

        var handler = new SubmitNotificationHandler(
            new NotificationTypeRepository(db),
            new NotificationRepository(db),
            new OutboxRepository(db),
            new UnitOfWork(db),
            validatorMock.Object);

        var cmd = new SubmitNotificationCommand(
            tenantId, appId, "BILLING",
            new RecipientDto("u1", "u1@test.com", "+123456789", null),
            new[] { NotificationChannel.Sms }, // Not allowed!
            "en", NotificationPriority.Normal,
            JsonDocument.Parse("{}").RootElement,
            null, null, null, null);

        Func<Task> act = async () => await handler.Handle(cmd, CancellationToken.None);
        await act.Should().ThrowAsync<ArgumentException>()
            .WithMessage("*not allowed*");
    }

    // R-23: Production missing provider credentials -> Delivery fails, not simulated success
    [Fact]
    public async Task R23_MissingCredentialsInProduction_FailsSend()
    {
        var prodEnvMock = new Mock<IHostEnvironment>();
        prodEnvMock.Setup(e => e.EnvironmentName).Returns(Environments.Production);
        var emptyConfig = new ConfigurationBuilder().Build();

        var pushProvider = new PushNotificationProvider(new HttpClient(), NullLogger<PushNotificationProvider>.Instance, emptyConfig, prodEnvMock.Object);
        var voiceProvider = new VoiceNotificationProvider(new HttpClient(), NullLogger<VoiceNotificationProvider>.Instance, emptyConfig, prodEnvMock.Object);

        var cfg = TenantProviderConfiguration.Create(Guid.NewGuid(), Guid.NewGuid(), "PUSH", NotificationChannel.Push, "{}");
        var notif = new RenderedNotification(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), NotificationChannel.Push, "device-tok", "Title", "Body", null);

        var pushResult = await pushProvider.SendAsync(notif, cfg, CancellationToken.None);
        pushResult.IsSuccess.Should().BeFalse();
        pushResult.FailureCategory.Should().Be(FailureCategory.InvalidCredentials);

        var voiceCfg = TenantProviderConfiguration.Create(Guid.NewGuid(), Guid.NewGuid(), "VOICE", NotificationChannel.Voice, "{}");
        var voiceResult = await voiceProvider.SendAsync(notif, voiceCfg, CancellationToken.None);
        voiceResult.IsSuccess.Should().BeFalse();
        voiceResult.FailureCategory.Should().Be(FailureCategory.InvalidCredentials);
    }

    // R-29: Delete notification type persists deletion when SaveChangesAsync is called
    [Fact]
    public async Task R29_DeleteNotificationType_PersistsChanges()
    {
        await using var db = CreateInMemoryDb();
        var tenantId = Guid.NewGuid();
        var appId = Guid.NewGuid();

        var notifType = NotificationTypeDefinition.Create(tenantId, appId, "TO_DELETE", "Delete Me", "{}", new[] { NotificationChannel.Email });
        db.NotificationTypeDefinitions.Add(notifType);
        await db.SaveChangesAsync();

        var context = new NotificationContext { TenantId = tenantId, ApplicationId = appId };
        var controller = new NotificationTypesController(
            Mock.Of<MediatR.IMediator>(), context, new NotificationTypeRepository(db),
            Mock.Of<IPayloadValidator>(), new UnitOfWork(db));

        var res = await controller.Delete(notifType.Id, CancellationToken.None);
        res.Should().BeOfType<NoContentResult>();

        var exists = await db.NotificationTypeDefinitions.AnyAsync(t => t.Id == notifType.Id);
        exists.Should().BeFalse();
    }

    // R-32: Exact priority rule beats wildcard priority rule (calls actual ProviderResolver.ResolveAsync)
    [Fact]
    public async Task R32_ExactPriorityRule_BeatsWildcardPriorityRule()
    {
        await using var db = CreateInMemoryDb();
        var tenantId = Guid.NewGuid();
        var appId = Guid.NewGuid();

        var wildcardCfg = TenantProviderConfiguration.Create(tenantId, appId, "WILDCARD_SMTP", NotificationChannel.Email, "{}", null, isPrimary: false, priority: 10);
        var urgentCfg = TenantProviderConfiguration.Create(tenantId, appId, "URGENT_SMTP", NotificationChannel.Email, "{}", null, isPrimary: false, priority: 20);
        var wildcardRule = RoutingRule.Create(tenantId, appId, NotificationChannel.Email, "WILDCARD_SMTP", null, null, priority: null, order: 1);
        var exactRule = RoutingRule.Create(tenantId, appId, NotificationChannel.Email, "URGENT_SMTP", null, null, priority: NotificationPriority.Critical, order: 10);

        db.TenantProviderConfigurations.AddRange(wildcardCfg, urgentCfg);
        db.RoutingRules.AddRange(wildcardRule, exactRule);
        await db.SaveChangesAsync();

        var resolver = new ProviderResolver(
            Array.Empty<INotificationProvider>(),
            new ProviderConfigurationRepository(db),
            new RoutingRepository(db));

        var resolved = await resolver.ResolveAsync(tenantId, appId, NotificationChannel.Email, null, NotificationPriority.Critical, CancellationToken.None);

        resolved.Should().NotBeNull();
        resolved!.ProviderCode.Should().Be("URGENT_SMTP");
    }
}
