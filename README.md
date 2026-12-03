# Team Expense API

A multi-tenant Team Expense API built with **.NET 10**, **ASP.NET Core Controllers**, **Entity Framework Core 10**, **SQLite**, and **JWT Bearer Authentication**. It supports both the original evaluated demo companies (`Acme Corp`, `Globex Inc`) and dynamic self-service multi-tenant company onboarding.

---

## How to Run

### Prerequisites
- [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0) (verified on `10.0.401`)

### Configure JWT Signing Secret (Outside Source Control)
`Jwt:SigningKey` is intentionally omitted from [appsettings.json](src/TeamExpense.Api/appsettings.json) and [appsettings.Development.json](src/TeamExpense.Api/appsettings.Development.json) so signing secrets are never committed to source control.

For local Development (recommended):
```powershell
dotnet user-secrets set "Jwt:SigningKey" "your-at-least-32-character-random-signing-secret" --project src/TeamExpense.Api
```
Or via environment variable (Development, Staging, or Production):
```powershell
$env:Jwt__SigningKey = "your-at-least-32-character-random-signing-secret"
```
> **Development Fallback vs. Production Fail-Closed:** Outside `Development`, missing or short (`< 32` byte) `Jwt:SigningKey` values fail startup immediately with an `InvalidOperationException`. In `Development`, if no key is configured yet, an ephemeral cryptographically random 256-bit key is generated in memory with a startup warning (tokens become invalid upon restart).

### Run the API (Development)
```powershell
dotnet run --project src/TeamExpense.Api
```
- **API Base URL:** `http://localhost:5008` (or `https://localhost:7166`)
- **Health Check:** `GET http://localhost:5008/health`
- **OpenAPI Spec:** `GET http://localhost:5008/openapi/v1.json` (Development only)
- **Swagger UI:** `http://localhost:5008/swagger` (Development only)

On startup, `DatabaseInitializer` applies EF Core migrations idempotently to `teamexpense.db` preserving all existing data, enables SQLite WAL mode (`PRAGMA journal_mode = WAL;`), and seeds the two original demo companies exclusively in `Development`/`Testing`.

### Run the Tests
```powershell
dotnet test TeamExpense.slnx
```
All integration tests run against isolated, temporary file-backed SQLite databases via `WebApplicationFactory<Program>` (never EF Core `InMemory`).

### Optional: Seed 100,000 Synthetic Expenses & Run SQLite Benchmark
```powershell
dotnet run --project src/TeamExpense.Api -c Release -- --seed-perf=100000 --benchmark-perf
```

---

## Dynamic Tenant Provisioning Architecture

```text
Unauthenticated Onboarding / Login                  Authenticated Tenant Requests
----------------------------------                  -----------------------------
POST /api/companies/register                        GET  /api/companies/me
POST /api/auth/register                             POST /api/companies/invitations (CompanyAdmin)
POST /api/auth/login                                GET  /api/auth/me
       │                                            GET/POST /api/expenses/**
       ▼                                                   │
ISystemDbContextFactory (.IgnoreQueryFilters())            ▼
 - Global unique Email check                        AppDbContext (Scoped ITenantContext)
 - Atomic Company + Admin creation                   - Global query filters:
 - SHA-256 CodeHash lookup + atomic consume            Company, User, CompanyInvitation,
 - Email + PBKDF2 password verification                Expense, OutboxMessage (CompanyId == CurrentCompanyId)
       │                                             - SaveChanges write ownership guard (403 on cross-tenant)
       ▼                                                   │
Signed 1-Hour HS256 JWT                                    ▼
 (sub, user_id, company_id, permission[]) ─────────► ClaimsPrincipal -> HttpTenantContext (Fail-Closed)
```

### Key Multi-Tenancy Guarantees
1. **No Hardcoded Tenants Required:** Every dynamically registered company gets a server-generated `Guid` `CompanyId` and unique URL slug. Expenses, duplicate detection, monthly total cache keys (`monthly-total:{CompanyId}:{Year:D4}-{Month:D2}`), invitations, and outbox notifications work automatically for any number of companies.
2. **Global Query Filters & Write Guardrails:** [AppDbContext.cs](src/TeamExpense.Api/Data/AppDbContext.cs) filters `Company`, `User`, `CompanyInvitation`, `Expense`, and `OutboxMessage` by `_tenantContext.CompanyId` and rejects any cross-tenant write in `SaveChanges`/`SaveChangesAsync`.
3. **Narrowly Scoped System Access:** [SystemDbContextFactory.cs](src/TeamExpense.Api/Data/SystemDbContextFactory.cs) (`.IgnoreQueryFilters()`) is restricted strictly to startup migration/seeding, cross-tenant background outbox draining, idempotent payment webhook persistence, public registration/login lookups, and active-user token validation.

---

## Company Onboarding Workflow

1. **Company & Administrator Registration (`POST /api/companies/register`):**
   - Validates and normalizes `email` (`Trim().ToLowerInvariant()`), validates non-empty company/admin names and password (`8..128` chars).
   - Generates a unique `CompanyId` and unique slug, hashes the password via `IPasswordHasher<User>` (`PBKDF2-HMAC-SHA512`), assigns `CompanyAdmin` and `Approver` permissions, and inserts `Company` + `User` in one atomic transaction.
   - Database enforces a unique index on `Users.Email` (`409 Conflict` on duplicates). Never returns `PasswordHash`.
2. **Invite Employees or Approvers (`POST /api/companies/invitations`):**
   - Restricted to `CompanyAdmin` policy (`403` for `Employee` or non-admin `Approver`).
   - Derives `CompanyId` and `CreatedByUserId` strictly from authenticated claims (forbids cross-company creation).
   - Accepts only `"Employee"` or `"Approver"` permissions (`"CompanyAdmin"` is rejected with `400 Bad Request` to prevent privilege escalation).
   - Generates a 192-bit cryptographically random code (`RandomNumberGenerator`), stores only its SHA-256 `CodeHash` with a **24-hour expiration**, and returns the plaintext code in the response for local demonstration (no email provider is integrated).
3. **Redeem Invitation (`POST /api/auth/register`):**
   - Looks up invitation by `CodeHash`, verifies it is unconsumed, unexpired (`ExpiresAtUtc > UtcNow`), and matches the submitted email exactly.
   - Resolves `CompanyId` and `Permission` strictly from the persisted invitation (ignoring any forged `companyId`, `role`, or `permission` body fields).
   - Uses an atomic conditional `ExecuteUpdateAsync` inside a database transaction as the first write statement (`WHERE ConsumedAtUtc IS NULL AND ExpiresAtUtc > now`) paired with user creation—guaranteeing single-use consumption under concurrent requests (`409 Conflict` on concurrent/repeat replay).
4. **Password Login (`POST /api/auth/login`):**
   - Verifies email + password against `IPasswordHasher<User>` (with dummy hash verification on unknown emails) and confirms both `User.IsActive` and `Company.IsActive`, returning a generic `401 Unauthorized` on bad credentials or inactive accounts.
   - Issues a signed 1-hour HMAC-SHA256 JWT carrying `sub`, `user_id`, `company_id`, and `permission` claims.

---

## Authentication & Authorization

### Dual Authentication Scheme (`BearerOrApiKey`)
- **JWT Bearer (`Authorization: Bearer <token>`):** Primary authentication for dynamically onboarded and logged-in users. Validates issuer, audience, 1-hour lifetime (`ClockSkew = 5s`), HMAC-SHA256 signature (`RequireSignedTokens = true`), and checks active user/company status in `OnTokenValidated`.
- **Demo API Key (`X-Api-Key`):** Preserved for original assignment compatibility and restricted strictly to `Development`/`Testing` (`DemoAuth:Enabled = false` in [appsettings.json](src/TeamExpense.Api/appsettings.json)).
- **Webhook Secret (`X-Webhook-Secret`):** Independent shared secret strictly for `POST /webhooks/payment` using constant-time comparison (`CryptographicOperations.FixedTimeEquals`). Neither JWTs nor API keys are accepted.

### Authorization Policies & Guardrails
| Policy / Rule | Enforcement |
|---|---|
| `CompanyAdmin` policy | Required for `POST /api/companies/invitations`. Rejects `Employee` and non-admin `Approver` with `403`. |
| `Approver` policy | Required for `POST /api/expenses/{id}/approve` and `/reject`. `CompanyAdmin` users receive `Approver` on company creation, while invited `Approver` users receive `Approver` only. |
| Self-approval guard | `SubmittedByUserId == currentUserId` returns `403 Forbidden` for **all** roles including `CompanyAdmin`. |
| Client-input distrust | Server ignores forged `companyId`, `userId`, `role`, `permission` body fields or `X-Company-Id`/`X-Role` headers. |
| Rate limiting | Built-in ASP.NET Core `FixedWindowRateLimiter` protects `/api/companies/register`, `/api/auth/register` (`10 req / 60s` per IP), and `/api/auth/login` (`15 req / 60s` per IP), returning `429 Too Many Requests` (`ProblemDetails`). |

---

## API Endpoints

| Method | Route | Auth / Policy | Purpose |
|---|---|---|---|
| `GET` | `/health` | Anonymous | Verifies SQLite connectivity |
| `POST` | `/api/companies/register` | Anonymous (Rate limited) | Register a new company + initial `CompanyAdmin`/`Approver` (`201`) |
| `GET` | `/api/companies/me` | Authenticated | Return caller's company profile from tenant claims |
| `POST` | `/api/companies/invitations` | `CompanyAdmin` | Create 24h single-use `Employee`/`Approver` invitation (`201`) |
| `POST` | `/api/auth/register` | Anonymous (Rate limited) | Redeem invitation code + create user atomically (`201`) |
| `POST` | `/api/auth/login` | Anonymous (Rate limited) | Login with email/password for 1-hour JWT (`200`) |
| `GET` | `/api/auth/me` | Authenticated | Return current user identity, tenant ID, and claims |
| `POST` | `/api/expenses` | Authenticated | Submit expense (`Pending`) + return duplicate warnings (`201`) |
| `GET` | `/api/expenses` | Authenticated | Filtered (`fromDate`, `toDate`, `status`) & paged list |
| `GET` | `/api/expenses/{id}` | Authenticated | Retrieve single expense (`404` for foreign tenants) |
| `POST` | `/api/expenses/{id}/approve` | `Approver` | Approve `Pending` expense + transactional `OutboxMessage` |
| `POST` | `/api/expenses/{id}/reject` | `Approver` | Reject `Pending` expense with optional reason |
| `GET` | `/api/expenses/monthly-total` | Authenticated | Cached monthly total (`Approved`) per `(CompanyId, Year, Month)` |
| `POST` | `/api/expenses/suggest-category` | Authenticated (Rate limited) | Optional Google Gemini category suggestion (`Travel`..`Other`) with HTTP `200` fallback |
| `POST` | `/webhooks/payment` | `X-Webhook-Secret` | Idempotent payment webhook (`processed: true` once) |

---

## Swagger UI Testing Examples

Open `http://localhost:5008/swagger` when running in `Development`.

1. **Register a New Company:**
   Call `POST /api/companies/register` (no token required):
   ```json
   {
     "companyName": "Northwind Labs",
     "adminName": "Nora Admin",
     "email": "nora@northwind.example",
     "password": "Password123!"
   }
   ```
   Copy `accessToken` from the response.
2. **Authorize in Swagger UI:**
   Click **Authorize**, paste only the raw JWT string into the **`Bearer`** input (Swagger automatically sends `Authorization: Bearer <token>`), and click **Authorize**.
3. **Invite an Employee:**
   Call `POST /api/companies/invitations`:
   ```json
   {
     "email": "sam@northwind.example",
     "permission": "Employee"
   }
   ```
   Copy `invitationCode` from the response.
4. **Register the Employee & Log In:**
   Call `POST /api/auth/register` (no JWT needed):
   ```json
   {
     "name": "Sam Employee",
     "email": "sam@northwind.example",
     "password": "SamPassword123!",
     "invitationCode": "<paste-invitationCode>"
   }
   ```
   Or later call `POST /api/auth/login` with `{ "email": "sam@northwind.example", "password": "SamPassword123!" }`.
5. **Submit & Approve an Expense:**
   - Authorize as Sam using his JWT and `POST /api/expenses` (note: self-approval is rejected with `403`, and Nora cannot approve her own expenses either).
   - Switch **Authorize -> Bearer** to Nora's JWT (`CompanyAdmin` + `Approver`) and call `POST /api/expenses/{id}/approve`.
6. **Test the Payment Webhook:**
   Click **Authorize**, enter `demo-payment-webhook-secret` under **`PaymentWebhook`** (`X-Webhook-Secret`), and invoke `POST /webhooks/payment` with `{ "eventId": "evt-swagger-1" }`.
7. **Test Optional AI Category Suggestion:**
   While authorized via **`Bearer`** or **`DemoApiKey`**, invoke `POST /api/expenses/suggest-category`:
   ```json
   {
     "description": "Taxi to client office"
   }
   ```
   - With `Gemini:Enabled = true` and `Gemini:ApiKey` configured: returns `200 OK` `{ "suggestedCategory": "Travel", "source": "Gemini", "isFallback": false }`.
   - When disabled or without an API key: uses `MockCategorySuggestionProvider` and returns `200 OK` `{ "suggestedCategory": "Travel", "source": "Mock", "isFallback": false }`.
   - When Gemini fails, times out, or returns invalid output: returns safe `200 OK` `{ "suggestedCategory": "Other", "source": "Fallback", "isFallback": true, "message": "AI categorization is temporarily unavailable." }`.

---

## Optional AI Expense Category Suggestion (Dual Gemini + Mock Modes)

> **Optional Bonus Feature:** The core Team Expense assignment (tenant isolation, expense workflows, outbox notifications, webhook idempotency, monthly total caching, duplicate checks, and onboarding) works 100% independently without any Gemini API key or external AI service.

### Dual Provider Architecture & Automatic Selection
- **[GeminiOptions.cs](src/TeamExpense.Api/Services/GeminiOptions.cs):** Strongly typed `Gemini` configuration (`Enabled`, `ApiKey`, `Model` defaulting to `gemini-3.1-flash-lite`, `BaseUrl`, `TimeoutSeconds` defaulting to `5`).
- **[GeminiCategorySuggestionProvider.cs](src/TeamExpense.Api/Services/GeminiCategorySuggestionProvider.cs):** Keyed `Gemini` provider using a typed `HttpClient` registered via `IHttpClientFactory` to call Google Gemini's `generateContent` REST endpoint with `x-goog-api-key`.
- **[MockCategorySuggestionProvider.cs](src/TeamExpense.Api/Services/MockCategorySuggestionProvider.cs):** Keyed `Mock` offline provider using deterministic normalized keyword matching over `DuplicateDetector.Tokenize`.
- **[CategorySuggestionService.cs](src/TeamExpense.Api/Services/CategorySuggestionService.cs):**
  - Selects **`GeminiCategorySuggestionProvider`** (`source: "Gemini"`, `isFallback: false`) when `Gemini:Enabled == true` and `Gemini:ApiKey` is configured.
  - Selects **`MockCategorySuggestionProvider`** (`source: "Mock"`, `isFallback: false`) when `Gemini:Enabled == false` OR `Gemini:ApiKey` is missing/blank.
  - Returns safe **`Fallback`** (`suggestedCategory: "Other"`, `source: "Fallback"`, `isFallback: true`, `message: "AI categorization is temporarily unavailable."`) when Gemini fails, times out, blocks the prompt, or returns invalid/unsupported output.

### Execution Modes Summary
| Configuration State | Selected Provider | `source` | `isFallback` | External Call? |
|---|---|---|---|---|
| `Gemini:Enabled = true` + valid `Gemini:ApiKey` (success) | `GeminiCategorySuggestionProvider` | `"Gemini"` | `false` | Yes (5s timeout) |
| `Gemini:Enabled = false` OR `Gemini:ApiKey` missing/empty | `MockCategorySuggestionProvider` | `"Mock"` | `false` | No (offline keywords) |
| `Gemini` active, but HTTP error / timeout / invalid response | Safe Fallback handler | `"Fallback"` | `true` | Attempted / aborted |

### Supported Categories & Structured Output Strategy
- Supported categories defined in [ExpenseCategories.cs](src/TeamExpense.Api/Domain/ExpenseCategories.cs): `Travel`, `Lodging`, `Meals`, `Software`, `Supplies`, and `Other`.
- Gemini requests set `generationConfig.responseMimeType = "application/json"` and `generationConfig.responseSchema` with `"enum": ["Travel", "Lodging", "Meals", "Software", "Supplies", "Other"]` plus `systemInstruction` and `<<<DESCRIPTION>>>` delimiters treating expense descriptions strictly as untrusted data.
- `CategorySuggestionService` independently re-validates returned values against `ExpenseCategories.TryNormalize` so malformed JSON, missing fields, unsupported categories, blocked candidates (`promptFeedback.blockReason` / non-`STOP` `finishReason`), HTTP `400/401/403/429/500/503`, timeouts, and network failures safely return `"Fallback"` without failing requests or performing retry storms.

### Behavior Without an API Key
- In [appsettings.json](src/TeamExpense.Api/appsettings.json), `Gemini:Enabled` is `false` and `Gemini:ApiKey` is empty; in [appsettings.Development.json](src/TeamExpense.Api/appsettings.Development.json), `Gemini:ApiKey` is intentionally omitted.
- When disabled or unconfigured, the API starts normally, makes **zero outbound HTTP calls** to Google, and `POST /api/expenses/suggest-category` routes cleanly to `MockCategorySuggestionProvider` (`source: "Mock"`) while normal expense submission (`POST /api/expenses`) remains completely unaffected.

### Rate Limiting & Quota Protection
- Protected by `[Authorize]` and `UseAuthorization()` **before** `UseRateLimiter()`, so unauthenticated requests return `401` immediately without consuming AI quota.
- Combines configurable **per-user** (`CategorySuggestionPerUserPermitLimit = 10` per `60s`) and **global** (`CategorySuggestionGlobalPermitLimit = 30` per `60s`) fixed-window rate limits returning RFC 7807 `429 Too Many Requests` (`ProblemDetails`) to safeguard free-tier quota across all users/tenants.

### Data Privacy & Security Considerations
- **Data Minimization:** Sends *only* the normalized expense `description` text to Gemini—never user IDs, company IDs, amounts, dates, email addresses, JWTs, or database records.
- **Secret Hygiene:** Sent strictly via `x-goog-api-key` header (never query strings), never logged, never returned in HTTP responses, and never committed to source control.
- **Read-Only Side Effects:** `POST /api/expenses/suggest-category` never creates or modifies expenses.

### Google AI Studio Free-Tier Limitations
- **Quota & Throughput Caps:** Free-tier keys enforce strict per-minute (RPM), token (TPM), and daily (RPD) quotas that are shared across requests to the project, which can trigger HTTP `429` or `503` responses (handled via immediate fallback with no retry storms).
- **Model Availability:** Default model `gemini-3.1-flash-lite` is configurable (`Gemini:Model`) because specific preview/model IDs depend on the Google AI Studio project's region and tier; non-existent model IDs return HTTP `404`/`400` and safely fall back to `"Other"`.
- **Timeout Sensitivity & Single-Instance Rate Limits:** Free-tier latency spikes exceeding `TimeoutSeconds` (`5s` default) drop cleanly to `Fallback`, and rate-limit counters live in-process (`FixedWindowRateLimiter`).

### Google AI Studio Setup & Manual Testing (Free Tier)
1. Create a free-tier API key in **Google AI Studio** (do not commit the key or store it in `appsettings*.json`).
2. Verify whether your project has access to `gemini-3.1-flash-lite` (free-tier availability, RPM/RPD limits, and model IDs vary by account/region; override `"Gemini:Model"` if needed).
3. Configure the key locally using User Secrets or an environment variable:
   ```powershell
   dotnet user-secrets set "Gemini:ApiKey" "YOUR_GOOGLE_AI_STUDIO_KEY" --project src/TeamExpense.Api
   # Optional overrides:
   # $env:Gemini__Enabled = "true"
   # $env:Gemini__Model = "gemini-3.1-flash-lite"
   ```
   Or via environment variable:
   ```powershell
   $env:Gemini__Enabled = "true"
   $env:Gemini__ApiKey = "YOUR_GOOGLE_AI_STUDIO_KEY"
   ```
4. Start the API (`dotnet run --project src/TeamExpense.Api`) and test either via Swagger UI (`/swagger`) or PowerShell (`$login = ...` then `POST /api/expenses/suggest-category` with `{ "description": "Taxi to client office" }`).

---

## Database Migration Instructions

Existing `teamexpense.db` databases are preserved in place—never delete or recreate the database file. Startup automatically runs `Database.MigrateAsync()` safely, normalizing existing user emails and backfilling `Permissions` from `Role`.

To apply migrations manually via the local EF Core CLI tool ([dotnet-tools.json](dotnet-tools.json)):
```powershell
dotnet tool restore
dotnet tool run dotnet-ef database update --project src/TeamExpense.Api
```

To scaffold a future migration:
```powershell
dotnet tool run dotnet-ef migrations add <MigrationName> --project src/TeamExpense.Api --output-dir Data/Migrations
```

---

## Demo Credentials (Development & Test Environments Only)

> **Security Notice:** Demo API keys and seeded passwords are defined **only** in [appsettings.Development.json](src/TeamExpense.Api/appsettings.Development.json) and seeded solely when `IHostEnvironment` is `Development` or `Testing`. In [appsettings.json](src/TeamExpense.Api/appsettings.json), `DemoAuth:Enabled` is `false` and `Webhook:Secret` / `Jwt:SigningKey` are empty.

### Seeded Companies & Demo Accounts
All 4 seeded demo accounts support password login in Development (`POST /api/auth/login`) with demo password `DemoPassword123!` as well as `X-Api-Key`:

| Company | User | Email (for `/api/auth/login`) | Role / Permission | `X-Api-Key` (Dev Only) |
|---|---|---|---|---|
| Acme Corp | Alice Employee | `alice@acme.example` | `Employee` | `demo-acme-employee-key` |
| Acme Corp | Bob Approver | `bob@acme.example` | `Approver` | `demo-acme-approver-key` |
| Globex Inc | Carol Employee | `carol@globex.example` | `Employee` | `demo-globex-employee-key` |
| Globex Inc | Dave Approver | `dave@globex.example` | `Approver` | `demo-globex-approver-key` |

- **Demo Webhook Secret (`X-Webhook-Secret` header):** `demo-payment-webhook-secret`

---

## Duplicate Check Logic

Duplicate detection warns on `POST /api/expenses` **without blocking submission** (`201 Created` with a `duplicateWarnings` list) via [DuplicateDetector.cs](src/TeamExpense.Api/Services/DuplicateDetector.cs):

1. **Indexed Database Narrowing:** Queries `Expenses` using composite index `(CompanyId, SubmittedByUserId, AmountMinorUnits, ExpenseDate)` for expenses with the same `CompanyId`, same `SubmittedByUserId`, exact same `AmountMinorUnits`, and `ExpenseDate` within **±3 days**.
2. **Jaccard Token Similarity (`>= 0.60`):** Normalizes descriptions (lowercased, split on non-alphanumeric characters to strip punctuation/whitespace) into unique token sets $A$ and $B$, scoring $\text{Jaccard}(A, B) = \frac{|A \cap B|}{|A \cup B|}$.

---

## Key Original & Onboarding Engineering Decisions

1. **Minor Units (`long AmountMinorUnits`):** Monetary amounts validate range (`0.01..1,000,000.00`) and max 2 decimal places before converting to cents to eliminate floating-point drift.
2. **100k-Row SQLite Performance:** Composite indexes on `(CompanyId, ExpenseDate DESC, Id DESC)` and `(CompanyId, Status, ExpenseDate DESC, Id DESC)` keep filtered/sorted SQL pagination fast at 100,000+ rows.
3. **Optimistic Concurrency & Transactional Outbox:** `Expense.Status` and `ConcurrencyToken` detect races (`DbUpdateConcurrencyException` -> `409 Conflict`). Approvals persist the status change and `ExpenseApproved` `OutboxMessage` in one transaction, processed at-least-once by [OutboxProcessorHostedService.cs](src/TeamExpense.Api/Background/OutboxProcessorHostedService.cs).
4. **Atomic SQLite Webhook & Invitation Concurrency:** Webhooks use `INSERT ... ON CONFLICT(EventId) DO NOTHING`; invitation redemption runs an explicit transaction whose first SQL write is a conditional `UPDATE CompanyInvitations ... WHERE ConsumedAtUtc IS NULL AND ExpiresAtUtc > now` so SQLite WAL acquires its write lock cleanly via `busy_timeout` without `DEFERRED` snapshot-upgrade conflicts.
5. **Cached Monthly Total Synchronization:** [MonthlyTotalCache.cs](src/TeamExpense.Api/Services/MonthlyTotalCache.cs) uses `IMemoryCache` with 5-minute expiration, `CompanyId`-scoped keys, and per-key `SemaphoreSlim` locks shared across reads and mutations.

---

## Security Assumptions, Limitations & Future Production Improvements

- **Single-Instance Assumptions:** `IMemoryCache`, `MonthlyTotalLockStore`, the in-memory `FixedWindowRateLimiter`, and `OutboxProcessorHostedService` assume a single API process, while SQLite serializes writes through one database file. For multi-instance scale-out, migrate to **PostgreSQL**, **Redis** (distributed monthly-total cache + rate limiting), and a distributed message broker or DB lease lock for outbox processing.
- **Synchronous Invitation Delivery for Local Demo:** `POST /api/companies/invitations` returns the plaintext code directly because email delivery is out of scope. In production, send a time-limited redemption link via an email provider (e.g., SendGrid/SES) rather than returning the secret code in the API response, and add invitation listing/revocation endpoints.
- **Token Lifecycle & User Deactivation:** JWTs use a 1-hour lifetime without refresh tokens, and `OnTokenValidated` performs a lightweight PK lookup to honor `IsActive` immediately. In production, add short-lived access tokens (`15m`) + rotating refresh tokens, asymmetric RSA/ECDSA signing keys with `JWKS`/`kid` rotation, account lockout backoff, password complexity/breach checks, and optional SSO/OIDC per tenant.
- **No Unauthenticated Tenant Discovery:** Registration and login avoid exposing company rosters; however, login/invitation duplicate-email checks prioritize clear UX (`409` when registering/inviting an existing email) over strict email-enumeration opacity—production SaaS onboarding could send generic confirmation emails instead.
