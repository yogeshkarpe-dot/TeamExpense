# Team Expense API — Architecture

## 1. High-Level Topology (Database-Per-Tenant SQLite)

The Team Expense API keeps a clean layered structure inside a single ASP.NET Core Web API project (`src/TeamExpense.Api`) while enforcing **physical database isolation per tenant** across SQLite files:

- **HTTP / OpenAPI Layer (`Controllers/`, `OpenApi/`):** Model binding, authorization policies, Swagger/OpenAPI schemas, rate limiting, and RFC 7807 `ProblemDetails` responses (`GlobalExceptionHandler`).
- **Authentication & Tenant Identity Layer (`Auth/`):** Dual authentication (`Bearer` JWT primary + `Development`-only `DemoApiKey`), `ClaimsPrincipal` resolution via `ITenantContext`, and `ConfigureJwtBearerOptions.OnTokenValidated` checks against `MasterDbContext`.
- **Database Resolution & Provisioning Layer (`Data/`):**
  - `MasterDbContext` — global control plane (`Companies`, `Users`, `CompanyInvitations`, `PaymentWebhookEvents`).
  - `TenantDbContext` — per-company SQLite operational database (`Expenses`, `OutboxMessages`).
  - `TenantPathResolver` — canonical filename & root-directory confinement + safe `SqliteConnectionStringBuilder`.
  - `TenantConnectionResolver` — request-scoped verification of user membership, `Company.IsActive`, `ProvisioningStatus.Active`, and database existence (`SqliteOpenMode.ReadWrite`).
  - `TenantDbContextFactory` / `SystemTenantDbContextFactory` — separates user-scoped HTTP resolution from trusted `HttpContext`-free worker/migration resolution.
  - `TenantProvisioningService` — creates, migrates, enables `WAL`, verifies tables, and runs failure compensation.
  - `LegacyDatabaseMigrator` — WAL-safe online snapshot offline migrator from shared `teamexpense.db`.
- **Application Services (`Services/`):** `CompanyOnboardingService`, `AuthService`, `ExpenseService`, `DuplicateDetector`, `MonthlyTotalCache`, `PaymentWebhookService`, `CategorySuggestionService` (`GeminiCategorySuggestionProvider` + `MockCategorySuggestionProvider`).
- **Background Processing (`Background/`):** `OutboxProcessorHostedService` + `OutboxProcessor` discovering active tenants via `MasterDbContext` and processing per-tenant `OutboxMessages` with failure isolation.

---

## 2. Database Schema & Query Patterns

### Master Database (`master.db`)
- **`Companies`:** `Id` (PK), `Slug` (Unique), `Name`, `DatabaseName` (Unique, e.g. `tenant_<guidN>.db`), `ProvisioningStatus` (`Provisioning` / `Active` / `Failed` / `Suspended`), `IsActive`, `CreatedAtUtc`.
- **`Users`:** `Id` (PK), `CompanyId` (FK -> `Companies.Id`), `Email` (Unique global index), `DisplayName`, `Role`, `Permissions`, `PasswordHash`, `IsActive`, `CreatedAtUtc`.
- **`CompanyInvitations`:** `Id` (PK), `CompanyId`, `CreatedByUserId`, `InvitedEmail`, `Permission`, `CodeHash` (Unique SHA-256), `ExpiresAtUtc`, `ConsumedAtUtc`, `ConsumedByUserId`.
- **`PaymentWebhookEvents`:** `Id` (PK), `EventId` (Unique), `ProcessedAtUtc`.

### Per-Tenant Databases (`tenants/tenant_<companyIdN>.db`)
- **`Expenses`:** `Id` (PK), `CompanyId`, `SubmittedByUserId`, `AmountMinorUnits` (`long`), `Currency`, `ExpenseDate` (`DateOnly`), `Description`, `Category`, `Status` (concurrency token), `RejectionReason`, `ReviewedByUserId`, `ReviewedAtUtc`, `PaidAtUtc`, `CreatedAtUtc`, `UpdatedAtUtc`, `ConcurrencyToken`.
  - Composite Indexes:
    - `IX_Expenses_CompanyId_ExpenseDate_Id`
    - `IX_Expenses_CompanyId_Status_ExpenseDate_Id`
    - `IX_Expenses_CompanyId_SubmittedByUserId_AmountMinorUnits_ExpenseDate`
- **`OutboxMessages`:** `Id` (PK), `CompanyId`, `ExpenseId` (local FK -> `Expenses.Id`), `EventType`, `PayloadJson`, `CreatedAtUtc`, `ProcessedAtUtc`, `NextAttemptAtUtc`, `Attempts`, `LastError`.
  - Composite Index: `IX_OutboxMessages_ProcessedAtUtc_NextAttemptAtUtc_Attempts_CreatedAtUtc`.

All database connections enable `PRAGMA foreign_keys = ON; PRAGMA journal_mode = WAL; PRAGMA synchronous = NORMAL; PRAGMA busy_timeout = 5000;` via `SqlitePragmaInterceptor`.

---

## 3. Core Safety & Concurrency Guarantees

1. **Zero Client-Trusted Tenant Routing:** Every tenant database handle is opened solely from server-validated JWT/API-key claims (`CompanyId`) looked up in `MasterDbContext.Companies.DatabaseName`.
2. **Defense-in-Depth Query Filters & Write Guards:** `TenantDbContext` enforces `CompanyId == TenantCompanyId` query filters and blocks `Guid.Empty` or mismatched `CompanyId` writes inside `SaveChangesAsync`.
3. **No Silent Runtime File Creation:** Missing tenant `.db` files reject requests with `503 Service Unavailable` rather than creating empty database files on the fly.
4. **Atomic Approval + Outbox + Cache Invalidation:** `ExpenseService.TransitionPendingExpenseAsync` executes optimistic concurrency (`Status` concurrency token) + `OutboxMessage` insertion inside one tenant `SaveChangesAsync` transaction wrapped by per-key `SemaphoreSlim` cache invalidation (`expenses:monthly-total:{companyId:D}:{year}:{month}`).
5. **Cross-Database Trade-Off:** Because `master.db` and `tenants/*.db` are distinct SQLite files, company provisioning uses an explicit reservation -> migration -> table verification -> activation saga with compensating cleanup (`Failed` status + file removal) instead of cross-file foreign keys or distributed 2PC.
