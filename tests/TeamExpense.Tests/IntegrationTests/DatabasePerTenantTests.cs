using System.Data.Common;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using TeamExpense.Api.Auth;
using TeamExpense.Api.Background;
using TeamExpense.Api.Data;
using TeamExpense.Api.Domain;
using TeamExpense.Api.Dtos;
using TeamExpense.Api.Exceptions;
using TeamExpense.Api.Services;
using TeamExpense.Tests.Infrastructure;

namespace TeamExpense.Tests.IntegrationTests;

public sealed class DatabasePerTenantTests
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };
    [Fact]
    public async Task SeededTenants_UseDistinctPhysicalSqliteFiles_SeparatedFromMasterDatabase()
    {
        await using var factory = new TeamExpenseApiFactory();
        await factory.InitializeAsync();

        var acmePath = factory.GetTenantDatabasePath(DemoSeedIds.AcmeCompanyId);
        var globexPath = factory.GetTenantDatabasePath(DemoSeedIds.GlobexCompanyId);

        Assert.NotEqual(acmePath, globexPath);
        Assert.NotEqual(factory.MasterDatabasePath, acmePath);
        Assert.NotEqual(factory.MasterDatabasePath, globexPath);

        Assert.True(File.Exists(factory.MasterDatabasePath));
        Assert.True(File.Exists(acmePath));
        Assert.True(File.Exists(globexPath));

        Assert.Equal($"tenant_{DemoSeedIds.AcmeCompanyId:N}.db", Path.GetFileName(acmePath));
        Assert.Equal($"tenant_{DemoSeedIds.GlobexCompanyId:N}.db", Path.GetFileName(globexPath));

        var masterTables = await GetSqliteTableNamesAsync(factory.MasterDatabasePath);
        Assert.Contains("Companies", masterTables);
        Assert.Contains("Users", masterTables);
        Assert.Contains("CompanyInvitations", masterTables);
        Assert.Contains("PaymentWebhookEvents", masterTables);
        Assert.DoesNotContain("Expenses", masterTables);
        Assert.DoesNotContain("OutboxMessages", masterTables);

        var acmeTables = await GetSqliteTableNamesAsync(acmePath);
        Assert.Contains("Expenses", acmeTables);
        Assert.Contains("OutboxMessages", acmeTables);
        Assert.DoesNotContain("Companies", acmeTables);
        Assert.DoesNotContain("Users", acmeTables);

        var globexTables = await GetSqliteTableNamesAsync(globexPath);
        Assert.Contains("Expenses", globexTables);
        Assert.Contains("OutboxMessages", globexTables);
        Assert.DoesNotContain("Companies", globexTables);
        Assert.DoesNotContain("Users", globexTables);
    }

    [Fact]
    public async Task RegisterCompany_ProvisionsPhysicalTenantDatabase_AppliesSchemaAndWal_AndActivatesCompany()
    {
        await using var factory = new TeamExpenseApiFactory();
        await factory.InitializeAsync();

        using var anonClient = factory.CreateClient();
        var regResponse = await anonClient.PostAsJsonAsync("/api/companies/register", new RegisterCompanyRequest
        {
            CompanyName = "Initech Systems",
            AdminName = "Peter Gibbons",
            Email = "peter@initech.test",
            Password = "StrongPassword123!"
        });

        Assert.Equal(HttpStatusCode.Created, regResponse.StatusCode);
        var registration = await regResponse.Content.ReadFromJsonAsync<RegisterCompanyResponse>();
        Assert.NotNull(registration);
        Assert.True(registration.Company.IsActive);

        var companyId = registration.Company.Id;
        await using (var masterDb = factory.CreateMasterDbContext())
        {
            var company = await masterDb.Companies.AsNoTracking().SingleAsync(c => c.Id == companyId);
            Assert.Equal($"tenant_{companyId:N}.db", company.DatabaseName);
            Assert.Equal(TenantProvisioningStatus.Active, company.ProvisioningStatus);
            Assert.True(company.IsActive);
        }

        var tenantDbPath = factory.GetTenantDatabasePath(companyId);
        Assert.True(File.Exists(tenantDbPath));
        Assert.StartsWith(
            Path.GetFullPath(factory.TenantDatabaseRootPath) + Path.DirectorySeparatorChar,
            Path.GetFullPath(tenantDbPath),
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

        await using var tenantDb = factory.CreateTenantDbContext(companyId);
        Assert.Empty(await tenantDb.Database.GetPendingMigrationsAsync());

        var tables = await GetSqliteTableNamesAsync(tenantDbPath);
        Assert.Contains("Expenses", tables);
        Assert.Contains("OutboxMessages", tables);

        var journalMode = await ExecuteScalarStringAsync(tenantDbPath, "PRAGMA journal_mode;");
        Assert.Equal("wal", journalMode, ignoreCase: true);

        using var tenantClient = factory.CreateBearerClient(registration.AccessToken);
        var createResp = await tenantClient.PostAsJsonAsync("/api/expenses", new CreateExpenseRequest
        {
            Amount = 88.25m,
            Currency = "USD",
            ExpenseDate = new DateOnly(2026, 12, 10),
            Description = "Dedicated tenant keyboard",
            Category = "Supplies"
        });
        Assert.Equal(HttpStatusCode.Created, createResp.StatusCode);

        var listed = await tenantClient.GetFromJsonAsync<PagedResponse<ExpenseResponse>>("/api/expenses", JsonOptions);
        Assert.NotNull(listed);
        Assert.Single(listed.Items);
        Assert.Equal(companyId, listed.Items[0].CompanyId);
    }

    [Fact]
    public async Task RegisterCompany_WhenProvisioningFails_CompensatesMarksFailedAndDeletesOrphanedFile()
    {
        FailingProvisioningServiceDecorator? failingDecorator = null;
        await using var factory = TeamExpenseApiFactory.Create(
            configureTestServices: services =>
            {
                services.AddSingleton<TenantProvisioningService>();
                services.AddSingleton<ITenantProvisioningService>(sp =>
                {
                    failingDecorator = new FailingProvisioningServiceDecorator(
                        sp.GetRequiredService<TenantProvisioningService>(),
                        sp.GetRequiredService<TenantPathResolver>());
                    return failingDecorator;
                });
            });
        await factory.InitializeAsync();
        Assert.NotNull(failingDecorator);
        failingDecorator.FailOnProvisioning = true;

        var existingTenantFilesBefore = Directory.GetFiles(factory.TenantDatabaseRootPath, "*.db").ToHashSet(StringComparer.OrdinalIgnoreCase);

        using var anonClient = factory.CreateClient();
        var regResponse = await anonClient.PostAsJsonAsync("/api/companies/register", new RegisterCompanyRequest
        {
            CompanyName = "Failing Provision Co",
            AdminName = "Failed Admin",
            Email = "failed-admin@broken.test",
            Password = "StrongPassword123!"
        });

        Assert.Equal(HttpStatusCode.InternalServerError, regResponse.StatusCode);
        var problem = await regResponse.Content.ReadFromJsonAsync<ProblemDetails>();
        Assert.NotNull(problem);

        await using var masterDb = factory.CreateMasterDbContext();
        var company = await masterDb.Companies.AsNoTracking().SingleAsync(c => c.Name == "Failing Provision Co");
        Assert.Equal(TenantProvisioningStatus.Failed, company.ProvisioningStatus);
        Assert.False(company.IsActive);

        var admin = await masterDb.Users.AsNoTracking().SingleAsync(u => u.CompanyId == company.Id);
        Assert.False(admin.IsActive);

        var pathResolver = factory.Services.GetRequiredService<TenantPathResolver>();
        var orphanPath = pathResolver.ValidateAndResolvePath(company.DatabaseName);
        Assert.False(File.Exists(orphanPath));
        Assert.False(File.Exists($"{orphanPath}-wal"));
        Assert.False(File.Exists($"{orphanPath}-shm"));

        var existingTenantFilesAfter = Directory.GetFiles(factory.TenantDatabaseRootPath, "*.db").ToHashSet(StringComparer.OrdinalIgnoreCase);
        Assert.Equal(existingTenantFilesBefore, existingTenantFilesAfter);

        var loginResp = await anonClient.PostAsJsonAsync("/api/auth/login", new LoginRequest
        {
            Email = "failed-admin@broken.test",
            Password = "StrongPassword123!"
        });
        Assert.Equal(HttpStatusCode.Unauthorized, loginResp.StatusCode);
    }

    [Fact]
    public async Task Expenses_AndCrossTenantLookupsOrDecisions_ArePhysicallyIsolatedAcrossThreeTenants()
    {
        await using var factory = new TeamExpenseApiFactory();
        await factory.InitializeAsync();

        var (companyCId, tokenC) = await RegisterDynamicCompanyAsync(factory, "Umbrella Labs", "alice.umbrella@umbrella.test");

        using var acmeClient = factory.CreateAuthenticatedClient(TeamExpenseApiFactory.AcmeEmployeeKey);
        using var acmeApprover = factory.CreateAuthenticatedClient(TeamExpenseApiFactory.AcmeApproverKey);
        using var globexClient = factory.CreateAuthenticatedClient(TeamExpenseApiFactory.GlobexEmployeeKey);
        using var globexApprover = factory.CreateAuthenticatedClient(TeamExpenseApiFactory.GlobexApproverKey);
        using var clientC = factory.CreateBearerClient(tokenC);

        var acmeCreated = await CreateExpenseAsync(acmeClient, 100.00m, "2026-12-03", "Acme conference flight", "Travel");
        var globexCreated = await CreateExpenseAsync(globexClient, 200.00m, "2026-12-03", "Globex workshop lunch", "Meals");
        var cCreated = await CreateExpenseAsync(clientC, 300.00m, "2026-12-03", "Umbrella server license", "Software");

        await using (var acmeDb = factory.CreateTenantDbContext(DemoSeedIds.AcmeCompanyId))
        await using (var globexDb = factory.CreateTenantDbContext(DemoSeedIds.GlobexCompanyId))
        await using (var dbC = factory.CreateTenantDbContext(companyCId))
        {
            Assert.Single(await acmeDb.Expenses.AsNoTracking().Where(e => e.Id == acmeCreated.Expense.Id).ToListAsync());
            Assert.Empty(await acmeDb.Expenses.IgnoreQueryFilters().AsNoTracking().Where(e => e.Id == globexCreated.Expense.Id || e.Id == cCreated.Expense.Id).ToListAsync());

            Assert.Single(await globexDb.Expenses.AsNoTracking().Where(e => e.Id == globexCreated.Expense.Id).ToListAsync());
            Assert.Empty(await globexDb.Expenses.IgnoreQueryFilters().AsNoTracking().Where(e => e.Id == acmeCreated.Expense.Id || e.Id == cCreated.Expense.Id).ToListAsync());

            Assert.Single(await dbC.Expenses.AsNoTracking().Where(e => e.Id == cCreated.Expense.Id).ToListAsync());
            Assert.Empty(await dbC.Expenses.IgnoreQueryFilters().AsNoTracking().Where(e => e.Id == acmeCreated.Expense.Id || e.Id == globexCreated.Expense.Id).ToListAsync());
        }

        // Cross-tenant GET/Approve/Reject returns 404 without mutating target tenant DB.
        Assert.Equal(HttpStatusCode.NotFound, (await globexApprover.GetAsync($"/api/expenses/{acmeCreated.Expense.Id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await globexApprover.PostAsync($"/api/expenses/{acmeCreated.Expense.Id}/approve", null)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await globexApprover.PostAsJsonAsync($"/api/expenses/{acmeCreated.Expense.Id}/reject", new RejectExpenseRequest { Reason = "Cross-tenant" })).StatusCode);

        Assert.Equal(HttpStatusCode.NotFound, (await clientC.GetAsync($"/api/expenses/{globexCreated.Expense.Id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await acmeApprover.PostAsync($"/api/expenses/{cCreated.Expense.Id}/approve", null)).StatusCode);

        await using var verifyAcme = factory.CreateTenantDbContext(DemoSeedIds.AcmeCompanyId);
        var acmeEntity = await verifyAcme.Expenses.AsNoTracking().SingleAsync(e => e.Id == acmeCreated.Expense.Id);
        Assert.Equal(ExpenseStatus.Pending, acmeEntity.Status);
    }

    [Fact]
    public async Task IdenticalPrimaryKeyAcrossDistinctTenantDatabases_ResolvesStrictlyPerAuthenticatedTenant()
    {
        await using var factory = new TeamExpenseApiFactory();
        await factory.InitializeAsync();

        var sharedExpenseId = Guid.NewGuid();
        var now = DateTime.UtcNow;

        await using (var acmeDb = factory.CreateTenantDbContext(DemoSeedIds.AcmeCompanyId))
        {
            acmeDb.Expenses.Add(new Expense
            {
                Id = sharedExpenseId,
                CompanyId = DemoSeedIds.AcmeCompanyId,
                SubmittedByUserId = DemoSeedIds.AcmeEmployeeId,
                AmountMinorUnits = 1111,
                Currency = "USD",
                ExpenseDate = new DateOnly(2026, 12, 4),
                Description = "ACME-COLLIDING-UUID",
                Category = "Travel",
                Status = ExpenseStatus.Pending,
                CreatedAtUtc = now,
                UpdatedAtUtc = now,
                ConcurrencyToken = Guid.NewGuid()
            });
            await acmeDb.SaveChangesAsync();
        }

        await using (var globexDb = factory.CreateTenantDbContext(DemoSeedIds.GlobexCompanyId))
        {
            globexDb.Expenses.Add(new Expense
            {
                Id = sharedExpenseId,
                CompanyId = DemoSeedIds.GlobexCompanyId,
                SubmittedByUserId = DemoSeedIds.GlobexEmployeeId,
                AmountMinorUnits = 9999,
                Currency = "USD",
                ExpenseDate = new DateOnly(2026, 12, 4),
                Description = "GLOBEX-COLLIDING-UUID",
                Category = "Meals",
                Status = ExpenseStatus.Pending,
                CreatedAtUtc = now,
                UpdatedAtUtc = now,
                ConcurrencyToken = Guid.NewGuid()
            });
            await globexDb.SaveChangesAsync();
        }

        using var acmeClient = factory.CreateAuthenticatedClient(TeamExpenseApiFactory.AcmeEmployeeKey);
        using var globexClient = factory.CreateAuthenticatedClient(TeamExpenseApiFactory.GlobexEmployeeKey);

        var acmeDto = await acmeClient.GetFromJsonAsync<ExpenseResponse>($"/api/expenses/{sharedExpenseId}", JsonOptions);
        var globexDto = await globexClient.GetFromJsonAsync<ExpenseResponse>($"/api/expenses/{sharedExpenseId}", JsonOptions);

        Assert.NotNull(acmeDto);
        Assert.Equal(DemoSeedIds.AcmeCompanyId, acmeDto.CompanyId);
        Assert.Equal("ACME-COLLIDING-UUID", acmeDto.Description);
        Assert.Equal(1111, acmeDto.AmountMinorUnits);

        Assert.NotNull(globexDto);
        Assert.Equal(DemoSeedIds.GlobexCompanyId, globexDto.CompanyId);
        Assert.Equal("GLOBEX-COLLIDING-UUID", globexDto.Description);
        Assert.Equal(9999, globexDto.AmountMinorUnits);
    }

    [Fact]
    public async Task InvalidInactiveOrSuspendedTenant_RejectsRequests()
    {
        await using var factory = new TeamExpenseApiFactory();
        await factory.InitializeAsync();

        // 1. Nonexistent tenant JWT -> 401 Unauthorized.
        var tokenService = factory.Services.GetRequiredService<IJwtTokenService>();
        var bogusToken = tokenService.CreateAccessToken(new User
        {
            Id = Guid.NewGuid(),
            CompanyId = Guid.NewGuid(),
            Email = "ghost@nowhere.test",
            DisplayName = "Ghost",
            Role = AppPermissions.Approver,
            Permissions = AppPermissions.Approver,
            IsActive = true
        });

        using var bogusClient = factory.CreateBearerClient(bogusToken.AccessToken);
        Assert.Equal(HttpStatusCode.Unauthorized, (await bogusClient.GetAsync("/api/expenses")).StatusCode);

        // 2. Dynamic company suspended -> JWT rejected with 401 Unauthorized.
        var (companyId, dynamicToken) = await RegisterDynamicCompanyAsync(factory, "Suspendable Co", "admin@suspendable.test");
        using var dynamicClient = factory.CreateBearerClient(dynamicToken);

        await using (var masterDb = factory.CreateMasterDbContext())
        {
            var company = await masterDb.Companies.SingleAsync(c => c.Id == companyId);
            company.ProvisioningStatus = TenantProvisioningStatus.Suspended;
            await masterDb.SaveChangesAsync();
        }

        Assert.Equal(HttpStatusCode.Unauthorized, (await dynamicClient.GetAsync("/api/expenses")).StatusCode);

        // 3. Suspended tenant using Dev ApiKey -> rejected by TenantConnectionResolver with 403 Forbidden ProblemDetails.
        using var acmeClient = factory.CreateAuthenticatedClient(TeamExpenseApiFactory.AcmeEmployeeKey);
        await using (var masterDb = factory.CreateMasterDbContext())
        {
            var acme = await masterDb.Companies.SingleAsync(c => c.Id == DemoSeedIds.AcmeCompanyId);
            acme.ProvisioningStatus = TenantProvisioningStatus.Suspended;
            await masterDb.SaveChangesAsync();
        }

        var suspendedResp = await acmeClient.GetAsync("/api/expenses");
        Assert.Equal(HttpStatusCode.Forbidden, suspendedResp.StatusCode);
        var suspendedProblem = await suspendedResp.Content.ReadFromJsonAsync<ProblemDetails>();
        Assert.NotNull(suspendedProblem);
        Assert.Equal(403, suspendedProblem.Status);

        // 4. Inactive company (IsActive == false) -> rejected with 401 Unauthorized.
        await using (var masterDb = factory.CreateMasterDbContext())
        {
            var acme = await masterDb.Companies.SingleAsync(c => c.Id == DemoSeedIds.AcmeCompanyId);
            acme.ProvisioningStatus = TenantProvisioningStatus.Active;
            acme.IsActive = false;
            await masterDb.SaveChangesAsync();
        }

        Assert.Equal(HttpStatusCode.Unauthorized, (await acmeClient.GetAsync("/api/expenses")).StatusCode);
    }

    [Fact]
    public async Task MissingTenantDatabaseFile_FailsWith503_AndNeverAutoCreatesEmptyFile()
    {
        await using var factory = new TeamExpenseApiFactory();
        await factory.InitializeAsync();

        var (companyId, token) = await RegisterDynamicCompanyAsync(factory, "Deleted File Corp", "ops@deletedfile.test");
        var tenantDbPath = factory.GetTenantDatabasePath(companyId);
        Assert.True(File.Exists(tenantDbPath));

        SqliteConnection.ClearAllPools();
        DeleteSqliteFiles(tenantDbPath);
        Assert.False(File.Exists(tenantDbPath));

        using var client = factory.CreateBearerClient(token);
        var getResp = await client.GetAsync("/api/expenses");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, getResp.StatusCode);
        var problem = await getResp.Content.ReadFromJsonAsync<ProblemDetails>();
        Assert.NotNull(problem);
        Assert.Equal(503, problem.Status);

        var postResp = await client.PostAsJsonAsync("/api/expenses", new CreateExpenseRequest
        {
            Amount = 15.00m,
            Currency = "USD",
            ExpenseDate = new DateOnly(2026, 12, 5),
            Description = "Should fail cleanly without recreating file",
            Category = "Supplies"
        });
        Assert.Equal(HttpStatusCode.ServiceUnavailable, postResp.StatusCode);
        Assert.False(File.Exists(tenantDbPath));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("../master.db")]
    [InlineData(@"..\master.db")]
    [InlineData("sub/tenant.db")]
    [InlineData(@"sub\tenant.db")]
    [InlineData(@"C:\temp\evil.db")]
    [InlineData("/tmp/evil.db")]
    [InlineData("tenant\0.db")]
    [InlineData(" tenant_abc.db")]
    [InlineData("tenant_abc.db ")]
    [InlineData("not-a-db.txt")]
    public async Task TenantPathResolver_AndRuntimeResolution_RejectPathTraversalAndInvalidFilenames(string? maliciousName)
    {
        await using var factory = new TeamExpenseApiFactory();
        await factory.InitializeAsync();

        var resolver = factory.Services.GetRequiredService<TenantPathResolver>();
        Assert.Throws<ForbiddenException>(() => resolver.ValidateAndResolvePath(maliciousName));
        Assert.Throws<ForbiddenException>(() => resolver.ResolveExistingDatabase(DemoSeedIds.AcmeCompanyId, maliciousName));

        if (!string.IsNullOrEmpty(maliciousName))
        {
            await using (var masterDb = factory.CreateMasterDbContext())
            {
                var acme = await masterDb.Companies.SingleAsync(c => c.Id == DemoSeedIds.AcmeCompanyId);
                acme.DatabaseName = maliciousName;
                await masterDb.SaveChangesAsync();
            }

            using var acmeClient = factory.CreateAuthenticatedClient(TeamExpenseApiFactory.AcmeEmployeeKey);
            var resp = await acmeClient.GetAsync("/api/expenses");
            Assert.Equal(HttpStatusCode.Forbidden, resp.StatusCode);
        }
    }

    [Fact]
    public async Task DynamicTenant_ConcurrentApproval_Enforces409AndAtomicOutbox()
    {
        var raceInterceptor = new ConcurrentStatusBumpInterceptor();
        await using var factory = TeamExpenseApiFactory.Create(
            disableOutboxWorker: true,
            configureTestServices: services =>
            {
                services.AddSingleton<IInterceptor>(raceInterceptor);
            });
        await factory.InitializeAsync();

        var (companyId, adminToken) = await RegisterDynamicCompanyAsync(factory, "Concurrent Race Co", "boss@race.test");
        using var adminClient = factory.CreateBearerClient(adminToken);

        var approverToken = await InviteAndRegisterUserAsync(
            factory,
            adminClient,
            "Approver One",
            "approver1@race.test",
            AppPermissions.Approver);
        using var approverClient = factory.CreateBearerClient(approverToken);

        var created = await CreateExpenseAsync(adminClient, 240.00m, "2026-12-06", "Dynamic tenant approval race", "Travel");

        raceInterceptor.Armed = true;
        raceInterceptor.TargetExpenseId = created.Expense.Id;
        raceInterceptor.DatabasePath = factory.GetTenantDatabasePath(companyId);

        var approveResp = await approverClient.PostAsync($"/api/expenses/{created.Expense.Id}/approve", null);
        Assert.Equal(HttpStatusCode.Conflict, approveResp.StatusCode);
        var problem = await approveResp.Content.ReadFromJsonAsync<ProblemDetails>();
        Assert.NotNull(problem);
        Assert.Equal(409, problem.Status);

        await using var tenantDb = factory.CreateTenantDbContext(companyId);
        Assert.Equal(0, await tenantDb.OutboxMessages.CountAsync(m => m.ExpenseId == created.Expense.Id));
    }

    [Fact]
    public async Task DynamicTenant_RestartRecovery_ProcessesPersistedOutboxAfterHostRestart()
    {
        var sharedTempDir = Path.Combine(Path.GetTempPath(), "teamexpense-pertenant-recovery", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(sharedTempDir);

        try
        {
            Guid companyId;
            Guid expenseId;
            Guid outboxMessageId;

            await using (var app1 = TeamExpenseApiFactory.Create(existingRootDirectory: sharedTempDir, disableOutboxWorker: true))
            {
                await app1.InitializeAsync();
                var registered = await RegisterDynamicCompanyAsync(app1, "Restart Co", "owner@restart.test");
                companyId = registered.CompanyId;
                using var adminClient = app1.CreateBearerClient(registered.AccessToken);
                var approverToken = await InviteAndRegisterUserAsync(app1, adminClient, "Restart Approver", "approver@restart.test", AppPermissions.Approver);
                using var approverClient = app1.CreateBearerClient(approverToken);

                var created = await CreateExpenseAsync(adminClient, 99.00m, "2026-12-07", "Recoverable expense", "Software");
                expenseId = created.Expense.Id;

                var approveResp = await approverClient.PostAsync($"/api/expenses/{expenseId}/approve", null);
                Assert.Equal(HttpStatusCode.OK, approveResp.StatusCode);

                await using var tenantDb = app1.CreateTenantDbContext(companyId);
                var msg = await tenantDb.OutboxMessages.SingleAsync(m => m.ExpenseId == expenseId);
                Assert.Null(msg.ProcessedAtUtc);
                outboxMessageId = msg.Id;
            }

            await using (var app2 = TeamExpenseApiFactory.Create(existingRootDirectory: sharedTempDir, disableOutboxWorker: false))
            {
                await app2.InitializeAsync();

                OutboxMessage? processed = null;
                var deadline = DateTime.UtcNow.AddSeconds(10);
                while (DateTime.UtcNow < deadline)
                {
                    await using var tenantDb = app2.CreateTenantDbContext(companyId);
                    processed = await tenantDb.OutboxMessages.AsNoTracking().SingleAsync(m => m.Id == outboxMessageId);
                    if (processed.ProcessedAtUtc is not null)
                    {
                        break;
                    }

                    await Task.Delay(50);
                }

                Assert.NotNull(processed);
                Assert.NotNull(processed.ProcessedAtUtc);
                Assert.Equal(1, processed.Attempts);
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(sharedTempDir))
            {
                Directory.Delete(sharedTempDir, recursive: true);
            }
        }
    }

    [Fact]
    public async Task BackgroundOutboxWorker_ProcessesAcrossSeededAndDynamicTenantsWithoutHttpContext()
    {
        await using var factory = new TeamExpenseApiFactory();
        await factory.InitializeAsync();

        var (companyCId, tokenC) = await RegisterDynamicCompanyAsync(factory, "MultiOutbox Co", "admin@multioutbox.test");
        using var adminC = factory.CreateBearerClient(tokenC);
        var approverCToken = await InviteAndRegisterUserAsync(factory, adminC, "Approver C", "approver-c@multioutbox.test", AppPermissions.Approver);
        using var approverC = factory.CreateBearerClient(approverCToken);

        using var acmeEmp = factory.CreateAuthenticatedClient(TeamExpenseApiFactory.AcmeEmployeeKey);
        using var acmeApp = factory.CreateAuthenticatedClient(TeamExpenseApiFactory.AcmeApproverKey);
        using var globexEmp = factory.CreateAuthenticatedClient(TeamExpenseApiFactory.GlobexEmployeeKey);
        using var globexApp = factory.CreateAuthenticatedClient(TeamExpenseApiFactory.GlobexApproverKey);

        var expA = await CreateExpenseAsync(acmeEmp, 51.00m, "2026-12-08", "Acme outbox test", "Meals");
        var expB = await CreateExpenseAsync(globexEmp, 62.00m, "2026-12-08", "Globex outbox test", "Meals");
        var expC = await CreateExpenseAsync(adminC, 73.00m, "2026-12-08", "Dynamic outbox test", "Meals");

        Assert.Equal(HttpStatusCode.OK, (await acmeApp.PostAsync($"/api/expenses/{expA.Expense.Id}/approve", null)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await globexApp.PostAsync($"/api/expenses/{expB.Expense.Id}/approve", null)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await approverC.PostAsync($"/api/expenses/{expC.Expense.Id}/approve", null)).StatusCode);

        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (DateTime.UtcNow < deadline)
        {
            await using var dbA = factory.CreateTenantDbContext(DemoSeedIds.AcmeCompanyId);
            await using var dbB = factory.CreateTenantDbContext(DemoSeedIds.GlobexCompanyId);
            await using var dbC = factory.CreateTenantDbContext(companyCId);

            var doneA = await dbA.OutboxMessages.AsNoTracking().AnyAsync(m => m.ExpenseId == expA.Expense.Id && m.ProcessedAtUtc != null);
            var doneB = await dbB.OutboxMessages.AsNoTracking().AnyAsync(m => m.ExpenseId == expB.Expense.Id && m.ProcessedAtUtc != null);
            var doneC = await dbC.OutboxMessages.AsNoTracking().AnyAsync(m => m.ExpenseId == expC.Expense.Id && m.ProcessedAtUtc != null);

            if (doneA && doneB && doneC)
            {
                return;
            }

            await Task.Delay(50);
        }

        Assert.Fail("Timed out waiting for OutboxProcessorHostedService to drain messages across all 3 tenant databases.");
    }

    [Fact]
    public async Task OutboxProcessor_IsolatesMissingOrCorruptedTenantDatabase_AndContinuesProcessingHealthyTenants()
    {
        await using var factory = TeamExpenseApiFactory.Create(disableOutboxWorker: true);
        await factory.InitializeAsync();

        var (companyCId, tokenC) = await RegisterDynamicCompanyAsync(factory, "Healthy Tenant", "admin@healthy.test");
        using var adminC = factory.CreateBearerClient(tokenC);
        var approverCToken = await InviteAndRegisterUserAsync(factory, adminC, "Healthy Approver", "approver@healthy.test", AppPermissions.Approver);
        using var approverC = factory.CreateBearerClient(approverCToken);

        using var acmeEmp = factory.CreateAuthenticatedClient(TeamExpenseApiFactory.AcmeEmployeeKey);
        using var acmeApp = factory.CreateAuthenticatedClient(TeamExpenseApiFactory.AcmeApproverKey);

        var expA = await CreateExpenseAsync(acmeEmp, 25.00m, "2026-12-08", "Acme before DB deletion", "Travel");
        var expC = await CreateExpenseAsync(adminC, 45.00m, "2026-12-08", "Healthy tenant expense", "Travel");

        Assert.Equal(HttpStatusCode.OK, (await acmeApp.PostAsync($"/api/expenses/{expA.Expense.Id}/approve", null)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await approverC.PostAsync($"/api/expenses/{expC.Expense.Id}/approve", null)).StatusCode);

        // Remove Acme's physical database to simulate an unavailable/corrupted tenant file.
        var acmePath = factory.GetTenantDatabasePath(DemoSeedIds.AcmeCompanyId);
        SqliteConnection.ClearAllPools();
        DeleteSqliteFiles(acmePath);

        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var processor = scope.ServiceProvider.GetRequiredService<IOutboxProcessor>();
            var processedCount = await processor.ProcessPendingBatchAsync(CancellationToken.None);
            Assert.Equal(1, processedCount);
        }

        await using var dbC = factory.CreateTenantDbContext(companyCId);
        var processedC = await dbC.OutboxMessages.AsNoTracking().SingleAsync(m => m.ExpenseId == expC.Expense.Id);
        Assert.NotNull(processedC.ProcessedAtUtc);
    }

    [Fact]
    public async Task MonthlyTotalCache_IsIsolatedPerTenantKey_AndInvalidatesOnlyTargetTenant()
    {
        await using var factory = new TeamExpenseApiFactory();
        await factory.InitializeAsync();

        var (companyCId, tokenC) = await RegisterDynamicCompanyAsync(factory, "Cache Co", "admin@cache.test");
        using var adminC = factory.CreateBearerClient(tokenC);
        var approverCToken = await InviteAndRegisterUserAsync(factory, adminC, "Approver Cache", "approver@cache.test", AppPermissions.Approver);
        using var approverC = factory.CreateBearerClient(approverCToken);

        using var acmeEmp = factory.CreateAuthenticatedClient(TeamExpenseApiFactory.AcmeEmployeeKey);
        using var acmeApp = factory.CreateAuthenticatedClient(TeamExpenseApiFactory.AcmeApproverKey);

        var acmeExp = await CreateExpenseAsync(acmeEmp, 120.00m, "2026-12-09", "Acme monthly item", "Supplies");
        Assert.Equal(HttpStatusCode.OK, (await acmeApp.PostAsync($"/api/expenses/{acmeExp.Expense.Id}/approve", null)).StatusCode);

        var cExp1 = await CreateExpenseAsync(adminC, 450.00m, "2026-12-09", "Tenant C item 1", "Supplies");
        Assert.Equal(HttpStatusCode.OK, (await approverC.PostAsync($"/api/expenses/{cExp1.Expense.Id}/approve", null)).StatusCode);

        var acmeTotal1 = await acmeEmp.GetFromJsonAsync<MonthlyTotalResponse>("/api/expenses/monthly-total?year=2026&month=12");
        var cTotal1 = await adminC.GetFromJsonAsync<MonthlyTotalResponse>("/api/expenses/monthly-total?year=2026&month=12");

        Assert.NotNull(acmeTotal1);
        Assert.Equal(12000L, acmeTotal1.TotalMinorUnits);
        Assert.NotNull(cTotal1);
        Assert.Equal(45000L, cTotal1.TotalMinorUnits);

        var memoryCache = factory.Services.GetRequiredService<IMemoryCache>();
        var acmeKey = MonthlyTotalCache.BuildCacheKey(DemoSeedIds.AcmeCompanyId, 2026, 12);
        var cKey = MonthlyTotalCache.BuildCacheKey(companyCId, 2026, 12);
        Assert.True(memoryCache.TryGetValue(acmeKey, out MonthlyTotalResponse? _));
        Assert.True(memoryCache.TryGetValue(cKey, out MonthlyTotalResponse? _));

        // Approve a new expense in Tenant C only -> invalidates cKey, preserves acmeKey!
        var cExp2 = await CreateExpenseAsync(adminC, 50.00m, "2026-12-10", "Tenant C item 2", "Supplies");
        Assert.Equal(HttpStatusCode.OK, (await approverC.PostAsync($"/api/expenses/{cExp2.Expense.Id}/approve", null)).StatusCode);

        Assert.True(memoryCache.TryGetValue(acmeKey, out MonthlyTotalResponse? preservedAcme));
        Assert.Equal(12000L, preservedAcme!.TotalMinorUnits);
        Assert.False(memoryCache.TryGetValue(cKey, out MonthlyTotalResponse? _));

        var cTotal2 = await adminC.GetFromJsonAsync<MonthlyTotalResponse>("/api/expenses/monthly-total?year=2026&month=12");
        Assert.NotNull(cTotal2);
        Assert.Equal(50000L, cTotal2.TotalMinorUnits);
    }

    [Fact]
    public async Task DuplicateWarnings_AreScopedPerTenantDatabase()
    {
        await using var factory = new TeamExpenseApiFactory();
        await factory.InitializeAsync();

        var (_, tokenC) = await RegisterDynamicCompanyAsync(factory, "DupScope Co", "owner@dupscope.test");
        using var acmeClient = factory.CreateAuthenticatedClient(TeamExpenseApiFactory.AcmeEmployeeKey);
        using var clientC = factory.CreateBearerClient(tokenC);

        var firstAcme = await CreateExpenseAsync(acmeClient, 250.00m, "2026-12-05", "Client flight ticket to Boston", "Travel");
        Assert.Empty(firstAcme.DuplicateWarnings);

        var firstC = await CreateExpenseAsync(clientC, 250.00m, "2026-12-05", "Client flight ticket to Boston", "Travel");
        Assert.Empty(firstC.DuplicateWarnings);

        var secondC = await CreateExpenseAsync(clientC, 250.00m, "2026-12-06", "Client flight ticket Boston trip", "Travel");
        Assert.Single(secondC.DuplicateWarnings);
        Assert.Equal(firstC.Expense.Id, secondC.DuplicateWarnings[0].ExistingExpenseId);
    }

    [Fact]
    public async Task PaymentWebhook_StoresInMasterDatabaseAndDeduplicatesUnderConcurrency()
    {
        await using var factory = new TeamExpenseApiFactory();
        await factory.InitializeAsync();

        var eventId = $"evt-{Guid.NewGuid():N}";
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add(WebhookOptions.SecretHeaderName, TeamExpenseApiFactory.WebhookSecret);

        var responses = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ =>
            client.PostAsJsonAsync("/webhooks/payment", new PaymentWebhookRequest { EventId = eventId })));

        var bodies = new List<PaymentWebhookResponse>();
        foreach (var resp in responses)
        {
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            bodies.Add((await resp.Content.ReadFromJsonAsync<PaymentWebhookResponse>())!);
        }

        Assert.Equal(1, bodies.Count(b => b.Processed));
        Assert.Equal(5, bodies.Count(b => !b.Processed));

        await using var masterDb = factory.CreateMasterDbContext();
        Assert.Equal(1, await masterDb.PaymentWebhookEvents.CountAsync(e => e.EventId == eventId));
    }

    [Fact]
    public async Task LegacyDatabaseMigrator_MigratesWalSnapshotNonDestructively_IsIdempotent_AndResumesPartialRun()
    {
        var sandboxDir = Path.Combine(Path.GetTempPath(), "teamexpense-legacy-migration-test", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(sandboxDir);

        try
        {
            var legacyDbPath = Path.Combine(sandboxDir, "legacy-shared.db");
            var targetRootDir = Path.Combine(sandboxDir, "migrated-host");
            Directory.CreateDirectory(targetRootDir);

            var company1Id = Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaa1");
            var company2Id = Guid.Parse("bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbb2");
            var user1Id = Guid.Parse("11111111-aaaa-aaaa-aaaa-111111111111");
            var user2Id = Guid.Parse("22222222-aaaa-aaaa-aaaa-222222222222");
            var user3Id = Guid.Parse("33333333-bbbb-bbbb-bbbb-333333333333");
            var user4Id = Guid.Parse("44444444-bbbb-bbbb-bbbb-444444444444");

            // Keep an open WAL connection with autocheckpoint disabled so committed frames remain in -wal.
            await using var walHolderConnection = await CreateSyntheticLegacyWalDatabaseAsync(
                legacyDbPath, company1Id, company2Id, user1Id, user2Id, user3Id, user4Id);

            await using var factory = TeamExpenseApiFactory.Create(existingRootDirectory: targetRootDir, disableOutboxWorker: true);
            await factory.InitializeAsync();

            await using var scope = factory.Services.CreateAsyncScope();
            var migrator = scope.ServiceProvider.GetRequiredService<LegacyDatabaseMigrator>();

            // First full migration directly from WAL-active legacy DB.
            var report1 = await migrator.MigrateAsync(legacyDbPath);
            Assert.Equal(2, report1.CompaniesCopied);
            Assert.Equal(4, report1.UsersCopied);
            Assert.Equal(1, report1.InvitationsCopied);
            Assert.Equal(2, report1.WebhookEventsCopied);

            // Seeded companies already exist in factory + 2 migrated companies => total >= 4.
            Assert.True(report1.TotalCompaniesVerified >= 4);
            Assert.Equal(2, report1.TenantSummaries.Count);

            var summary1 = report1.TenantSummaries.Single(s => s.CompanyId == company1Id);
            Assert.Equal(3, summary1.ExpensesCopied);
            Assert.Equal(3, summary1.TotalExpensesVerified);
            Assert.Equal(1, summary1.TotalOutboxVerified);
            Assert.Equal(15000L, summary1.TotalMinorUnitsVerified); // 5000 (Approved) + 4000 (Approved) + 6000 (Pending)
            Assert.Equal(9000L, summary1.ApprovedMinorUnitsVerified);

            var summary2 = report1.TenantSummaries.Single(s => s.CompanyId == company2Id);
            Assert.Equal(2, summary2.ExpensesCopied);
            Assert.Equal(2, summary2.TotalExpensesVerified);
            Assert.Equal(1, summary2.TotalOutboxVerified);
            Assert.Equal(10500L, summary2.TotalMinorUnitsVerified); // 7500 (Approved) + 3000 (Rejected)
            Assert.Equal(7500L, summary2.ApprovedMinorUnitsVerified);

            // Both migrated companies are Active in MasterDbContext with working physical databases.
            await using (var masterDb = factory.CreateMasterDbContext())
            {
                var migratedCompanies = await masterDb.Companies
                    .AsNoTracking()
                    .Where(c => c.Id == company1Id || c.Id == company2Id)
                    .ToListAsync();
                Assert.Equal(2, migratedCompanies.Count);
                Assert.All(migratedCompanies, c => Assert.Equal(TenantProvisioningStatus.Active, c.ProvisioningStatus));
            }

            // Second run must be 100% idempotent (zero duplicates added).
            var report2 = await migrator.MigrateAsync(legacyDbPath);
            Assert.Equal(0, report2.CompaniesCopied);
            Assert.Equal(0, report2.UsersCopied);
            Assert.Equal(0, report2.InvitationsCopied);
            Assert.Equal(0, report2.WebhookEventsCopied);
            Assert.All(report2.TenantSummaries, s =>
            {
                Assert.Equal(0, s.ExpensesCopied);
                Assert.Equal(0, s.OutboxMessagesCopied);
            });

            // Simulate incomplete/interrupted migration for company2 and verify clean resumption.
            var company2DbPath = factory.GetTenantDatabasePath(company2Id);
            SqliteConnection.ClearAllPools();
            DeleteSqliteFiles(company2DbPath);

            await using (var masterDb = factory.CreateMasterDbContext())
            {
                var c2 = await masterDb.Companies.SingleAsync(c => c.Id == company2Id);
                c2.ProvisioningStatus = TenantProvisioningStatus.Provisioning;
                await masterDb.SaveChangesAsync();
            }

            var report3 = await migrator.MigrateAsync(legacyDbPath);
            var resumed2 = report3.TenantSummaries.Single(s => s.CompanyId == company2Id);
            Assert.Equal(2, resumed2.ExpensesCopied);
            Assert.Equal(2, resumed2.TotalExpensesVerified);
            Assert.Equal(7500L, resumed2.ApprovedMinorUnitsVerified);
            Assert.True(File.Exists(company2DbPath));

            // Source legacy DB rows remain untouched and queryable.
            await using var checkCmd = walHolderConnection.CreateCommand();
            checkCmd.CommandText = "SELECT COUNT(*) FROM Expenses;";
            Assert.Equal(5, Convert.ToInt32(await checkCmd.ExecuteScalarAsync()));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(sandboxDir))
            {
                Directory.Delete(sandboxDir, recursive: true);
            }
        }
    }

    private static async Task<(Guid CompanyId, string AccessToken)> RegisterDynamicCompanyAsync(
        TeamExpenseApiFactory factory,
        string companyName,
        string adminEmail)
    {
        using var client = factory.CreateClient();
        var response = await client.PostAsJsonAsync("/api/companies/register", new RegisterCompanyRequest
        {
            CompanyName = companyName,
            AdminName = $"{companyName} Admin",
            Email = adminEmail,
            Password = "StrongPassword123!"
        });
        response.EnsureSuccessStatusCode();
        var payload = await response.Content.ReadFromJsonAsync<RegisterCompanyResponse>();
        Assert.NotNull(payload);
        return (payload.Company.Id, payload.AccessToken);
    }

    private static async Task<string> InviteAndRegisterUserAsync(
        TeamExpenseApiFactory factory,
        HttpClient adminClient,
        string userName,
        string userEmail,
        string permission)
    {
        var inviteResp = await adminClient.PostAsJsonAsync("/api/companies/invitations", new CreateInvitationRequest
        {
            Email = userEmail,
            Permission = permission
        });
        inviteResp.EnsureSuccessStatusCode();
        var invite = await inviteResp.Content.ReadFromJsonAsync<CreateInvitationResponse>();
        Assert.NotNull(invite);

        using var anon = factory.CreateClient();
        var regResp = await anon.PostAsJsonAsync("/api/auth/register", new RegisterWithInvitationRequest
        {
            Name = userName,
            Email = userEmail,
            Password = "StrongPassword123!",
            InvitationCode = invite.InvitationCode
        });
        regResp.EnsureSuccessStatusCode();
        var auth = await regResp.Content.ReadFromJsonAsync<AuthResponse>();
        Assert.NotNull(auth);
        return auth.AccessToken;
    }

    private static async Task<CreateExpenseResponse> CreateExpenseAsync(
        HttpClient client,
        decimal amount,
        string date,
        string description,
        string category)
    {
        var resp = await client.PostAsJsonAsync("/api/expenses", new CreateExpenseRequest
        {
            Amount = amount,
            Currency = "USD",
            ExpenseDate = DateOnly.Parse(date),
            Description = description,
            Category = category
        });
        resp.EnsureSuccessStatusCode();
        var body = await resp.Content.ReadFromJsonAsync<CreateExpenseResponse>(JsonOptions);
        Assert.NotNull(body);
        return body;
    }

    private static async Task<HashSet<string>> GetSqliteTableNamesAsync(string dbPath)
    {
        var csb = new SqliteConnectionStringBuilder
        {
            DataSource = dbPath,
            Mode = SqliteOpenMode.ReadOnly
        };

        await using var conn = new SqliteConnection(csb.ConnectionString);
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT name FROM sqlite_master WHERE type = 'table';";

        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            result.Add(reader.GetString(0));
        }

        return result;
    }

    private static async Task<string> ExecuteScalarStringAsync(string dbPath, string sql)
    {
        var csb = new SqliteConnectionStringBuilder
        {
            DataSource = dbPath,
            Mode = SqliteOpenMode.ReadOnly
        };

        await using var conn = new SqliteConnection(csb.ConnectionString);
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        return Convert.ToString(await cmd.ExecuteScalarAsync()) ?? string.Empty;
    }

    private static void DeleteSqliteFiles(string dbPath)
    {
        foreach (var path in new[] { dbPath, $"{dbPath}-wal", $"{dbPath}-shm" })
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
    }

    private static async Task<SqliteConnection> CreateSyntheticLegacyWalDatabaseAsync(
        string dbPath,
        Guid c1,
        Guid c2,
        Guid u1,
        Guid u2,
        Guid u3,
        Guid u4)
    {
        var csb = new SqliteConnectionStringBuilder
        {
            DataSource = dbPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            ForeignKeys = true
        };

        var conn = new SqliteConnection(csb.ConnectionString);
        await conn.OpenAsync();

        await using (var initCmd = conn.CreateCommand())
        {
            initCmd.CommandText = """
                PRAGMA journal_mode = WAL;
                PRAGMA wal_autocheckpoint = 0;

                CREATE TABLE Companies (
                    Id TEXT PRIMARY KEY,
                    Slug TEXT NOT NULL UNIQUE,
                    Name TEXT NOT NULL,
                    IsActive INTEGER NOT NULL,
                    CreatedAtUtc TEXT NOT NULL
                );

                CREATE TABLE Users (
                    Id TEXT PRIMARY KEY,
                    CompanyId TEXT NOT NULL REFERENCES Companies(Id),
                    Email TEXT NOT NULL UNIQUE,
                    DisplayName TEXT NOT NULL,
                    Role TEXT NOT NULL,
                    Permissions TEXT NOT NULL,
                    PasswordHash TEXT NULL,
                    IsActive INTEGER NOT NULL,
                    CreatedAtUtc TEXT NOT NULL
                );

                CREATE TABLE CompanyInvitations (
                    Id TEXT PRIMARY KEY,
                    CompanyId TEXT NOT NULL REFERENCES Companies(Id),
                    CreatedByUserId TEXT NOT NULL REFERENCES Users(Id),
                    InvitedEmail TEXT NOT NULL,
                    Permission TEXT NOT NULL,
                    CodeHash TEXT NOT NULL UNIQUE,
                    CreatedAtUtc TEXT NOT NULL,
                    ExpiresAtUtc TEXT NOT NULL,
                    ConsumedAtUtc TEXT NULL,
                    ConsumedByUserId TEXT NULL
                );

                CREATE TABLE PaymentWebhookEvents (
                    Id TEXT PRIMARY KEY,
                    EventId TEXT NOT NULL UNIQUE,
                    ProcessedAtUtc TEXT NOT NULL
                );

                CREATE TABLE Expenses (
                    Id TEXT PRIMARY KEY,
                    CompanyId TEXT NOT NULL,
                    SubmittedByUserId TEXT NOT NULL,
                    AmountMinorUnits INTEGER NOT NULL,
                    Currency TEXT NOT NULL,
                    ExpenseDate TEXT NOT NULL,
                    Description TEXT NOT NULL,
                    Category TEXT NOT NULL,
                    Status TEXT NOT NULL,
                    RejectionReason TEXT NULL,
                    ReviewedByUserId TEXT NULL,
                    ReviewedAtUtc TEXT NULL,
                    PaidAtUtc TEXT NULL,
                    CreatedAtUtc TEXT NOT NULL,
                    UpdatedAtUtc TEXT NOT NULL,
                    ConcurrencyToken TEXT NOT NULL
                );

                CREATE TABLE OutboxMessages (
                    Id TEXT PRIMARY KEY,
                    CompanyId TEXT NOT NULL,
                    ExpenseId TEXT NOT NULL,
                    EventType TEXT NOT NULL,
                    PayloadJson TEXT NOT NULL,
                    CreatedAtUtc TEXT NOT NULL,
                    ProcessedAtUtc TEXT NULL,
                    NextAttemptAtUtc TEXT NULL,
                    Attempts INTEGER NOT NULL,
                    LastError TEXT NULL
                );
                """;
            await initCmd.ExecuteNonQueryAsync();
        }

        // Insert master + tenant data into WAL without checkpointing back into main DB file.
        var now = DateTime.UtcNow.ToString("O");
        await using (var dataCmd = conn.CreateCommand())
        {
            var e1 = Guid.NewGuid();
            var e2 = Guid.NewGuid();
            var e3 = Guid.NewGuid();
            var e4 = Guid.NewGuid();
            var e5 = Guid.NewGuid();

            dataCmd.CommandText = $"""
                INSERT INTO Companies VALUES ('{c1:D}', 'legacy-one', 'Legacy One', 1, '{now}');
                INSERT INTO Companies VALUES ('{c2:D}', 'legacy-two', 'Legacy Two', 1, '{now}');

                INSERT INTO Users VALUES ('{u1:D}', '{c1:D}', 'u1@legacy1.test', 'User 1', 'Employee', 'Employee', 'hash1', 1, '{now}');
                INSERT INTO Users VALUES ('{u2:D}', '{c1:D}', 'u2@legacy1.test', 'User 2', 'Approver', 'CompanyAdmin,Approver', 'hash2', 1, '{now}');
                INSERT INTO Users VALUES ('{u3:D}', '{c2:D}', 'u3@legacy2.test', 'User 3', 'Employee', 'Employee', 'hash3', 1, '{now}');
                INSERT INTO Users VALUES ('{u4:D}', '{c2:D}', 'u4@legacy2.test', 'User 4', 'Approver', 'CompanyAdmin,Approver', 'hash4', 1, '{now}');

                INSERT INTO CompanyInvitations VALUES ('{Guid.NewGuid():D}', '{c1:D}', '{u2:D}', 'u1@legacy1.test', 'Employee', 'codehash123', '{now}', '{now}', '{now}', '{u1:D}');

                INSERT INTO PaymentWebhookEvents VALUES ('{Guid.NewGuid():D}', 'legacy-evt-1', '{now}');
                INSERT INTO PaymentWebhookEvents VALUES ('{Guid.NewGuid():D}', 'legacy-evt-2', '{now}');

                INSERT INTO Expenses VALUES ('{e1:D}', '{c1:D}', '{u1:D}', 5000, 'USD', '2026-12-01', 'Legacy C1 Exp 1', 'Travel', 'Approved', NULL, '{u2:D}', '{now}', NULL, '{now}', '{now}', '{Guid.NewGuid():D}');
                INSERT INTO Expenses VALUES ('{e2:D}', '{c1:D}', '{u1:D}', 4000, 'USD', '2026-12-02', 'Legacy C1 Exp 2', 'Meals', 'Approved', NULL, '{u2:D}', '{now}', NULL, '{now}', '{now}', '{Guid.NewGuid():D}');
                INSERT INTO Expenses VALUES ('{e3:D}', '{c1:D}', '{u1:D}', 6000, 'USD', '2026-12-03', 'Legacy C1 Exp 3', 'Software', 'Pending', NULL, NULL, NULL, NULL, '{now}', '{now}', '{Guid.NewGuid():D}');

                INSERT INTO Expenses VALUES ('{e4:D}', '{c2:D}', '{u3:D}', 7500, 'USD', '2026-12-01', 'Legacy C2 Exp 1', 'Travel', 'Approved', NULL, '{u4:D}', '{now}', NULL, '{now}', '{now}', '{Guid.NewGuid():D}');
                INSERT INTO Expenses VALUES ('{e5:D}', '{c2:D}', '{u3:D}', 3000, 'USD', '2026-12-02', 'Legacy C2 Exp 2', 'Supplies', 'Rejected', 'No receipt', '{u4:D}', '{now}', NULL, '{now}', '{now}', '{Guid.NewGuid():D}');

                INSERT INTO OutboxMessages VALUES ('{Guid.NewGuid():D}', '{c1:D}', '{e1:D}', 'ExpenseApproved', $p1, '{now}', '{now}', NULL, 1, NULL);
                INSERT INTO OutboxMessages VALUES ('{Guid.NewGuid():D}', '{c2:D}', '{e4:D}', 'ExpenseApproved', $p2, '{now}', NULL, NULL, 0, NULL);
                """;
            dataCmd.Parameters.AddWithValue("$p1", $"{{\"expenseId\":\"{e1:D}\"}}");
            dataCmd.Parameters.AddWithValue("$p2", $"{{\"expenseId\":\"{e4:D}\"}}");
            await dataCmd.ExecuteNonQueryAsync();
        }

        return conn;
    }

    private sealed class FailingProvisioningServiceDecorator(
        TenantProvisioningService inner,
        TenantPathResolver pathResolver) : ITenantProvisioningService
    {
        public bool FailOnProvisioning { get; set; }

        public Task ProvisionAndVerifyTenantDatabaseAsync(
            Guid companyId,
            string databaseName,
            CancellationToken cancellationToken = default)
        {
            if (!FailOnProvisioning)
            {
                return inner.ProvisionAndVerifyTenantDatabaseAsync(companyId, databaseName, cancellationToken);
            }

            // Simulate a partial file created on disk before failing migration/verification.
            Directory.CreateDirectory(pathResolver.GetCanonicalRootDirectory());
            var partialPath = pathResolver.ValidateAndResolvePath(databaseName);
            File.WriteAllText(partialPath, "partial-unmigrated-file");
            throw new InvalidOperationException("Simulated tenant migration verification failure.");
        }

        public Task CompensateFailedProvisioningAsync(
            Guid companyId,
            string databaseName,
            Guid? reservedAdminUserId = null,
            CancellationToken cancellationToken = default) =>
            inner.CompensateFailedProvisioningAsync(companyId, databaseName, reservedAdminUserId, cancellationToken);
    }

    private sealed class ConcurrentStatusBumpInterceptor : SaveChangesInterceptor
    {
        public bool Armed { get; set; }
        public Guid TargetExpenseId { get; set; }
        public string DatabasePath { get; set; } = string.Empty;
        private int _fired;

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            if (Armed &&
                eventData.Context is TenantDbContext &&
                Interlocked.Exchange(ref _fired, 1) == 0)
            {
                await using var conn = new SqliteConnection($"Data Source={DatabasePath}");
                await conn.OpenAsync(cancellationToken);
                await using var cmd = conn.CreateCommand();
                cmd.CommandText = "UPDATE Expenses SET Status = 'Approved', ConcurrencyToken = $newToken WHERE Id = $id;";
                cmd.Parameters.AddWithValue("$newToken", Guid.NewGuid().ToString("D").ToUpperInvariant());
                cmd.Parameters.AddWithValue("$id", TargetExpenseId.ToString("D").ToUpperInvariant());
                await cmd.ExecuteNonQueryAsync(cancellationToken);
            }

            return await base.SavingChangesAsync(eventData, result, cancellationToken);
        }
    }
}
