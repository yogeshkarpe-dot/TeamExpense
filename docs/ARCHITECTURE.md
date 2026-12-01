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
│       ├── Auth/                 # ApiKeyAuthenticationHandler, DemoAuthOptions, TenantContext
│       ├── Background/           # OutboxProcessorHostedService
│       ├── Controllers/          # ExpensesController, WebhooksController, HealthController
│       ├── Data/                 # AppDbContext, Entity configurations, DatabaseInitializer, SystemDbContextFactory
│       ├── Domain/               # Company, User, Expense, ExpenseStatus, OutboxMessage, PaymentWebhookEvent
│       ├── Dtos/                 # Request/Response records & pagination contracts
│       ├── Exceptions/           # DomainException hierarchy & GlobalExceptionHandler
│       ├── Services/             # ExpenseService, DuplicateDetector, MonthlyTotalCache, WebhookService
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
| 1 | Shared-DB multi-tenancy (`CompanyId`) | Every `Expense` and `OutboxMessage` stores `CompanyId` | Simple operational footprint for 2+ companies in one SQLite DB |
| 2 | Scoped tenant context + EF global query filters | `ITenantContext` reads `CompanyId`/`UserId` from `HttpContext.User`; `AppDbContext` applies `HasQueryFilter(e => e.CompanyId == _tenantContext.CompanyId)` | Impossible to accidentally leak another tenant's rows in standard EF queries |
| 3 | Configured demo API-key auth | `AuthenticationHandler<AuthenticationSchemeOptions>` validates `X-Api-Key` against configured key map and builds server-derived `ClaimsPrincipal` | Never trusts client-supplied tenant or role headers; easy to test and explain |
| 4 | Policy-based `Approver` authorization | `options.AddPolicy("Approver", p => p.RequireClaim("permission", "Approver"))` | Decouples endpoint authorization from hardcoded role checks |
| 5 | Integer minor units for money | `long AmountMinorUnits` (e.g., `$12.34` = `1234`) | Exact arithmetic with zero floating-point rounding drift |
| 6 | DB-side filtering, paging & indexes | `AsNoTracking()`, SQL `WHERE`/`ORDER BY`/`LIMIT`/`OFFSET`, composite indexes on `(CompanyId, ExpenseDate, Id)` and `(CompanyId, Status, ExpenseDate, Id)` | Fast execution at 100,000+ rows without loading entities into memory |
| 7 | Optimistic concurrency token | `Expense.Status` (and `ConcurrencyToken`) configured with `.IsConcurrencyToken()` | Prevents double-approval / concurrent state corruption in SQLite and triggers `DbUpdateConcurrencyException` → `409 Conflict` |
| 8 | DB-enforced webhook idempotency | `PaymentWebhookEvents` table with `UNIQUE` index on `EventId`, inserted inside the same transaction as marking the expense `Paid` | Guarantees once-only processing even under concurrent duplicate webhook deliveries |
| 9 | Transactional outbox | Approval updates `Expense.Status` and inserts `OutboxMessage` in one `SaveChangesAsync()` transaction | Eliminates dual-write loss if the app crashes right after approving |
| 10 | `BackgroundService` outbox processor | Single-instance worker (`OutboxProcessorHostedService`) uses `IServiceScopeFactory` and `ISystemDbContextFactory` (`.IgnoreQueryFilters()`), polls bounded batches, logs notification with `OutboxMessage.Id`, marks `ProcessedAtUtc` only after success, and retries failures with bounded exponential backoff | Persistent **at-least-once** notification delivery without an external broker |
| 11 | Company-specific monthly total cache | `IMemoryCache` keyed by `monthly-total:{CompanyId}:{Year:D4}-{Month:D2}`, explicitly evicted on expense create/approve/reject/pay | Tenant-safe read caching with deterministic invalidation |
| 12 | Jaccard similarity duplicate warning | Tokenizes description (lowercase alphanumeric words), computes `|A ∩ B| / |A ∪ B|` against candidate expenses (same user, same amount, `ExpenseDate` within ±3 days) | Fast, deterministic, explainable, requires no external NLP dependencies |
| 13 | Real relational SQLite integration tests | `WebApplicationFactory<Program>` wired to a real temp-file SQLite database (with migrations/schema created) | Exercises real SQLite constraints, unique indexes, concurrency tokens, and query filters |

## 3. Data Model

```text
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
- CompanyId (string, required)
- ExpenseId (Guid, required)
- EventType (string, e.g. "ExpenseApproved")
- PayloadJson (string, required)
- CreatedAtUtc (DateTime, required)
- ProcessedAtUtc (DateTime?, indexed)
- Attempts (int)
- LastError (string?)

ProcessedWebhookEvent
- EventId (string, PK / Unique)
- ExpenseId (Guid, required)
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
1. Caller sends `POST /webhooks/payment` with `X-Webhook-Secret`, `eventId`, `expenseId`.
2. Controller/endpoint validates `X-Webhook-Secret` (`401` on mismatch).
3. Inside a DB transaction:
   - Check `ProcessedWebhookEvents` for `EventId`; if present, return `200 OK` (already processed).
   - Load `Expense` via `IgnoreQueryFilters()` (because webhook is system-authenticated, not tenant-user-authenticated). If missing → `404`.
   - If `Status != Approved` (and not already `Paid` by this event), return `409 Conflict`.
   - Update `Status = Paid`, `PaidAtUtc`, new `ConcurrencyToken`, and insert `ProcessedWebhookEvent(EventId, ExpenseId, UtcNow)`.
   - Commit `SaveChangesAsync()`. If a concurrent request hit the `UNIQUE` constraint on `EventId`, catch the SQLite unique-constraint `DbUpdateException`, verify `EventId` exists, and return `200 OK` idempotently.
   - Evict `IMemoryCache` for the expense's `(CompanyId, ExpenseDate.Year, ExpenseDate.Month)`.

### Error Handling (`IExceptionHandler` + `ProblemDetails`)
- Typed domain exceptions (`NotFoundException` → `404`, `ConflictException` → `409`, `ValidationException` → `400`) and `DbUpdateConcurrencyException` (`409`) are converted into RFC 7807 `ProblemDetails` responses with no leaked stack traces in production.

### SQLite Concurrency & Reliability Configuration
- Enable SQLite WAL mode (`PRAGMA journal_mode=WAL;`) and `PRAGMA busy_timeout=5000;` on connection open so concurrent API requests and the `BackgroundService` outbox worker do not fail with transient `SQLITE_BUSY` errors.

