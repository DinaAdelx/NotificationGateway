using System.Reflection;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Hangfire;
using MediatR;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NotificationGateway.API.Authentication;
using NotificationGateway.API.Controllers;
using NotificationGateway.API.Middleware;
using NotificationGateway.Application.Abstractions;
using NotificationGateway.Application.Notifications.GetNotification;
using NotificationGateway.Application.Users.RegisterUser;
using NotificationGateway.Domain.Entities;
using NotificationGateway.Domain.Enums;
using NotificationGateway.Infrastructure.BackgroundJobs;
using NotificationGateway.Infrastructure.Persistence;
using NotificationGateway.Infrastructure.Persistence.Repositories;
using NotificationGateway.Infrastructure.Providers.SignalR;
using NotificationGateway.Infrastructure.Providers.Webhook;
using NotificationGateway.Infrastructure.Security;
using NotificationGateway.Infrastructure.Services;

namespace NotificationGateway.Tests.Security;

public class SecurityAndReliabilityTests
{
    private static NotificationGatewayDbContext CreateInMemoryDb()
    {
        var opts = new DbContextOptionsBuilder<NotificationGatewayDbContext>()
            .UseInMemoryDatabase($"SecTestDb_{Guid.NewGuid()}")
            .Options;
        return new NotificationGatewayDbContext(opts);
    }

    // NG-02: Public self-registration cannot assign Admin role
    [Fact]
    public async Task PublicRegistration_ForcesCustomerRole()
    {
        var mediatorMock = new Mock<IMediator>();
        RegisterUserCommand? captured = null;
        mediatorMock.Setup(m => m.Send(It.IsAny<RegisterUserCommand>(), It.IsAny<CancellationToken>()))
            .Callback<IRequest<RegisterUserResult>, CancellationToken>((c, _) => captured = (RegisterUserCommand)c)
            .ReturnsAsync(new RegisterUserResult(Guid.NewGuid(), "u@test.com", "User", "Customer", "tok"));

        var ctx = new NotificationContext { TenantId = Guid.NewGuid(), ApplicationId = Guid.NewGuid() };
        var controller = new AuthController(mediatorMock.Object, ctx);

        await controller.Register(new AuthController.RegisterRequest("u@test.com", "Pass123!", "User"), CancellationToken.None);

        captured.Should().NotBeNull();
        captured!.Role.Should().Be("Customer");
        typeof(AuthController.RegisterRequest).GetProperty("Role").Should().BeNull();
    }

    // NG-03 & NG-11: AES-256-GCM rejects zero keys and tampers
    [Fact]
    public void AesGcmEncryptor_RejectsZeroKey_AndFailsClosedOnTamper()
    {
        var zeroKey = Convert.ToBase64String(new byte[32]);
        Action actZero = () => new AesCredentialEncryptor(zeroKey);
        actZero.Should().Throw<ArgumentException>();

        var validKey = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        var enc = new AesCredentialEncryptor(validKey);
        var cipher = enc.Encrypt("top-secret-token");
        cipher.Should().StartWith("v1:");
        enc.Decrypt(cipher).Should().Be("top-secret-token");

        // Tamper ciphertext byte
        var raw = Convert.FromBase64String(cipher[3..]);
        raw[^1] ^= 0xFF;
        var tampered = "v1:" + Convert.ToBase64String(raw);
        Action actTamper = () => enc.Decrypt(tampered);
        actTamper.Should().Throw<CryptographicException>();
    }

    // NG-03: JwtTokenService rejects missing/weak secret
    [Fact]
    public void JwtTokenService_RejectsMissingOrWeakSecret()
    {
        var cfg = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Jwt:SecretKey"] = "too-short"
        }).Build();

        var svc = new JwtTokenService(cfg);
        var user = User.Create(Guid.NewGuid(), Guid.NewGuid(), "a@b.com", "hash", "Test", "Customer");
        Action act = () => svc.GenerateToken(user);
        act.Should().Throw<InvalidOperationException>();
    }

    [Fact]
    public void JwtTokenService_GeneratesValidAdminToken_WithRoleAndTenantClaims()
    {
        var secret = "DevOnly_ReplaceInProd_9f3c2a8b7d4e1f6a0c5b8e3d2a7f9c1e4b6d8a0f";
        var cfg = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Jwt:SecretKey"] = secret,
            ["Jwt:Issuer"] = "NotificationGateway",
            ["Jwt:Audience"] = "NotificationGatewayClients"
        }).Build();

        var svc = new JwtTokenService(cfg);
        var tenantId = Guid.NewGuid();
        var appId = Guid.NewGuid();
        var admin = User.Create(tenantId, appId, "admin@test.local", "hash", "Admin", "Admin");

        var token = svc.GenerateToken(admin);
        token.Should().NotBeNullOrWhiteSpace();

        var handler = new System.IdentityModel.Tokens.Jwt.JwtSecurityTokenHandler();
        var principal = handler.ValidateToken(token, new Microsoft.IdentityModel.Tokens.TokenValidationParameters
        {
            ValidateIssuer = true,
            ValidateAudience = true,
            ValidateLifetime = true,
            ValidateIssuerSigningKey = true,
            ValidIssuer = "NotificationGateway",
            ValidAudience = "NotificationGatewayClients",
            IssuerSigningKey = new Microsoft.IdentityModel.Tokens.SymmetricSecurityKey(Encoding.UTF8.GetBytes(secret)),
            RoleClaimType = ClaimTypes.Role,
            NameClaimType = ClaimTypes.NameIdentifier
        }, out _);

        principal.IsInRole("Admin").Should().BeTrue();
        principal.FindFirst("tenant_id")?.Value.Should().Be(tenantId.ToString());
        principal.FindFirst("app_id")?.Value.Should().Be(appId.ToString());
    }

    // NG-04: SignalR Hub requires [Authorize] and never broadcasts to Clients.All
    [Fact]
    public async Task SignalR_RequiresAuth_AndNeverBroadcastsGlobally()
    {
        typeof(NotificationHub).GetCustomAttribute<AuthorizeAttribute>().Should().NotBeNull();
        typeof(NotificationHub).GetMethod("JoinTenantGroup").Should().BeNull();

        var groupProxy = new Mock<IClientProxy>();
        var clientsMock = new Mock<IHubClients>();
        clientsMock.Setup(c => c.Group(It.IsAny<string>())).Returns(groupProxy.Object);

        var hubMock = new Mock<IHubContext<NotificationHub>>();
        hubMock.Setup(h => h.Clients).Returns(clientsMock.Object);

        var provider = new SignalRNotificationProvider(hubMock.Object);
        var tenantId = Guid.NewGuid();
        var rendered = new RenderedNotification(tenantId, Guid.NewGuid(), Guid.NewGuid(), NotificationChannel.SignalR, "user-1", "Hi", "Body", null);
        var cfg = TenantProviderConfiguration.Create(tenantId, Guid.NewGuid(), "SIGNALR", NotificationChannel.SignalR, "{}");

        var res = await provider.SendAsync(rendered, cfg, CancellationToken.None);
        res.IsSuccess.Should().BeTrue();
        clientsMock.Verify(c => c.Group($"{tenantId}:user-1"), Times.AtLeastOnce);
        clientsMock.Verify(c => c.All, Times.Never);
    }

    // NG-05, NG-10, NG-12: WebhooksController rejects invalid signature & replays
    [Fact]
    public async Task WebhooksController_RejectsInvalidSignature_AndReplayEvents()
    {
        var cfg = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Webhooks:TestSecretKey"] = "test_secret_123"
        }).Build();
        var envMock = new Mock<IHostEnvironment>();
        envMock.Setup(e => e.EnvironmentName).Returns(Environments.Development);
        var webEnvMock = new Mock<Microsoft.AspNetCore.Hosting.IWebHostEnvironment>();
        webEnvMock.Setup(e => e.EnvironmentName).Returns(Environments.Development);

        var controller = new WebhooksController(cfg, webEnvMock.Object);
        var evtId = $"evt-{Guid.NewGuid():N}";
        var body = $"{{\"eventId\":\"{evtId}\",\"hello\":\"world\"}}";
        var ts = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString();
        var canonical = WebhookNotificationProvider.BuildCanonicalMessage(ts, evtId, "1", body);
        var validSig = WebhookNotificationProvider.ComputeHmacSha256(canonical, "test_secret_123");

        // 1. Invalid signature -> 401
        controller.ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() };
        controller.HttpContext.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(body));
        var badSig = await controller.ReceiveTestWebhook("sha256=deadbeef", ts, evtId, "1");
        badSig.Should().BeOfType<UnauthorizedObjectResult>();

        // 2. Valid signature -> 200
        controller.HttpContext.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(body));
        var okRes = await controller.ReceiveTestWebhook(validSig, ts, evtId, "1");
        okRes.Should().BeOfType<OkObjectResult>();

        // 3. Replay same eventId -> 409 Conflict
        controller.HttpContext.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(body));
        var replayRes = await controller.ReceiveTestWebhook(validSig, ts, evtId, "1");
        replayRes.Should().BeOfType<ConflictObjectResult>();
    }

    // NG-06: Webhook SSRF protection
    [Theory]
    [InlineData("http://example.com/hook", false)]
    [InlineData("https://localhost/hook", false)]
    [InlineData("https://127.0.0.1/hook", false)]
    [InlineData("https://169.254.169.254/latest/meta-data", false)]
    [InlineData("https://10.0.0.5/internal", false)]
    [InlineData("https://192.168.1.10/admin", false)]
    [InlineData("https://[::1]/hook", false)]
    public async Task WebhookProvider_BlocksSsrfDestinations(string url, bool expectedSafe)
    {
        var (isSafe, _) = await WebhookNotificationProvider.ValidateTargetUrlAsync(url);
        isSafe.Should().Be(expectedSafe);
    }

    // NG-07: Cross-application isolation within the same tenant
    [Fact]
    public async Task CrossApplicationAccess_ReturnsNotFound_WithinSameTenant()
    {
        await using var db = CreateInMemoryDb();
        var tenantId = Guid.NewGuid();
        var appA = Guid.NewGuid();
        var appB = Guid.NewGuid();

        var typeB = NotificationTypeDefinition.Create(tenantId, appB, "B_TYPE", "App B Type", "{}", new[] { NotificationChannel.Email });
        var tplB = NotificationTemplate.Create(tenantId, appB, typeB.Id, NotificationChannel.Email, "en", "{\"content\":\"hi\"}");
        var cfgB = TenantProviderConfiguration.Create(tenantId, appB, "SMTP", NotificationChannel.Email, "{}");
        db.NotificationTypeDefinitions.Add(typeB);
        db.NotificationTemplates.Add(tplB);
        db.TenantProviderConfigurations.Add(cfgB);
        await db.SaveChangesAsync();

        var ctxA = new NotificationContext { TenantId = tenantId, ApplicationId = appA };
        var typeCtrl = new NotificationTypesController(Mock.Of<IMediator>(), ctxA, new NotificationTypeRepository(db), Mock.Of<IPayloadValidator>());
        var tplCtrl = new TemplatesController(Mock.Of<IMediator>(), ctxA, new TemplateRepository(db));
        var cfgCtrl = new ProviderConfigurationsController(ctxA, new ProviderConfigurationRepository(db), db, new AesCredentialEncryptor(Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))), new UnitOfWork(db));

        (await typeCtrl.GetById(typeB.Id, CancellationToken.None)).Should().BeOfType<NotFoundResult>();
        (await tplCtrl.GetById(tplB.Id, CancellationToken.None)).Should().BeOfType<NotFoundResult>();
        (await cfgCtrl.GetById(cfgB.Id, CancellationToken.None)).Should().BeOfType<NotFoundResult>();
    }

    // NG-08: Rejects authenticated JWT missing tenant_id or app_id claims
    [Fact]
    public async Task TenantMiddleware_RejectsJwtMissingTenantClaims_With401()
    {
        await using var db = CreateInMemoryDb();
        var ctx = new DefaultHttpContext();
        ctx.User = new ClaimsPrincipal(new ClaimsIdentity(new[]
        {
            new Claim(ClaimTypes.NameIdentifier, Guid.NewGuid().ToString())
        }, "Bearer"));

        var middleware = new TenantResolutionMiddleware(_ => Task.CompletedTask);
        await middleware.InvokeAsync(ctx, new NotificationContext(), db, new Pbkdf2PasswordHasher());

        ctx.Response.StatusCode.Should().Be(StatusCodes.Status401Unauthorized);
    }

    // NG-09: Outbox processor does not create duplicate deliveries on rerun
    [Fact]
    public async Task OutboxProcessor_IsIdempotent_WhenRunTwiceBeforeMarkedProcessed()
    {
        await using var db = CreateInMemoryDb();
        var tenantId = Guid.NewGuid();
        var appId = Guid.NewGuid();
        var notifType = NotificationTypeDefinition.Create(tenantId, appId, "ORD", "Order", "{}", new[] { NotificationChannel.Email });
        var notif = Notification.Create(tenantId, appId, notifType.Id, "ORD", 1, "{}", NotificationPriority.Normal);
        var outbox = NotificationOutbox.Create(tenantId, notif.Id, "NotificationAccepted",
            JsonSerializer.Serialize(new { notif.Id, Channels = new[] { NotificationChannel.Email }, Language = "en", Recipient = new { Email = "a@b.com" } }));

        db.NotificationTypeDefinitions.Add(notifType);
        db.Notifications.Add(notif);
        db.NotificationOutbox.Add(outbox);
        await db.SaveChangesAsync();

        var jobMock = new Mock<IBackgroundJobClient>();
        var processor = new OutboxProcessor(
            new OutboxRepository(db), new DeliveryRepository(db), new NotificationRepository(db),
            new UserPreferenceRepository(db), new UnitOfWork(db), jobMock.Object, NullLogger<OutboxProcessor>.Instance);

        await processor.ProcessAsync();
        // Simulate crash before outbox marked processed: reset IsProcessed to false via raw reflection/re-add
        typeof(NotificationOutbox).GetProperty("IsProcessed")!.SetValue(outbox, false);
        await db.SaveChangesAsync();

        await processor.ProcessAsync();

        var deliveries = await db.NotificationDeliveries.Where(d => d.NotificationId == notif.Id).ToListAsync();
        deliveries.Should().HaveCount(1);
    }
}
