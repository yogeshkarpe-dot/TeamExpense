# Team Expense API

An interview-ready **multi-tenant ASP.NET Core (.NET 10) Team Expense API** built with **EF Core 10**, **SQLite database-per-tenant physical isolation**, **JWT Bearer + Development-only API Key authentication**, **optimistic concurrency**, **transactional outbox processing**, **tenant-isolated memory caching**, and **optional dual-provider AI category suggestion (Google Gemini + deterministic local Mock)**.

---

## 1. Architecture Overview (Database-Per-Tenant SQLite)

The application uses a **control-plane / data-plane split** so every company stores its operational financial records (`Expenses`, `OutboxMessages`) in its own physical SQLite database file while a lightweight Master database manages global tenant metadata, authentication identities, invitations, and webhook deduplication.

```text
                       +-------------------------------------------+
                       |             Master SQLite DB              |
                       |                (master.db)                |
                       |  Companies, Users, CompanyInvitations,    |
                       |  PaymentWebhookEvents                     |
                       +-------------+---------------+-------------+
                                     |               |
        Catalog / Auth Lookup        |               |  Background Active
        (JWT & TenantConnection-     |               |  Tenant Discovery
         Resolver)                   |               |  (OutboxProcessor)
                                     v               v
+--------------------------------------+   +--------------------------------------+
| Authenticated Request                |   | Trusted Worker Context               |
| ITenantContext ->                    |   | ISystemTenantDbContextFactory        |
| ITenantConnectionResolver ->         |   | (No HttpContext dependency)          |
| ITenantDbContextFactory              |   +------------------+-------------------+
+------------------+-------------------+                      |
                   | Strict Canonical Path + Active +         |
                   | SqliteOpenMode.ReadWrite                 |
                   v                                          v
      +-------------------------------------------------------------------------+
      |         Application-Owned Tenant Database Directory (/tenants)          |
      |                                                                         |
      |  tenant_11111111111111111111111111111100.db  (Acme Corp)               |
      |  tenant_22222222222222222222222222222200.db  (Globex Inc)              |
      |  tenant_<companyGuidN>.db                    (Dynamically provisioned)  |
      |  [Expenses, OutboxMessages]                                             |
      +-------------------------------------------------------------------------+
```

### Master Database Responsibilities (`MasterDbContext`)
- **Database file:** Configured via `ConnectionStrings:MasterConnection` (default `Data Source=master.db`).
- **Tables:**
  - `Companies` — Company catalog including `DatabaseName` (unique) and `ProvisioningStatus` (`Provisioning`, `Active`, `Failed`, `Suspended`), plus `IsActive`.
  - `Users` — Cross-tenant identity lookup (unique `Email`, hashed passwords via `IPasswordHasher<User>`, permissions `Employee`, `Approver`, `CompanyAdmin`).
  - `CompanyInvitations` — Single-use hashed 24-hour onboarding invitation codes.
  - `PaymentWebhookEvents` — Global idempotent webhook log with unique `EventId` constraint.

### Tenant Database Responsibilities (`TenantDbContext`)
- **Database files:** Application-owned root configured via `Tenancy:TenantDatabaseDirectory` (default `tenants`), named strictly via `TenantPathResolver.GenerateTrustedDatabaseName(companyId)` as `tenant_{companyId:N}.db`.
- **Tables:**
  - `Expenses` — Monetary amounts persisted as `long AmountMinorUnits` (never `float` or `double`), `DateOnly ExpenseDate`, `Status` configured as an EF Core concurrency token alongside `ConcurrencyToken`, and composite indexes for paginated queries and duplicate detection.
  - `OutboxMessages` — `ExpenseApproved` notification events with `ExpenseId -> Expenses.Id` local FK, retry tracking (`Attempts`, `NextAttemptAtUtc`, `ProcessedAtUtc`, `LastError`).
- **Defense-in-Depth Isolation:** Each `TenantDbContext` instance binds to its resolved tenant `CompanyId` (`TenantCompanyId`), retains global EF Core query filters (`CompanyId == TenantCompanyId`), and validates `ITenantEntity.CompanyId` on `SaveChanges` / `SaveChangesAsync` (failing closed on `Guid.Empty` or mismatch).

---

## 2. Dynamic Connection Resolution & Security Guardrails

Implemented in [`TenantPathResolver`](src/TeamExpense.Api/Data/TenantPathResolver.cs), [`TenantConnectionResolver`](src/TeamExpense.Api/Data/TenantConnectionResolver.cs), and [`TenantDbContextFactory`](src/TeamExpense.Api/Data/TenantDbContextFactory.cs):

1. **Server-Derived Tenant Identity:** `ITenantContext` (`HttpTenantContext`) derives `CompanyId`, `UserId`, and `Permissions` strictly from validated `ClaimsPrincipal` claims — never from client headers, query parameters, or request bodies.
2. **Canonical Path Validation:** `TenantPathResolver.ValidateAndResolvePath` rejects empty/whitespace strings, null bytes, `/`, `\`, `..`, rooted paths, and non-matching filenames (`^[a-zA-Z0-9._-]+\.db$`), and verifies `Path.GetFullPath(combined)` starts with `Path.GetFullPath(TenantDatabaseRootPath) + Path.DirectorySeparatorChar` (returning `403 Forbidden` via `ForbiddenException` if invalid).
3. **Active Membership & Status Check:** `TenantConnectionResolver` verifies the authenticated user is active, the company `IsActive == true`, and `ProvisioningStatus == TenantProvisioningStatus.Active` in `MasterDbContext` (`401 Unauthorized` if inactive/missing, `403 Forbidden` if suspended/provisioning).
4. **No Silent File Creation at Runtime:** Runtime requests resolve with `SqliteOpenMode.ReadWrite` AND verify `File.Exists(fullPath)`. If a tenant's `.db` file is missing or deleted, the request fails cleanly with **`503 Service Unavailable`** (`ProblemDetails`) without creating an empty SQLite file.

---

## 3. Company Provisioning Lifecycle & Compensation

Handled by [`CompanyOnboardingService`](src/TeamExpense.Api/Services/CompanyOnboardingService.cs) and [`TenantProvisioningService`](src/TeamExpense.Api/Data/TenantProvisioningService.cs):

1. Validate input (`CompanyName`, `AdminName`, normalized email uniqueness, password policy).
2. Generate server-side `companyId`, `adminUserId`, and trusted `DatabaseName = tenant_{companyId:N}.db`.
3. Insert `Company` (`ProvisioningStatus = Provisioning`, `IsActive = false`) and initial `User` (`IsActive = false`) in `MasterDbContext`.
4. Provision the dedicated physical SQLite file using `SqliteOpenMode.ReadWriteCreate` via `ISystemTenantDbContextFactory.CreateProvisioningDbContext`.
5. Run `tenantDb.Database.MigrateAsync()` and enable `PRAGMA journal_mode = WAL;`.
6. Verify zero pending migrations remain and both `Expenses` and `OutboxMessages` tables exist in `sqlite_master`.
7. Mark `Company.ProvisioningStatus = Active`, `Company.IsActive = true`, and `AdminUser.IsActive = true` in `MasterDbContext`, then issue the JWT access token.
8. **Failure Compensation:** If provisioning or verification throws, `CompensateFailedProvisioningAsync` sets `ProvisioningStatus = Failed`, `IsActive = false` (admin stays inactive), clears SQLite pools, and deletes any partial `.db`, `.db-wal`, and `.db-shm` files so partially provisioned tenants can never serve requests.

---

## 4. Quick Start & Running the Application

No external database server, paid service, or API credentials are required.

```bash
dotnet restore TeamExpense.slnx
dotnet build TeamExpense.slnx
dotnet run --project src/TeamExpense.Api
```

- Opening `launchUrl: "swagger"` navigates directly to Swagger UI at `http://localhost:5008/swagger` (or `https://localhost:7166/swagger`), consuming `.NET 10` built-in OpenAPI at `/openapi/v1.json`.
- On startup in `Development`, [`DatabaseInitializer`](src/TeamExpense.Api/Data/DatabaseInitializer.cs) applies `MasterDbContext` migrations, upgrades any existing `Active` tenant `.db` files on disk, and idempotently seeds **Acme Corp** and **Globex Inc** into dedicated SQLite files (`tenants/tenant_11111111111111111111111111111100.db` and `tenants/tenant_22222222222222222222222222222200.db`).

### Generated Local File Locations (Gitignored)
- Master DB: `src/TeamExpense.Api/master.db` (`-wal`, `-shm`)
- Tenant DBs: `src/TeamExpense.Api/tenants/tenant_<companyGuidN>.db`
- Preserved Legacy Shared DB (read-only migration source): `src/TeamExpense.Api/teamexpense.db`

---

## 5. Authentication & Authorization

### Primary Flow: Dynamic Onboarding & JWT Bearer (`Authorization: Bearer <token>`)
- `POST /api/companies/register` — Registers a new company + initial `CompanyAdmin,Approver`, creates its physical SQLite database, and returns a signed HS256 JWT (1-hour lifetime).
- `POST /api/companies/invitations` — Requires `CompanyAdmin` policy; creates a single-use 24-hour invitation code for `Employee` or `Approver`.
- `POST /api/auth/register` — Atomically consumes a valid invitation code matching the email and returns a signed JWT.
- `POST /api/auth/login` — Authenticates active users across tenants by normalized email + `IPasswordHasher<User>` verification.
- `GET /api/companies/me` & `GET /api/auth/me` — Return server-verified company and user claims.
- Every JWT request passes `ConfigureJwtBearerOptions.OnTokenValidated`, confirming the user, company `IsActive`, and `ProvisioningStatus == Active` exist in `MasterDbContext`.

### Local Development / Seeded Keys (`X-Api-Key`)
- Enabled only when `DemoAuth:Enabled = true` (`appsettings.Development.json` only), passed via the `X-Api-Key` header:
  - `demo-acme-employee-key` / `demo-acme-approver-key` (Acme Corp)
  - `demo-globex-employee-key` / `demo-globex-approver-key` (Globex Inc)
- Email/password login (`POST /api/auth/login`) also works for seeded demo users (`alice@acme.example`, `bob@acme.example`, `carol@globex.example`, `dave@globex.example`) with `DemoAuth:SeededUserPassword` (`DemoPassword123!`) to issue JWT Bearer tokens.

### Webhook Authentication (`X-Webhook-Secret`)
- `POST /webhooks/payment` validates `X-Webhook-Secret` in fixed time (`CryptographicOperations.FixedTimeEquals`) against `Webhook:Secret` and performs an atomic `INSERT ... ON CONFLICT(EventId) DO NOTHING` in `MasterDbContext.PaymentWebhookEvents` (`processed: true` on first delivery, `processed: false` on replay).

### Swagger UI Flow
1. Open `/swagger`.
2. Either register a company via `POST /api/companies/register` or login via `POST /api/auth/login` to obtain `accessToken`.
3. Click **Authorize** and enter either the JWT token (`Bearer` HTTP scheme), a Development API key (`DemoApiKey` scheme -> `X-Api-Key` header), or `PaymentWebhook` (`X-Webhook-Secret` header) when testing `/webhooks/payment`.

---

## 6. Expense Workflows, Outbox & Tenant-Isolated Caching

| Endpoint | Behavior |
|---|---|
| `POST /api/expenses` | Validates minor units (`0.01..1,000,000.00`, max 2 decimals), `DateOnly`, category/description; forces `Pending`; runs Jaccard token-similarity duplicate check (same tenant/submitter, identical minor-unit amount, `±3` days). Returns `201 Created`. |
| `GET /api/expenses` | Inclusive `fromDate`/`toDate`, `status`, bounded `page`/`pageSize` (max 100), SQL-side `AsNoTracking` + `ExpenseDate DESC, Id DESC`. |
| `GET /api/expenses/{id}` | Returns `200 OK` or `404 NotFound` (including foreign-tenant IDs). |
| `POST /api/expenses/{id}/approve` | Requires `Approver`, rejects self-approval (`403`), enforces terminal states & EF Core concurrency token (`409 Conflict`), invalidates monthly total cache, and inserts an `ExpenseApproved` `OutboxMessages` row in the **same tenant SQLite `SaveChangesAsync` transaction**. |
| `POST /api/expenses/{id}/reject` | Requires `Approver`, rejects self-rejection (`403`), records optional reason, never creates an approval outbox event. |
| `GET /api/expenses/monthly-total?year=&month=` | Caches per-tenant approved total under `expenses:monthly-total:{companyId:D}:{year}:{month}` for 5 minutes with per-key `SemaphoreSlim` stampede/race protection. Approving an expense invalidates only that company + month cache key. |

### Multi-Tenant Outbox Worker ([`OutboxProcessor`](src/TeamExpense.Api/Background/OutboxProcessorHostedService.cs))
- Polls `MasterDbContext` for active tenants (`IsActive && ProvisioningStatus == Active`).
- Opens each tenant database directly via trusted `ISystemTenantDbContextFactory` (no `HttpContext`) in bounded batches.
- Wraps each tenant in an isolated `try/catch` block so one unavailable/corrupted tenant database logs an error without stalling pending notifications for other healthy tenants.
- Persists attempts, exponential backoff (`NextAttemptAtUtc`), `LastError`, and `ProcessedAtUtc`, automatically recovering un-sent messages across process restarts.

### AI Category Suggestion (`POST /api/expenses/suggest-category`)
- **Dual Provider Modes** ([`CategorySuggestionService`](src/TeamExpense.Api/Services/CategorySuggestionService.cs)):
  - **Gemini mode:** Active when `Gemini:Enabled = true` and `Gemini:ApiKey` is configured (`dotnet user-secrets set "Gemini:ApiKey" "<key>"` — never commit secrets to source control). Calls configured `Gemini:Model` (default `gemini-3.1-flash-lite`) via typed `HttpClient` and validates returned category against `ExpenseCategories`. Returns `source: "Gemini"`.
  - **Mock mode (Default):** Used whenever `Gemini:Enabled = false` or `Gemini:ApiKey` is blank. Runs deterministic keyword matching and returns `source: "Mock"`, allowing local startup and full test execution without credentials or internet access.
  - **Safe Fallback:** If Gemini fails, times out, or returns an unexpected category, returns HTTP `200 OK` with `{ suggestedCategory: "Other", source: "Fallback", isFallback: true }`.

---

## 7. Separate EF Core Migrations (`MasterDbContext` vs `TenantDbContext`)

Design-time factories live in [`DesignTimeDbContextFactories.cs`](src/TeamExpense.Api/Data/DesignTimeDbContextFactories.cs). Always target the specific context and output folder:

```bash
# Master control-plane migrations
dotnet tool run dotnet-ef migrations add <MigrationName> --project src/TeamExpense.Api --context MasterDbContext --output-dir Data/Migrations/Master

# Per-tenant operational migrations
dotnet tool run dotnet-ef migrations add <MigrationName> --project src/TeamExpense.Api --context TenantDbContext --output-dir Data/Migrations/Tenant
```

Existing baseline migrations:
- `src/TeamExpense.Api/Data/Migrations/Master/20261203054535_InitialMaster.cs`
- `src/TeamExpense.Api/Data/Migrations/Tenant/20261203054540_InitialTenant.cs`

---

## 8. Legacy Database Migration & Verification Runbook

[`LegacyDatabaseMigrator`](src/TeamExpense.Api/Data/LegacyDatabaseMigrator.cs) safely migrates legacy shared SQLite data (`teamexpense.db`, including committed WAL frames in `-wal`) without modifying the legacy file:

```bash
cd src/TeamExpense.Api
dotnet run -- --migrate-legacy --source=teamexpense.db
```

**What it guarantees:**
1. Uses SQLite online backup (`SqliteConnection.BackupDatabase`) to capture an application-consistent read snapshot of `teamexpense.db` + `teamexpense.db-wal` without modifying the legacy files.
2. Idempotently inserts missing `Companies`, `Users`, `CompanyInvitations`, and `PaymentWebhookEvents` into `MasterDbContext` (`ProvisioningStatus = Provisioning` initially).
3. Creates, migrates (`WAL`), and idempotently populates each company's dedicated `tenants/tenant_<companyIdN>.db` (`Expenses`, `OutboxMessages`).
4. Verifies exact row counts (`Expenses`, `OutboxMessages`, pending vs processed outbox) and minor-unit sums (`TotalMinorUnits`, `ApprovedMinorUnits`) per company BEFORE transitioning each company to `ProvisioningStatus = Active`.
5. Safe to re-run repeatedly or resume after an interrupted run without creating duplicate records.

### Rollback Plan
Because the legacy database is never modified or deleted during migration:
1. Keep `src/TeamExpense.Api/teamexpense.db` (`-wal`, `-shm`) intact until production sign-off is complete.
2. If rollback is ever required prior to cutover write traffic, stop the API host and redeploy the previous shared-database release pointing back to `teamexpense.db`.
3. Note: Once new companies/expenses are written post-cutover into `master.db` and `tenants/*.db`, forward-export or reconciliation would be needed before reverting to the pre-cutover snapshot.

---

## 9. Cross-Database Consistency Limitations

- **No Distributed 2PC:** SQLite does not share ACID transactions across `master.db` and `tenant_<id>.db`.
- **Handled via Provisioning State Machine & Compensation:** `CompanyOnboardingService` creates the company in `Provisioning` (`IsActive = false`) first, verifies the new tenant DB schema completely, and only then activates it; failures mark `Failed` and delete partial files.
- **No Cross-File SQLite Foreign Keys:** `Expenses.SubmittedByUserId` / `ReviewedByUserId` and `CompanyId` are validated at the application layer against authenticated `MasterDbContext` state rather than SQLite `REFERENCES` across database files.

---

## 10. Testing & Performance Verification

### Running the Full Test Suite (`WebApplicationFactory` + Real Relational SQLite)

```bash
dotnet restore TeamExpense.slnx
dotnet build TeamExpense.slnx -c Release --no-restore
dotnet test TeamExpense.slnx -c Release --no-build
```

All **139 tests** run against isolated temporary SQLite Master + per-tenant databases (never EF Core `InMemory`):
- Core expense CRUD, validation, deterministic paging, Jaccard duplicate warnings
- Optimistic concurrency (`DbUpdateConcurrencyException` -> `409`), transactional outbox atomicity, restart notification recovery
- Dynamic onboarding, JWT verification, role/self-approval enforcement, webhook SQLite `ON CONFLICT DO NOTHING`
- Dual Gemini (`HttpMessageHandler` stubs) + Mock + Fallback category suggestion
- Dedicated [`DatabasePerTenantTests`](tests/TeamExpense.Tests/IntegrationTests/DatabasePerTenantTests.cs) covering multi-tenant file separation, schema verification, failed-provisioning cleanup, overlapping UUID PK isolation, suspended/missing tenant (`503` without auto-creation), path-traversal guards, multi-tenant background outbox draining & tenant-error isolation, per-tenant cache invalidation, and non-destructive/idempotent legacy WAL migration.

### 100,000-Row Single-Tenant Benchmark

Run against a disposable isolated directory without bloating the local working tenant databases:

```bash
cd src/TeamExpense.Api
dotnet run -c Release -- --seed-perf=100000 --benchmark-perf "--ConnectionStrings:MasterConnection=Data Source=<temp>\master-perf.db" "--Tenancy:TenantDatabaseDirectory=<temp>\tenants"
```

Observed results (`Release`, 100,000 rows in `tenant_11111111111111111111111111111100.db`, seeded in `8066.7 ms`):
- `Q1` Unfiltered Page 1 (`pageSize=20`, total 100,000): **33.43 ms** — `SEARCH Expenses USING INDEX IX_Expenses_CompanyId_ExpenseDate_Id`
- `Q2` Date Range Filter Page 1 (`2026-06-01..2026-06-30`, total 8,220): **16.89 ms** — `SEARCH Expenses USING INDEX IX_Expenses_CompanyId_ExpenseDate_Id`
- `Q3` `Status=Approved` + Date Range Page 1 (total 2,054): **22.00 ms** — `SEARCH Expenses USING INDEX IX_Expenses_CompanyId_Status_ExpenseDate_Id`
- `Q4` `Status=Approved` + Date Range Deep Page (`page=50`, offset 980): **15.02 ms**
- `Q5` Deep Unfiltered Offset (`page=1000`, offset 19,980): **18.34 ms**
- Duplicate Lookup & Monthly Total SUM: Both hit `SEARCH Expenses USING INDEX` (zero full-table scans).

---

## 11. Production Migration Path (SQLite Files -> PostgreSQL) & Future Improvements

- **Production Database Evolution:** Replace `MasterConnection` SQLite with a managed **PostgreSQL** `master` database (`Npgsql.EntityFrameworkCore.PostgreSQL`), and evolve `TenantPathResolver` + `TenantConnectionResolver` to resolve isolated **PostgreSQL database-per-tenant** (or schema-per-tenant) connection strings backed by pooled connections, PgBouncer, and Key Vault/Secret Manager secret resolution rather than local `.db` paths.
- **Scale & Architecture Improvements:**
  - Replace local `IMemoryCache` with distributed Redis (`IDistributedCache` / pub-sub invalidation) when scaling horizontally across multiple API instances.
  - Add tenant archival/deprovisioning workflows, connection-pool eviction hooks when a tenant is suspended, and keyset/cursor pagination for deep offsets beyond page 1000.
  - Attach `CompanyId` metadata to payment webhooks if automatic settlement transition (`Approved` -> `Paid`) is added in a future phase.
