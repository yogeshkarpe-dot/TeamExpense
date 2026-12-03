# Team Expense API

A multi-tenant Team Expense API built with **.NET 10**, **ASP.NET Core Controllers**, **Entity Framework Core 10**, and **SQLite** for a timeboxed technical interview assignment.

---

## How to Run

### Prerequisites
- [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0) (verified on `10.0.401`)

### Run the API (Development)
```powershell
dotnet run --project src/TeamExpense.Api
```
- **API Base URL:** `http://localhost:5008` (or `https://localhost:7166`)
- **Health Check:** `GET http://localhost:5008/health`
- **OpenAPI Spec:** `GET http://localhost:5008/openapi/v1.json`
- **Swagger UI:** `http://localhost:5008/swagger` (or `https://localhost:7166/swagger`)

On startup, `DatabaseInitializer` applies EF Core migrations idempotently to a file-backed SQLite database (`teamexpense.db`), enables WAL mode (`PRAGMA journal_mode = WAL;`), and seeds two demo companies with an employee and an approver each.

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

## Demo Authentication (Local Development Only)

> **Security Notice:** Demo credentials live **only** in [appsettings.Development.json](src/TeamExpense.Api/appsettings.Development.json). In [appsettings.json](src/TeamExpense.Api/appsettings.json), `DemoAuth:Enabled` is `false` and `Webhook:Secret` is empty so production deployments fail closed unless real credentials are configured.

### Tenant API Keys (`X-Api-Key` header)

| Company | User | Role / Permission | `X-Api-Key` |
|---|---|---|---|
| Acme Corp | Alice Employee | Employee | `demo-acme-employee-key` |
| Acme Corp | Bob Approver | `Approver` | `demo-acme-approver-key` |
| Globex Inc | Carol Employee | Employee | `demo-globex-employee-key` |
| Globex Inc | Dave Approver | `Approver` | `demo-globex-approver-key` |

Identity (`user_id`, `company_id`, `permission`) is derived exclusively server-side from the configured key map. Arbitrary client headers (`X-Company-Id`, `X-Role`) and forged body fields are ignored.

### Payment Webhook Secret (`X-Webhook-Secret` header)
- Local demo secret: `demo-payment-webhook-secret`

---

## API Endpoints

| Method | Route | Auth / Policy | Purpose |
|---|---|---|---|
| `GET` | `/health` | Anonymous | Verifies SQLite database connectivity |
| `POST` | `/api/expenses` | `X-Api-Key` | Submit an expense (`Pending`) + return non-blocking duplicate warnings |
| `GET` | `/api/expenses` | `X-Api-Key` | Filtered (`fromDate`, `toDate`, `status`) & paged (`page`, `pageSize` max `100`) list |
| `GET` | `/api/expenses/{id}` | `X-Api-Key` | Retrieve a single expense (`404` for other tenants) |
| `POST` | `/api/expenses/{id}/approve` | `Approver` policy | Approve a `Pending` expense + enqueue `ExpenseApproved` outbox row |
| `POST` | `/api/expenses/{id}/reject` | `Approver` policy | Reject a `Pending` expense with optional reason (no outbox row) |
| `GET` | `/api/expenses/monthly-total` | `X-Api-Key` | Cached monthly total (`Approved` expenses) for `year` & `month` |
| `POST` | `/api/expenses/suggest-category` | `X-Api-Key` | Bonus: suggest category from description with timeout/invalid fallback |
| `POST` | `/webhooks/payment` | `X-Webhook-Secret` | Idempotent payment webhook (`processed: true` once, `false` on replay) |

---

## Duplicate Check Logic

Duplicate detection warns on `POST /api/expenses` **without blocking submission** (`201 Created` with a `duplicateWarnings` list). It uses a two-stage strategy implemented in [DuplicateDetector.cs](src/TeamExpense.Api/Services/DuplicateDetector.cs):

1. **Indexed Database Narrowing:** Queries `Expenses` using the composite index `(CompanyId, SubmittedByUserId, AmountMinorUnits, ExpenseDate)` to find existing expenses with:
   - Same tenant (`CompanyId`)
   - Same submitting user (`SubmittedByUserId`)
   - Exact same minor-unit amount (`AmountMinorUnits`)
   - `ExpenseDate` within **±3 days** (`[expenseDate - 3, expenseDate + 3]`)
2. **Jaccard Token Similarity (`>= 0.60`):** Both descriptions are normalized (lowercased, split on non-alphanumeric characters to strip punctuation and extra whitespace) into unique token sets $A$ and $B$, then scored as:
   $$\text{Jaccard}(A, B) = \frac{|A \cap B|}{|A \cup B|}$$
   Any candidate scoring $\ge 0.60$ is returned in `duplicateWarnings`.

---

## Key Architectural Decisions & Why

1. **Shared-Database Multi-Tenancy + Fail-Closed `ITenantContext` + Write Validation:**
   - [HttpTenantContext.cs](src/TeamExpense.Api/Auth/HttpTenantContext.cs) reads `company_id` and `user_id` strictly from authenticated `ClaimsPrincipal` and throws `UnauthorizedAccessException` if unauthenticated.
   - [AppDbContext.cs](src/TeamExpense.Api/Data/AppDbContext.cs) applies global query filters (`e => e.CompanyId == CurrentCompanyId`) and validates tenant ownership on `SaveChanges`/`SaveChangesAsync` (`403` on cross-tenant write attempts).
   - Privileged background/system paths (`DatabaseInitializer`, `OutboxProcessor`, `PaymentWebhookService`) use [SystemDbContextFactory.cs](src/TeamExpense.Api/Data/SystemDbContextFactory.cs) and explicitly call `.IgnoreQueryFilters()` instead of sharing request-scoped tenant access.
2. **Integer Minor Units for Money:**
   - Amounts are validated for positive range (`0.01` to `1,000,000.00`) and at most 2 decimal places, then stored as `long AmountMinorUnits` (cents) to avoid floating-point rounding bugs.
3. **100,000-Row Query Performance:**
   - `GET /api/expenses` uses `AsNoTracking()`, SQL-side `WHERE`/`COUNT`/`ORDER BY ExpenseDate DESC, Id DESC`/`LIMIT`/`OFFSET`, DTO projection, and composite indexes on `(CompanyId, ExpenseDate DESC, Id DESC)` and `(CompanyId, Status, ExpenseDate DESC, Id DESC)`.
   - Global query filters avoid `OR` predicates so SQLite uses the composite indexes directly (verified via `EXPLAIN QUERY PLAN` with 100,000 seeded rows).
4. **Approval Rules & Optimistic Concurrency:**
   - `Approver` policy enforces role permissions (`403`), self-approval/self-rejection is blocked (`403`), and `Approved`/`Rejected` are terminal for review actions (`409`).
   - `Expense.Status` (alongside `ConcurrencyToken`) is configured as `.IsConcurrencyToken()`. `ExpenseService` catches `DbUpdateConcurrencyException` and returns `409 Conflict` (`ProblemDetails`), rolling back any outbox insert.
5. **Transactional Outbox & At-Least-Once `BackgroundService`:**
   - Approving an expense persists the `Expense` update and an `OutboxMessage` (`ExpenseApproved`) in one `SaveChangesAsync()` transaction.
   - [OutboxProcessorHostedService.cs](src/TeamExpense.Api/Background/OutboxProcessorHostedService.cs) (single hosted worker instance) uses `IServiceScopeFactory` to poll bounded batches immediately on startup and periodically thereafter, logs notifications with the unique `OutboxMessage.Id`, marks `ProcessedAtUtc` only after delivery succeeds, and retries failures with bounded exponential backoff (`NextAttemptAtUtc`, `MaxAttempts`).
   - **Delivery Semantics:** Guarantees **at-least-once** delivery (not exactly-once), because a crash after logging but before committing `ProcessedAtUtc` causes re-delivery on restart.
6. **Atomic DB-Enforced Webhook Idempotency:**
   - [PaymentWebhookService.cs](src/TeamExpense.Api/Services/PaymentWebhookService.cs) executes parameterized SQL `INSERT INTO PaymentWebhookEvents (Id, EventId, ProcessedAtUtc) VALUES (...) ON CONFLICT(EventId) DO NOTHING;` backed by a `UNIQUE` index on `EventId`. Simultaneous or replayed requests produce exactly one row (`processed: true` once, `processed: false` on repeats).
7. **Cached Monthly Total with Concurrent Read/Mutation Protection:**
   - [MonthlyTotalCache.cs](src/TeamExpense.Api/Services/MonthlyTotalCache.cs) computes SQL `SUM(AmountMinorUnits)` over `Approved` expenses in the requested calendar month and caches it in `IMemoryCache` under `monthly-total:{CompanyId}:{Year:D4}-{Month:D2}` with a 5-minute absolute expiration.
   - Host-singleton `MonthlyTotalLockStore` (`ConcurrentDictionary<string, SemaphoreSlim>`) synchronizes cache misses and expense mutations (`Create`, `Approve`, `Reject`) so concurrent reads cannot repopulate stale totals after invalidation.
8. **Resilient Bonus Category Suggester:**
   - [CategorySuggestionService.cs](src/TeamExpense.Api/Services/CategorySuggestionService.cs) wraps `ICategoryModel` (`MockKeywordCategoryModel`) with a bounded timeout (`500ms`) and strict category allow-list validation, falling back cleanly to `"Other"` if the model times out, errors, or returns an invalid category.

---

## Single-Instance Assumptions & What I Would Improve With More Time

- **Single-Instance Assumption:** `IMemoryCache`, `MonthlyTotalLockStore` (`SemaphoreSlim`), and the single `OutboxProcessorHostedService` loop assume a single API process. For horizontal scale-out, I would move caching/invalidation to Redis (e.g., pub/sub or versioned cache keys) and add distributed worker leasing or a dedicated message broker (Service Bus / RabbitMQ / Kafka) with consumer-side deduplication.
- **Database & Pagination at Deeper Scale:** Migrate from SQLite to PostgreSQL for higher write concurrency and true row-level locking, and add cursor/keyset pagination (`afterDate`, `afterId`) alongside offset paging for deep-page queries on millions of rows.
- **Authentication & Security:** Replace demo `X-Api-Key` configuration with JWT / OIDC authentication, hashed/rotated API keys or HMAC-signed webhook payloads with timestamp replay protection.
- **Observability & AI Integration:** Add OpenTelemetry tracing/metrics (`outbox_lag`, `cache_hit_ratio`) and plug a real LLM/classifier behind `ICategoryModel` with circuit breaking.
