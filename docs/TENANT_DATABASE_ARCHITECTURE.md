# Database-Per-Tenant Migration Architecture & Plan

## 1. Current State Inspection (Shared-Database Model)

Previously, the Team Expense API used a single shared `AppDbContext` against one SQLite file (`teamexpense.db`), enforcing tenant boundaries via `ITenantContext` + EF Core global query filters (`CompanyId == CurrentCompanyId`).

### Components Coupled to a Shared Database
| Component | Previous Coupling | Required Change |
|---|---|---|
| `AppDbContext` | Held all 6 tables (`Companies`, `Users`, `CompanyInvitations`, `Expenses`, `OutboxMessages`, `PaymentWebhookEvents`) with cross-entity FKs | Split into `MasterDbContext` (catalog, identity, webhooks) and `TenantDbContext` (tenant operational data); remove cross-DB EF navigations/FKs |
| `DatabaseInitializer` | Migrated and seeded single DB | Migrate `MasterDbContext`, ensure seeded Acme/Globex companies have `DatabaseName` + `ProvisioningStatus`, and idempotently provision their separate tenant `.db` files |
| `Company` entity | Had `Id`, `Slug`, `Name`, `IsActive`, `CreatedAtUtc` | Add `DatabaseName` (unique) and `ProvisioningStatus` (`Provisioning`, `Active`, `Failed`, `Suspended`) |
| `ConfigureJwtBearerOptions` | Queried `AppDbContext` (`IgnoreQueryFilters()`) on `OnTokenValidated` | Query `IDbContextFactory<MasterDbContext>` directly to verify active user and active/provisioned tenant |
| `CompanyOnboardingService` & `AuthService` | Used `AppDbContext` + `ISystemDbContextFactory` on one DB | Use `MasterDbContext` for catalog/auth/invitations; invoke `ITenantProvisioningService` on company registration to create, migrate, and verify tenant DB before activating |
| `ExpenseService` & `DuplicateDetector` | Injected shared `AppDbContext` | Resolve request-scoped `TenantDbContext` via `ITenantDbContextFactory` (bound strictly to validated authenticated `CompanyId`) |
| `MonthlyTotalCache` | Queried shared `AppDbContext` under key `monthly-total:...` | Query `TenantDbContext` via `ITenantDbContextFactory` under key `expenses:monthly-total:{companyId}:{year}:{month}` |
| `OutboxProcessor` | Polled single `OutboxMessages` table via `ISystemDbContextFactory` | Query `MasterDbContext` for active tenants, then poll each tenant's database via trusted `ISystemTenantDbContextFactory` (no `HttpContext`) with per-tenant error isolation |
| `PaymentWebhookService` | Used `ISystemDbContextFactory` on shared DB | Use `IDbContextFactory<MasterDbContext>` for atomic `ON CONFLICT(EventId) DO NOTHING` |
| `PerformanceSeeder` | Seeded 100k rows into shared DB | Seed and benchmark 100k rows inside a target tenant SQLite DB file |
| `HealthController` | Checked single `AppDbContext` connectivity | Verify `MasterDbContext` connectivity via `IDbContextFactory<MasterDbContext>` |

---

## 2. Target Database-Per-Tenant Architecture

```text
                       ┌─────────────────────────────────────────────┐
                       │               Master SQLite DB              │
                       │  (Companies, Users, CompanyInvitations,     │
                       │   PaymentWebhookEvents)                     │
                       └───────────┬───────────────────┬─────────────┘
                                   │                   │
                 Catalog Lookup    │                   │ Background Active Tenant
                 + Auth/Membership │                   │ Discovery (No HttpContext)
                                   ▼                   ▼
┌─────────────────────────────────────────┐   ┌──────────────────────────────────────────┐
│ HTTP Request -> ITenantContext (Claims) │   │ SystemTenantDbContextFactory (Worker)    │
│ -> ITenantConnectionResolver            │   └────────────────────┬─────────────────────┘
│ -> ITenantDbContextFactory              │                        │
└──────────────────┬──────────────────────┘                        │
                   │ (Canonical Path + Active Check + ReadWrite)   │
                   ▼                                               ▼
      ┌─────────────────────────────────────────────────────────────────────────┐
      │              Application-Owned Tenant DB Directory (/tenants)           │
      │                                                                         │
      │   tenant_<acmeGuid>.db       tenant_<globexGuid>.db     tenant_<dyn>.db │
      │   (Expenses, OutboxMessages) (Expenses, OutboxMessages) (Expenses, ...) │
      └─────────────────────────────────────────────────────────────────────────┘
```

### Master Database Responsibilities (`MasterDbContext`)
- Stores global control-plane state: `Companies` (`DatabaseName`, `ProvisioningStatus`, `IsActive`), `Users`, `CompanyInvitations`, and `PaymentWebhookEvents`.
- Provides global email uniqueness across tenants (`IX_Users_Email`) for password login.
- Acts as the single source of truth for tenant database filenames and provisioning lifecycle status.

### Tenant Database Responsibilities (`TenantDbContext`)
- Stores operational financial records per company: `Expenses` and `OutboxMessages`.
- Retains `CompanyId` on all tenant records with composite indexes and internal FK (`OutboxMessages.ExpenseId -> Expenses.Id`).
- Maintains defense-in-depth EF Core global query filters (`CompanyId == _companyId`) and `SaveChanges` tenant write guards inside each `TenantDbContext` instance so foreign-tenant records can never leak even in unexpected file scenarios.
- No EF Core relationships or SQLite FK constraints point across database files; `SubmittedByUserId` / `ReviewedByUserId` / `CompanyId` membership is validated at the application layer against `MasterDbContext`.

---

## 3. Security & Connection Resolution Guardrails

1. **Trusted Database Naming:** Tenant filenames are derived solely from server-generated `Guid` IDs (`tenant_{companyId:N}.db`), never from `companyName`, `Slug`, headers, or request bodies.
2. **Canonical Path Validation:** `TenantPathResolver` validates that `DatabaseName` is a simple filename without directory separators or traversal segments and verifies `Path.GetFullPath(combined)` strictly resides under `Path.GetFullPath(TenantDatabaseRootPath)`.
3. **No Silent Creation on Requests:** Runtime `TenantConnectionResolver` verifies `Company.IsActive == true`, `Company.ProvisioningStatus == Active`, active user membership in `MasterDbContext`, `File.Exists(fullPath)`, and opens SQLite connections with `SqliteOpenMode.ReadWrite` (never `ReadWriteCreate`).
4. **Provisioning Lifecycle & Compensation:** Registration creates `Company` (`Provisioning`, `IsActive = false`) and `Admin` (`IsActive = false`) first, creates/migrates/verifies the dedicated SQLite file + schema (`SqliteOpenMode.ReadWriteCreate`), and only then marks `Active`. Any failure marks `Failed`, cleans up orphaned database files, and leaves the tenant unusable until recovered/retried idempotently.

---

## 4. Incremental Execution Sequence

1. Add `TenantProvisioningStatus` and extend `Company` (`DatabaseName`, `ProvisioningStatus`).
2. Create `MasterDbContext`, `TenantDbContext`, configurations, design-time factories, and separate migration folders (`Data/Migrations/Master` and `Data/Migrations/Tenant`).
3. Implement `ITenantConnectionResolver`, `ITenantDbContextFactory`, `ISystemTenantDbContextFactory`, and `ITenantProvisioningService`.
4. Migrate `MasterDatabaseInitializer`, `CompanyOnboardingService`, `AuthService`, `ExpenseService`, `DuplicateDetector`, `MonthlyTotalCache`, `OutboxProcessor`, `PaymentWebhookService`, `HealthController`, and `PerformanceSeeder`.
5. Build `LegacyDatabaseMigrator` (consistent SQLite online backup snapshot, idempotent copy, financial aggregate + count verification, safe resume, non-destructive preservation of `teamexpense.db`, rollback runbook).
6. Update tests for dual-context isolation and add all 22+ tenant-database, provisioning, failure, recovery, outbox, cache, security, and migration tests plus 100k-row tenant benchmark.
7. Update documentation (`README.md`, `docs/DEMO_WALKTHROUGH.md`, `docs/ARCHITECTURE.md`, `docs/REQUIREMENTS.md`, `docs/TASKS.md`) and verify with full Release build/tests and live 3-tenant API walkthrough.

