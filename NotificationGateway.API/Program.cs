using System.Security.Claims;
using Hangfire;
using Hangfire.MemoryStorage;
using Hangfire.SqlServer;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Tokens;
using Microsoft.OpenApi.Models;
using NotificationGateway.API.Authentication;
using NotificationGateway.API.Middleware;
using NotificationGateway.API.OpenApi;
using NotificationGateway.Application.Abstractions;
using NotificationGateway.Application.Notifications.SubmitNotification;
using NotificationGateway.Domain.Interfaces;
using NotificationGateway.Infrastructure.BackgroundJobs;
using NotificationGateway.Infrastructure.Persistence;
using NotificationGateway.Infrastructure.Persistence.Repositories;
using NotificationGateway.Infrastructure.Providers.Email;
using NotificationGateway.Infrastructure.Providers.InApp;
using NotificationGateway.Infrastructure.Providers.Push;
using NotificationGateway.Infrastructure.Providers.SignalR;
using NotificationGateway.Infrastructure.Providers.Sms;
using NotificationGateway.Infrastructure.Providers.Voice;
using NotificationGateway.Infrastructure.Providers.WhatsApp;
using NotificationGateway.Infrastructure.Providers.Webhook;
using NotificationGateway.Infrastructure.Security;
using NotificationGateway.Infrastructure.Services;
using System.Text;

var builder = WebApplication.CreateBuilder(args);

// Add Controllers & SignalR
builder.Services.AddControllers()
    .AddJsonOptions(options =>
    {
        options.JsonSerializerOptions.ReferenceHandler = System.Text.Json.Serialization.ReferenceHandler.IgnoreCycles;
        options.JsonSerializerOptions.DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull;
        options.JsonSerializerOptions.Converters.Add(new System.Text.Json.Serialization.JsonStringEnumConverter());
    });
// Rate limiting for auth endpoints (F-35)
builder.Services.AddRateLimiter(options =>
{
    options.AddFixedWindowLimiter("auth", opt =>
    {
        opt.PermitLimit = 30;
        opt.Window = TimeSpan.FromMinutes(1);
        opt.QueueLimit = 0;
    });
});
builder.Services.AddSignalR();

// JWT Authentication (fail fast in Production if secret is missing or weak)
var jwtSecret = builder.Configuration["Jwt:SecretKey"];
if (string.IsNullOrWhiteSpace(jwtSecret) || jwtSecret.Length < 32)
{
    if (!builder.Environment.IsDevelopment())
        throw new InvalidOperationException("Jwt:SecretKey must be configured with at least 32 characters in non-Development environments.");

    // Ephemeral random key if unconfigured in local dev/test
    jwtSecret = Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
}
var jwtIssuer = builder.Configuration["Jwt:Issuer"] ?? "NotificationGateway";
var jwtAudience = builder.Configuration["Jwt:Audience"] ?? "NotificationGatewayClients";

builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
    .AddJwtBearer(options =>
    {
        options.TokenValidationParameters = new TokenValidationParameters
        {
            ValidateIssuer = true,
            ValidateAudience = true,
            ValidateLifetime = true,
            ValidateIssuerSigningKey = true,
            ValidIssuer = jwtIssuer,
            ValidAudience = jwtAudience,
            IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(jwtSecret)),
            RoleClaimType = ClaimTypes.Role,
            NameClaimType = ClaimTypes.NameIdentifier,
            ClockSkew = TimeSpan.FromMinutes(2)
        };

        // Resilient JWT extraction for SignalR, Swagger, and raw Authorization headers
        options.Events = new JwtBearerEvents
        {
            OnMessageReceived = context =>
            {
                // 1. Support JWT access_token query parameter for SignalR WebSockets
                var accessToken = context.Request.Query["access_token"];
                if (!string.IsNullOrEmpty(accessToken) && context.HttpContext.Request.Path.StartsWithSegments("/hubs/notifications"))
                {
                    context.Token = accessToken;
                    return Task.CompletedTask;
                }

                // 2. Resilient Authorization header parsing:
                // Accepts "Bearer <token>", "Bearer Bearer <token>", or raw "<token>" pasted into Swagger/Postman
                var authHeader = context.Request.Headers.Authorization.ToString();
                if (!string.IsNullOrWhiteSpace(authHeader))
                {
                    var raw = authHeader.Trim();
                    while (raw.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
                    {
                        raw = raw["Bearer ".Length..].Trim();
                    }
                    if (raw.StartsWith('\"') && raw.EndsWith('\"') && raw.Length > 2)
                    {
                        raw = raw[1..^1].Trim();
                    }
                    if (!string.IsNullOrEmpty(raw))
                    {
                        context.Token = raw;
                    }
                }
                return Task.CompletedTask;
            },
            OnAuthenticationFailed = context =>
            {
                var logger = context.HttpContext.RequestServices.GetRequiredService<ILogger<Program>>();
                logger.LogWarning("JWT Authentication failed for path '{Path}': {Message}",
                    context.HttpContext.Request.Path, context.Exception.Message);
                return Task.CompletedTask;
            },
            OnChallenge = context =>
            {
                var logger = context.HttpContext.RequestServices.GetRequiredService<ILogger<Program>>();
                logger.LogWarning("JWT Challenge triggered for path '{Path}': Error={Error}, Description={Description}",
                    context.HttpContext.Request.Path, context.Error, context.ErrorDescription);
                return Task.CompletedTask;
            }
        };
    });

// Swagger / OpenAPI with Tenant Context headers & Bearer Auth support
builder.Services.AddSwaggerGen(c =>
{
    c.SwaggerDoc("v1", new OpenApiInfo
    {
        Title = "Multi-Tenant Notification Gateway API",
        Version = "v1",
        Description = "Generic, multi-tenant notification gateway for user authentication, template authoring per user/type, and reliable delivery."
    });

    c.OperationFilter<TenantHeaderOperationFilter>();

    c.AddSecurityDefinition("Bearer", new OpenApiSecurityScheme
    {
        Description = "JWT Authorization header. You can enter **either** 'Bearer {token}' or just the raw token '{token}' directly.",
        Name = "Authorization",
        In = ParameterLocation.Header,
        Type = SecuritySchemeType.ApiKey,
        Scheme = "Bearer"
    });

    c.AddSecurityRequirement(new OpenApiSecurityRequirement
    {
        {
            new OpenApiSecurityScheme
            {
                Reference = new OpenApiReference
                {
                    Type = ReferenceType.SecurityScheme,
                    Id = "Bearer"
                }
            },
            Array.Empty<string>()
        }
    });
});

// Database Context (SQL Server) with robust empty/whitespace check (F-32)
var connString = new[]
{
    builder.Configuration.GetConnectionString("DefaultConnection"),
    builder.Configuration.GetConnectionString("NotificationGatewayDb"),
    builder.Configuration["ConnectionStrings:DefaultConnection"],
    builder.Configuration["ConnectionStrings:NotificationGatewayDb"]
}.FirstOrDefault(s => !string.IsNullOrWhiteSpace(s))
?? "Server=localhost;Database=NotificationGatewayDb;User Id=YOUR_SQL_USERNAME;Password=YOUR_SQL_PASSWORD;TrustServerCertificate=True;MultipleActiveResultSets=true";

builder.Services.AddDbContext<NotificationGatewayDbContext>(opts =>
{
    opts.UseSqlServer(connString, sqlOpts =>
    {
        sqlOpts.EnableRetryOnFailure(
            maxRetryCount: 5,
            maxRetryDelay: TimeSpan.FromSeconds(30),
            errorNumbersToAdd: null);
    });
});

// Tenant Context & Repositories
builder.Services.AddScoped<NotificationContext>();
builder.Services.AddScoped<INotificationContext>(sp => sp.GetRequiredService<NotificationContext>());
builder.Services.AddScoped<IUnitOfWork, UnitOfWork>();
builder.Services.AddScoped<IUserRepository, UserRepository>();
builder.Services.AddScoped<INotificationRepository, NotificationRepository>();
builder.Services.AddScoped<INotificationTypeRepository, NotificationTypeRepository>();
builder.Services.AddScoped<ITemplateRepository, TemplateRepository>();
builder.Services.AddScoped<IOutboxRepository, OutboxRepository>();
builder.Services.AddScoped<IDeliveryRepository, DeliveryRepository>();
builder.Services.AddScoped<IProviderConfigurationRepository, ProviderConfigurationRepository>();
builder.Services.AddScoped<IRoutingRepository, RoutingRepository>();
builder.Services.AddScoped<IUserPreferenceRepository, UserPreferenceRepository>();

// Core Services & Auth
builder.Services.AddScoped<IPayloadValidator, JsonSchemaPayloadValidator>();
builder.Services.AddScoped<ITemplateRenderer, HandlebarsTemplateRenderer>();
builder.Services.AddScoped<IPasswordHasher, Pbkdf2PasswordHasher>();
builder.Services.AddScoped<IJwtTokenService>(sp =>
    new JwtTokenService(sp.GetRequiredService<IConfiguration>(), jwtSecret));
var encryptionKey = builder.Configuration["Security:EncryptionKey"];
if (string.IsNullOrWhiteSpace(encryptionKey) || Convert.FromBase64String(encryptionKey).All(b => b == 0))
{
    if (!builder.Environment.IsDevelopment())
        throw new InvalidOperationException("Security:EncryptionKey must be a non-zero 32-byte Base64 key in non-Development environments.");

    encryptionKey = Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
}
builder.Services.AddSingleton<ICredentialEncryptor>(new AesCredentialEncryptor(encryptionKey));

// HTTP Client for providers & webhooks (with SSRF-safe SocketsHttpHandler: no auto-redirect + DNS IP pinning)
builder.Services.AddHttpClient();
builder.Services.AddHttpClient<SmsNotificationProvider>(c =>
{
    c.Timeout = TimeSpan.FromSeconds(15);
    c.MaxResponseContentBufferSize = 1_048_576;
});
builder.Services.AddHttpClient<WebhookNotificationProvider>(c =>
{
    c.Timeout = TimeSpan.FromSeconds(15);
    c.MaxResponseContentBufferSize = 1_048_576;
}).ConfigurePrimaryHttpMessageHandler(() =>
    OutboundUrlValidator.CreateSafeSocketsHttpHandler(allowLocalTestDestination: builder.Environment.IsDevelopment()));
builder.Services.AddHttpClient<WhatsAppNotificationProvider>(c =>
{
    c.Timeout = TimeSpan.FromSeconds(15);
    c.MaxResponseContentBufferSize = 1_048_576;
});
builder.Services.AddHttpClient<PushNotificationProvider>(c =>
{
    c.Timeout = TimeSpan.FromSeconds(15);
    c.MaxResponseContentBufferSize = 1_048_576;
}).ConfigurePrimaryHttpMessageHandler(() =>
    OutboundUrlValidator.CreateSafeSocketsHttpHandler(allowLocalTestDestination: false));
builder.Services.AddHttpClient<VoiceNotificationProvider>(c =>
{
    c.Timeout = TimeSpan.FromSeconds(15);
    c.MaxResponseContentBufferSize = 1_048_576;
}).ConfigurePrimaryHttpMessageHandler(() =>
    OutboundUrlValidator.CreateSafeSocketsHttpHandler(allowLocalTestDestination: false));

// Providers & Resolver
builder.Services.AddScoped<INotificationProvider, InAppProvider>();
builder.Services.AddScoped<INotificationProvider, SmtpEmailProvider>();
builder.Services.AddScoped<INotificationProvider, SignalRNotificationProvider>();
builder.Services.AddScoped<INotificationProvider>(sp =>
    new PushNotificationProvider(
        sp.GetRequiredService<IHttpClientFactory>().CreateClient(nameof(PushNotificationProvider)),
        sp.GetRequiredService<ILogger<PushNotificationProvider>>(),
        sp.GetRequiredService<IConfiguration>(),
        sp.GetRequiredService<IHostEnvironment>()));
builder.Services.AddScoped<INotificationProvider>(sp =>
    new VoiceNotificationProvider(
        sp.GetRequiredService<IHttpClientFactory>().CreateClient(nameof(VoiceNotificationProvider)),
        sp.GetRequiredService<ILogger<VoiceNotificationProvider>>(),
        sp.GetRequiredService<IConfiguration>(),
        sp.GetRequiredService<IHostEnvironment>()));
// SMS, WhatsApp, Webhook use typed HttpClient — register via factory so DI injects the typed client
builder.Services.AddScoped<INotificationProvider>(sp =>
    new SmsNotificationProvider(
        sp.GetRequiredService<IHttpClientFactory>().CreateClient(nameof(SmsNotificationProvider)),
        sp.GetRequiredService<IConfiguration>(),
        sp.GetRequiredService<ILogger<SmsNotificationProvider>>(),
        sp.GetRequiredService<IHostEnvironment>()));
builder.Services.AddScoped<INotificationProvider>(sp =>
    new WhatsAppNotificationProvider(
        sp.GetRequiredService<IHttpClientFactory>().CreateClient(nameof(WhatsAppNotificationProvider)),
        sp.GetRequiredService<IConfiguration>(),
        sp.GetRequiredService<ILogger<WhatsAppNotificationProvider>>(),
        sp.GetRequiredService<IHostEnvironment>()));
builder.Services.AddScoped<INotificationProvider>(sp =>
    new WebhookNotificationProvider(
        sp.GetRequiredService<IHttpClientFactory>().CreateClient(nameof(WebhookNotificationProvider)),
        sp.GetRequiredService<ILogger<WebhookNotificationProvider>>(),
        sp.GetRequiredService<IHostEnvironment>()));
builder.Services.AddScoped<ProviderResolver>();
builder.Services.AddScoped<IProviderResolver>(sp => sp.GetRequiredService<ProviderResolver>());

// MediatR
builder.Services.AddMediatR(cfg => cfg.RegisterServicesFromAssembly(typeof(SubmitNotificationCommand).Assembly));

// Background processing with Hangfire (SQL Server or Memory fallback if credentials not yet configured)
var useMemory = builder.Configuration.GetValue<bool>("Hangfire:UseMemoryStorage");
bool isPlaceholderConfigured = connString.Contains("YOUR_SQL_USERNAME");

builder.Services.AddHangfire(cfg =>
{
    cfg.SetDataCompatibilityLevel(CompatibilityLevel.Version_180)
       .UseSimpleAssemblyNameTypeSerializer()
       .UseRecommendedSerializerSettings();

    if (useMemory || isPlaceholderConfigured)
    {
        if (!builder.Environment.IsDevelopment() && !useMemory && !isPlaceholderConfigured)
            throw new InvalidOperationException("Hangfire SQL storage must be configured in Production; silent in-memory fallback is forbidden.");

        cfg.UseMemoryStorage();
    }
    else
    {
        try
        {
            cfg.UseSqlServerStorage(connString, new SqlServerStorageOptions
            {
                CommandBatchMaxTimeout = TimeSpan.FromMinutes(5),
                SlidingInvisibilityTimeout = TimeSpan.FromMinutes(5),
                QueuePollInterval = TimeSpan.Zero,
                UseRecommendedIsolationLevel = true,
                DisableGlobalLocks = true
            });
        }
        catch (Exception ex)
        {
            if (!builder.Environment.IsDevelopment())
                throw new InvalidOperationException("Failed to initialize Hangfire SQL Server storage in Production.", ex);

            cfg.UseMemoryStorage();
        }
    }
});

builder.Services.AddHangfireServer();
builder.Services.AddScoped<DeliveryDispatcher>();
builder.Services.AddScoped<OutboxProcessor>();

var app = builder.Build();

// Automatically apply EF Core migrations and seed default Tenant/Application on startup
using (var scope = app.Services.CreateScope())
{
    var db = scope.ServiceProvider.GetRequiredService<NotificationGatewayDbContext>();
    if (!isPlaceholderConfigured)
    {
        try
        {
            db.Database.Migrate();
            app.Logger.LogInformation("SQL Server database and all entity tables migrated/created successfully.");

            // Ensure per-user UserId & Language columns exist
            db.Database.ExecuteSqlRaw(@"
                IF COL_LENGTH('TenantProviderConfigurations', 'UserId') IS NULL
                    ALTER TABLE TenantProviderConfigurations ADD UserId UNIQUEIDENTIFIER NULL;
                IF COL_LENGTH('Notifications', 'UserId') IS NULL
                    ALTER TABLE Notifications ADD UserId UNIQUEIDENTIFIER NULL;
                IF COL_LENGTH('Notifications', 'Language') IS NULL
                    ALTER TABLE Notifications ADD Language NVARCHAR(16) NOT NULL DEFAULT 'en';");

            // Seed default test tenant and application client if they don't exist
            var defaultTenantId = Guid.Parse("11111111-1111-1111-1111-111111111111");
            var defaultAppId = Guid.Parse("22222222-2222-2222-2222-222222222222");

            if (!db.Tenants.Any(t => t.Id == defaultTenantId))
            {
                var defaultTenant = NotificationGateway.Domain.Entities.Tenant.Create("Default Tenant", "default-tenant");
                typeof(NotificationGateway.Domain.Entities.Tenant).GetProperty("Id")!.SetValue(defaultTenant, defaultTenantId);
                db.Tenants.Add(defaultTenant);

                var defaultApp = NotificationGateway.Domain.Entities.ApplicationClient.Create(
                    defaultTenantId,
                    "Default Client App",
                    "order-service",
                    "hashed-api-key-sample",
                    "prefix");
                typeof(NotificationGateway.Domain.Entities.ApplicationClient).GetProperty("Id")!.SetValue(defaultApp, defaultAppId);
                db.ApplicationClients.Add(defaultApp);

                db.SaveChanges();
                app.Logger.LogInformation("Default Tenant ({TenantId}) and ApplicationClient ({AppId}) seeded successfully.", defaultTenantId, defaultAppId);
            }

            // Do NOT delete tenant-wide provider configurations on startup (F-01 fix).

            // Seed initial Administrator account if no admin exists (F-22)
            var bootstrapAdminEmail = builder.Configuration["Admin:BootstrapEmail"] ?? (app.Environment.IsDevelopment() ? "admin@gateway.local" : null);
            var bootstrapAdminPassword = builder.Configuration["Admin:BootstrapPassword"] ?? (app.Environment.IsDevelopment() ? "Admin@Dev2026!" : null);
            if (!string.IsNullOrWhiteSpace(bootstrapAdminEmail) && !string.IsNullOrWhiteSpace(bootstrapAdminPassword) && !db.Users.Any(u => u.Role == "Admin"))
            {
                var hasher = scope.ServiceProvider.GetRequiredService<IPasswordHasher>();
                var adminUser = NotificationGateway.Domain.Entities.User.Create(
                    defaultTenantId, defaultAppId, bootstrapAdminEmail, hasher.HashPassword(bootstrapAdminPassword), "System Administrator", "Admin");
                db.Users.Add(adminUser);
                db.SaveChanges();
                app.Logger.LogInformation("Bootstrap Administrator account ({Email}) seeded successfully.", bootstrapAdminEmail);
            }

            // Seed default NotificationType "ORDER_SHIPPED" and channel-specific active templates
            var defaultNotifType = db.NotificationTypeDefinitions.FirstOrDefault(t => t.TenantId == defaultTenantId && t.Code == "ORDER_SHIPPED");
            if (defaultNotifType == null)
            {
                defaultNotifType = NotificationGateway.Domain.Entities.NotificationTypeDefinition.Create(
                    defaultTenantId, defaultAppId, "ORDER_SHIPPED", "Order Shipped Notification",
                    "{\"type\":\"object\",\"properties\":{\"customerName\":{\"type\":\"string\"},\"orderId\":{\"type\":\"string\"},\"carrier\":{\"type\":\"string\"},\"trackingUrl\":{\"type\":\"string\"}},\"required\":[\"customerName\",\"orderId\"]}",
                    new[] {
                        NotificationGateway.Domain.Enums.NotificationChannel.Email,
                        NotificationGateway.Domain.Enums.NotificationChannel.Sms,
                        NotificationGateway.Domain.Enums.NotificationChannel.WhatsApp,
                        NotificationGateway.Domain.Enums.NotificationChannel.SignalR,
                        NotificationGateway.Domain.Enums.NotificationChannel.Webhook
                    });
                db.NotificationTypeDefinitions.Add(defaultNotifType);
                db.SaveChanges();
                app.Logger.LogInformation("Default ORDER_SHIPPED NotificationType seeded successfully.");
            }

            // Ensure each channel has its own tailored active template for ORDER_SHIPPED
            var vars = new[] { "customerName", "orderId", "carrier", "trackingUrl" };
            var channelTemplates = new (NotificationGateway.Domain.Enums.NotificationChannel Channel, string ContentJson, string? Subject)[]
            {
                (
                    NotificationGateway.Domain.Enums.NotificationChannel.Email,
                    "{\"content\":\"<h1>Order Shipped</h1><p>Hi {{customerName}},</p><p>Your order <strong>{{orderId}}</strong> has been dispatched via {{carrier}}.</p><p><a href=\\\"{{trackingUrl}}\\\">Track Package</a></p>\"}",
                    "Great news, {{customerName}}! Your order {{orderId}} is on the way"
                ),
                (
                    NotificationGateway.Domain.Enums.NotificationChannel.Sms,
                    "{\"message\":\"Hi {{customerName}}, your order {{orderId}} shipped via {{carrier}}. Track: {{trackingUrl}}\"}",
                    null
                ),
                (
                    NotificationGateway.Domain.Enums.NotificationChannel.WhatsApp,
                    "{\"message\":\"*Order Shipped!* 🚚\\nHi {{customerName}},\\nYour order *{{orderId}}* has been dispatched via {{carrier}}.\\nTrack your package: {{trackingUrl}}\"}",
                    null
                ),
                (
                    NotificationGateway.Domain.Enums.NotificationChannel.SignalR,
                    "{\"message\":\"Order {{orderId}} for {{customerName}} has been dispatched via {{carrier}}.\"}",
                    "Order {{orderId}} Shipped"
                ),
                (
                    NotificationGateway.Domain.Enums.NotificationChannel.Webhook,
                    "{\"event\":\"ORDER_SHIPPED\",\"orderId\":\"{{orderId}}\",\"customerName\":\"{{customerName}}\",\"carrier\":\"{{carrier}}\",\"trackingUrl\":\"{{trackingUrl}}\" }",
                    "ORDER_SHIPPED"
                )
            };

            var existingChannels = db.NotificationTemplates
                .Where(t => t.TenantId == defaultTenantId
                         && t.NotificationTypeDefinitionId == defaultNotifType.Id
                         && t.Status == NotificationGateway.Domain.Enums.TemplateStatus.Active)
                .Select(t => t.Channel)
                .ToHashSet();

            var seededAnyTemplate = false;
            foreach (var (channel, contentJson, subject) in channelTemplates)
            {
                if (!existingChannels.Contains(channel))
                {
                    var tpl = NotificationGateway.Domain.Entities.NotificationTemplate.Create(
                        defaultTenantId, defaultAppId, defaultNotifType.Id, channel, "en", contentJson, subject, vars);
                    tpl.Publish();
                    db.NotificationTemplates.Add(tpl);
                    seededAnyTemplate = true;
                }
            }

            if (seededAnyTemplate)
            {
                db.SaveChanges();
                app.Logger.LogInformation("Channel-specific ORDER_SHIPPED templates seeded successfully.");
            }
        }
        catch (Exception ex)
        {
            app.Logger.LogError(ex, "SQL Server migration/seed failed.");
            if (!app.Environment.IsDevelopment())
                throw;
        }
    }
    else
    {
        app.Logger.LogInformation("Database connection contains placeholder credentials. Set 'User Id' and 'Password' in appsettings.json to connect to your SQL Server.");
    }
}

// Serve testing UI from wwwroot (no-store so updated login gate & scripts load immediately)
app.UseDefaultFiles();
app.UseStaticFiles(new StaticFileOptions
{
    OnPrepareResponse = ctx =>
    {
        ctx.Context.Response.Headers.CacheControl = "no-store, no-cache, must-revalidate";
        ctx.Context.Response.Headers.Pragma = "no-cache";
        ctx.Context.Response.Headers.Expires = "0";
    }
});

// Enable Swagger UI (kept accessible at /swagger)
app.UseSwagger();
app.UseSwaggerUI(c =>
{
    c.SwaggerEndpoint("/swagger/v1/swagger.json", "Multi-Tenant Notification Gateway API v1");
    c.RoutePrefix = "swagger";
});

app.UseRouting();
app.UseRateLimiter();

// Middleware order: Authentication -> TenantResolution -> Authorization
app.UseAuthentication();
app.UseMiddleware<TenantResolutionMiddleware>();
app.UseAuthorization();

app.MapControllers();
app.MapHub<NotificationHub>("/hubs/notifications");

// Recurring job for outbox processor
try
{
    app.UseHangfireDashboard("/hangfire");
    RecurringJob.AddOrUpdate<OutboxProcessor>(
        "process-outbox",
        p => p.ProcessAsync(CancellationToken.None),
        "*/10 * * * * *");
}
catch (Exception ex)
{
    app.Logger.LogWarning(ex, "Could not initialize Hangfire dashboard or recurring job.");
}

app.Run();

public partial class Program { }
