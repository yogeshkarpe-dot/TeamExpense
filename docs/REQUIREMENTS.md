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
- **Duplicate Warning:** Before or during submission, check for potential duplicates for the **same company and same user**, **exact same `AmountMinorUnits`**, **`ExpenseDate` within ±3 days**, and **similar description** (Jaccard similarity over normalized word tokens ≥ configured threshold, default `0.5`). Return warnings in the response without blocking submission.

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
  - Caller cannot approve or reject their own expense (`SubmittedByUserId == currentUserId` → `400 Bad Request` or `409 Conflict` / `403 Forbidden`—explicitly `400`/`409` `ProblemDetails`; see Assumptions).
  - Only `Pending` expenses can transition to `Approved` or `Rejected` (already `Approved`, `Rejected`, or `Paid` → `409 Conflict` with clear `ProblemDetails` message).
  - Optimistic concurrency token prevents concurrent double-approval/race conditions (`DbUpdateConcurrencyException` → `409 Conflict`).
- **Outbox:** Approving an expense atomically inserts an `OutboxMessage` in the same database transaction (`SaveChangesAsync`).

**Acceptance Criteria:**
- Non-approver receives `403 Forbidden`.
- Approver approving own expense receives `400`/`409` `ProblemDetails` with a clear error message, and status remains unchanged.
- Re-approving an already approved (or rejected/paid) expense receives `409 Conflict` `ProblemDetails` with a clear error message.
- Successful approval updates status to `Approved`, invalidates the company's monthly total cache for that month, and persists an `OutboxMessage` in the same transaction.

## 5. Payment Webhook Idempotency

- **Endpoint:** `POST /webhooks/payment`
- **Inputs:** `eventId` (required unique string), `expenseId` (required), optional payment status/timestamp.
- **Authentication:** Verified via a configured `X-Webhook-Secret` header (separate from tenant API keys).
- **Idempotency:** Persisting `ProcessedWebhookEvent` with a `UNIQUE` index on `EventId` enforces database-level once-only processing.
- **Behavior:** On first delivery of `eventId` for an `Approved` expense, marks the expense `Paid` (with concurrency protection) and records the `EventId` atomically. Duplicate deliveries of the same `eventId` return `200 OK` (idempotent ack) without mutating the expense or re-processing side effects.

**Acceptance Criteria:**
- Sending the same `eventId` twice (sequentially or concurrently) processes the payment state transition only once and returns `200 OK` on both (or safe idempotent response) without errors or duplicate side effects.
- Missing/invalid webhook secret returns `401 Unauthorized`.
- Unknown `expenseId` returns `404 Not Found`; invalid state transition (e.g., paying a `Rejected` or `Pending` expense) returns `409 Conflict` without leaving a false processed record.

## 6. Persistent Outbox Notification Processing

- **Mechanism:** `BackgroundService` polls `OutboxMessages` where `ProcessedAtUtc IS NULL` on a short interval (e.g. every 2 seconds) and processes pending approval notifications by logging structured notification details via `ILogger`, then sets `ProcessedAtUtc`.
- **Crash Recovery:** Because the `OutboxMessage` commits in the same transaction as the `Approved` status, if the process crashes before the worker runs, the pending message is picked up automatically after restart.

**Acceptance Criteria:**
- Approving an expense writes an unprocessed `OutboxMessage` atomically.
- The background service logs the notification and marks `ProcessedAtUtc`.
- Pre-existing unprocessed `OutboxMessages` left in SQLite across an app restart are processed on startup.

## 7. Monthly Total per Company (Cached)

- **Endpoint:** `GET /api/expenses/monthly-total?year=YYYY&month=MM` (defaults to current UTC year/month if omitted).
- **Caching:** Stored in `IMemoryCache` under a company- and month-specific key (`monthly-total:{CompanyId}:{Year:D4}-{Month:D2}`).
- **Invalidation:** Evicted whenever an expense in that `(CompanyId, Year, Month)` is submitted, approved, rejected, or updated (including payment webhook).

**Acceptance Criteria:**
- Subsequent reads for the same company and month serve from `IMemoryCache` without recomputing from SQLite.
- Company A and Company B never share cache entries.
- Submitting, approving, rejecting, or paying an expense updates/invalidates the corresponding company-month total so the next read reflects the new total.

## 8. Error Handling, OpenAPI & Documentation

- Global `IExceptionHandler` maps unhandled exceptions and domain/validation/concurrency errors cleanly to RFC 7807 `ProblemDetails`.
- OpenAPI document + Scalar UI enabled in development for interactive inspection.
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

## Assumptions

1. **Money & Currency:** Single currency (`USD`, 2 decimal places) stored as `long AmountMinorUnits` (cents). Input accepts decimal amount (rounded/validated to 2 decimal places) or minor units; API responses return both `amountMinorUnits` and formatted decimal `amount` for clarity.
2. **Monthly Total Status Scope:** Monthly total sums all non-`Rejected` expenses (`Pending`, `Approved`, `Paid`) for `(CompanyId, Year, Month)` based on `ExpenseDate`. Invalidation occurs on Submit, Approve, Reject, and Payment so any change updates the cached total immediately.
3. **Self-Approval Error Code:** Self-approval/self-rejection returns `403 Forbidden` or `409 Conflict` (`ProblemDetails`)—we standardize on `400 Bad Request` or `409 Conflict`? Let's standardize on `409 Conflict` (business rule violation on the resource state/actor) or `403 Forbidden` (actor forbidden from approving own expense). Standardizing on `400 Bad Request` / `409 Conflict` with a clear `ProblemDetails` `detail` distinguishes business rule failures from missing `Approver` role (`403`). We will use `409 Conflict` for business rule violations (self-approval, already approved/rejected, concurrency conflict) and `403 Forbidden` for missing `Approver` permission.
4. **Duplicate Check Threshold:** Text similarity uses token-based Jaccard similarity (`|A ∩ B| / |A ∪ B|`) after lowercasing and splitting on non-alphanumeric characters, with a default threshold of `0.5`.
5. **Webhook Caller:** `POST /webhooks/payment` is called by an external payment provider without a tenant API key; it authenticates via `X-Webhook-Secret` and resolves the target `Expense` by `ExpenseId` (bypassing user tenant filters after secret validation).
6. **Outbox Delivery:** Logging a structured message via `ILogger` satisfies notification delivery per `ASSIGNMENT.md`.

