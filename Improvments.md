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
