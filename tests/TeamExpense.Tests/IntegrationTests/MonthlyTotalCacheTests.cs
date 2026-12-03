using System.Data.Common;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using TeamExpense.Api.Data;
using TeamExpense.Api.Domain;
using TeamExpense.Api.Dtos;
using TeamExpense.Api.Services;
using TeamExpense.Tests.Infrastructure;

namespace TeamExpense.Tests.IntegrationTests;

public sealed class MonthlyTotalCacheTests
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };

    [Fact]
    public async Task MonthlyTotal_CorrectlySumsOnlyApprovedExpensesInRequestedCalendarMonth()
    {
        await using var factory = TeamExpenseApiFactory.Create(disableOutboxWorker: true);
        await factory.InitializeAsync();

        using var acmeEmployee = factory.CreateAuthenticatedClient(TeamExpenseApiFactory.AcmeEmployeeKey);
        using var acmeApprover = factory.CreateAuthenticatedClient(TeamExpenseApiFactory.AcmeApproverKey);
        using var globexEmployee = factory.CreateAuthenticatedClient(TeamExpenseApiFactory.GlobexEmployeeKey);
        using var globexApprover = factory.CreateAuthenticatedClient(TeamExpenseApiFactory.GlobexApproverKey);

        // Dec 2026 Acme: 2 approved ($125.75 + $24.25 = $150.00), 1 pending ($100.00), 1 rejected ($500.00)
        var decPending = await CreateExpenseAsync(acmeEmployee, 100.00m, "2026-12-01");
        var decApproved1 = await CreateExpenseAsync(acmeEmployee, 125.75m, "2026-12-10");
        var decApproved2 = await CreateExpenseAsync(acmeEmployee, 24.25m, "2026-12-31");
        var decRejected = await CreateExpenseAsync(acmeEmployee, 500.00m, "2026-12-15");

        // Adjacent months for Acme (must not bleed into Dec 2026)
        var novApproved = await CreateExpenseAsync(acmeEmployee, 300.00m, "2026-11-30");
        var janApproved = await CreateExpenseAsync(acmeEmployee, 400.00m, "2027-01-01");

        // Dec 2026 Globex approved (must be tenant-isolated)
        var globexDec = await CreateExpenseAsync(globexEmployee, 999.00m, "2026-12-12");

        Assert.Equal(HttpStatusCode.OK, (await acmeApprover.PostAsync($"/api/expenses/{decApproved1}/approve", null)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await acmeApprover.PostAsync($"/api/expenses/{decApproved2}/approve", null)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await acmeApprover.PostAsync($"/api/expenses/{decRejected}/reject", null)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await acmeApprover.PostAsync($"/api/expenses/{novApproved}/approve", null)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await acmeApprover.PostAsync($"/api/expenses/{janApproved}/approve", null)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await globexApprover.PostAsync($"/api/expenses/{globexDec}/approve", null)).StatusCode);

        // Verify Dec 2026 Acme total = $150.00 (excludes Pending $100, Rejected $500, Nov, Jan, Globex)
        var acmeDecTotal = await acmeEmployee.GetFromJsonAsync<MonthlyTotalResponse>(
            "/api/expenses/monthly-total?year=2026&month=12", JsonOptions);
        Assert.NotNull(acmeDecTotal);
        Assert.Equal(DemoSeedIds.AcmeCompanyId, acmeDecTotal.CompanyId);
        Assert.Equal(2026, acmeDecTotal.Year);
        Assert.Equal(12, acmeDecTotal.Month);
        Assert.Equal(15000L, acmeDecTotal.TotalMinorUnits);
        Assert.Equal(150.00m, acmeDecTotal.TotalAmount);

        // Verify Nov 2026 Acme total = $300.00
        var acmeNovTotal = await acmeEmployee.GetFromJsonAsync<MonthlyTotalResponse>(
            "/api/expenses/monthly-total?year=2026&month=11", JsonOptions);
        Assert.Equal(30000L, acmeNovTotal!.TotalMinorUnits);

        // Pending Dec item was left pending deliberately to prove pending items don't contribute
        Assert.NotEqual(Guid.Empty, decPending);
    }

    [Fact]
    public async Task MonthlyTotal_CachesPerCompanyAndMonth_WithFiveMinuteExpiration_AndIsolatesTenants()
    {
        await using var factory = TeamExpenseApiFactory.Create(disableOutboxWorker: true);
        await factory.InitializeAsync();

        using var acmeEmployee = factory.CreateAuthenticatedClient(TeamExpenseApiFactory.AcmeEmployeeKey);
        using var acmeApprover = factory.CreateAuthenticatedClient(TeamExpenseApiFactory.AcmeApproverKey);
        using var globexEmployee = factory.CreateAuthenticatedClient(TeamExpenseApiFactory.GlobexEmployeeKey);
        using var globexApprover = factory.CreateAuthenticatedClient(TeamExpenseApiFactory.GlobexApproverKey);

        var acmeId = await CreateExpenseAsync(acmeEmployee, 200.00m, "2026-12-05");
        var globexId = await CreateExpenseAsync(globexEmployee, 750.00m, "2026-12-05");
        Assert.Equal(HttpStatusCode.OK, (await acmeApprover.PostAsync($"/api/expenses/{acmeId}/approve", null)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await globexApprover.PostAsync($"/api/expenses/{globexId}/approve", null)).StatusCode);

        var acmeRead1 = await acmeEmployee.GetFromJsonAsync<MonthlyTotalResponse>(
            "/api/expenses/monthly-total?year=2026&month=12", JsonOptions);
        var globexRead1 = await globexEmployee.GetFromJsonAsync<MonthlyTotalResponse>(
            "/api/expenses/monthly-total?year=2026&month=12", JsonOptions);

        Assert.Equal(20000L, acmeRead1!.TotalMinorUnits);
        Assert.Equal(75000L, globexRead1!.TotalMinorUnits);

        // Direct DB insert bypassing API should NOT affect cached reads (proving IMemoryCache hit!)
        await using (var sysDb = factory.CreateSystemDbContext())
        {
            var now = DateTime.UtcNow;
            sysDb.Expenses.Add(new Expense
            {
                Id = Guid.NewGuid(),
                CompanyId = DemoSeedIds.AcmeCompanyId,
                SubmittedByUserId = DemoSeedIds.AcmeEmployeeId,
                AmountMinorUnits = 5000,
                Currency = "USD",
                ExpenseDate = new DateOnly(2026, 12, 6),
                Description = "Direct DB row",
                Category = "Travel",
                Status = ExpenseStatus.Approved,
                CreatedAtUtc = now,
                UpdatedAtUtc = now,
                ConcurrencyToken = Guid.NewGuid()
            });
            await sysDb.SaveChangesAsync();
        }

        var acmeCachedRead = await acmeEmployee.GetFromJsonAsync<MonthlyTotalResponse>(
            "/api/expenses/monthly-total?year=2026&month=12", JsonOptions);
        Assert.Equal(acmeRead1.ComputedAtUtc, acmeCachedRead!.ComputedAtUtc);
        Assert.Equal(20000L, acmeCachedRead.TotalMinorUnits);

        // Verify cache keys include CompanyId, Year, Month and expiration is 5 minutes
        var memoryCache = factory.Services.GetRequiredService<IMemoryCache>();
        Assert.True(memoryCache.TryGetValue(
            MonthlyTotalCache.BuildCacheKey(DemoSeedIds.AcmeCompanyId, 2026, 12),
            out MonthlyTotalResponse? cachedAcme));
        Assert.True(memoryCache.TryGetValue(
            MonthlyTotalCache.BuildCacheKey(DemoSeedIds.GlobexCompanyId, 2026, 12),
            out MonthlyTotalResponse? cachedGlobex));
        Assert.Equal(20000L, cachedAcme!.TotalMinorUnits);
        Assert.Equal(75000L, cachedGlobex!.TotalMinorUnits);
        Assert.Equal(TimeSpan.FromMinutes(5), MonthlyTotalCache.CacheExpiration);
    }

    [Fact]
    public async Task MonthlyTotal_InvalidatesCacheAfterSubmissionApprovalAndRejection()
    {
        await using var factory = TeamExpenseApiFactory.Create(disableOutboxWorker: true);
        await factory.InitializeAsync();

        using var acmeEmployee = factory.CreateAuthenticatedClient(TeamExpenseApiFactory.AcmeEmployeeKey);
        using var acmeApprover = factory.CreateAuthenticatedClient(TeamExpenseApiFactory.AcmeApproverKey);

        // Populate initial empty cache
        var read0 = await acmeEmployee.GetFromJsonAsync<MonthlyTotalResponse>(
            "/api/expenses/monthly-total?year=2026&month=12", JsonOptions);
        Assert.Equal(0L, read0!.TotalMinorUnits);

        // Submit -> invalidates cache (still 0 because Pending)
        await Task.Delay(15);
        var exp1 = await CreateExpenseAsync(acmeEmployee, 80.00m, "2026-12-10");
        var readAfterSubmit = await acmeEmployee.GetFromJsonAsync<MonthlyTotalResponse>(
            "/api/expenses/monthly-total?year=2026&month=12", JsonOptions);
        Assert.True(readAfterSubmit!.ComputedAtUtc > read0.ComputedAtUtc);
        Assert.Equal(0L, readAfterSubmit.TotalMinorUnits);

        // Approve -> invalidates cache and increases total to $80.00
        await Task.Delay(15);
        Assert.Equal(HttpStatusCode.OK, (await acmeApprover.PostAsync($"/api/expenses/{exp1}/approve", null)).StatusCode);
        var readAfterApprove = await acmeEmployee.GetFromJsonAsync<MonthlyTotalResponse>(
            "/api/expenses/monthly-total?year=2026&month=12", JsonOptions);
        Assert.True(readAfterApprove!.ComputedAtUtc > readAfterSubmit.ComputedAtUtc);
        Assert.Equal(8000L, readAfterApprove.TotalMinorUnits);

        // Submit + Reject -> invalidates cache and keeps total at $80.00
        var exp2 = await CreateExpenseAsync(acmeEmployee, 20.00m, "2026-12-11");
        var readBeforeReject = await acmeEmployee.GetFromJsonAsync<MonthlyTotalResponse>(
            "/api/expenses/monthly-total?year=2026&month=12", JsonOptions);
        await Task.Delay(15);
        Assert.Equal(HttpStatusCode.OK, (await acmeApprover.PostAsync($"/api/expenses/{exp2}/reject", null)).StatusCode);
        var readAfterReject = await acmeEmployee.GetFromJsonAsync<MonthlyTotalResponse>(
            "/api/expenses/monthly-total?year=2026&month=12", JsonOptions);
        Assert.True(readAfterReject!.ComputedAtUtc > readBeforeReject!.ComputedAtUtc);
        Assert.Equal(8000L, readAfterReject.TotalMinorUnits);

        // Mutating an adjacent month (Nov 2026) or foreign tenant must NOT invalidate Acme Dec 2026 cache
        using var globexEmployee = factory.CreateAuthenticatedClient(TeamExpenseApiFactory.GlobexEmployeeKey);
        var globexDecBefore = await globexEmployee.GetFromJsonAsync<MonthlyTotalResponse>(
            "/api/expenses/monthly-total?year=2026&month=12", JsonOptions);

        var novId = await CreateExpenseAsync(acmeEmployee, 45.00m, "2026-11-15");
        Assert.Equal(HttpStatusCode.OK, (await acmeApprover.PostAsync($"/api/expenses/{novId}/approve", null)).StatusCode);

        var acmeDecAfterNovApprove = await acmeEmployee.GetFromJsonAsync<MonthlyTotalResponse>(
            "/api/expenses/monthly-total?year=2026&month=12", JsonOptions);
        var globexDecAfterAcmeNovApprove = await globexEmployee.GetFromJsonAsync<MonthlyTotalResponse>(
            "/api/expenses/monthly-total?year=2026&month=12", JsonOptions);

        Assert.Equal(readAfterReject.ComputedAtUtc, acmeDecAfterNovApprove!.ComputedAtUtc);
        Assert.Equal(globexDecBefore!.ComputedAtUtc, globexDecAfterAcmeNovApprove!.ComputedAtUtc);
    }

    [Fact]
    public async Task MonthlyTotal_ConcurrentReadAndApproval_PreventsStaleCacheRepopulation()
    {
        var interceptor = new PauseMonthlySumInterceptor();

        await using var factory = TeamExpenseApiFactory.Create(
            disableOutboxWorker: true,
            configureTestServices: services =>
            {
                services.RemoveAll<DbContextOptions<AppDbContext>>();
                services.AddDbContext<AppDbContext>((sp, options) =>
                {
                    options.UseSqlite($"Data Source={interceptor.DatabasePath}");
                    options.AddInterceptors(
                        sp.GetRequiredService<SqlitePragmaInterceptor>(),
                        interceptor);
                }, optionsLifetime: ServiceLifetime.Singleton);
            });

        interceptor.DatabasePath = factory.DatabasePath;
        await factory.InitializeAsync();

        using var acmeEmployee = factory.CreateAuthenticatedClient(TeamExpenseApiFactory.AcmeEmployeeKey);
        using var acmeApprover = factory.CreateAuthenticatedClient(TeamExpenseApiFactory.AcmeApproverKey);

        var expenseId = await CreateExpenseAsync(acmeEmployee, 50.00m, "2026-12-20");

        // Arm the reader SUM query to pause mid-flight while an approval request starts concurrently.
        interceptor.Arm();
        var readTask = acmeEmployee.GetFromJsonAsync<MonthlyTotalResponse>(
            "/api/expenses/monthly-total?year=2026&month=12", JsonOptions);

        await interceptor.ReadEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Approval starts while the reader holds the per-key lock; it must wait and invalidate AFTER the reader finishes.
        var approveTask = acmeApprover.PostAsync($"/api/expenses/{expenseId}/approve", null);

        // Give approveTask a brief moment to hit the semaphore wait, then release the paused reader.
        await Task.Delay(50);
        interceptor.ReleaseRead.SetResult();

        var firstRead = await readTask;
        var approveResp = await approveTask;
        Assert.Equal(HttpStatusCode.OK, approveResp.StatusCode);
        Assert.Equal(0L, firstRead!.TotalMinorUnits);

        // Because the approval held the shared lock across commit + invalidation, the cache MUST NOT hold stale 0!
        var readAfterRace = await acmeEmployee.GetFromJsonAsync<MonthlyTotalResponse>(
            "/api/expenses/monthly-total?year=2026&month=12", JsonOptions);
        Assert.Equal(5000L, readAfterRace!.TotalMinorUnits);
    }

    [Theory]
    [InlineData("/api/expenses/monthly-total?year=2026&month=0")]
    [InlineData("/api/expenses/monthly-total?year=2026&month=13")]
    [InlineData("/api/expenses/monthly-total?year=0&month=1")]
    public async Task MonthlyTotal_InvalidYearOrMonth_Returns400ProblemDetails(string url)
    {
        await using var factory = TeamExpenseApiFactory.Create(disableOutboxWorker: true);
        await factory.InitializeAsync();

        using var client = factory.CreateAuthenticatedClient(TeamExpenseApiFactory.AcmeEmployeeKey);
        var response = await client.GetAsync(url);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
    }

    private static async Task<Guid> CreateExpenseAsync(HttpClient client, decimal amount, string expenseDate)
    {
        var response = await client.PostAsJsonAsync("/api/expenses", new
        {
            amount,
            currency = "USD",
            expenseDate,
            description = "Monthly total test item",
            category = "Operations"
        });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<CreateExpenseResponse>(JsonOptions);
        return body!.Expense.Id;
    }

    private sealed class PauseMonthlySumInterceptor : DbCommandInterceptor
    {
        private int _armed;

        public string DatabasePath { get; set; } = string.Empty;
        public TaskCompletionSource ReadEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseRead { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Arm() => Interlocked.Exchange(ref _armed, 1);

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            if (_armed == 1 &&
                command.CommandText.Contains("SUM(", StringComparison.OrdinalIgnoreCase) &&
                Interlocked.Exchange(ref _armed, 0) == 1)
            {
                ReadEntered.TrySetResult();
                await ReleaseRead.Task.WaitAsync(cancellationToken);
            }

            return await base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }
}
