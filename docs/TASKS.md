# Implementation Plan & Milestones

Timebox target: **4 hours** total. Update checkboxes only after each milestone is implemented, built, and verified.

## Milestone 1: Solution Setup & Core Foundation (~30 min)
- [x] Create `TeamExpense.slnx`, `src/TeamExpense.Api` (.NET 10 Web API), and `tests/TeamExpense.Tests` (xUnit).
- [x] Add NuGet packages:
  - API: `Microsoft.EntityFrameworkCore.Sqlite`, `Microsoft.EntityFrameworkCore.Design`, `Microsoft.AspNetCore.OpenApi`, `Swashbuckle.AspNetCore.SwaggerUI`.
  - Tests: `Microsoft.AspNetCore.Mvc.Testing`, `Microsoft.EntityFrameworkCore.Sqlite`.
- [x] Configure `IExceptionHandler` + `ProblemDetails`, `ILogger`, built-in OpenAPI + Swagger UI (`/swagger`), and `Program.cs` (`public partial class Program` for `WebApplicationFactory`).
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
- [x] Implement and verify `MonthlyTotalCache` (`IMemoryCache` cache-aside with `monthly-total:{CompanyId}:{Year:D4}-{Month:D2}` keys, 5-minute absolute expiration, SQL `SUM` over `Approved` expenses, per-key `SemaphoreSlim` synchronization, invalidation on submission/approval/rejection) and `GET /api/expenses/monthly-total`.
- [x] Implement `POST /api/expenses/{id}/approve` and `POST /api/expenses/{id}/reject` with:
  - `Approver` policy check (`403`)
  - Self-approval/rejection guard (`403`)
  - Valid state transition check (`Pending` only → `409` otherwise; `Approved`/`Rejected` terminal)
  - Optimistic concurrency token on `Expense.Status` (`DbUpdateConcurrencyException` caught → `409`)
  - Atomic `OutboxMessage` (`ExpenseApproved`) insertion on approval only + cache invalidation
- [x] Implement `OutboxProcessor` and single-instance `OutboxProcessorHostedService` (`BackgroundService` using `IServiceScopeFactory` and `ISystemDbContextFactory`), logging unique `OutboxMessage.Id`, marking `ProcessedAtUtc` only after success, bounded exponential backoff retry, cancellation handling, and crash recovery (at-least-once semantics).
- **Verify:** Approval, rejection, concurrency token, outbox recovery/backoff, and monthly total cache tests pass.

## Milestone 5: Payment Webhook Idempotency (~30 min)
- [x] Configure `Webhook:Secret` and implement `POST /webhooks/payment` with `X-Webhook-Secret` validation (`401` on invalid/missing) and `eventId` validation (`400`).
- [x] Implement atomic SQLite idempotency using `PaymentWebhookEvents` (`UNIQUE` index on `EventId`) with `INSERT ... ON CONFLICT(EventId) DO NOTHING` (`processed=true` first time, `processed=false` on duplicate/concurrent/restart replay).
- **Verify:** Repeated, concurrent, and cross-restart webhook calls with the same `eventId` persist once.

## Milestone 6: Real SQLite Integration Tests (~45 min)
- [x] Build `TeamExpenseApiFactory` using a dedicated real SQLite database file per test fixture (isolated cleanup, no EF `InMemory`).
- [x] Write integration tests covering:
  - [x] Multi-tenancy isolation (Company A vs Company B list, get, approve, monthly total cache).
  - [x] Approval rules (non-approver `403`, self-approval `403`, re-approval `409`, concurrent approval conflict `409`).
  - [x] Payment webhook idempotency (duplicate `eventId`, concurrent duplicate `eventId`, persistence across restarts, invalid secret `401`).
  - [x] Duplicate check warning (same user + amount + ±3 days + similar description `>= 0.60` warns; different user or `< 0.60` does not).
  - [x] Outbox persistence & crash recovery + monthly total cache isolation, invalidation, and stale-repopulation protection.
  - [x] 100k-row query/index composite index verification test (`EXPLAIN QUERY PLAN` + timing).
- **Verify:** `dotnet test` passes 100% against real SQLite.

## Milestone 7: Documentation & Optional Bonus (~15 min)
- [x] Write `README.md` (how to run, demo API keys, key architectural decisions, duplicate detection explanation, what would be improved with more time).
- [x] (Optional Bonus) Add `ICategorySuggester` (`MockKeywordCategoryModel` + `ResilientCategorySuggester`) with bounded timeout and invalid-response fallback (`POST /api/expenses/suggest-category`) + tests.
- [x] Add optional `--seed-perf=100000` / `--benchmark-perf` CLI utility and verify `dotnet restore`, `dotnet build -c Release`, and `dotnet test -c Release`.
- **Verify:** Final Release build (`0 Warning(s)`, `0 Error(s)`) and all tests pass cleanly.

## Milestone 8: Dynamic Multi-Tenant Onboarding & JWT Auth
- [x] Update `Company` and `User` entities (`IsActive`, `Permissions`, `PasswordHash`, globally unique `Email`), add `CompanyInvitation`, and generate `AddDynamicOnboardingAndJwtAuth` migration preserving existing data.
- [x] Implement `JwtOptions` + `JwtSigningKeyProvider` (signing key kept outside source control; fail-closed outside Development), `JwtTokenService` (1-hour expiration), `ConfigureJwtBearerOptions`, `PolicyScheme` (`BearerOrApiKey`), `CompanyAdmin` policy, and endpoint rate limiting (`RegistrationRateLimit`, `LoginRateLimit`).
- [x] Implement `CompaniesController` (`/api/companies/register`, `/api/companies/me`, `/api/companies/invitations`) and `AuthController` (`/api/auth/register`, `/api/auth/login`, `/api/auth/me`) with atomic provisioning/redemption, SHA-256 hashed single-use 24h invitation codes, and strict privilege-escalation / cross-tenant guards.
- [x] Update OpenAPI / Swagger UI (`Bearer`, `DemoApiKey`, `PaymentWebhook` schemes and endpoint summaries), restrict demo credentials to Development/Testing, and update documentation (`README.md`, `docs/ARCHITECTURE.md`, `docs/REQUIREMENTS.md`).
- **Verify:** `dotnet test TeamExpense.slnx` passes (`81/81`) covering all onboarding, concurrency, isolation, security, rate-limit, and legacy scenarios.

## Milestone 9: Optional Dual AI Category Suggestion (Gemini + Mock)
- [x] Create `ExpenseCategories`, `GeminiOptions` (`gemini-3.1-flash-lite`, `TimeoutSeconds = 5`, User Secrets / `Gemini__ApiKey`), `ICategorySuggestionProvider`, `GeminiCategorySuggestionProvider` (typed `HttpClient`, `x-goog-api-key` header, minimal untrusted description payload, structured JSON enum schema), and `MockCategorySuggestionProvider` (deterministic keyword matching).
- [x] Register keyed `Gemini` and `Mock` providers and implement `CategorySuggestionService` routing automatically (`Gemini` when enabled + key configured, `Mock` otherwise; safe `Fallback` on Gemini failures/timeouts/invalid output without swallowing caller cancellation).
- [x] Update `POST /api/expenses/suggest-category` response DTO (`suggestedCategory`, `source`, `isFallback`, `message`), configure per-user + global rate limiting (`UseAuthorization()` before `UseRateLimiter()`), and add Swagger/OpenAPI request/response examples + `README.md` documentation.
- **Verify:** Deterministic integration tests (`Mock`, `Gemini`, `Fallback`, `429` rate limits, OpenAPI) and all assignment tests pass (`111/111`).



## Milestone 10 — Database-Per-Tenant Multi-Tenancy Migration

- [x] Split shared `AppDbContext` into control-plane `MasterDbContext` (`Companies`, `Users`, `CompanyInvitations`, `PaymentWebhookEvents`) and per-company `TenantDbContext` (`Expenses`, `OutboxMessages`) with separate `Master` and `Tenant` EF Core migrations.
- [x] Implement canonical path confinement (`TenantPathResolver`), active tenant/user connection resolution without runtime DB creation (`TenantConnectionResolver`), request/system factories (`ITenantDbContextFactory`, `ISystemTenantDbContextFactory`), and provisioning/compensation (`TenantProvisioningService`).
- [x] Migrate onboarding, expense CRUD/approval concurrency/outbox, monthly total cache (`expenses:monthly-total:{companyId:D}:{year}:{month}`), webhook idempotency, multi-tenant background outbox worker with per-tenant failure isolation, health checks, and 100k-row tenant benchmark.
- [x] Implement and verify WAL-safe non-destructive `LegacyDatabaseMigrator` preserving `teamexpense.db`, `DatabasePerTenantTests` integration suite, and updated documentation (`README.md`, `docs/DEMO_WALKTHROUGH.md`, `docs/ARCHITECTURE.md`, `docs/REQUIREMENTS.md`).
