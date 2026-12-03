# Requirements & Acceptance Criteria

Source of truth: [ASSIGNMENT.md](../ASSIGNMENT.md).

## 1. Authentication, Authorization & Multi-Tenancy

- **Demo API-Key Authentication:** Requests authenticate via a configured `X-Api-Key` header mapped server-side in configuration (`appsettings.json`) to a user record (`UserId`, `CompanyId`, `DisplayName`, `Permissions`/`Roles`).
- **Tenant Isolation:** Shared-database multi-tenancy keyed by `CompanyId`. A scoped `ITenantContext` exposes `CompanyId` and `UserId` from the authenticated `ClaimsPrincipal`—never from client-supplied headers, query strings, or request bodies.
- **EF Core Global Query Filters:** Tenant-owned entities (`Expense`) automatically filter by `CompanyId == _tenantContext.CompanyId`.
- **Policy-Based Authorization:** An `Approver` authorization policy checks the server-derived permission/role claim before allowing expense approval or rejection.

**Acceptance Criteria:**
- Missing or unknown `X-Api-Key` returns `401 Unauthorized`.
- A user from Company A cannot read, list, approve, reject, or view totals for Company B's expenses (`404 Not Found` on single-item lookup/actions; excluded from list results).
- Client-supplied `CompanyId` or role headers/fields cannot elevate privileges or access another tenant's data.
- A non-approver calling approve or reject receives `403 Forbidden`.

## 2. Submit Expenses

- **Endpoint:** `POST /api/expenses`
- **Inputs:** Amount (positive decimal or minor units validated > 0 and converted/persisted as `long AmountMinorUnits`), `ExpenseDate` (`DateOnly` or UTC date), `Description` (required, bounded length), `Category` (required, bounded length).
- **Server-Assigned Fields:** `Id`, `CompanyId`, `SubmittedByUserId`, `Status = Pending`, `CreatedAtUtc`, `UpdatedAtUtc`, concurrency token.
- **Duplicate Warning:** Before or during submission, check for potential duplicates for the **same company and same user**, **exact same `AmountMinorUnits`**, **`ExpenseDate` within ±3 days**, and **similar description** (Jaccard similarity over normalized word tokens ≥ configured threshold, default `0.60`). Return warnings in the response without blocking submission.

**Acceptance Criteria:**
- Valid submission returns `201 Created` with the created expense and a `duplicateWarnings` list (empty when none match).
- Invalid payload (negative/zero amount, missing description/category) returns `400 Bad Request` (`ProblemDetails`).
- Submitting an expense matching user, amount, ±3 days, and similar description creates the expense (`201 Created`) and includes at least one warning identifying the matching expense(s).
- Matching expenses from a *different* user or *different* company never trigger a duplicate warning.

## 3. List Expenses (100k-Row Scale)

- **Endpoint:** `GET /api/expenses`
- **Filters:** Optional `fromDate`, `toDate`, `status`.
- **Paging:** `page` (1-based, default `1`) and `pageSize` (default `20`, capped e.g. max `100`).
- **Performance:** Filtering, sorting (`ExpenseDate DESC, Id DESC`), counting, and paging execute in SQLite using composite indexes on `(CompanyId, ExpenseDate, Id)` and `(CompanyId, Status, ExpenseDate, Id)`.

**Acceptance Criteria:**
- Returns only the authenticated user's company expenses matching the filters, along with pagination metadata (`page`, `pageSize`, `totalCount`, `items`).
- Query executes server-side (`Skip`/`Take` translated to SQL `LIMIT`/`OFFSET`) with no full-table in-memory enumeration.
- Remains responsive when the database contains 100,000+ rows across tenants.

## 4. Approve or Reject Expenses

- **Endpoints:** `POST /api/expenses/{id}/approve`, `POST /api/expenses/{id}/reject` (optional rejection reason).
- **Business Rules:**
  - Caller must satisfy the `Approver` policy (`403 Forbidden` otherwise).
  - Caller cannot approve or reject their own expense (`SubmittedByUserId == currentUserId` → `403 Forbidden` `ProblemDetails`).
  - Only `Pending` expenses can transition to `Approved` or `Rejected` (already `Approved`, `Rejected`, or `Paid` → `409 Conflict` with clear `ProblemDetails` message).
  - Optimistic concurrency token (`Expense.Status` and `ConcurrencyToken`) prevents concurrent double-approval/race conditions (`DbUpdateConcurrencyException` → `409 Conflict`).
- **Outbox:** Approving an expense atomically inserts an `OutboxMessage` in the same database transaction (`SaveChangesAsync`). Rejecting never creates an approval notification.

**Acceptance Criteria:**
- Non-approver receives `403 Forbidden`.
- Approver approving/rejecting own expense receives `403 Forbidden` `ProblemDetails` with a clear error message, and status remains unchanged.
- Re-approving an already approved (or rejected/paid) expense receives `409 Conflict` `ProblemDetails` with a clear error message.
- Successful approval updates status to `Approved`, invalidates the company's monthly total cache for that month, and persists an `OutboxMessage` in the same transaction.

## 5. Payment Webhook Idempotency

- **Endpoint:** `POST /webhooks/payment`
- **Inputs:** JSON `{ "eventId": "..." }` (trimmed, `1..128` non-whitespace characters).
- **Authentication:** Verified via a configured `X-Webhook-Secret` header (`Webhook:Secret`, separate from tenant employee API keys).
- **Idempotency:** `PaymentWebhookEvents` enforces a `UNIQUE` index on `EventId`. Inserts execute atomically via parameterized SQL (`INSERT INTO PaymentWebhookEvents (Id, EventId, ProcessedAtUtc) VALUES (...) ON CONFLICT(EventId) DO NOTHING`).
- **Behavior:** The persistent `PaymentWebhookEvents` record is the simulated business effect (no expense ID or payment amount is specified by [ASSIGNMENT.md](../ASSIGNMENT.md)). First delivery returns `200 OK` with `processed = true`; repeated or concurrent duplicate deliveries return `200 OK` with `processed = false` and persist exactly one record.

**Acceptance Criteria:**
- Missing/invalid webhook secret (including employee API keys) returns `401 Unauthorized`; blank/invalid `eventId` returns `400 Bad Request`.
- Sending the same `eventId` sequentially, concurrently, or across application restarts persists exactly one `PaymentWebhookEvent` record (`processed = true` once, `processed = false` thereafter).

## 6. Persistent Outbox Notification Processing

- **Mechanism:** A single-instance `BackgroundService` (`OutboxProcessorHostedService`) uses `IServiceScopeFactory` to poll `OutboxMessages` where `ProcessedAtUtc IS NULL` in bounded batches, dispatches/logs notifications with the unique `OutboxMessage.Id` via `ILogger`, and sets `ProcessedAtUtc` only after successful delivery. Failures record `Attempts`, `LastError`, and `NextAttemptAtUtc` using bounded exponential backoff.
- **Delivery Semantics:** Provides **at-least-once** delivery (not exactly-once): if the process crashes after logging/sending a notification but before committing `ProcessedAtUtc`, the message remains unprocessed and is retried on startup.
- **Crash Recovery:** Because the `OutboxMessage` commits in the same transaction as the `Approved` status, if the process crashes before the worker runs, the pending message is picked up automatically after restart.

**Acceptance Criteria:**
- Approving an expense writes an unprocessed `OutboxMessage` atomically.
- The background service logs the notification and marks `ProcessedAtUtc`.
- Pre-existing unprocessed `OutboxMessages` left in SQLite across an app restart are processed on startup.

## 7. Monthly Total per Company (Cached)

- **Endpoint:** `GET /api/expenses/monthly-total?year=YYYY&month=MM` (defaults to current UTC year/month if omitted).
- **Definition:** Database-side `SUM(AmountMinorUnits)` of **`Approved`** expenses whose `ExpenseDate` falls within the requested calendar month for the authenticated `CompanyId`, converted to decimal for output.
- **Caching & Synchronization:** Cache-aside using `IMemoryCache` keyed by `monthly-total:{CompanyId}:{Year:D4}-{Month:D2}` with a **5-minute absolute expiration** and per-key `SemaphoreSlim` synchronization (`MonthlyTotalLockStore`) shared across reads and mutations to prevent stale cache repopulation.
- **Invalidation:** Key is invalidated inside the per-key lock after successful expense submission, approval, and rejection.
- **Deployment Assumption:** Single-instance API deployment (`IMemoryCache` and in-process `SemaphoreSlim` are local to one process).

**Acceptance Criteria:**
- Monthly total includes only `Approved` expenses in the requested `(CompanyId, Year, Month)` calendar window.
- Subsequent reads for the same company and month serve from `IMemoryCache` without recomputing from SQLite until invalidated or 5-minute expiration elapses.
- Company A and Company B never share cache entries.
- Submitting, approving, or rejecting an expense invalidates the corresponding company-month total, and concurrent reads + mutations cannot repopulate stale values.

## 8. Error Handling, OpenAPI & Documentation

- Global `IExceptionHandler` maps unhandled exceptions and domain/validation/concurrency errors cleanly to RFC 7807 `ProblemDetails`.
- Built-in .NET 10 OpenAPI document (`/openapi/v1.json`) and Swagger UI (`/swagger`) enabled in `Development` only, with `DemoApiKey` (`X-Api-Key`) and `PaymentWebhook` (`X-Webhook-Secret`) security schemes configured.
- `README.md` documents how to run, key architectural decisions, duplicate detection logic, and future improvements.

## 9. Testing

- Dedicated xUnit + `WebApplicationFactory` integration test project backed by a **real relational SQLite database**.
- Minimum 5 meaningful integration tests covering:
  1. Tenant isolation (Company A vs Company B read/write/cache isolation).
  2. Approval authorization & business rules (non-approver `403`, self-approval blocked, re-approval blocked).
  3. Payment webhook idempotency (duplicate `eventId` processed once).
  4. Duplicate expense detection warning (same user, same amount, ±3 days, similar description warns; non-matching does not).
  5. Persistent outbox recovery/processing + monthly total cache invalidation + concurrency conflict handling.

## 10. Optional Bonus (Time Permitting)

- Category suggestion endpoint/helper (`ICategorySuggester`) using a local deterministic/mock keyword classifier with timeout/invalid-output fallback so failures never block expense workflows. Implement only after all core requirements and tests are green.

## 11. Dynamic Multi-Tenant Onboarding & JWT Auth Enhancement

- **Company Registration (`POST /api/companies/register`):** Dynamically provisions a `Company` + initial `CompanyAdmin`/`Approver` `User` atomically using `IPasswordHasher<User>`, enforces globally unique lowercase email addresses (`409 Conflict` on duplicate), rate-limits requests (`429`), never exposes `PasswordHash`, and returns a 1-hour HS256 JWT.
- **Company Profile (`GET /api/companies/me`) & Invitations (`POST /api/companies/invitations`):** Protected by `[Authorize]` and `CompanyAdmin` policy respectively; derives `CompanyId` strictly from authenticated claims; issues 24-hour single-use cryptographically random codes (stored hashed via SHA-256) strictly for `Employee` or `Approver` permissions.
- **Invitation Redemption (`POST /api/auth/register`):** Validates invitation hash, expiration (`24h`), and exact email match; ignores client-supplied `companyId`/`role`/`permission`; atomically claims the invitation (`ConsumedAtUtc IS NULL`) before creating the `User` and populating `ConsumedByUserId` inside one transaction (`409 Conflict` on concurrent/repeat reuse); rate-limited.
- **Login & Identity (`POST /api/auth/login`, `GET /api/auth/me`):** Authenticates active users via email + password (`401` on invalid credentials or inactive user/company), issues 1-hour JWT with `sub`, `user_id`, `company_id`, `permission` claims, validates issuer/audience/lifetime/signature (`Jwt:SigningKey` kept outside source control), and rate-limits login attempts (`429`).
- **Demo Credentials Boundary:** Seeded Acme/Globex accounts and `DemoAuth` API keys remain restricted to `Development`/`Testing`.
- **Category Suggestion (Dual Gemini + Mock Modes):** Optional `POST /api/expenses/suggest-category` routes to `GeminiCategorySuggestionProvider` (`source: "Gemini"`) when `Gemini:Enabled == true` and `Gemini:ApiKey` is set (`gemini-3.1-flash-lite` default, structured JSON enum output over `ExpenseCategories.Supported`, 5s configurable timeout, per-user + global rate limiting -> `429`), or deterministically to `MockCategorySuggestionProvider` (`source: "Mock"`) via keyword matching when disabled/unconfigured. Preserves caller cancellation and degrades safely on Gemini failures/invalid outputs (`{ suggestedCategory: "Other", source: "Fallback", isFallback: true }`).

1. **Money & Currency:** Single currency (`USD`, 2 decimal places) stored as `long AmountMinorUnits` (cents). Input accepts decimal amount (rounded/validated to 2 decimal places) or minor units; API responses return both `amountMinorUnits` and formatted decimal `amount` for clarity.
2. **Monthly Total Status Scope:** Monthly total sums `Approved` expenses for `(CompanyId, Year, Month)` based on `ExpenseDate`. Cache invalidation runs on Submit, Approve, and Reject under per-key in-process synchronization (single-instance deployment assumption).
3. **Self-Approval Error Code:** Missing `Approver` permission and self-approval/self-rejection both return `403 Forbidden` (`ProblemDetails`), while invalid state transitions and concurrency conflicts return `409 Conflict`.
4. **Duplicate Check Threshold:** Text similarity uses token-based Jaccard similarity (`|A ∩ B| / |A ∪ B|`) after normalizing case, punctuation, and whitespace, with a default threshold of `0.60`.
5. **Webhook Caller & Effect:** `POST /webhooks/payment` is called by an external payment provider without a tenant API key; it authenticates via `X-Webhook-Secret` (`Webhook:Secret`) and persists `PaymentWebhookEvents` (`EventId` unique constraint) as the simulated idempotent business effect.
6. **Outbox Delivery:** Logging a structured message via `ILogger` satisfies notification delivery per `ASSIGNMENT.md`.



## Database-Per-Tenant Isolation Requirements (Implemented)

- **Physical Data Isolation:** Each active company stores `Expenses` and `OutboxMessages` in a dedicated SQLite database (`tenants/tenant_<companyGuidN>.db`), while `master.db` stores global control-plane entities (`Companies`, `Users`, `CompanyInvitations`, `PaymentWebhookEvents`).
- **Path & Provisioning Safety:** Tenant database names are server-generated from company UUIDs, canonicalized strictly under the configured tenant directory, and never auto-created during HTTP request handling (`503 Service Unavailable` when missing). Partial provisioning failures mark `Failed`, deactivate unverified admins, and clean up orphaned SQLite files.
- **Multi-Tenant Worker & Cache Isolation:** `OutboxProcessor` drains pending `ExpenseApproved` outbox rows across all active tenants without `HttpContext` and isolates per-tenant errors; `MonthlyTotalCache` scopes keys by `companyId:D`, `year`, and `month` and invalidates only the affected tenant/month on approval.
- **Non-Destructive Legacy Upgrade:** `--migrate-legacy --source=<path>` snapshots legacy SQLite + WAL state via `SqliteConnection.BackupDatabase`, copies control-plane and per-tenant records idempotently, and verifies counts and minor-unit sums before activation without modifying `teamexpense.db`.
