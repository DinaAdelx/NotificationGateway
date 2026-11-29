# Multi-Tenant Notification Gateway — Comprehensive Testing Guide & API Walkthrough

The Multi-Tenant Notification Gateway delivers secure, multi-channel notifications across **SignalR, WhatsApp, SMS, Email, Push, Voice, and Webhooks** built on Clean Architecture, tenant & customer isolation, AES-256-GCM credential encryption, outbound SSRF prevention, PBKDF2 (600,000 iterations), and Hangfire resilience.

---

## 🚀 Two Ways to Test

### 1. Interactive Web Test UI (`/`)
Open in your browser:  
👉 **`http://localhost:5022/`**

- **Mandatory Login Gate**: A clean modal gate requires authentication before accessing any gateway controls or viewing notification data.
- **SignalR Real-Time Push Stream**: Live inbound stream with browser toast cards, unread badges, audio chime, and XSS-safe text rendering (`escapeHtml`).
- **Multi-Channel Dispatch Form**: Dispatch a single payload simultaneously across Email, SMS, WhatsApp, SignalR, Push, Voice, and Webhook.
- **Provider Settings Tab**: Configure and encrypt your personal provider credentials (AES-256-GCM) with zero plaintext exposure.
- **Delivery Tracker**: View per-channel delivery attempts, provider codes, retry states, and aggregate delivery status in real-time.
- **Webhook Consumer Inspector**: Inspect incoming webhooks received by `/api/webhooks/receive-test` with canonical HMAC-SHA256 signature verification and tenant isolation.
- **Admin Dashboard**: Inspect tenant- and application-scoped KPIs (total users, deliveries, notification types, failure rates).

---

### 2. Swagger API Documentation (`/swagger`)
Open in your browser:  
👉 **`http://localhost:5022/swagger`**

> **💡 Multi-Tenant Headers in Development:**  
> When running in Development mode, the gateway allows standard development headers:
> - `X-Tenant-Id`: `11111111-1111-1111-1111-111111111111`
> - `X-Application-Id`: `22222222-2222-2222-2222-222222222222`  
> In non-Development environments, valid tenant and application contexts must always be supplied via headers or validated JWT claims.

---

## 📋 Quick Reference: Test Variables & Values

| Variable Name | Obtained From | Example Value | Where Used |
|---|---|---|---|
| `ADMIN_TOKEN` | Bootstrapped Admin Login (`POST /api/v1/auth/login`) | `eyJhbGciOiJIUzI1Ni...` | Admin-only APIs, Dashboard, Provisioning |
| `CUSTOMER_TOKEN` | Customer Registration/Login (`POST /api/v1/auth/register`) | `eyJhbGciOiJIUzI1Ni...` | Customer dispatch, preference management |
| `CUSTOMER_USER_ID` | Response of Registration/Login | `ee259c97-fcb9-4b1d-8175-13aeaffbffe3` | Ownership verification, SignalR group |
| `CUSTOMER_B_TOKEN` | Second Customer Registration | `eyJhbGciOiJIUzI1Ni...` | IDOR & security boundary testing |
| `TYPE_ID` | `POST /api/v1/notification-types` | `3fa85f64-5717-4562-b3fc-2c963f66afa6` | Template creation & schema validation |
| `TEMPLATE_ID` | `POST /api/v1/templates` | `99887766-5544-3322-1100-aabbccddeeff` | Template publish endpoint |
| `NOTIFICATION_ID` | `POST /api/v1/notifications` | `33445566-7788-9900-aabb-ccddeeff0011` | Status query, deliveries, and cancellation |

---

## Step 1: Authentication, Password Hashing & Rate Limiting

### 1.1 Log in as the Bootstrapped System Administrator
The gateway automatically bootstraps a development Administrator on startup if no Admin exists in the database.

- **Method**: `POST`
- **URL**: `http://localhost:5022/api/v1/auth/login`
- **Headers**:
  - `Content-Type: application/json`
  - `X-Tenant-Id: 11111111-1111-1111-1111-111111111111`
  - `X-Application-Id: 22222222-2222-2222-2222-222222222222`
- **Request Body**:
```json
{
  "email": "admin@gateway.local",
  "password": "Admin@Dev2026!"
}
```
- **Expected Response (`200 OK`)**:
```json
{
  "userId": "a1b2c3d4-e5f6-7890-abcd-ef1234567890",
  "email": "admin@gateway.local",
  "fullName": "System Administrator",
  "role": "Admin",
  "token": "eyJhbGciOiJIUzI1NiIsInR5cCI6IkpXVCJ9..."
}
```
> 📌 **Save the `token` ➔ This is your `ADMIN_TOKEN`.**

---

### 1.2 Register Customer Account (Role Escalation Protection)
Public self-registration strictly assigns the **`Customer`** role, ignoring any caller attempts to request `Admin`. Password hashing uses hardened PBKDF2 with 600,000 iterations (`v2$600000$...`).

- **Method**: `POST`
- **URL**: `http://localhost:5022/api/v1/auth/register`
- **Headers**:
  - `Content-Type: application/json`
  - `X-Tenant-Id: 11111111-1111-1111-1111-111111111111`
  - `X-Application-Id: 22222222-2222-2222-2222-222222222222`
- **Request Body**:
```json
{
  "email": "dina.customer@example.com",
  "password": "CustomerSecurePass2026!",
  "fullName": "Dina Customer"
}
```
- **Expected Response (`200 OK`)**:
```json
{
  "userId": "ee259c97-fcb9-4b1d-8175-13aeaffbffe3",
  "email": "dina.customer@example.com",
  "fullName": "Dina Customer",
  "role": "Customer",
  "token": "eyJhbGciOiJIUzI1NiIsInR5cCI6IkpXVCJ9..."
}
```
> 📌 **Save:**
> 1. `userId` ➔ This is your `CUSTOMER_USER_ID`.
> 2. `token` ➔ This is your `CUSTOMER_TOKEN`.

---

### 1.3 Register Second Customer Account (For IDOR Isolation Tests)
- **Method**: `POST`
- **URL**: `http://localhost:5022/api/v1/auth/register`
- **Headers**: Same as above
- **Request Body**:
```json
{
  "email": "other.user@example.com",
  "password": "OtherSecurePass2026!",
  "fullName": "Other User"
}
```
- **Expected Response (`200 OK`)**:
```json
{
  "userId": "99887766-4433-2211-00aa-bbccddeeff00",
  "email": "other.user@example.com",
  "fullName": "Other User",
  "role": "Customer",
  "token": "eyJhbGciOiJIUzI1NiIsInR5cCI6IkpXVCJ9..."
}
```
> 📌 **Save the `token` ➔ This is your `CUSTOMER_B_TOKEN`.**

---

### 1.4 Test Authentication Rate Limiting
To prevent brute-force attacks on credentials, `/api/v1/auth/*` endpoints enforce fixed-window rate limiting (10 requests per minute per IP).

- **Action**: Execute 12 consecutive requests to `POST /api/v1/auth/login`.
- **Expected Response on 11th+ Request (`429 Too Many Requests`)**:
```text
Status: 429 Too Many Requests
```

---

## Step 2: Authorize in Swagger

1. Open `http://localhost:5022/swagger` in your browser.
2. Click the green **Authorize** button at the top-right.
3. In the `Value` input box, you can enter **either**:
   - Just the raw token: `<YOUR_TOKEN>` (e.g. `eyJhbGciOi...`)
   - Or with the Bearer prefix: `Bearer <YOUR_TOKEN>`  
   *(The gateway's resilient extractor automatically handles raw tokens, `Bearer ` prefixes, and strips any surrounding quotes).*
4. Click **Authorize** and then **Close**.

> **💡 Header Consistency Tip:**  
> Ensure the Swagger header parameter `X-Tenant-Id` matches the tenant of your token (`11111111-1111-1111-1111-111111111111` for the default admin and users). If `X-Tenant-Id` differs from the token's `tenant_id` claim, the gateway will return `403 Forbidden` for tenant isolation protection.

---

## Step 3: Configure Provider Credentials (AES-256-GCM Encrypted)

All provider credentials are encrypted at rest using AES-256-GCM authenticated ciphertext (`v1:{iv}:{cipher}:{tag}`). Secrets are never exposed in API responses.

### 3.1 Customer Upsert Personal Provider Settings (SMTP Email)
- **Method**: `POST`
- **URL**: `/api/v1/provider-configurations/upsert`
- **Authorization**: `Bearer <CUSTOMER_TOKEN>`
- **Request Body**:
```json
{
  "providerCode": "SMTP",
  "channel": "Email",
  "isPrimary": true,
  "priority": 1,
  "configuration": {
    "Host": "smtp.gmail.com",
    "Port": 587,
    "UseSsl": false,
    "Username": "dina.notifications@gmail.com",
    "Password": "my-google-app-password-16char",
    "FromEmail": "dina.notifications@gmail.com",
    "FromName": "Dina Orders Gateway"
  }
}
```
- **Expected Response (`200 OK`)**:
```json
{
  "id": "778899aa-bbcc-ddee-ff00-112233445566",
  "providerCode": "SMTP",
  "channel": "Email",
  "isEnabled": true,
  "isPrimary": true,
  "isConfigured": true,
  "message": "Your Email (SMTP) settings were encrypted and saved."
}
```

---

### 3.2 Customer Upsert Personal Webhook Provider
- **Method**: `POST`
- **URL**: `/api/v1/provider-configurations/upsert`
- **Authorization**: `Bearer <CUSTOMER_TOKEN>`
- **Request Body**:
```json
{
  "providerCode": "WEBHOOK",
  "channel": "Webhook",
  "isPrimary": true,
  "priority": 1,
  "configuration": {
    "Secret": "production-webhook-hmac-key-v2-dina-test",
    "TimeoutSeconds": 15
  }
}
```
- **Expected Response (`200 OK`)**: Returns `isConfigured: true`.

---

### 3.3 Verify Provider Privilege Gate (Non-Admin Cannot Create Tenant-Wide Config)
Tenant-wide configurations (`UserId == null`) apply as fallbacks for all users in the tenant. Only Administrators are permitted to create or modify them.

- **Method**: `POST`
- **URL**: `/api/v1/provider-configurations`
- **Authorization**: `Bearer <CUSTOMER_TOKEN>` *(Non-admin caller)*
- **Request Body**:
```json
{
  "providerCode": "TWILIO",
  "channel": "Sms",
  "configuration": { "AccountSid": "AC123", "AuthToken": "secret" },
  "isPrimary": true,
  "priority": 0
}
```
- **Expected Response (`403 Forbidden`)**:
```json
{
  "error": "Only administrators can configure tenant-wide providers."
}
```

---

### 3.4 Admin Upsert Tenant-Wide Provider
- **Method**: `POST`
- **URL**: `/api/v1/provider-configurations`
- **Authorization**: `Bearer <ADMIN_TOKEN>`
- **Request Body**: Same as above.
- **Expected Response (`201 Created`)**: Tenant-wide configuration saved with `userId: null`.

---

### 3.5 Inspect Provider Configurations (No Plaintext Secrets Returned)
- **Method**: `GET`
- **URL**: `/api/v1/provider-configurations`
- **Authorization**: `Bearer <CUSTOMER_TOKEN>`
- **Expected Response (`200 OK`)**:
```json
[
  {
    "id": "778899aa-bbcc-ddee-ff00-112233445566",
    "providerCode": "SMTP",
    "channel": "Email",
    "isEnabled": true,
    "isConfigured": true,
    "requiresReconfiguration": false
  },
  {
    "id": "00000000-0000-0000-0000-000000000000",
    "providerCode": "SMS",
    "channel": "Sms",
    "isEnabled": false,
    "isConfigured": false,
    "requiresReconfiguration": false
  }
]
```
> 🔒 **Security Notice:** The ciphertext and decrypted configuration secrets are strictly stripped from response payloads.

---

## Step 4: Manage User Communication Preferences

Configure user preferred channels, language, disabled notification categories, and quiet hours.

### 4.1 Upsert User Preferences (Language & Quiet Hours)
- **Method**: `PUT`
- **URL**: `/api/v1/preferences`
- **Authorization**: `Bearer <CUSTOMER_TOKEN>`
- **Request Body**:
```json
{
  "externalUserId": "dina.customer@example.com",
  "preferredLanguage": "en",
  "preferredChannels": [
    "Email",
    "SignalR",
    "Webhook"
  ],
  "disabledNotificationTypes": [
    "PROMOTIONAL_NEWSLETTER"
  ],
  "quietHoursEnabled": true,
  "quietHoursStart": "22:00:00",
  "quietHoursEnd": "07:00:00",
  "quietHoursTimezone": "Egypt Standard Time"
}
```
- **Expected Response (`200 OK`)**:
```json
{
  "id": "c1d2e3f4-5678-90ab-cdef-1234567890ab",
  "tenantId": "11111111-1111-1111-1111-111111111111",
  "applicationId": "22222222-2222-2222-2222-222222222222",
  "externalUserId": "dina.customer@example.com",
  "preferredLanguage": "en",
  "preferredChannels": ["Email", "SignalR", "Webhook"],
  "disabledNotificationTypes": ["PROMOTIONAL_NEWSLETTER"],
  "quietHoursEnabled": true,
  "quietHoursStart": "22:00:00",
  "quietHoursEnd": "07:00:00",
  "quietHoursTimezone": "Egypt Standard Time"
}
```

---

### 4.2 Inspect Own Preferences
- **Method**: `GET`
- **URL**: `/api/v1/preferences/dina.customer@example.com`
- **Authorization**: `Bearer <CUSTOMER_TOKEN>`
- **Expected Response (`200 OK`)**: Returns Dina's saved preferences.

---

### 4.3 Verify Cross-User Preference Isolation (IDOR Protection)
Try to inspect Dina's preferences using `CUSTOMER_B_TOKEN`.
- **Method**: `GET`
- **URL**: `/api/v1/preferences/dina.customer@example.com`
- **Authorization**: `Bearer <CUSTOMER_B_TOKEN>`
- **Expected Response (`403 Forbidden`)**:
```text
Status: 403 Forbidden
```
*(Customer accounts can only view and edit their own preferences).*

---

## Step 5: Register Notification Type & Schema (`Admin` Role)

Define a notification category, its `allowedChannels`, and payload JSON schema validation rules.

### 5.1 Register Notification Type
- **Method**: `POST`
- **URL**: `/api/v1/notification-types`
- **Authorization**: `Bearer <ADMIN_TOKEN>`
- **Request Body**:
```json
{
  "code": "ORDER_SHIPPED_V2",
  "displayName": "Order Shipped V2 Notification",
  "description": "Triggered when a package has left the fulfillment warehouse",
  "allowedChannels": [
    "Email",
    "Sms",
    "WhatsApp",
    "SignalR",
    "Webhook"
  ],
  "defaultLanguage": "en",
  "payloadSchema": {
    "type": "object",
    "required": ["orderId", "customerName", "carrier", "trackingUrl"],
    "properties": {
      "orderId": { "type": "string" },
      "customerName": { "type": "string" },
      "carrier": { "type": "string" },
      "trackingUrl": { "type": "string" }
    },
    "additionalProperties": false
  }
}
```
- **Expected Response (`201 Created`)**:
```json
{
  "id": "3fa85f64-5717-4562-b3fc-2c963f66afa6",
  "code": "ORDER_SHIPPED_V2"
}
```
> 📌 **Save the `id` ➔ This is your `TYPE_ID`.**

---

### 5.2 Verify UnitOfWork Persistence on Delete
- **Method**: `DELETE`
- **URL**: `/api/v1/notification-types/{id}`
- **Authorization**: `Bearer <ADMIN_TOKEN>`
- **Expected Behavior**: Properly persists removal with `SaveChangesAsync` and returns `204 No Content`. (Re-create the type if tested).

---

## Step 6: Validate Payload Against Registered Schema

- **Method**: `POST`
- **URL**: `/api/v1/notification-types/{id}/validate-payload` *(Use `TYPE_ID`)*
- **Authorization**: `Bearer <CUSTOMER_TOKEN>`
- **Request Body (Valid)**:
```json
{
  "payload": {
    "orderId": "ORD-2026-X99",
    "customerName": "Dina Adel",
    "carrier": "Aramex Express",
    "trackingUrl": "https://aramex.com/track/ORD-2026-X99"
  }
}
```
- **Expected Response (`200 OK`)**:
```json
{
  "isValid": true,
  "errors": []
}
```

- **Request Body (Invalid — Missing Required Field `orderId`)**:
```json
{
  "payload": {
    "customerName": "Dina Adel",
    "carrier": "Aramex Express",
    "trackingUrl": "https://aramex.com/track/ORD-2026-X99"
  }
}
```
- **Expected Response (`200 OK`)**:
```json
{
  "isValid": false,
  "errors": [
    "Required properties [\"orderId\"] are not present"
  ]
}
```

---

## Step 7: Create & Publish Channel Templates

Templates format message content per channel and language using Handlebars syntax.

### 7.1 Create Email Template
- **Method**: `POST`
- **URL**: `/api/v1/templates`
- **Authorization**: `Bearer <ADMIN_TOKEN>`
- **Request Body**:
```json
{
  "notificationTypeDefinitionId": "3fa85f64-5717-4562-b3fc-2c963f66afa6",
  "channel": "Email",
  "language": "en",
  "subject": "Great news, {{customerName}}! Order {{orderId}} is on the way",
  "content": {
    "content": "<h1>Order Dispatched</h1><p>Hi {{customerName}},</p><p>Your package (Order <strong>{{orderId}}</strong>) has been shipped via {{carrier}}.</p><p><a href=\"{{trackingUrl}}\">Track Package Online</a></p>"
  },
  "variables": ["customerName", "orderId", "carrier", "trackingUrl"]
}
```
- **Expected Response (`201 Created`)**:
```json
{
  "id": "99887766-5544-3322-1100-aabbccddeeff",
  "notificationTypeDefinitionId": "3fa85f64-5717-4562-b3fc-2c963f66afa6"
}
```
> 📌 **Save the `id` ➔ This is your `TEMPLATE_ID`.**

---

### 7.2 Publish the Template
- **Method**: `POST`
- **URL**: `/api/v1/templates/{id}/publish` *(Use `TEMPLATE_ID`)*
- **Authorization**: `Bearer <ADMIN_TOKEN>`
- **Expected Response (`200 OK`)**:
```json
{
  "message": "Template published successfully."
}
```

---

## Step 8: Submit Notification & Policy Enforcement

Submit notifications with channel validation, recipient checking, payload limits, and idempotency guarantees.

### 8.1 Submit Valid Multi-Channel Notification
- **Method**: `POST`
- **URL**: `/api/v1/notifications`
- **Authorization**: `Bearer <CUSTOMER_TOKEN>`
- **Header**: `Idempotency-Key: order-2026-x99-dispatch-01`
- **Request Body**:
```json
{
  "type": "ORDER_SHIPPED_V2",
  "channels": [
    "Email",
    "SignalR",
    "Webhook"
  ],
  "language": "en",
  "priority": "Normal",
  "recipient": {
    "externalUserId": "dina.customer@example.com",
    "email": "dina.adel.sobhi@gmail.com",
    "phone": "+201012345678",
    "webhookUrl": "http://localhost:5022/api/webhooks/receive-test"
  },
  "payload": {
    "orderId": "ORD-2026-X99",
    "customerName": "Dina Adel",
    "carrier": "Aramex Express",
    "trackingUrl": "https://aramex.com/track/ORD-2026-X99"
  },
  "correlationId": "checkout-txn-8877",
  "scheduledAt": null
}
```
- **Expected Response (`202 Accepted`)**:
```json
{
  "notificationId": "33445566-7788-9900-aabb-ccddeeff0011",
  "status": "Accepted",
  "acceptedAt": "2026-11-29T11:45:00Z",
  "statusUrl": "/api/v1/notifications/33445566-7788-9900-aabb-ccddeeff0011",
  "isDuplicate": false
}
```
> 📌 **Save the `notificationId` ➔ This is your `NOTIFICATION_ID`.**

---

### 8.2 Verify Idempotency Guarantee
Re-send the exact same request with header `Idempotency-Key: order-2026-x99-dispatch-01`.
- **Expected Response (`200 OK`)**:
```json
{
  "notificationId": "33445566-7788-9900-aabb-ccddeeff0011",
  "status": "Accepted",
  "acceptedAt": "2026-11-29T11:45:00Z",
  "statusUrl": "/api/v1/notifications/33445566-7788-9900-aabb-ccddeeff0011",
  "isDuplicate": true
}
```
*(No duplicate notifications or deliveries are enqueued).*

---

### 8.3 Verify Channel Policy Enforcement (`AllowedChannels`)
Submit a notification requesting a channel not permitted by `ORDER_SHIPPED_V2` (e.g. `Voice`).
- **Method**: `POST`
- **URL**: `/api/v1/notifications`
- **Authorization**: `Bearer <CUSTOMER_TOKEN>`
- **Request Body**:
```json
{
  "type": "ORDER_SHIPPED_V2",
  "channels": [ "Voice" ],
  "recipient": { "phone": "+201012345678" },
  "payload": { "orderId": "ORD-1", "customerName": "Dina", "carrier": "DHL", "trackingUrl": "https://dhl.com" }
}
```
- **Expected Response (`400 Bad Request`)**:
```json
{
  "error": "Channel 'Voice' is not allowed for notification type 'ORDER_SHIPPED_V2'."
}
```

---

### 8.4 Verify Recipient Channel Validation
Submit an `Email` notification without an email address in the recipient block:
- **Expected Response (`400 Bad Request`)**:
```json
{
  "error": "Recipient email address is required for Email delivery."
}
```

---

### 8.5 Verify Payload Size Limit
Submit a payload with a string field exceeding 256KB:
- **Expected Response (`413 Payload Too Large`)**:
```json
{
  "error": "Notification payload exceeds the maximum allowed size of 256KB."
}
```

---

## Step 9: Track Delivery Status, Lifecycle States & Attempts

### 9.1 Inspect Notification Aggregate Status
- **Method**: `GET`
- **URL**: `/api/v1/notifications/{id}` *(Use `NOTIFICATION_ID`)*
- **Authorization**: `Bearer <CUSTOMER_TOKEN>`
- **Expected Response (`200 OK`)**:
```json
{
  "id": "33445566-7788-9900-aabb-ccddeeff0011",
  "typeCode": "ORDER_SHIPPED_V2",
  "status": "Sent",
  "priority": "Normal",
  "createdAt": "2026-11-29T11:45:00Z",
  "completedAt": "2026-11-29T11:45:02Z",
  "correlationId": "checkout-txn-8877",
  "schemaVersion": 1
}
```

---

### 9.2 Inspect Detailed Per-Channel Deliveries & Attempts
- **Method**: `GET`
- **URL**: `/api/v1/notifications/{id}/deliveries`
- **Authorization**: `Bearer <CUSTOMER_TOKEN>`
- **Expected Response (`200 OK`)**:
```json
[
  {
    "id": "d1e2f3a4-b5c6-7890-1234-567890abcdef",
    "notificationId": "33445566-7788-9900-aabb-ccddeeff0011",
    "channel": "Email",
    "recipientAddress": "dina.adel.sobhi@gmail.com",
    "status": "Sent",
    "attemptCount": 1,
    "createdAt": "2026-11-29T11:45:01Z",
    "completedAt": "2026-11-29T11:45:02Z",
    "attempts": [
      {
        "id": "a1b2c3d4-0000-1111-2222-333344445555",
        "attemptNumber": 1,
        "providerCode": "SMTP",
        "status": "Sent",
        "failureCategory": "None",
        "isRetryable": false,
        "startedAt": "2026-11-29T11:45:01Z",
        "completedAt": "2026-11-29T11:45:02Z"
      }
    ]
  },
  {
    "id": "d2e3f4a5-b6c7-8901-2345-678901bcdefa",
    "notificationId": "33445566-7788-9900-aabb-ccddeeff0011",
    "channel": "SignalR",
    "recipientAddress": "dina.customer@example.com",
    "status": "Sent",
    "attemptCount": 1,
    "createdAt": "2026-11-29T11:45:01Z",
    "completedAt": "2026-11-29T11:45:01Z",
    "attempts": [
      {
        "id": "b2c3d4e5-1111-2222-3333-444455556666",
        "attemptNumber": 1,
        "providerCode": "SIGNALR",
        "status": "Sent",
        "failureCategory": "None",
        "isRetryable": false,
        "startedAt": "2026-11-29T11:45:01Z",
        "completedAt": "2026-11-29T11:45:01Z"
      }
    ]
  }
]
```

---

## Step 10: Verify Security Boundaries & Isolation Protections

### 10.1 Cross-User Ownership Isolation (IDOR Protection)
Try to inspect Dina's notification using Customer B's token:
- **Method**: `GET /api/v1/notifications/{NOTIFICATION_ID}`
- **Authorization**: `Bearer <CUSTOMER_B_TOKEN>`
- **Expected Response**: `404 Not Found` (Notification does not exist in Customer B's scope).

---

### 10.2 Header Spoofing Protection
Send a request with a valid JWT belonging to Tenant A, but provide header `X-Tenant-Id: 99999999-9999-9999-9999-999999999999`.
- **Expected Response (`403 Forbidden`)**:
```json
{
  "error": "Cross-tenant header mismatch is forbidden."
}
```

---

### 10.3 Outbound SSRF Protection (Webhook, Push & Voice)
Attempt to submit a Webhook notification targeting a private loopback or cloud metadata address:
```json
{
  "type": "ORDER_SHIPPED_V2",
  "channels": [ "Webhook" ],
  "recipient": {
    "webhookUrl": "http://169.254.169.254/latest/meta-data/"
  },
  "payload": { "orderId": "X", "customerName": "Dina", "carrier": "X", "trackingUrl": "X" }
}
```
- **Delivery Result**: The delivery attempt immediately fails with `Blocked: Private or loopback IP addresses are not permitted`. Outbound requests to private subnets (`10.0.0.0/8`, `172.16.0.0/12`, `192.168.0.0/16`, `127.0.0.1`, and `169.254.169.254`) are strictly denied at the socket level.

---

## Step 11: Cancel a Notification with Pending Deliveries

- **Method**: `POST`
- **URL**: `/api/v1/notifications/{id}/cancel` *(Use `NOTIFICATION_ID`)*
- **Authorization**: `Bearer <CUSTOMER_TOKEN>`
- **Expected Response (`200 OK`)**:
```json
{
  "message": "Notification cancellation requested."
}
```
- **Verification**: Query `/api/v1/notifications/{id}/deliveries`. Any deliveries that were in `Pending` or `Retrying` state are cascaded to `Cancelled`.

---

## Step 12: Webhook Canonical HMAC-SHA256 & Replay Protection

The gateway computes signatures over a canonical message binding headers and payload together:
```text
v1.{X-Webhook-Timestamp}.{X-Event-ID}.{X-Delivery-Attempt}.{RawBody}
```

### 12.1 Receive Test Webhook
- **Method**: `POST`
- **URL**: `http://localhost:5022/api/webhooks/receive-test`
- **Headers**:
  - `Content-Type: application/json`
  - `X-Webhook-Timestamp: <CURRENT_UNIX_TIMESTAMP>`
  - `X-Event-ID: evt-test-unique-001`
  - `X-Delivery-Attempt: 1`
  - `X-Hub-Signature-256: sha256=<HMAC_SHA256_HEX>`
- **Request Body**:
```json
{
  "eventId": "evt-test-unique-001",
  "eventType": "notification.delivered",
  "orderId": "ORD-2026-X99",
  "tenantId": "11111111-1111-1111-1111-111111111111"
}
```
- **Expected Response (`200 OK`)**:
```json
{
  "status": "accepted",
  "message": "Webhook received and verified successfully.",
  "eventId": "evt-test-unique-001",
  "signatureValid": true
}
```

---

### 12.2 Replay Protection Verification
Re-send the exact same webhook request with identical `X-Event-ID`.
- **Expected Response (`409 Conflict`)**:
```json
{
  "error": "Duplicate webhook event ID (replay rejected)."
}
```

---

### 12.3 Header Tampering Verification
Modify `X-Webhook-Timestamp` or `X-Event-ID` without re-signing the payload.
- **Expected Response (`401 Unauthorized`)**:
```json
{
  "error": "Invalid webhook signature."
}
```

---

## Step 13: Service-to-Service Dispatch with `X-Api-Key`

For backend microservices (e.g., checkout or payment services) dispatching notifications without user tokens:

- **Method**: `POST`
- **URL**: `http://localhost:5022/api/v1/notifications`
- **Headers**:
  - `Content-Type: application/json`
  - `X-Tenant-Id: 11111111-1111-1111-1111-111111111111`
  - `X-Application-Id: 22222222-2222-2222-2222-222222222222`
  - `X-Api-Key: order-service-key-sample`
  - `Idempotency-Key: svc-order-8812`
- **Request Body**: Same schema as Step 8.
- **Expected Response (`202 Accepted`)**: Dispatches the notification under the service's application client.

---

## Step 14: Inspect Admin Dashboard KPIs (`Admin` Only)

- **Method**: `GET`
- **URL**: `/api/v1/admin/dashboard`
- **Authorization**: `Bearer <ADMIN_TOKEN>`
- **Expected Response (`200 OK`)**:
```json
{
  "summary": {
    "totalUsers": 3,
    "adminCount": 1,
    "customerCount": 2,
    "totalNotificationTypes": 1,
    "totalTemplates": 1,
    "totalNotifications": 1,
    "totalDeliveries": 2,
    "sentDeliveries": 2,
    "failedDeliveries": 0
  },
  "users": [ ... ],
  "notificationTypes": [ ... ],
  "recentDeliveries": [ ... ]
}
```
*(KPI counts and recent deliveries are strictly filtered to the authenticated tenant and application).*

---

## 🧪 Automated Regression Test Suite Execution

Run the complete 53-case automated test suite in Release configuration from the terminal:

```powershell
dotnet test NotificationGateway.Tests/NotificationGateway.Tests.csproj --configuration Release --logger "console;verbosity=normal"
```

**Expected Result:**
```text
Passed: 53
Failed: 0
Skipped: 0
Duration: ~4.36s
```
