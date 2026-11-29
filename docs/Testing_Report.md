# Testing Report

## 1. Automated Test Suite (`NotificationGateway.Tests`)
- **Framework**: xUnit 2.9.2 + FluentAssertions 7.0.0 + Moq 4.20.72 + EF Core InMemory 9.0.0
- **Command**:
  ```powershell
  dotnet test NotificationGateway.Tests/NotificationGateway.Tests.csproj --configuration Release --no-restore --logger "console;verbosity=normal"
  ```
- **Latest Observed Result (2026-11-29)**:
  - **Total**: 53
  - **Passed**: 53
  - **Failed**: 0
  - **Skipped**: 0
  - **Duration**: 4.38s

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

### D. Regression Tests V2 (`NotificationGateway.Tests/Regression/RegressionTestsV2.cs` — 17 cases)
| Test | Area Verified | Scenario |
|---|---|---|
| `R01_StartupDoesNotDeleteTenantWideConfigurations` | Data Loss Protection | Multiple tenant-wide configurations remain untouched across startups |
| `R02_CustomerCannotReadAnotherCustomerNotification` | IDOR / Read Isolation | Customer token cannot read another user's notification |
| `R03_CustomerCannotCancelAnotherCustomerNotification` | IDOR / Cancellation | Customer token cannot cancel another user's notification |
| `R05_CustomerCannotUpdateAnotherCustomerPreferences` | IDOR / User Preference | Customer token cannot alter another external user's preferences (`403`) |
| `R06_ProviderResolver_NeverSelectsAnotherUsersConfig` | Credential Isolation | ProviderResolver never leaks another user's provider configuration |
| `R08_R10_OutboundUrlValidator_BlocksPrivateAndHttp` (4 rows) | SSRF Defense | Blocks loopback, metadata, RFC1918, and non-HTTPS across Webhook/Push/Voice |
| `R11_R12_R13_WebhookHmac_TamperedHeadersFailVerification` | Replay & Header Tampering | Tampered timestamp or event ID headers fail HMAC verification |
| `R14_R15_WebhookHistory_IsTenantIsolated` | Cross-Tenant Webhooks | Received webhook queue and clear actions are scoped strictly by tenant |
| `R19_DeliveryDispatcher_UpdatesParentNotificationStatus` | Status Lifecycle | Completion of delivery attempt updates parent notification to `Sent` |
| `R21_CancelNotification_CancelsPendingDeliveries` | Cancellation Propagation | Cancelling a notification cascades to mark pending/retrying deliveries `Cancelled` |
| `R22_SubmitDisallowedChannel_ThrowsArgumentException` | Policy Enforcement | Submitting channel not listed in `AllowedChannels` is rejected (`400`) |
| `R23_MissingCredentialsInProduction_FailsSend` | Truthful Delivery | Missing provider credentials return `InvalidCredentials`, not simulated success |
| `R29_DeleteNotificationType_PersistsChanges` | Entity Persistence | Deleting a notification type persists to database via `IUnitOfWork` |
| `R32_ExactPriorityRule_BeatsWildcardPriorityRule` | Routing Priority | Exact priority routing rules take precedence over wildcard rules |
