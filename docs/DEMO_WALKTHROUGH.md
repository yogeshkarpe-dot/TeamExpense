# Multi-Tenant Walkthrough & Verification Guide

This walkthrough demonstrates the end-to-end database-per-tenant architecture using exact endpoints, payloads, components, and SQLite database inspection queries.

## Key Implementation Classes

- **Control Plane (`MasterDbContext`):** [`src/TeamExpense.Api/Data/MasterDbContext.cs`](../src/TeamExpense.Api/Data/MasterDbContext.cs)
- **Tenant Data Plane (`TenantDbContext`):** [`src/TeamExpense.Api/Data/TenantDbContext.cs`](../src/TeamExpense.Api/Data/TenantDbContext.cs)
- **Path & Security Guardrails:** [`TenantPathResolver`](../src/TeamExpense.Api/Data/TenantPathResolver.cs) & [`TenantConnectionResolver`](../src/TeamExpense.Api/Data/TenantConnectionResolver.cs)
- **Tenant Context Factories:** [`TenantDbContextFactory`](../src/TeamExpense.Api/Data/TenantDbContextFactory.cs) (`ITenantDbContextFactory` for requests, `ISystemTenantDbContextFactory` for workers/seeding)
- **Provisioning & Compensation:** [`TenantProvisioningService`](../src/TeamExpense.Api/Data/TenantProvisioningService.cs) & [`CompanyOnboardingService`](../src/TeamExpense.Api/Services/CompanyOnboardingService.cs)
- **Outbox Worker:** [`OutboxProcessor`](../src/TeamExpense.Api/Background/OutboxProcessorHostedService.cs)
- **Monthly Total Cache:** [`MonthlyTotalCache`](../src/TeamExpense.Api/Services/MonthlyTotalCache.cs)
- **Legacy Snapshot Migrator:** [`LegacyDatabaseMigrator`](../src/TeamExpense.Api/Data/LegacyDatabaseMigrator.cs)

---

## Step 1: Verify Seeded Master + Tenant Databases

Start the API (`dotnet run --project src/TeamExpense.Api`) or inspect the generated files under `src/TeamExpense.Api`:
- `master.db` — contains `Companies`, `Users`, `CompanyInvitations`, `PaymentWebhookEvents`.
- `tenants/tenant_11111111111111111111111111111100.db` — Acme Corp (`Expenses`, `OutboxMessages`).
- `tenants/tenant_22222222222222222222222222222200.db` — Globex Inc (`Expenses`, `OutboxMessages`).

Example SQLite table inspection:
```sql
-- In master.db:
SELECT Id, Slug, Name, DatabaseName, ProvisioningStatus, IsActive FROM Companies;

-- In tenants/tenant_11111111111111111111111111111100.db:
SELECT name FROM sqlite_master WHERE type = 'table';
-- Returns: __EFMigrationsHistory, Expenses, OutboxMessages
```

---

## Step 2: Register a Third Company (Tenant C Provisioning Flow)

```http
POST /api/companies/register
Content-Type: application/json

{
  "companyName": "Stark Ventures",
  "adminName": "Pepper Potts",
  "email": "pepper@stark.example",
  "password": "StrongPassword123!"
}
```

**What happens internally (`CompanyOnboardingService` + `TenantProvisioningService`):**
1. Creates `Company` (`ProvisioningStatus = Provisioning`, `IsActive = false`, `DatabaseName = tenant_<companyGuidN>.db`) and inactive admin `User` in `MasterDbContext`.
2. Creates `tenants/tenant_<companyGuidN>.db` using `SqliteOpenMode.ReadWriteCreate`, applies `TenantDbContext` migrations, sets `PRAGMA journal_mode = WAL;`, and verifies `Expenses` + `OutboxMessages` tables.
3. Marks `ProvisioningStatus = Active`, `IsActive = true`, and returns `201 Created` with a signed JWT access token (`RegisterCompanyResponse`).

---

## Step 3: Invite an Employee & Approver in Tenant C

Using the admin Bearer token returned in Step 2:

```http
POST /api/companies/invitations
Authorization: Bearer <admin_jwt>
Content-Type: application/json

{
  "email": "happy@stark.example",
  "permission": "Employee"
}
```

Happy then completes onboarding using the returned `invitationCode`:

```http
POST /api/auth/register
Content-Type: application/json

{
  "name": "Happy Hogan",
  "email": "happy@stark.example",
  "password": "StrongPassword123!",
  "invitationCode": "<invitationCode>"
}
```

---

## Step 4: AI Category Suggestion & Isolated Expense Submission

### Optional Category Suggestion (`POST /api/expenses/suggest-category`)
With `Gemini:Enabled = false` (default local mode), deterministic local keyword matching runs cleanly with zero external credentials:

```http
POST /api/expenses/suggest-category
Authorization: Bearer <happy_jwt>
Content-Type: application/json

{
  "description": "Uber ride from JFK airport to client office"
}
```
Response (`200 OK`): `{ "suggestedCategory": "Travel", "source": "Mock", "isFallback": false }`.

### Submit Expense (`POST /api/expenses`)
```http
POST /api/expenses
Authorization: Bearer <happy_jwt>
Content-Type: application/json

{
  "amount": 124.50,
  "currency": "USD",
  "expenseDate": "2026-12-03",
  "description": "Uber ride from JFK airport to client office",
  "category": "Travel"
}
```
Response (`201 Created`) persists `AmountMinorUnits = 12450` and `Status = "Pending"` strictly inside Stark Ventures' physical database (`tenant_<companyGuidN>.db`).

---

## Step 5: Verify Cross-Tenant Isolation Across Acme, Globex & Stark

- Fetching Stark's expense ID with Acme (`X-Api-Key: demo-acme-approver-key`) or Globex (`X-Api-Key: demo-globex-approver-key`) returns **`404 Not Found`**.
- Approving Acme's expense from Globex returns **`404 Not Found`** without ever opening Acme's database file.
- Happy attempting self-approval on Stark's expense (`POST /api/expenses/{id}/approve`) fails with **`403 Forbidden`** (requires `Approver` and `SubmittedByUserId != currentUserId`).

---

## Step 6: Approve Expense, Verify Outbox & Isolated Monthly Total Cache

Using Stark's admin/approver Bearer token (`Pepper`):

```http
POST /api/expenses/{starkExpenseId}/approve
Authorization: Bearer <pepper_jwt>
```

1. **Atomic Transaction (`ExpenseService`):** Updates `Expense.Status` to `Approved` (checked against EF concurrency token — conflicting updates return `409 Conflict`), invalidates cache key `expenses:monthly-total:<starkCompanyId>:2026:12`, and inserts an `ExpenseApproved` message into Stark's `OutboxMessages` table in the same `SaveChangesAsync` transaction.
2. **Background Outbox Processing (`OutboxProcessorHostedService`):** Discovers Stark in `MasterDbContext`, opens Stark's tenant database via `ISystemTenantDbContextFactory` without `HttpContext`, logs the notification, and stamps `ProcessedAtUtc`.
3. **Monthly Totals (`GET /api/expenses/monthly-total?year=2026&month=12`):** Returns `{ "totalMinorUnits": 12450, "totalAmount": 124.50, ... }` for Stark while Acme and Globex cached totals remain isolated under their own tenant cache keys.

---

## Step 7: Global Idempotent Payment Webhook (`MasterDbContext`)

```http
POST /webhooks/payment
X-Webhook-Secret: demo-payment-webhook-secret
Content-Type: application/json

{
  "eventId": "evt-walkthrough-001"
}
```
- First request -> `200 OK` `{ "eventId": "evt-walkthrough-001", "processed": true }`
- Repeated / concurrent request -> `200 OK` `{ "eventId": "evt-walkthrough-001", "processed": false }`
- Stored in `MasterDbContext.PaymentWebhookEvents` with SQLite `ON CONFLICT("EventId") DO NOTHING`.

---

## Step 8: Legacy Shared Database Migration (Non-Destructive)

```bash
cd src/TeamExpense.Api
dotnet run -- --migrate-legacy --source=teamexpense.db
```
Captures a WAL-consistent online SQLite backup snapshot of `teamexpense.db`, copies control-plane tables into `master.db`, splits each company's `Expenses` and `OutboxMessages` into `tenants/tenant_<companyIdN>.db`, verifies exact counts and `AmountMinorUnits` totals before activation, and leaves `teamexpense.db` unmodified.

