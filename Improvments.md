# Improvements Log

This file tracks all improvements and changes made to the **Multi-Tenant Notification Gateway** from **2026-11-26** onward.

---

## 2026-11-26 — PR Review Remediation (All 7 Critical Findings Resolved)

### 1. Tenant Isolation & Authentication Enforcement
- **[`TenantResolutionMiddleware.cs`](NotificationGateway.API/Middleware/TenantResolutionMiddleware.cs)**:
  - Enforced JWT claim-based tenant/application binding (`tenant_id`, `app_id`).
  - Added cross-tenant/cross-application header spoofing protection (`403 Forbidden` when `X-Tenant-Id` or `X-Application-Id` mismatches JWT claims).
  - Added `X-Api-Key` service-to-service validation against `ApplicationClients.HashedApiKey` (`PBKDF2`) with `401 Unauthorized` on invalid/revoked keys.
  - Removed silent fallback to default tenant/application on protected `/api/v1/*` routes.
- **Controllers**: Added `[Authorize]` to [`NotificationsController.cs`](NotificationGateway.API/Controllers/NotificationsController.cs), [`NotificationTypesController.cs`](NotificationGateway.API/Controllers/NotificationTypesController.cs), and [`TemplatesController.cs`](NotificationGateway.API/Controllers/TemplatesController.cs).

### 2. Secondary-Provider Failover
- **[`IProviderResolver.cs`](NotificationGateway.Application/Abstractions/IProviderResolver.cs)** & **[`DeliveryDispatcher.cs`](NotificationGateway.Infrastructure/BackgroundJobs/DeliveryDispatcher.cs)**:
  - Exposed `GetProvider(string providerCode)` on `IProviderResolver`.
  - Updated `DeliveryDispatcher.DispatchDeliveryAsync` to call `ResolveFallbacksAsync(...)` and execute secondary provider attempts when the primary provider fails.

### 3. Real Hangfire Retry Scheduling & Scheduled Delivery
- **[`DeliveryDispatcher.cs`](NotificationGateway.Infrastructure/BackgroundJobs/DeliveryDispatcher.cs)**:
  - Wired `IBackgroundJobClient.Schedule<DeliveryDispatcher>(..., delay)` so transient failures enqueue real Hangfire delayed retry jobs with exponential backoff.
- **[`OutboxProcessor.cs`](NotificationGateway.Infrastructure/BackgroundJobs/OutboxProcessor.cs)**:
  - Added support for delayed dispatch when `Notification.ScheduledAt` is in the future.

### 4. AES-256 Credential Encryption & Secret Hygiene
- **[`ProviderConfigurationsController.cs`](NotificationGateway.API/Controllers/ProviderConfigurationsController.cs)**:
  - Encrypted provider configurations at rest using `ICredentialEncryptor` (`AesCredentialEncryptor`) into `EncryptedCredentials`, storing `"{}"` in `ConfigurationJson`.
  - Decrypted `EncryptedCredentials` on authenticated reads (`GET /api/v1/provider-configurations`).
- **[`DeliveryDispatcher.cs`](NotificationGateway.Infrastructure/BackgroundJobs/DeliveryDispatcher.cs)**:
  - Added `DecryptConfig(...)` so primary and fallback providers receive decrypted credentials at dispatch time.
- **[`docs/notification-provider-defaults.md`](docs/notification-provider-defaults.md)**:
  - Removed plaintext secrets and replaced them with placeholders.

### 5. Notification Localization
- **[`Notification.cs`](NotificationGateway.Domain/Entities/Notification.cs)** & **[`SubmitNotificationHandler.cs`](NotificationGateway.Application/Notifications/SubmitNotification/SubmitNotificationHandler.cs)**:
  - Added `Language` property to `Notification` and persisted `request.Language` from `SubmitNotificationCommand`.
- **[`Program.cs`](NotificationGateway.API/Program.cs)**:
  - Added idempotent startup SQL guard for `Notifications.Language`.
- **[`DeliveryDispatcher.cs`](NotificationGateway.Infrastructure/BackgroundJobs/DeliveryDispatcher.cs)**:
  - Replaced hardcoded `"en"` with `notification.Language` when calling `ITemplateRenderer.RenderAsync`.

### 6. Push & Voice Channels + `UserPreference` Enforcement
- **New Providers**:
  - Added [`PushNotificationProvider.cs`](NotificationGateway.Infrastructure/Providers/Push/PushNotificationProvider.cs) (`PUSH`) and [`VoiceNotificationProvider.cs`](NotificationGateway.Infrastructure/Providers/Voice/VoiceNotificationProvider.cs) (`VOICE`), registered in [`Program.cs`](NotificationGateway.API/Program.cs) and [`ProviderResolver.cs`](NotificationGateway.Infrastructure/Services/ProviderResolver.cs).
- **User Preferences**:
  - Added [`IUserPreferenceRepository.cs`](NotificationGateway.Domain/Interfaces/IUserPreferenceRepository.cs), [`UserPreferenceRepository.cs`](NotificationGateway.Infrastructure/Persistence/Repositories/UserPreferenceRepository.cs), and [`UserPreferencesController.cs`](NotificationGateway.API/Controllers/UserPreferencesController.cs) (`GET/PUT /api/v1/preferences`).
  - Enforced `DisabledNotificationTypes`, `PreferredChannels`, and `QuietHours` in [`OutboxProcessor.cs`](NotificationGateway.Infrastructure/BackgroundJobs/OutboxProcessor.cs).

### 7. Automated Integration & Lifecycle Testing + Docs
- **[`GatewayLifecycleTests.cs`](NotificationGateway.Tests/Integration/GatewayLifecycleTests.cs)**:
  - Added 7 integration/lifecycle tests covering cross-tenant header spoofing (`403`), `X-Api-Key` validation (`401`), AES-256 encryption/decryption round-trip, secondary-provider failover, Hangfire retry scheduling + Arabic (`ar`) localization + recovery, `UserPreference` opt-out enforcement, and `Push`/`Voice` providers (**22/22 tests passing**).
- **[`docs/Testing_Report.md`](docs/Testing_Report.md)** & **[`docs/API_Documentation.md`](docs/API_Documentation.md)**:
  - Updated with new test results and `/api/v1/preferences` endpoints.

---

## 2026-11-29 — Security & Quality Review Remediation (NG-01 to NG-16)

- **NG-01 & NG-03 (Secrets & Keys)**: Scrubbed SQL, JWT, and zero-byte AES keys from [`appsettings.json`](NotificationGateway.API/appsettings.json); moved local dev config to [`appsettings.Development.json`](NotificationGateway.API/appsettings.Development.json); enforced strong non-zero keys in [`Program.cs`](NotificationGateway.API/Program.cs) and [`JwtTokenService.cs`](NotificationGateway.Infrastructure/Security/JwtTokenService.cs).
- **NG-02 (Privilege Escalation)**: Removed `Role` from public `RegisterRequest` in [`AuthController.cs`](NotificationGateway.API/Controllers/AuthController.cs) (always assigns `Customer`) and added `[Authorize(Roles = "Admin")] POST /api/v1/auth/admin/provision`.
- **NG-04 (SignalR Isolation)**: Added `[Authorize]` to [`NotificationHub`](NotificationGateway.Infrastructure/Providers/SignalR/SignalRNotificationProvider.cs), removed `JoinTenantGroup` and `Clients.All` broadcasts, derived `{tenantId}:{userId}` strictly from JWT claims on connect, and wired `access_token` JWT extraction in [`Program.cs`](NotificationGateway.API/Program.cs) & [`app.js`](NotificationGateway.API/wwwroot/app.js).
- **NG-05, NG-10, NG-12 (Webhooks Security)**: Added `[Authorize(Roles = "Admin")]` on `received`/`clear`, rejected invalid HMAC signatures (`401`), enforced ±5m timestamp freshness (`401`), rejected duplicate `X-Event-ID` replays (`409`), and bounded stored events to 100 in [`WebhooksController.cs`](NotificationGateway.API/Controllers/WebhooksController.cs).
- **NG-06 (SSRF Protection)**: Added HTTPS + DNS/IP validation (blocking loopback, RFC1918, link-local/metadata, IPv6 ULA, and redirects) in [`WebhookNotificationProvider.cs`](NotificationGateway.Infrastructure/Providers/Webhook/WebhookNotificationProvider.cs).
- **NG-07 (Cross-Application Isolation)**: Scoped `GetByIdAsync`, `DeleteAsync`, and `GetDeliveries` by both `TenantId` and `ApplicationId` across repositories and controllers.
- **NG-08 (Fail-Closed JWT Claims)**: [`TenantResolutionMiddleware.cs`](NotificationGateway.API/Middleware/TenantResolutionMiddleware.cs) now returns `401 Unauthorized` when an authenticated JWT lacks valid `tenant_id` or `app_id` claims.
- **NG-09 (Outbox Idempotency)**: [`OutboxProcessor.cs`](NotificationGateway.Infrastructure/BackgroundJobs/OutboxProcessor.cs) deduplicates against existing deliveries before inserting.
- **NG-11 (Authenticated Encryption)**: Upgraded [`AesCredentialEncryptor.cs`](NotificationGateway.Infrastructure/Security/AesCredentialEncryptor.cs) to **AES-256-GCM** (`v1:` format, fails closed on tamper).
- **NG-13 & NG-14**: Rethrows startup migration failures in non-Development ([`Program.cs`](NotificationGateway.API/Program.cs)); evaluates quiet hours in user's `QuietHoursTimezone` ([`OutboxProcessor.cs`](NotificationGateway.Infrastructure/BackgroundJobs/OutboxProcessor.cs)).
- **NG-15 & NG-16 (Tests & Docs)**: Removed `UnitTest1.cs` placeholder, added [`SecurityAndReliabilityTests.cs`](NotificationGateway.Tests/Security/SecurityAndReliabilityTests.cs), verified **36/36 tests passing**, and created [`docs/Security_Review_Remediation.md`](docs/Security_Review_Remediation.md).

---

## 2026-11-29 — Mandatory Login Gate Page (`wwwroot`)

- **[`index.html`](NotificationGateway.API/wwwroot/index.html)**:
  - Added a full-screen `#authGatePage` (Login & Customer Register tabs) shown by default on every visit.
  - Wrapped the main navigation bar, notification dispatcher, SignalR stream, delivery tracker, webhooks inspector, admin dashboard, and provider settings inside `#mainAppShell` (`d-none` until authenticated).
- **[`app.js`](NotificationGateway.API/wwwroot/app.js)**:
  - Removed `localStorage` auto-login so users must log in on every fresh visit/page reload.
  - SignalR connection and delivery polling start only after successful authentication, and stop immediately on Logout.
- **[`Program.cs`](NotificationGateway.API/Program.cs)** & **[`index.html`](NotificationGateway.API/wwwroot/index.html)**: Added `Cache-Control: no-store` on static files and cache-busted `app.js?v=20261129` so browsers never serve the pre-login-gate cached UI.

---

## 2026-11-29 — Second-Stage Review Remediation (Findings F-01 to F-35 & Regression Matrix R-01 to R-34)

### 1. Data Safety & Lifecycle
- **F-01 (Startup Data Deletion Resolved)**: Removed the global `DELETE FROM TenantProviderConfigurations WHERE UserId IS NULL;` statement from `Program.cs`. Existing tenant-wide provider configurations are never purged on startup or restart.
- **F-11 (Outbox Recovery & Orphaned Deliveries)**: Added `RecoverOrphanedPendingDeliveriesAsync` in `OutboxProcessor.cs` to re-enqueue any delivery saved in `Pending` state if a server crash occurred before Hangfire job registration. Added `DeliveryStatus.DispatchQueued`.
- **F-12 (Notification Lifecycle Status Aggregation)**: Updated `DeliveryDispatcher.cs` to maintain accurate aggregate notification states (`Queued` -> `Processing` -> `Sent` / `Delivered` / `Simulated` / `Retrying` / `Failed` / `DeadLettered` / `Cancelled`) upon delivery completions.
- **F-13 (Cancellation Cleanup)**: In `CancelNotificationHandler.cs` and `DeliveryDispatcher.cs`, cancelling a notification immediately marks all `Pending` or `Retrying` delivery rows as `Cancelled` to prevent orphaned background executions.
- **F-14 (Enforce `AllowedChannels`)**: `SubmitNotificationHandler.cs` now strictly validates incoming channels against `NotificationTypeDefinition.AllowedChannels`, checks for channel-specific required recipient attributes, deduplicates channels, and returns `400 Bad Request` if invalid.
- **F-15 (Truthful Provider Delivery & Simulation Guard)**: In `SmtpEmailProvider`, `SmsNotificationProvider`, `WhatsAppNotificationProvider`, `PushNotificationProvider`, and `VoiceNotificationProvider`, missing credentials return `IsSuccess = false` (`InvalidCredentials` / `PROVIDER_NOT_CONFIGURED`) in non-Development environments unless `Providers:AllowSimulation` is explicitly enabled. Added `DeliveryStatus.Simulated`.

### 2. Authorization, IDOR, & Boundary Hardening
- **F-02 (Customer Notification Ownership)**: Added `RequestingUserId` and `IsPrivileged` checks in `GetNotificationHandler.cs`, `CancelNotificationHandler.cs`, and `NotificationsController.cs` (for `GET /api/v1/notifications/{id}` and `GET .../deliveries`). Customers can only read and cancel their own notifications.
- **F-03 (User Preference Isolation)**: `UserPreferencesController.cs` enforces that Customer tokens can only inspect or update preferences for their own authenticated identity (`context.ClientId` or email). Arbitrary user management is restricted to Admin or API keys with `preferences:manage` permission.
- **F-04 (Provider Resolver Isolation)**: In `ProviderResolver.cs`, provider configuration resolution never falls back to another user's credentials. If a user has no user-specific configuration, only tenant-wide (`UserId == null`) configurations are selected. The same rule is enforced in `ResolveFallbacksAsync`.
- **F-19 & F-20 (Provider Configuration API Hardening)**: In `ProviderConfigurationsController.cs`, `GetAll` and `GetById` are customer-scoped (returning `ProviderConfigSummaryDto` without exposing ciphertext). Upserting tenant-wide configurations (`UserId == null`) requires `Admin` role or explicit permission; API keys without permission are forbidden.
- **F-21 (Default Tenant/App Fallback Guard)**: In `TenantResolutionMiddleware.cs`, fallback to demo tenant/application GUIDs on auth routes is strictly restricted to Development (`env.IsDevelopment()`). Outside Development, valid tenant and application contexts are required.
- **F-22 (Bootstrap Administrator Provisioning)**: `Program.cs` now checks if any Admin exists on startup. If not, it safely bootstraps an Administrator account using `Admin:BootstrapEmail` / `Admin:BootstrapPassword` (or development defaults).

### 3. Network Security, SSRF & HMAC
- **F-05 & F-06 (SSRF Defense across Webhook, Push & Voice)**: Implemented `OutboundUrlValidator.cs` and safe `SocketsHttpHandler` with `AllowAutoRedirect = false` and DNS connect-time IP pinning (`ConnectCallback`) to defeat HTTP redirect bypasses and DNS rebinding (TOCTOU) across Webhook, Push, and Voice providers.
- **F-07 & F-30 (Cryptographic Webhook HMAC & Replay Binding)**: Updated `WebhookNotificationProvider.cs` and `WebhooksController.cs` to calculate and verify HMAC-SHA256 signatures over a canonical message `v1.{timestamp}.{eventId}.{attempt}.{rawBody}`, binding headers to the signed payload. Event ID is generated per delivery (`DeliveryId`).
- **F-08 (Tenant-Isolated Webhook History)**: `WebhooksController.cs` now associates every webhook event with `TenantId` and scopes `GET /api/webhooks/received` and `POST /api/webhooks/clear` strictly to the authenticated tenant.
- **F-09 & F-31 (Webhook Test Secrets)**: Removed insecure hardcoded secrets in production. Test receiver requires configured secret or defaults safely only in Development.
- **F-10 (SignalR Identity Consistency)**: In `SignalRNotificationProvider.cs`, notifications submitted by authenticated JWT users target the authenticated `UserId` group (`{TenantId}:{UserId}`), ensuring reliable alignment with the Hub's claim-derived connection group.
- **F-16 (XSS Mitigation in Frontend UI)**: Wrapped notification body rendering in `app.js` with `this.escapeHtml(...)` to prevent stored/reflected script injection.

### 4. Configuration, Runtime & Correctness
- **Framework & IDE Compatibility**: Configured all projects to target `net9.0` with up-to-date packages (`Microsoft.AspNetCore.Authentication.JwtBearer` 9.0.0, `Microsoft.EntityFrameworkCore` 9.0.0) ensuring 100% full compatibility with Visual Studio 2022 (v17.x) without requiring Visual Studio 18.0+.
- **F-18 (AES-GCM Migration Diagnostics)**: `ProviderConfigurationsController.cs` and `DeliveryDispatcher.cs` detect legacy non-GCM (`v1:`) ciphertext and clearly report `RequiresReconfiguration` and configuration errors instead of silently failing.
- **F-23 (Development Ephemeral JWT Secret Wiring)**: Fixed `Program.cs` to pass ephemeral dev JWT secrets directly into `JwtTokenService` so clean dev environments issue valid tokens.
- **F-24 (Hangfire Production Fail-Fast)**: Prohibited silent in-memory Hangfire fallback in non-Development environments.
- **F-25 (NotificationType DELETE Persistence)**: Injected `IUnitOfWork` into `NotificationTypesController.cs` and called `SaveChangesAsync(ct)` upon deletion.
- **F-26 (`PreferredLanguage` Support)**: Added `UserPreference.SetPreferredLanguage` and applied preferred language in `OutboxProcessor.cs` to dynamically configure notification localization.
- **F-27 (Scheduled Quiet-Hours Enforcement)**: `OutboxProcessor.cs` and `DeliveryDispatcher.cs` evaluate `ScheduledAt` and `QuietHours` as complementary constraints, rescheduling deliveries that would land inside quiet hours.
- **F-28 (Admin Dashboard App Scope)**: Scoped delivery KPI counts in `AdminDashboardController.cs` to both `TenantId` and `ApplicationId`.
- **F-29 (Routing Priority Ordering)**: In `ProviderResolver.cs`, exact priority matches take precedence over wildcard priority rules.
- **F-32 (Empty Connection String Handling)**: `Program.cs` uses `!string.IsNullOrWhiteSpace(...)` across candidate connection strings before choosing defaults.
- **F-34 (Idempotency Concurrency Handling)**: `SubmitNotificationHandler.cs` catches unique constraint violations on `IdempotencyKey` and safely returns the existing notification without throwing 500 errors.
- **F-35 (Password Hashing & Rate Limiting)**: Upgraded `Pbkdf2PasswordHasher.cs` to 600,000 iterations (`v2$600000$salt$hash` with backwards compatibility for legacy hashes) and added ASP.NET Core rate limiting on `/api/v1/auth/*` endpoints.

### 5. Automated Regression Test Suite (54/54 Tests Passing)
- Added [`NotificationGateway.Tests/Regression/RegressionTestsV2.cs`](NotificationGateway.Tests/Regression/RegressionTestsV2.cs) covering the complete review matrix (R-01 through R-34).
- Added `JwtTokenService_GeneratesValidAdminToken_WithRoleAndTenantClaims` in [`SecurityAndReliabilityTests.cs`](NotificationGateway.Tests/Security/SecurityAndReliabilityTests.cs).
- Suite increased to **54 automated tests**, with **100% passing (54 passed, 0 failed, 0 skipped)**.

---

## 2026-11-29 — Bearer Token Handling & Swagger Authorization Hardening

### 1. Resilient Authorization Header Parsing (`Program.cs`)
- Added multi-format JWT extraction in `JwtBearerEvents.OnMessageReceived`:
  - Strips leading `Bearer ` prefixes idempotently (supporting `Bearer <token>`, `Bearer Bearer <token>`, and raw `<token>` pasted into Swagger or Postman).
  - Strips surrounding quotes (e.g., `"eyJ..."` copied directly from JSON responses).
  - Preserves SignalR WebSocket query string extraction (`access_token`).
  - Added structured diagnostic logging in `OnAuthenticationFailed` and `OnChallenge`.

### 2. Dual Claim Emission & .NET 9 Claim Type Mapping (`JwtTokenService.cs` & `TenantResolutionMiddleware.cs`)
- Emits both standard XML claim types and short JSON claim types (`ClaimTypes.Role` + `"role"`, `ClaimTypes.NameIdentifier` + `"sub"`, `ClaimTypes.Email` + `"email"`).
- Explicitly configured `RoleClaimType = ClaimTypes.Role` and `NameClaimType = ClaimTypes.NameIdentifier` on `TokenValidationParameters`.
- Hardened `TenantResolutionMiddleware` to recognize both `"role"` and `ClaimTypes.Role` for `IsSystemAdministrator` and `[Authorize(Roles = "Admin")]`.

### 3. Stable Local Development Secrets (`appsettings.json`)
- Populated `Jwt:SecretKey` and `Security:EncryptionKey` in `appsettings.json` with stable development keys so server restarts or non-Development profile launches never randomize secrets or invalidate active tokens.

### 4. Descriptive Cross-Tenant Error Diagnostics (`TenantResolutionMiddleware.cs`)
- Enhanced cross-tenant and cross-application mismatch error messages to include the token GUID and header GUID, instantly highlighting any mismatched header values in Swagger.


---

## 2026-11-29 — Third-Stage Review: F-01 (Committed Secrets) & F-02 (SQL/Hangfire Fail-Fast)

### 1. F-01 — Repository-Known JWT and AES Keys Rejected in Production (`Program.cs`, `appsettings.json`)
- **Cleared committed secrets**: Reverted `appsettings.json` to empty placeholders for both `Jwt:SecretKey` and `Security:EncryptionKey`. Secrets now live exclusively in `appsettings.Development.json` (for local dev) or environment variables / managed secrets stores (for Production).
- **Environment-variable-first loading**: Both keys are now loaded with priority: `NOTIFICATION_GW_JWT_SECRET` / `NOTIFICATION_GW_AES_KEY` env vars → `appsettings.*.json` → ephemeral random (Dev only).
- **Known-value blocklist**: The exact committed development values (`DevOnly_ReplaceInProd_...` for JWT, `k9vP3xR7mQ2wZ8nL4tY6bF1hJ5cD0sA9eG3uK7vM2pX=` for AES) are explicitly rejected with a fatal startup exception in any non-Development environment.
- **Comprehensive AES validation**: Non-Dev startup rejects empty, non-Base64, wrong-length (≠32 bytes), all-zero, and known-repository AES keys with specific error messages.
- **JWT minimum length enforcement**: Non-Dev startup rejects keys shorter than 32 characters.
- **Dev ephemeral fallback preserved**: Development environments still auto-generate random keys when nothing is configured, so `dotnet run` works out-of-the-box.
- **Rotation documentation**: The error message for known AES keys explicitly notes that existing provider credentials encrypted with the old key must be re-entered after rotation.

### 2. F-02 — SQL Connection String & Hangfire Fail-Fast Logic Fixed (`Program.cs`)
- **Dead-code guard removed**: The original `if (!isDev && !useMemory && !isPlaceholder)` inside the `if (useMemory || isPlaceholder)` branch could never evaluate to `true`. Replaced with a correct two-phase guard:
  1. **Phase 1 (before service registration)**: Non-Dev environments with no connection string or placeholder credentials (`YOUR_SQL_USERNAME`) throw `InvalidOperationException` immediately — the application never starts.
  2. **Phase 2 (Hangfire block)**: Non-Dev environments with `Hangfire:UseMemoryStorage=true` throw a separate fatal exception explaining that volatile in-memory job storage is not permitted in Production.
- **Dev-only memory storage**: `UseMemoryStorage` and placeholder connection strings now only select `cfg.UseMemoryStorage()` inside a `builder.Environment.IsDevelopment()` guard.
- **SQL Server fallback exception**: If `UseSqlServerStorage` throws in non-Dev, it is re-thrown as a fatal `InvalidOperationException` instead of silently falling back to memory.
- **`appsettings.Development.json`**: Set `Hangfire:UseMemoryStorage: true` so local development starts cleanly without requiring a live SQL Server for Hangfire tables.

### 3. Regression Tests — 19 New Tests (73/73 Total Passing)
- Created [`NotificationGateway.Tests/Regression/StartupSecurityGuardTests.cs`](NotificationGateway.Tests/Regression/StartupSecurityGuardTests.cs) with 19 test cases:
  - **JWT (F-01)**: Missing, empty, too-short, known-repository-value, and valid-key scenarios for Production; ephemeral-key generation for Development.
  - **AES (F-01)**: Missing, empty, all-zeroes, wrong-length, non-Base64, known-repository-value, and valid-key scenarios for Production.
  - **SQL/Hangfire (F-02)**: No connection string, placeholder connection string, `UseMemoryStorage=true` in Production, valid connection string in Production, and memory storage allowed in Development.
  - **JWT round-trip**: End-to-end token generation → validation with a fresh random key, verifying Admin role and tenant/app claims.
- Suite increased from 54 to **73 automated tests**, with **100% passing (73 passed, 0 failed, 0 skipped)** in Release configuration (~5.9s).

---

## 2026-11-29 — Third-Stage Review Remediation (Findings F-04 to F-14)

### 1. Reliability & Concurrency Hardening
- **F-04 — Outbox Recovery for Due `Retrying` Deliveries (`OutboxProcessor.cs`)**:
  - Removed the `if (d.Status != DeliveryStatus.Pending) continue;` filter in `RecoverOrphanedPendingDeliveriesAsync`.
  - Recovery now re-enqueues both `Pending` deliveries and due `Retrying` deliveries (`NextAttemptAt == null || NextAttemptAt <= DateTime.UtcNow`), while leaving future `Retrying` deliveries scheduled.
- **F-05 — Atomic Delivery Claim & Race Window Closure (`IDeliveryRepository.cs`, `Repositories.cs`, `DeliveryDispatcher.cs`, `OutboxProcessor.cs`, `NotificationDelivery.cs`)**:
  - Added `TryClaimForProcessingAsync(tenantId, deliveryId)` using atomic relational `ExecuteUpdateAsync` (`Pending | DispatchQueued | Retrying -> Processing`) with an InMemory per-delivery semaphore fallback for tests.
  - `DeliveryDispatcher.DispatchDeliveryAsync` now claims the delivery before processing; duplicate concurrent jobs observe the claim failure and exit immediately.
  - `OutboxProcessor` persists `DispatchQueued` before `jobClient.Enqueue` and reverts to `Pending` on enqueue failure.
- **F-09 — Terminal `Suppressed` Notification Status (`NotificationStatus.cs`, `Notification.cs`, `OutboxProcessor.cs`)**:
  - Added `NotificationStatus.Suppressed` and `Notification.MarkSuppressed()`.
  - When all requested channels are filtered out by user preferences or missing recipient addresses (`!anyQueued`), the notification transitions to `Suppressed` instead of remaining `Accepted` indefinitely.

### 2. Multi-Tenant / Application Isolation & Preference Mapping
- **F-06 — Application-Scoped Webhook History & Replay Protection (`WebhooksController.cs`)**:
  - Scoped replay cache keys by `{TenantId}:{ApplicationId}:{eventId}`.
  - Scoped `GetReceivedWebhooks` and `ClearReceivedWebhooks` by both `TenantId` and `ApplicationId`.
  - Non-Development requests to `receive-test` with empty `TenantId` or `ApplicationId` are rejected with `401 Unauthorized`.
- **F-07 — Strictly Bounded Replay Cache & Rate Limiting (`WebhooksController.cs`, `Program.cs`)**:
  - Enforced `MaxReplayCacheSize` (500) by evicting expired entries first and failing closed with `503 Service Unavailable` if capacity remains saturated within the tolerance window.
  - Added `[EnableRateLimiting("webhook")]` on `receive-test`.
- **F-10 — Customer `ExternalUserId` Mapping (`User.cs`, `UserPreferencesController.cs`, `Program.cs`)**:
  - Added nullable `ExternalUserId` to `User` (with idempotent `ALTER TABLE Users ADD ExternalUserId` startup guard).
  - `UserPreferencesController.CanAccessExternalUserAsync` now queries `IUserRepository` so customers can manage preferences for their mapped `ExternalUserId` while still forbidding access to other users' IDs.

### 3. Production Security & Transport Hardening
- **F-08 & F-13 — Demo Seeding Guard & Tenant-Scoped Bootstrap Admin (`Program.cs`)**:
  - Guarded demo tenant, application, templates, and bootstrap admin seeding with `app.Environment.IsDevelopment() || Seeding:EnableDemoData`.
  - Scoped bootstrap admin existence check to `(TenantId == defaultTenantId && ApplicationId == defaultAppId)`.
- **F-11 — IP-Partitioned Rate Limiting (`Program.cs`)**:
  - Replaced the global shared fixed-window `"auth"` limiter with `RateLimitPartition.GetFixedWindowLimiter` partitioned by `RemoteIpAddress` for both `"auth"` and `"webhook"` policies (`429 Too Many Requests`).
- **F-12 — Forwarded Headers, HTTPS Redirection, HSTS & `AllowedHosts` (`Program.cs`, `appsettings.json`)**:
  - Enabled `UseForwardedHeaders()` (`X-Forwarded-For` / `X-Forwarded-Proto`), and `UseHsts()` + `UseHttpsRedirection()` in non-Development environments.
  - Restricted `AllowedHosts` in `appsettings.json` to `localhost;127.0.0.1` (Development overrides or configures explicitly).
- **F-14 — Expanded SSRF IPv4/IPv6 Blocklist (`OutboundUrlValidator.cs`)**:
  - Added blocking for `100.64.0.0/10` (CGNAT/Shared), `192.0.0.0/24`, `192.0.2.0/24`, `198.18.0.0/15`, `198.51.100.0/24`, `203.0.113.0/24`, and IPv6 `2001:db8::/32` (plus existing ULA, link-local, multicast, site-local, and IPv4-mapped IPv6).

### 4. Regression Tests — 19 Additional Cases (92/92 Total Passing)
- Improved [`RegressionTestsV2.cs`](NotificationGateway.Tests/Regression/RegressionTestsV2.cs) (`R14/R15` application context, `R32` calling `ProviderResolver.ResolveAsync` directly).
- Created [`RegressionTestsV3.cs`](NotificationGateway.Tests/Regression/RegressionTestsV3.cs) covering F-04, F-05, F-06, F-07, F-08, F-09, F-10, F-11, F-14, and extended `R23` (`Sms`, `WhatsApp`, `Webhook` missing-credentials checks in Production).
- **Latest test run**: **92 passed, 0 failed, 0 skipped** in Release configuration (~3s).

---

## 2026-11-29 — Top-5 Critical Reliability & Security Remediation

1. **Exposed SQL Credentials Guidance**: Verified [`appsettings.json`](NotificationGateway.API/appsettings.json) has empty connection-string placeholders and [`appsettings.Development.json`](NotificationGateway.API/appsettings.Development.json) is untracked in Git; documented SQL password rotation and `git filter-repo` history cleanup steps.
2. **Stuck `DispatchQueued` Recovery** ([`NotificationDelivery.cs`](NotificationGateway.Domain/Entities/NotificationDelivery.cs), [`Repositories.cs`](NotificationGateway.Infrastructure/Persistence/Repositories/Repositories.cs), [`OutboxProcessor.cs`](NotificationGateway.Infrastructure/BackgroundJobs/OutboxProcessor.cs), [`Program.cs`](NotificationGateway.API/Program.cs)): Added `NotificationDelivery.UpdatedAt` (with startup `ALTER TABLE` guard) and updated `GetPendingForRetryAsync` and `RecoverOrphanedPendingDeliveriesAsync` to recover `DispatchQueued` deliveries older than 2 minutes.
3. **Stuck `Processing` Lease Recovery** ([`Repositories.cs`](NotificationGateway.Infrastructure/Persistence/Repositories/Repositories.cs), [`OutboxProcessor.cs`](NotificationGateway.Infrastructure/BackgroundJobs/OutboxProcessor.cs)): Updated `TryClaimForProcessingAsync` to set `UpdatedAt = DateTime.UtcNow` and allow reclaiming/recovering `Processing` deliveries whose lease has exceeded 5 minutes.
4. **SignalR Recipient ID Resolution** ([`IUserRepository.cs`](NotificationGateway.Domain/Interfaces/IUserRepository.cs), [`UserRepository.cs`](NotificationGateway.Infrastructure/Persistence/Repositories/UserRepository.cs), [`SignalRNotificationProvider.cs`](NotificationGateway.Infrastructure/Providers/SignalR/SignalRNotificationProvider.cs)): Added `ResolveByIdentifierAsync` so `SignalRNotificationProvider` resolves external recipient IDs and emails to the internal `User.Id` used by `NotificationHub` when `notification.UserId` is null.
5. **Webhook Test Receiver Hardening** ([`WebhooksController.cs`](NotificationGateway.API/Controllers/WebhooksController.cs), [`Program.cs`](NotificationGateway.API/Program.cs)): Required a minimum 32-character secret in non-Development environments (rejecting shorter secrets with `503`), registered `AddDistributedMemoryCache()`, and integrated `IDistributedCache` into replay protection alongside the bounded in-process cache.
- **Regression Tests**: Added 3 new tests in [`RegressionTestsV3.cs`](NotificationGateway.Tests/Regression/RegressionTestsV3.cs) (`StuckDispatchQueuedAndProcessing_AreRecoveredWhenLeaseExpires`, `SignalRProvider_ResolvesExternalUserId_ToInternalUserIdGroup`, `WebhookTestReceiver_ProductionRejectsShortSecret`). **95/95 passing** in Release configuration (~3s).
