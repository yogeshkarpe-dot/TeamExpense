using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using TeamExpense.Api.Auth;
using TeamExpense.Api.Data;
using TeamExpense.Api.Domain;
using TeamExpense.Api.Exceptions;
using TeamExpense.Tests.Infrastructure;

namespace TeamExpense.Tests.IntegrationTests;

public sealed class ScaffoldingAndTenantIsolationTests : IClassFixture<TeamExpenseApiFactory>
{
    private readonly TeamExpenseApiFactory _factory;

    public ScaffoldingAndTenantIsolationTests(TeamExpenseApiFactory factory)
    {
        _factory = factory;
    }

    [Fact]
    public async Task HealthEndpoint_ReturnsHealthy_AndDatabaseIsIdempotentlySeeded()
    {
        var client = _factory.CreateClient();

        var response = await client.GetAsync("/health");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        // Re-running DatabaseInitializer must be idempotent.
        using (var scope = _factory.Services.CreateScope())
        {
            var initializer = scope.ServiceProvider.GetRequiredService<DatabaseInitializer>();
            await initializer.InitializeAsync();
        }

        await using var db = _factory.CreateSystemDbContext();
        var companies = await db.Companies.IgnoreQueryFilters().AsNoTracking().ToListAsync();
        var users = await db.Users.IgnoreQueryFilters().AsNoTracking().ToListAsync();

        Assert.Equal(2, companies.Count);
        Assert.Equal(4, users.Count);
        Assert.Contains(users, u => u.CompanyId == DemoSeedIds.AcmeCompanyId && u.Role == "Employee");
        Assert.Contains(users, u => u.CompanyId == DemoSeedIds.AcmeCompanyId && u.Role == "Approver");
        Assert.Contains(users, u => u.CompanyId == DemoSeedIds.GlobexCompanyId && u.Role == "Employee");
        Assert.Contains(users, u => u.CompanyId == DemoSeedIds.GlobexCompanyId && u.Role == "Approver");
    }

    [Fact]
    public async Task UnauthenticatedRequest_Returns401ProblemDetails_AndTenantContextFailsClosed()
    {
        var client = _factory.CreateClient();

        var missingKeyResponse = await client.GetAsync("/__test/whoami");
        Assert.Equal(HttpStatusCode.Unauthorized, missingKeyResponse.StatusCode);
        Assert.Equal("application/problem+json", missingKeyResponse.Content.Headers.ContentType?.MediaType);

        client.DefaultRequestHeaders.Add(ApiKeyAuthenticationHandler.HeaderName, "not-a-valid-key");
        var badKeyResponse = await client.GetAsync("/__test/whoami");
        Assert.Equal(HttpStatusCode.Unauthorized, badKeyResponse.StatusCode);

        // Verify ITenantContext and AppDbContext fail closed outside an authenticated HTTP request.
        using var scope = _factory.Services.CreateScope();
        var tenantContext = scope.ServiceProvider.GetRequiredService<ITenantContext>();
        var tenantDb = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        Assert.False(tenantContext.IsAuthenticated);
        Assert.Throws<UnauthorizedAccessException>(() => _ = tenantContext.CompanyId);
        Assert.Throws<UnauthorizedAccessException>(() => _ = tenantContext.UserId);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => tenantDb.Expenses.ToListAsync());

        tenantDb.Companies.Add(new Company
        {
            Id = Guid.NewGuid(),
            Slug = "rogue",
            Name = "Rogue",
            CreatedAtUtc = DateTime.UtcNow
        });
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => tenantDb.SaveChangesAsync());
    }

    [Fact]
    public async Task ApiKeyAuth_DerivesClaimsFromServerConfig_AndIgnoresForgedHeaders()
    {
        using var client = _factory.CreateAuthenticatedClient(TeamExpenseApiFactory.AcmeEmployeeKey);
        client.DefaultRequestHeaders.Add("X-Company-Id", DemoSeedIds.GlobexCompanyId.ToString());
        client.DefaultRequestHeaders.Add("X-User-Id", DemoSeedIds.GlobexApproverId.ToString());
        client.DefaultRequestHeaders.Add("X-Role", "Approver");
        client.DefaultRequestHeaders.Add("X-Permissions", "Approver");

        var response = await client.GetAsync("/__test/whoami");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var body = await response.Content.ReadFromJsonAsync<WhoAmIResponse>();
        Assert.NotNull(body);
        Assert.Equal(DemoSeedIds.AcmeCompanyId, body.CompanyId);
        Assert.Equal(DemoSeedIds.AcmeEmployeeId, body.UserId);
        Assert.Empty(body.Permissions);
    }

    [Fact]
    public async Task ApproverPolicy_RejectsEmployeesWith403_AndAllowsApprovers()
    {
        using var employeeClient = _factory.CreateAuthenticatedClient(TeamExpenseApiFactory.AcmeEmployeeKey);
        var forbiddenResponse = await employeeClient.GetAsync("/__test/approver-only");
        Assert.Equal(HttpStatusCode.Forbidden, forbiddenResponse.StatusCode);
        Assert.Equal("application/problem+json", forbiddenResponse.Content.Headers.ContentType?.MediaType);

        using var approverClient = _factory.CreateAuthenticatedClient(TeamExpenseApiFactory.AcmeApproverKey);
        var okResponse = await approverClient.GetAsync("/__test/approver-only");
        Assert.Equal(HttpStatusCode.OK, okResponse.StatusCode);
    }

    [Fact]
    public async Task EfGlobalQueryFilter_IsolatesExpensesPerTenant()
    {
        var now = DateTime.UtcNow;
        var acmeExpenseId = Guid.NewGuid();
        var globexExpenseId = Guid.NewGuid();

        await using (var sysDb = _factory.CreateSystemDbContext())
        {
            sysDb.Expenses.AddRange(
                new Expense
                {
                    Id = acmeExpenseId,
                    CompanyId = DemoSeedIds.AcmeCompanyId,
                    SubmittedByUserId = DemoSeedIds.AcmeEmployeeId,
                    AmountMinorUnits = 2500,
                    Currency = "USD",
                    ExpenseDate = new DateOnly(2026, 12, 1),
                    Description = "Acme flight",
                    Category = "Travel",
                    Status = ExpenseStatus.Pending,
                    CreatedAtUtc = now,
                    UpdatedAtUtc = now,
                    ConcurrencyToken = Guid.NewGuid()
                },
                new Expense
                {
                    Id = globexExpenseId,
                    CompanyId = DemoSeedIds.GlobexCompanyId,
                    SubmittedByUserId = DemoSeedIds.GlobexEmployeeId,
                    AmountMinorUnits = 4200,
                    Currency = "USD",
                    ExpenseDate = new DateOnly(2026, 12, 1),
                    Description = "Globex dinner",
                    Category = "Meals",
                    Status = ExpenseStatus.Pending,
                    CreatedAtUtc = now,
                    UpdatedAtUtc = now,
                    ConcurrencyToken = Guid.NewGuid()
                });

            await sysDb.SaveChangesAsync();
        }

        using var acmeClient = _factory.CreateAuthenticatedClient(TeamExpenseApiFactory.AcmeEmployeeKey);
        var acmeExpenses = await acmeClient.GetFromJsonAsync<List<ExpenseProbeDto>>("/__test/expenses");
        Assert.NotNull(acmeExpenses);
        Assert.Contains(acmeExpenses, e => e.Id == acmeExpenseId && e.CompanyId == DemoSeedIds.AcmeCompanyId);
        Assert.DoesNotContain(acmeExpenses, e => e.CompanyId == DemoSeedIds.GlobexCompanyId);

        using var globexClient = _factory.CreateAuthenticatedClient(TeamExpenseApiFactory.GlobexEmployeeKey);
        var globexExpenses = await globexClient.GetFromJsonAsync<List<ExpenseProbeDto>>("/__test/expenses");
        Assert.NotNull(globexExpenses);
        Assert.Contains(globexExpenses, e => e.Id == globexExpenseId && e.CompanyId == DemoSeedIds.GlobexCompanyId);
        Assert.DoesNotContain(globexExpenses, e => e.CompanyId == DemoSeedIds.AcmeCompanyId);
    }

    [Fact]
    public async Task TenantWriteValidation_BlocksCrossTenantWriteWith403ProblemDetails()
    {
        await using var sysDbBefore = _factory.CreateSystemDbContext();
        var countBefore = await sysDbBefore.Expenses
            .IgnoreQueryFilters()
            .CountAsync(e => e.CompanyId == DemoSeedIds.GlobexCompanyId);

        using var acmeClient = _factory.CreateAuthenticatedClient(TeamExpenseApiFactory.AcmeEmployeeKey);
        var response = await acmeClient.PostAsJsonAsync(
            "/__test/expenses/write-for-company",
            new TeamExpenseApiFactory.WriteCompanyRequest(DemoSeedIds.GlobexCompanyId));

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<ProblemDetails>();
        Assert.NotNull(problem);
        Assert.Equal(403, problem.Status);

        await using var sysDbAfter = _factory.CreateSystemDbContext();
        var countAfter = await sysDbAfter.Expenses
            .IgnoreQueryFilters()
            .CountAsync(e => e.CompanyId == DemoSeedIds.GlobexCompanyId);
        Assert.Equal(countBefore, countAfter);
    }

    [Fact]
    public async Task ExceptionHandler_AndOpenApi_WorkAsExpected()
    {
        var client = _factory.CreateClient();

        var conflictResponse = await client.GetAsync("/__test/conflict");
        Assert.Equal(HttpStatusCode.Conflict, conflictResponse.StatusCode);
        var problem = await conflictResponse.Content.ReadFromJsonAsync<ProblemDetails>();
        Assert.NotNull(problem);
        Assert.Equal(409, problem.Status);
        Assert.Equal("Simulated conflict error.", problem.Detail);

        var openApiResponse = await client.GetAsync("/openapi/v1.json");
        Assert.Equal(HttpStatusCode.OK, openApiResponse.StatusCode);
        using var doc = JsonDocument.Parse(await openApiResponse.Content.ReadAsStringAsync());
        Assert.True(doc.RootElement.TryGetProperty("paths", out _));
    }

    private sealed record WhoAmIResponse(Guid CompanyId, Guid UserId, string[] Permissions);
    private sealed record ExpenseProbeDto(Guid Id, Guid CompanyId, string Description);
}

