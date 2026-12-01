# Implementation Plan & Milestones

Timebox target: **4 hours** total. Update checkboxes only after each milestone is implemented, built, and verified.

## Milestone 1: Solution Setup & Core Foundation (~30 min)
- [x] Create `TeamExpense.slnx`, `src/TeamExpense.Api` (.NET 10 Web API), and `tests/TeamExpense.Tests` (xUnit).
- [x] Add NuGet packages:
  - API: `Microsoft.EntityFrameworkCore.Sqlite`, `Microsoft.EntityFrameworkCore.Design`, `Microsoft.AspNetCore.OpenApi`, `Scalar.AspNetCore`.
  - Tests: `Microsoft.AspNetCore.Mvc.Testing`, `Microsoft.EntityFrameworkCore.Sqlite`.
- [x] Configure `IExceptionHandler` + `ProblemDetails`, `ILogger`, OpenAPI + Scalar, and `Program.cs` (`public partial class Program` for `WebApplicationFactory`).
- **Verify:** `dotnet build` succeeds with zero errors.

## Milestone 2: Multi-Tenant Auth & SQLite Data Layer (~45 min)
- [x] Configure demo API-key mappings in `appsettings.Development.json` (2 companies: `acme` and `globex`, each with an employee and an approver key; disabled in `appsettings.json` production defaults).
- [x] Implement `ApiKeyAuthenticationHandler`, `ITenantContext` (scoped, reading claims from `IHttpContextAccessor` and failing closed when unauthenticated), and `Approver` authorization policy.
- [x] Implement domain entities (`Company`, `User`, `Expense`, `ExpenseStatus`, `OutboxMessage`, `PaymentWebhookEvent`) and `AppDbContext` with global query filters (`CompanyId`), tenant write validation, `ISystemDbContextFactory` separation, integer minor units (`AmountMinorUnits`), concurrency token (`ConcurrencyToken`), and composite indexes.
- [x] Configure SQLite WAL mode + `busy_timeout`, initial EF Core migration (`InitialCreate`), idempotent `DatabaseInitializer`, and `GET /health` endpoint.
- **Verify:** `dotnet build` and `dotnet test` pass against isolated real SQLite databases; unauthenticated requests return `401`.

## Milestone 3: Expense Submission, Duplicate Check & 100k-Scale Listing (~45 min)
- [x] Implement `DuplicateDetector` using normalized unique-token Jaccard similarity (`>= 0.60`) after indexed DB filtering (`CompanyId`, `SubmittedByUserId`, `AmountMinorUnits`, `ExpenseDate` within ±3 days).
- [x] Implement `POST /api/expenses` (`CreateExpenseRequest`, minor-unit conversion, DTOs, `201 Created` + `Location`, duplicate warning response) and `GET /api/expenses/{id}`.
- [x] Implement `GET /api/expenses` with database-side inclusive date/status filters (`fromDate`, `toDate`, `status`), `AsNoTracking()`, SQL projection, deterministic sorting (`ExpenseDate DESC, Id DESC`), and pagination (`page`, `pageSize` max `100`).
- **Verify:** Unit and real-SQLite integration tests (including 100k-row composite index query plan & timing check) pass.

## Milestone 4: Approve/Reject, Concurrency, Outbox & Monthly Total Cache (~60 min)
- [ ] Implement and test `MonthlyTotalCache` (`IMemoryCache` keyed by `CompanyId` + `Year` + `Month`, invalidation on create/approve/reject/pay) and `GET /api/expenses/monthly-total` (implementation wired; cache tests pending).
- [x] Implement `POST /api/expenses/{id}/approve` and `POST /api/expenses/{id}/reject` with:
  - `Approver` policy check (`403`)
  - Self-approval/rejection guard (`403`)
  - Valid state transition check (`Pending` only → `409` otherwise; `Approved`/`Rejected` terminal)
  - Optimistic concurrency token on `Expense.Status` (`DbUpdateConcurrencyException` caught → `409`)
  - Atomic `OutboxMessage` (`ExpenseApproved`) insertion on approval only + cache invalidation
- [x] Implement `OutboxProcessor` and single-instance `OutboxProcessorHostedService` (`BackgroundService` using `IServiceScopeFactory` and `ISystemDbContextFactory`), logging unique `OutboxMessage.Id`, marking `ProcessedAtUtc` only after success, bounded exponential backoff retry, cancellation handling, and crash recovery (at-least-once semantics).
- **Verify:** Approval, rejection, concurrency token, and outbox crash-recovery/backoff tests pass; monthly total cache verification pending.

## Milestone 5: Payment Webhook Idempotency (~30 min)
- [ ] Configure `Webhook:Secret` and implement `POST /webhooks/payment` with `X-Webhook-Secret` validation (`401` on invalid/missing).
- [ ] Implement transactional idempotency using `PaymentWebhookEvents` (`UNIQUE` index on `EventId`) + `ISystemDbContextFactory` expense lookup + `Approved` → `Paid` transition + cache eviction.
- [ ] Handle concurrent duplicate `EventId` inserts gracefully (`200 OK` idempotent response).
- **Verify:** Repeated and concurrent webhook calls with same `eventId` process once.

## Milestone 6: Real SQLite Integration Tests (~45 min)
- [x] Build `TeamExpenseApiFactory` using a dedicated real SQLite database file per test fixture (isolated cleanup, no EF `InMemory`).
- [ ] Write integration tests covering:
  - [ ] Multi-tenancy isolation (Company A vs Company B list, get, approve, monthly total cache).
  - [ ] Approval rules (non-approver `403`, self-approval `409`, re-approval `409`, concurrent approval conflict `409`).
  - [ ] Payment webhook idempotency (duplicate `eventId` processed once, invalid secret `401`, invalid state `409`).
  - [ ] Duplicate check warning (same user + amount + ±3 days + similar description warns; different user or low similarity does not).
  - [ ] Outbox persistence & crash recovery (unprocessed outbox rows in SQLite are picked up on host startup and marked processed) + monthly total cache update on expense changes.
  - [ ] Optional: 100k-row query/index smoke benchmark test (fast execution under seeded dataset).
- **Verify:** `dotnet test` passes 100% against real SQLite.

## Milestone 7: Documentation & Optional Bonus (~15 min)
- [ ] Write `README.md` (how to run, demo API keys, key architectural decisions, duplicate detection explanation, what would be improved with more time).
- [ ] (Optional Bonus, only if core milestones are green and time remains) Add `ICategorySuggester` with deterministic/mock classifier and timeout/invalid-response fallback.
- **Verify:** Final `dotnet build` and `dotnet test` pass cleanly.

