using System.Security.Claims;
using System.Threading.RateLimiting;
using Hangfire;
using Hangfire.MemoryStorage;
using Hangfire.SqlServer;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.HttpOverrides;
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
// F-11: Partitioned rate limiting per client IP for auth & webhook endpoints
builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    options.AddPolicy("auth", context =>
    {
        var ip = context.Connection.RemoteIpAddress?.ToString() ?? "unknown";
        return RateLimitPartition.GetFixedWindowLimiter(
            partitionKey: $"auth:{ip}",
            factory: _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = 30,
                Window = TimeSpan.FromMinutes(1),
                QueueLimit = 0
            });
    });
    options.AddPolicy("webhook", context =>
    {
        var ip = context.Connection.RemoteIpAddress?.ToString() ?? "unknown";
        return RateLimitPartition.GetFixedWindowLimiter(
            partitionKey: $"webhook:{ip}",
            factory: _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = 120,
                Window = TimeSpan.FromMinutes(1),
                QueueLimit = 0
            });
    });
});
builder.Services.Configure<ForwardedHeadersOptions>(options =>
{
    options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
});
builder.Services.AddDistributedMemoryCache();
builder.Services.AddSignalR();

// ─────────────────────────────────────────────────────────────────────────────
// F-01: JWT signing key — environment-variable-first, fail-fast in Production.
// Known repository development values are explicitly rejected in non-Dev.
// ─────────────────────────────────────────────────────────────────────────────
// Well-known insecure repository keys that must NEVER reach Production.
var _knownInsecureJwtKeys = new HashSet<string>(StringComparer.Ordinal)
{
    "DevOnly_ReplaceInProd_9f3c2a8b7d4e1f6a0c5b8e3d2a7f9c1e4b6d8a0f"
};

// Environment variable overrides all file-based config (highest-priority secrets store)
var jwtSecret =
    (!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("NOTIFICATION_GW_JWT_SECRET"))
        ? Environment.GetEnvironmentVariable("NOTIFICATION_GW_JWT_SECRET")
        : null)
    ?? builder.Configuration["Jwt:SecretKey"];

var jwtIssuer = builder.Configuration["Jwt:Issuer"] ?? "NotificationGateway";
var jwtAudience = builder.Configuration["Jwt:Audience"] ?? "NotificationGatewayClients";

if (builder.Environment.IsDevelopment())
{
    // Dev: use configured key or fall back to a per-process ephemeral random key.
    // Ephemeral key means every restart invalidates active sessions — acceptable in Development.
    if (string.IsNullOrWhiteSpace(jwtSecret) || jwtSecret.Length < 32)
        jwtSecret = Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
}
else
{
    // Non-Dev: fail fast — missing, too short, or committed repository key is fatal.
    if (string.IsNullOrWhiteSpace(jwtSecret))
        throw new InvalidOperationException(
            "FATAL: Jwt:SecretKey (or env NOTIFICATION_GW_JWT_SECRET) is not configured. " +
            "Set a cryptographically random value of at least 256 bits (32 characters) before deploying.");

    if (jwtSecret.Length < 32)
        throw new InvalidOperationException(
            "FATAL: Jwt:SecretKey must be at least 32 characters (256 bits). The current value is too short.");

    if (_knownInsecureJwtKeys.Contains(jwtSecret))
        throw new InvalidOperationException(
            "FATAL: The configured Jwt:SecretKey matches a known repository development value and " +
            "must not be used in Production. Generate a new cryptographically random key and supply " +
            "it via the NOTIFICATION_GW_JWT_SECRET environment variable or a managed secrets store.");
}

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

// ─────────────────────────────────────────────────────────────────────────────
// F-02: SQL connection string — fail fast in Production before service registration
// ─────────────────────────────────────────────────────────────────────────────
const string PlaceholderMarker = "YOUR_SQL_USERNAME";

var connString = new[]
{
    builder.Configuration.GetConnectionString("DefaultConnection"),
    builder.Configuration.GetConnectionString("NotificationGatewayDb"),
    builder.Configuration["ConnectionStrings:DefaultConnection"],
    builder.Configuration["ConnectionStrings:NotificationGatewayDb"]
}.FirstOrDefault(s => !string.IsNullOrWhiteSpace(s));

// Determine whether the string is a usable real connection string or a placeholder
bool isPlaceholderConfigured = string.IsNullOrWhiteSpace(connString)
    || connString.Contains(PlaceholderMarker, StringComparison.OrdinalIgnoreCase);

// In non-Development environments, a real SQL connection string is mandatory.
// Memory storage and placeholder credentials are rejected at startup — not silently at runtime.
if (!builder.Environment.IsDevelopment())
{
    if (isPlaceholderConfigured)
        throw new InvalidOperationException(
            "FATAL: A real SQL Server connection string is required in non-Development environments. " +
            "Set ConnectionStrings:DefaultConnection (or ConnectionStrings:NotificationGatewayDb) " +
            "via environment variable, app service config, or a secrets store before deploying.");
}

// Use placeholder string only as a Dev fallback so the app can start for in-memory testing
connString ??= "Server=localhost;Database=NotificationGatewayDb;User Id=YOUR_SQL_USERNAME;Password=YOUR_SQL_PASSWORD;TrustServerCertificate=True;MultipleActiveResultSets=true";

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
// ─────────────────────────────────────────────────────────────────────────────
// F-01: AES-256-GCM encryption key — environment-variable-first, fail-fast in Production.
// Known repository development values are explicitly rejected in non-Dev.
// ─────────────────────────────────────────────────────────────────────────────
const string KnownInsecureAesKey = "k9vP3xR7mQ2wZ8nL4tY6bF1hJ5cD0sA9eG3uK7vM2pX=";

// Environment variable overrides all file-based config
var encryptionKey =
    (!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("NOTIFICATION_GW_AES_KEY"))
        ? Environment.GetEnvironmentVariable("NOTIFICATION_GW_AES_KEY")
        : null)
    ?? builder.Configuration["Security:EncryptionKey"];

if (builder.Environment.IsDevelopment())
{
    // Dev: use configured key or fall back to a per-process ephemeral random key.
    // Note: ephemeral key means provider credentials saved this run cannot be re-read after restart.
    byte[]? keyBytes = null;
    bool validBase64 = !string.IsNullOrWhiteSpace(encryptionKey);
    if (validBase64)
    {
        try { keyBytes = Convert.FromBase64String(encryptionKey!); } catch { validBase64 = false; }
    }
    if (!validBase64 || keyBytes == null || keyBytes.Length != 32 || keyBytes.All(b => b == 0))
        encryptionKey = Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
}
else
{
    // Non-Dev: fail fast — missing, all-zero, wrong length, or committed repository key is fatal.
    if (string.IsNullOrWhiteSpace(encryptionKey))
        throw new InvalidOperationException(
            "FATAL: Security:EncryptionKey (or env NOTIFICATION_GW_AES_KEY) is not configured. " +
            "Set a cryptographically random 32-byte Base64 key before deploying.");

    byte[] keyBytes;
    try { keyBytes = Convert.FromBase64String(encryptionKey); }
    catch { throw new InvalidOperationException("FATAL: Security:EncryptionKey is not valid Base64."); }

    if (keyBytes.Length != 32)
        throw new InvalidOperationException(
            $"FATAL: Security:EncryptionKey must decode to exactly 32 bytes (AES-256). Got {keyBytes.Length} bytes.");

    if (keyBytes.All(b => b == 0))
        throw new InvalidOperationException(
            "FATAL: Security:EncryptionKey decodes to all-zero bytes and is not a valid key.");

    if (string.Equals(encryptionKey.Trim(), KnownInsecureAesKey.Trim(), StringComparison.Ordinal))
        throw new InvalidOperationException(
            "FATAL: Security:EncryptionKey matches a known repository development value and " +
            "must not be used in Production. Generate a new cryptographically random 32-byte key " +
            "and supply it via the NOTIFICATION_GW_AES_KEY environment variable or a managed secrets store. " +
            "Note: existing provider credentials encrypted with the old key must be re-entered after key rotation.");
}
builder.Services.AddSingleton<ICredentialEncryptor>(new AesCredentialEncryptor(encryptionKey!));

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

// ─────────────────────────────────────────────────────────────────────────────
// F-02: Hangfire storage — explicit, fail-fast rules per environment.
// Memory storage is ONLY allowed in Development. Any non-Dev environment with
// no real SQL connection string, placeholder credentials, or UseMemoryStorage=true
// is rejected at startup — not silently at runtime.
// ─────────────────────────────────────────────────────────────────────────────
var useMemory = builder.Configuration.GetValue<bool>("Hangfire:UseMemoryStorage");

if (!builder.Environment.IsDevelopment())
{
    // Memory storage explicitly requested in non-Dev → fatal
    if (useMemory)
        throw new InvalidOperationException(
            "FATAL: Hangfire:UseMemoryStorage=true is not allowed in non-Development environments. " +
            "Background jobs would be lost on every restart. Configure a real SQL Server connection string.");

    // Placeholder / missing connection string was already caught above, but guard again here
    // so the error message is specific to Hangfire if reached independently.
    if (isPlaceholderConfigured)
        throw new InvalidOperationException(
            "FATAL: Hangfire requires a real SQL Server connection string in non-Development environments. " +
            "Volatile in-memory job storage is not permitted in Production.");
}

builder.Services.AddHangfire(cfg =>
{
    cfg.SetDataCompatibilityLevel(CompatibilityLevel.Version_180)
       .UseSimpleAssemblyNameTypeSerializer()
       .UseRecommendedSerializerSettings();

    if (builder.Environment.IsDevelopment() && (useMemory || isPlaceholderConfigured))
    {
        // Development-only: allow memory storage when no real DB is configured yet
        cfg.UseMemoryStorage();
    }
    else
    {
        // Production / Staging: SQL Server storage, fail fast on any exception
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
                throw new InvalidOperationException(
                    "FATAL: Failed to initialize Hangfire SQL Server storage. " +
                    "Ensure the connection string is reachable and the Hangfire schema tables exist.", ex);

            // Dev fallback if SQL is momentarily unavailable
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

            // Ensure per-user UserId, Language & ExternalUserId columns exist
            db.Database.ExecuteSqlRaw(@"
                IF COL_LENGTH('TenantProviderConfigurations', 'UserId') IS NULL
                    ALTER TABLE TenantProviderConfigurations ADD UserId UNIQUEIDENTIFIER NULL;
                IF COL_LENGTH('Notifications', 'UserId') IS NULL
                    ALTER TABLE Notifications ADD UserId UNIQUEIDENTIFIER NULL;
                IF COL_LENGTH('Notifications', 'Language') IS NULL
                    ALTER TABLE Notifications ADD Language NVARCHAR(16) NOT NULL DEFAULT 'en';
                IF COL_LENGTH('Users', 'ExternalUserId') IS NULL
                    ALTER TABLE Users ADD ExternalUserId NVARCHAR(200) NULL;
                IF COL_LENGTH('NotificationDeliveries', 'UpdatedAt') IS NULL
                    ALTER TABLE NotificationDeliveries ADD UpdatedAt DATETIME2 NULL;");

            // F-08: Demo tenant, application, templates, and dev admin are seeded ONLY in Development
            // or when explicitly enabled via Seeding:EnableDemoData=true.
            var enableDemoSeeding = app.Environment.IsDevelopment()
                || builder.Configuration.GetValue<bool>("Seeding:EnableDemoData");

            if (enableDemoSeeding)
            {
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

                // F-13: Tenant- and application-scoped bootstrap Admin check
                var bootstrapAdminEmail = builder.Configuration["Admin:BootstrapEmail"] ?? (app.Environment.IsDevelopment() ? "admin@gateway.local" : null);
                var bootstrapAdminPassword = builder.Configuration["Admin:BootstrapPassword"] ?? (app.Environment.IsDevelopment() ? "Admin@Dev2026!" : null);
                if (!string.IsNullOrWhiteSpace(bootstrapAdminEmail)
                    && !string.IsNullOrWhiteSpace(bootstrapAdminPassword)
                    && !db.Users.Any(u => u.Role == "Admin" && u.TenantId == defaultTenantId && u.ApplicationId == defaultAppId))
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

// F-12: Forwarded headers + HTTPS redirection & HSTS in non-Development
app.UseForwardedHeaders();
if (!app.Environment.IsDevelopment())
{
    app.UseHsts();
    app.UseHttpsRedirection();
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
