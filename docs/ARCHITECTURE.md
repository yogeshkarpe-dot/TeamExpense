# Architecture Overview

## 1. Solution Structure

Single solution (`TeamExpense.slnx`) with one API project and one integration test project:

```text
TeamExpense/
├── AGENTS.md
├── ASSIGNMENT.md
├── README.md
├── TeamExpense.slnx
├── docs/
│   ├── ARCHITECTURE.md
│   ├── REQUIREMENTS.md
│   └── TASKS.md
├── src/
│   └── TeamExpense.Api/
│       ├── Auth/                 # ApiKeyAuthenticationHandler, JwtOptions/TokenService, HttpTenantContext, RateLimiting
│       ├── Background/           # OutboxProcessorHostedService
│       ├── Controllers/          # CompaniesController, AuthController, ExpensesController, WebhooksController, HealthController
│       ├── Data/                 # AppDbContext, Entity configurations, Migrations, DatabaseInitializer, SystemDbContextFactory
│       ├── Domain/               # Company, User, CompanyInvitation, Expense, ExpenseCategories, ExpenseStatus, OutboxMessage, PaymentWebhookEvent
│       ├── Dtos/                 # Request/Response records & pagination contracts
│       ├── Exceptions/           # DomainException hierarchy & GlobalExceptionHandler
│       ├── Services/             # CompanyOnboardingService, AuthService, ExpenseService, DuplicateDetector, MonthlyTotalCache, WebhookService, GeminiCategorySuggestionProvider, MockCategorySuggestionProvider, CategorySuggestionService
│       ├── appsettings.json
│       └── Program.cs
└── tests/
    └── TeamExpense.Tests/
        ├── Infrastructure/       # CustomWebApplicationFactory, SQLite test fixture, auth helpers
        └── IntegrationTests/     # End-to-end API, tenant isolation, auth, concurrency, outbox, cache, webhook tests
```

## 2. Core Engineering Decisions

| # | Decision | Implementation | Why |
|---|----------|----------------|-----|
| 1 | Shared-DB multi-tenancy (`CompanyId`) | Every `User`, `CompanyInvitation`, `Expense`, and `OutboxMessage` stores `CompanyId` | Supports unlimited dynamic companies alongside seeded tenants in one SQLite DB |
| 2 | Scoped tenant context + EF global query filters | `ITenantContext` reads `CompanyId`/`UserId` from `HttpContext.User`; `AppDbContext` applies `HasQueryFilter` (`CompanyId == _tenantContext.CompanyId`) across `Company`, `User`, `CompanyInvitation`, `Expense`, and `OutboxMessage` | Impossible to accidentally leak another tenant's rows in standard EF queries |
| 3 | Dual auth (`Bearer` JWT + Dev-only `DemoApiKey`) | `PolicyScheme` forwards `Authorization: Bearer` to `JwtBearer` (1h HS256 JWT + active check) and `X-Api-Key` to `ApiKeyAuthenticationHandler` (`DemoAuth:Enabled` in Dev/Test only) | Supports dynamic password/invitation auth and original demo API keys cleanly without trusting client headers |
| 4 | Policy-based `Approver` & `CompanyAdmin` authorization | `Approver` and `CompanyAdmin` policies enforce server-derived `permission` claims (`Employee`, `Approver`, `CompanyAdmin`) | Decouples endpoint authorization from hardcoded role checks and prevents privilege escalation |
| 5 | Integer minor units for money | `long AmountMinorUnits` (e.g., `$12.34` = `1234`) | Exact arithmetic with zero floating-point rounding drift |
| 6 | DB-side filtering, paging & indexes | `AsNoTracking()`, SQL `WHERE`/`ORDER BY`/`LIMIT`/`OFFSET`, composite indexes on `(CompanyId, ExpenseDate, Id)` and `(CompanyId, Status, ExpenseDate, Id)` | Fast execution at 100,000+ rows without loading entities into memory |
| 7 | Optimistic concurrency token | `Expense.Status` (and `ConcurrencyToken`) configured with `.IsConcurrencyToken()` | Prevents double-approval / concurrent state corruption in SQLite and triggers `DbUpdateConcurrencyException` → `409 Conflict` |
| 8 | DB-enforced webhook idempotency | `PaymentWebhookEvents` table with `UNIQUE` index on `EventId`, inserted via atomic `INSERT ... ON CONFLICT(EventId) DO NOTHING` | Guarantees once-only processing (`processed=true` once, `processed=false` on replay) even under concurrent deliveries |
| 9 | Transactional outbox | Approval updates `Expense.Status` and inserts `OutboxMessage` in one `SaveChangesAsync()` transaction | Eliminates dual-write loss if the app crashes right after approving |
| 10 | `BackgroundService` outbox processor | Single-instance worker (`OutboxProcessorHostedService`) uses `IServiceScopeFactory` and `ISystemDbContextFactory` (`.IgnoreQueryFilters()`), polls bounded batches, logs notification with `OutboxMessage.Id`, marks `ProcessedAtUtc` only after success, and retries failures with bounded exponential backoff | Persistent **at-least-once** notification delivery without an external broker |
| 11 | Company-specific monthly total cache | `IMemoryCache` cache-aside (`monthly-total:{CompanyId}:{Year:D4}-{Month:D2}`, 5-min absolute expiration) summing `Approved` expenses via SQL `SUM(AmountMinorUnits)`, coordinated by `MonthlyTotalLockStore` per-key `SemaphoreSlim` across reads and mutations | Tenant-safe read caching with stale-repopulation prevention under single-instance deployment |
| 12 | Jaccard similarity duplicate warning | Tokenizes description (lowercase alphanumeric words), computes `|A ∩ B| / |A ∪ B|` against candidate expenses (same user, same amount, `ExpenseDate` within ±3 days) | Fast, deterministic, explainable, requires no external NLP dependencies |
| 13 | Real relational SQLite integration tests | `WebApplicationFactory<Program>` wired to a real temp-file SQLite database (with migrations/schema created) | Exercises real SQLite constraints, unique indexes, concurrency tokens, and query filters |

## 3. Data Model

```text
Company
- Id (Guid, PK)
- Slug (string, max 64, UNIQUE)
- Name (string, max 200)
- IsActive (bool, default true)
- CreatedAtUtc (DateTime)

User
- Id (Guid, PK)
- CompanyId (Guid, FK, indexed)
- Email (string, max 200, globally UNIQUE)
- DisplayName (string, max 120)
- Role (string, max 50)
- Permissions (string, max 200, comma-separated canonical permissions)
- PasswordHash (string?, max 512, PBKDF2 via IPasswordHasher<User>)
- IsActive (bool, default true)
- CreatedAtUtc (DateTime)

CompanyInvitation
- Id (Guid, PK)
- CompanyId (Guid, FK)
- CreatedByUserId (Guid, FK)
- InvitedEmail (string, max 200)
- Permission (string, max 50: Employee | Approver)
- CodeHash (string, max 64, SHA-256 hex, UNIQUE)
- CreatedAtUtc (DateTime)
- ExpiresAtUtc (DateTime, +24 hours)
- ConsumedAtUtc (DateTime?)
- ConsumedByUserId (Guid?, FK)

Expense
- Id (Guid, PK)
- CompanyId (string, required, indexed)
- SubmittedByUserId (string, required)
- AmountMinorUnits (long, required)
- Currency (string, default "USD")
- ExpenseDate (DateOnly, required)
- Description (string, max 500)
- Category (string, max 100)
- Status (ExpenseStatus: Pending | Approved | Rejected | Paid)
- RejectionReason (string?, max 500)
- ReviewedByUserId (string?)
- ReviewedAtUtc (DateTime?)
- PaidAtUtc (DateTime?)
- CreatedAtUtc (DateTime)
- UpdatedAtUtc (DateTime)
- ConcurrencyToken (Guid, IsConcurrencyToken)

Indexes on Expense:
- IX_Expenses_Company_Date_Id (CompanyId, ExpenseDate DESC, Id DESC)
- IX_Expenses_Company_Status_Date_Id (CompanyId, Status, ExpenseDate DESC, Id DESC)
- IX_Expenses_DuplicateLookup (CompanyId, SubmittedByUserId, AmountMinorUnits, ExpenseDate)

OutboxMessage
- Id (Guid, PK)
- CompanyId (Guid, required)
- ExpenseId (Guid, required)
- EventType (string, e.g. "ExpenseApproved")
- PayloadJson (string, required)
- CreatedAtUtc (DateTime, required)
- ProcessedAtUtc (DateTime?, indexed)
- NextAttemptAtUtc (DateTime?)
- Attempts (int)
- LastError (string?)

PaymentWebhookEvent
- Id (Guid, PK)
- EventId (string, max 128, UNIQUE index)
- ProcessedAtUtc (DateTime, required)
```

## 4. Key Request & Background Flows

### Expense Approval + Transactional Outbox
1. Client sends `POST /api/expenses/{id}/approve` with `X-Api-Key`.
2. `ApiKeyAuthenticationHandler` resolves `CompanyId`, `UserId`, and `permission` claims.
3. `[Authorize(Policy = "Approver")]` rejects non-approvers (`403`).
4. `ExpenseService` loads `Expense` (scoped automatically by `CompanyId` global query filter). Missing/other-tenant → `404`.
5. Validates `SubmittedByUserId != currentUserId` (`403 Forbidden`) and `Status == Pending` (`409 Conflict`).
6. Updates `Status = Approved`, `ReviewedByUserId`, `ReviewedAtUtc`, `UpdatedAtUtc`, and generates a new `ConcurrencyToken`.
7. Adds `OutboxMessage` (`ExpenseApproved`) to `AppDbContext`.
8. Calls `SaveChangesAsync()` (atomic SQLite transaction). Catches `DbUpdateConcurrencyException` and throws `409 Conflict`.
9. Evicts `IMemoryCache` entry for `(CompanyId, ExpenseDate.Year, ExpenseDate.Month)`.

### Outbox Delivery Semantics (At-Least-Once)
- `OutboxProcessorHostedService` provides **at-least-once** delivery, **not** exactly-once delivery.
- If the worker logs/sends a notification and crashes before `SaveChangesAsync()` persists `ProcessedAtUtc`, the message stays pending (`ProcessedAtUtc == null`) and is dispatched again on restart.
- Failed dispatches increment `Attempts`, store `LastError`, and schedule `NextAttemptAtUtc` with bounded exponential backoff up to `MaxAttempts`.

### Payment Webhook Idempotency
1. Caller sends `POST /webhooks/payment` with `X-Webhook-Secret` and JSON `{ "eventId": "..." }`.
2. `PaymentWebhookService` validates `X-Webhook-Secret` using constant-time comparison (`401` on mismatch/unconfigured) and validates `eventId` (`400` if blank/invalid).
3. Executes parameterized SQLite `INSERT INTO PaymentWebhookEvents (Id, EventId, ProcessedAtUtc) VALUES (...) ON CONFLICT(EventId) DO NOTHING;`.
4. If `1` row inserted, returns `200 OK` with `{ eventId, processed: true, processedAtUtc }`.
5. If `0` rows inserted (duplicate or concurrent replay), reads existing row and returns `200 OK` with `{ eventId, processed: false, processedAtUtc }`.

### Monthly Total Cache Synchronization & Single-Instance Assumption
- `MonthlyTotalCache` uses `IMemoryCache` (5-minute absolute expiration) and `MonthlyTotalLockStore` (a host-singleton `ConcurrentDictionary<string, SemaphoreSlim>`).
- Cache misses and DB mutations (`Create`, `Approve`, `Reject`) acquire the same `(CompanyId, Year, Month)` semaphore so a reader cannot compute pre-mutation totals and write stale data after a concurrent mutation commits and invalidates the key.
- **Limitation / Assumption:** Because `IMemoryCache` and `SemaphoreSlim` live in-process, this synchronization assumes a single API server instance. Multi-instance horizontal scaling would require a distributed cache (e.g., Redis) and distributed invalidation/locking.

### Error Handling (`IExceptionHandler` + `ProblemDetails`)
- Typed domain exceptions (`NotFoundException` → `404`, `ConflictException` → `409`, `ValidationException` → `400`) and `DbUpdateConcurrencyException` (`409`) are converted into RFC 7807 `ProblemDetails` responses with no leaked stack traces in production.

### SQLite Concurrency & Reliability Configuration
- Enable SQLite WAL mode (`PRAGMA journal_mode=WAL;`) and `PRAGMA busy_timeout=5000;` on connection open so concurrent API requests and the `BackgroundService` outbox worker do not fail with transient `SQLITE_BUSY` errors.

