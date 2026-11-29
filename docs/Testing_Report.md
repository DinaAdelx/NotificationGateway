# Testing Report

## 1. Automated Test Suite (`NotificationGateway.Tests`)
- **Framework**: xUnit 2.9.2 + FluentAssertions 7.0.0 + Moq 4.20.72 + EF Core InMemory 9.0.0
- **Command**:
  ```powershell
  dotnet test NotificationGateway.Tests/NotificationGateway.Tests.csproj --configuration Release --no-restore --logger "console;verbosity=normal"
  ```
- **Latest Observed Result (2026-11-29)**:
  - **Total**: 36
  - **Passed**: 36
  - **Failed**: 0
  - **Skipped**: 0
  - **Duration**: 2.87s

---

### A. Unit Tests (`NotificationGateway.Tests/Unit/CoreTests.cs` — 14 cases)
| Test | Area Verified |
|---|---|
| `PayloadValidatorTests.ValidateAsync_ValidPayload_ReturnsTrue` | NJsonSchema valid payload check |
| `PayloadValidatorTests.ValidateAsync_MissingRequiredProperty_ReturnsFalse` | NJsonSchema missing required property rejection |
| `TemplateRendererTests.Preview_RendersPlaceholdersProperly` | Handlebars template placeholder rendering |
| `PasswordHasherTests.HashPassword_GeneratesSaltedHash_AndVerifiesCorrectly` | PBKDF2 password hash & verify |
| `PasswordHasherTests.VerifyPassword_WrongPassword_ReturnsFalse` | PBKDF2 wrong password rejection |
| `MultiProviderTests.WebhookSignature_GeneratesValidHmacSha256` | HMAC-SHA256 webhook signature format |
| `MultiProviderTests.SmsProvider_SimulatedSend_ReturnsSuccessAndId` | Vonage SMS simulation fallback |
| `MultiProviderTests.WhatsAppProvider_SimulatedSend_ReturnsSuccessAndWamid` | Green API WhatsApp simulation fallback |
| `MultiProviderTests.HandlebarsRenderer_WebhookJsonTemplate_RendersCleanJson` | Clean JSON rendering for Webhook templates |
| `MultiProviderTests.User_Create_AcceptsAdminAndCustomerRoles` (4 rows) | Normalizes `Admin` / `admin` / `Customer` / `customer` |
| `MultiProviderTests.User_Create_RejectsInvalidRole` | Rejects unsupported roles with `ArgumentException` |

### B. Integration & Lifecycle Tests (`NotificationGateway.Tests/Integration/GatewayLifecycleTests.cs` — 7 cases)
| Test | Area Verified |
|---|---|
| `TenantMiddleware_RejectsCrossTenantHeaderSpoofing_With403` | Rejects mismatched `X-Tenant-Id` header vs JWT claim (`403 Forbidden`) |
| `TenantMiddleware_ValidatesXApiKey_AndBlocksInvalidKey` | Validates `X-Api-Key` against `ApplicationClients` and rejects invalid keys (`401`) |
| `ProviderConfig_UpsertEncryptsAtRest_AndDecryptsOnRead` | Encrypts provider secrets at rest via `AesCredentialEncryptor` and decrypts on read |
| `DeliveryDispatcher_FailsOverToSecondaryProvider_WhenPrimaryFails` | Executes secondary-provider failover via `ResolveFallbacksAsync` |
| `DeliveryDispatcher_SchedulesHangfireRetryOnTransientFailure_AndRecovers` | Schedules Hangfire delayed retry (`ScheduledState`), verifies `ar` localization, and recovers |
| `OutboxProcessor_EnforcesUserPreferenceOptOut` | Enforces `UserPreference.PreferredChannels` opt-out |
| `PushAndVoiceProviders_SimulatedSend_Succeed` | Verifies `PushNotificationProvider` and `VoiceNotificationProvider` |

### C. Security & Reliability Tests (`NotificationGateway.Tests/Security/SecurityAndReliabilityTests.cs` — 15 cases)
| Test | Area Verified |
|---|---|
| `PublicRegistration_ForcesCustomerRole` | Public `Register` forces `Customer` and exposes no `Role` field (`NG-02`) |
| `AesGcmEncryptor_RejectsZeroKey_AndFailsClosedOnTamper` | Rejects all-zero keys and fails closed on tampered ciphertext (`NG-03`, `NG-11`) |
| `JwtTokenService_RejectsMissingOrWeakSecret` | Rejects missing/short JWT secret (`NG-03`) |
| `SignalR_RequiresAuth_AndNeverBroadcastsGlobally` | Verifies `[Authorize]`, no `JoinTenantGroup`, and no `Clients.All` (`NG-04`) |
| `WebhooksController_RejectsInvalidSignature_AndReplayEvents` | Rejects invalid HMAC (`401`) and duplicate `X-Event-ID` replays (`409`) (`NG-05`, `NG-10`, `NG-12`) |
| `WebhookProvider_BlocksSsrfDestinations` (7 rows) | Blocks `http://`, `localhost`, `127.0.0.1`, `169.254.169.254`, `10.0.0.5`, `192.168.1.10`, `[::1]` (`NG-06`) |
| `CrossApplicationAccess_ReturnsNotFound_WithinSameTenant` | Blocks cross-application `GetById` for types, templates, and provider configs (`NG-07`) |
| `TenantMiddleware_RejectsJwtMissingTenantClaims_With401` | Fail-closed `401` when JWT lacks `tenant_id` / `app_id` (`NG-08`) |
| `OutboxProcessor_IsIdempotent_WhenRunTwiceBeforeMarkedProcessed` | Prevents duplicate deliveries on outbox rerun (`NG-09`) |
