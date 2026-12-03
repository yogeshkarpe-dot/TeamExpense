using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using TeamExpense.Api.Data;
using TeamExpense.Api.Domain;
using TeamExpense.Api.Dtos;
using TeamExpense.Tests.Infrastructure;

namespace TeamExpense.Tests.IntegrationTests;

public sealed class ExpensesTests : IClassFixture<TeamExpenseApiFactory>
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly TeamExpenseApiFactory _factory;

    public ExpensesTests(TeamExpenseApiFactory factory)
    {
        _factory = factory;
    }

    [Fact]
    public async Task CreateExpense_PersistsMinorUnitsAndPending_AndIgnoresForgedTenantUserOrStatus()
    {
        using var client = _factory.CreateAuthenticatedClient(TeamExpenseApiFactory.AcmeEmployeeKey);

        // Include forged CompanyId, SubmittedByUserId, Status, and AmountMinorUnits in the JSON body.
        var payload = $$"""
        {
          "amount": 49.95,
          "currency": "usd",
          "expenseDate": "2026-11-10",
          "description": "  Team   flight booking  ",
          "category": "  Travel ",
          "companyId": "{{DemoSeedIds.GlobexCompanyId}}",
          "submittedByUserId": "{{DemoSeedIds.GlobexApproverId}}",
          "status": "Approved",
          "amountMinorUnits": 1
        }
        """;

        using var content = new StringContent(payload, Encoding.UTF8, "application/json");
        var response = await client.PostAsync("/api/expenses", content);

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.NotNull(response.Headers.Location);

        var created = await response.Content.ReadFromJsonAsync<CreateExpenseResponse>(JsonOptions);
        Assert.NotNull(created);
        Assert.Empty(created.DuplicateWarnings);

        var expense = created.Expense;
        Assert.Equal(DemoSeedIds.AcmeCompanyId, expense.CompanyId);
        Assert.Equal(DemoSeedIds.AcmeEmployeeId, expense.SubmittedByUserId);
        Assert.Equal(4995L, expense.AmountMinorUnits);
        Assert.Equal(49.95m, expense.Amount);
        Assert.Equal("USD", expense.Currency);
        Assert.Equal(new DateOnly(2026, 11, 10), expense.ExpenseDate);
        Assert.Equal("Team   flight booking", expense.Description);
        Assert.Equal("Travel", expense.Category);
        Assert.Equal(ExpenseStatus.Pending, expense.Status);

        var fetched = await client.GetFromJsonAsync<ExpenseResponse>(response.Headers.Location, JsonOptions);
        Assert.NotNull(fetched);
        Assert.Equal(expense.Id, fetched.Id);
        Assert.Equal(4995L, fetched.AmountMinorUnits);
    }

    [Theory]
    [InlineData(0, "USD", "2026-11-10", "Valid desc", "Meals")]
    [InlineData(-5.00, "USD", "2026-11-10", "Valid desc", "Meals")]
    [InlineData(1000000.01, "USD", "2026-11-10", "Valid desc", "Meals")]
    [InlineData(12.345, "USD", "2026-11-10", "Valid desc", "Meals")]
    [InlineData(12.34, "US1", "2026-11-10", "Valid desc", "Meals")]
    [InlineData(12.34, "USD", "2026-11-10", "   ", "Meals")]
    [InlineData(12.34, "USD", "2026-11-10", "Valid desc", "   ")]
    public async Task CreateExpense_InvalidInputs_Return400ProblemDetails(
        decimal amount,
        string currency,
        string expenseDate,
        string description,
        string category)
    {
        using var client = _factory.CreateAuthenticatedClient(TeamExpenseApiFactory.AcmeEmployeeKey);

        var response = await client.PostAsJsonAsync("/api/expenses", new
        {
            amount,
            currency,
            expenseDate,
            description,
            category
        });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
    }

    [Fact]
    public async Task CreateExpense_MissingExpenseDate_Returns400ProblemDetails()
    {
        using var client = _factory.CreateAuthenticatedClient(TeamExpenseApiFactory.AcmeEmployeeKey);

        using var content = new StringContent("""
            { "amount": 10.00, "currency": "USD", "description": "Coffee", "category": "Meals" }
            """, Encoding.UTF8, "application/json");

        var response = await client.PostAsync("/api/expenses", content);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task GetExpenseById_EnforcesTenantIsolation()
    {
        using var acmeClient = _factory.CreateAuthenticatedClient(TeamExpenseApiFactory.AcmeEmployeeKey);
        using var globexClient = _factory.CreateAuthenticatedClient(TeamExpenseApiFactory.GlobexEmployeeKey);

        var createResponse = await acmeClient.PostAsJsonAsync("/api/expenses", new
        {
            amount = 33.10m,
            currency = "USD",
            expenseDate = "2026-10-05",
            description = "Acme isolated lookup",
            category = "Software"
        });
        createResponse.EnsureSuccessStatusCode();
        var created = await createResponse.Content.ReadFromJsonAsync<CreateExpenseResponse>(JsonOptions);
        var expenseId = created!.Expense.Id;

        var acmeGet = await acmeClient.GetAsync($"/api/expenses/{expenseId}");
        Assert.Equal(HttpStatusCode.OK, acmeGet.StatusCode);

        var globexGet = await globexClient.GetAsync($"/api/expenses/{expenseId}");
        Assert.Equal(HttpStatusCode.NotFound, globexGet.StatusCode);
        var problem = await globexGet.Content.ReadFromJsonAsync<ProblemDetails>(JsonOptions);
        Assert.Equal(404, problem?.Status);
    }

    [Fact]
    public async Task ListExpenses_SupportsInclusiveDatesStatusPagingOrderingAndTenantIsolation()
    {
        using var factory = new TeamExpenseApiFactory();
        await factory.InitializeAsync();

        var now = DateTime.UtcNow;
        var idLow = Guid.Parse("00000000-0000-0000-0000-000000000010");
        var idHigh = Guid.Parse("ffffffff-ffff-ffff-ffff-ffffffffffff");
        var idOlderApproved = Guid.Parse("11111111-0000-0000-0000-000000000001");
        var idBeforeRange = Guid.Parse("22222222-0000-0000-0000-000000000002");
        var idGlobex = Guid.Parse("33333333-0000-0000-0000-000000000003");

        await using (var sysDb = factory.CreateSystemDbContext())
        {
            sysDb.Expenses.AddRange(
                new Expense
                {
                    Id = idLow,
                    CompanyId = DemoSeedIds.AcmeCompanyId,
                    SubmittedByUserId = DemoSeedIds.AcmeEmployeeId,
                    AmountMinorUnits = 1000,
                    Currency = "USD",
                    ExpenseDate = new DateOnly(2026, 11, 20),
                    Description = "Same day low ID",
                    Category = "Travel",
                    Status = ExpenseStatus.Pending,
                    CreatedAtUtc = now,
                    UpdatedAtUtc = now,
                    ConcurrencyToken = Guid.NewGuid()
                },
                new Expense
                {
                    Id = idHigh,
                    CompanyId = DemoSeedIds.AcmeCompanyId,
                    SubmittedByUserId = DemoSeedIds.AcmeEmployeeId,
                    AmountMinorUnits = 2000,
                    Currency = "USD",
                    ExpenseDate = new DateOnly(2026, 11, 20),
                    Description = "Same day high ID",
                    Category = "Travel",
                    Status = ExpenseStatus.Pending,
                    CreatedAtUtc = now,
                    UpdatedAtUtc = now,
                    ConcurrencyToken = Guid.NewGuid()
                },
                new Expense
                {
                    Id = idOlderApproved,
                    CompanyId = DemoSeedIds.AcmeCompanyId,
                    SubmittedByUserId = DemoSeedIds.AcmeEmployeeId,
                    AmountMinorUnits = 3000,
                    Currency = "USD",
                    ExpenseDate = new DateOnly(2026, 11, 15),
                    Description = "Approved on boundary start",
                    Category = "Meals",
                    Status = ExpenseStatus.Approved,
                    ReviewedByUserId = DemoSeedIds.AcmeApproverId,
                    ReviewedAtUtc = now,
                    CreatedAtUtc = now,
                    UpdatedAtUtc = now,
                    ConcurrencyToken = Guid.NewGuid()
                },
                new Expense
                {
                    Id = idBeforeRange,
                    CompanyId = DemoSeedIds.AcmeCompanyId,
                    SubmittedByUserId = DemoSeedIds.AcmeEmployeeId,
                    AmountMinorUnits = 4000,
                    Currency = "USD",
                    ExpenseDate = new DateOnly(2026, 11, 14),
                    Description = "Outside range",
                    Category = "Meals",
                    Status = ExpenseStatus.Pending,
                    CreatedAtUtc = now,
                    UpdatedAtUtc = now,
                    ConcurrencyToken = Guid.NewGuid()
                },
                new Expense
                {
                    Id = idGlobex,
                    CompanyId = DemoSeedIds.GlobexCompanyId,
                    SubmittedByUserId = DemoSeedIds.GlobexEmployeeId,
                    AmountMinorUnits = 5000,
                    Currency = "USD",
                    ExpenseDate = new DateOnly(2026, 11, 20),
                    Description = "Globex expense",
                    Category = "Meals",
                    Status = ExpenseStatus.Pending,
                    CreatedAtUtc = now,
                    UpdatedAtUtc = now,
                    ConcurrencyToken = Guid.NewGuid()
                });

            await sysDb.SaveChangesAsync();
        }

        using var acmeClient = factory.CreateAuthenticatedClient(TeamExpenseApiFactory.AcmeEmployeeKey);

        // Inclusive range [2026-11-15 .. 2026-11-20], page 1 size 2 -> deterministic ExpenseDate DESC, Id DESC
        var page1 = await acmeClient.GetFromJsonAsync<PagedResponse<ExpenseResponse>>(
            "/api/expenses?fromDate=2026-11-15&toDate=2026-11-20&page=1&pageSize=2",
            JsonOptions);

        Assert.NotNull(page1);
        Assert.Equal(3, page1.TotalCount);
        Assert.Equal(2, page1.TotalPages);
        Assert.Equal(2, page1.Items.Count);
        Assert.Equal(idHigh, page1.Items[0].Id);
        Assert.Equal(idLow, page1.Items[1].Id);
        Assert.DoesNotContain(page1.Items, i => i.CompanyId == DemoSeedIds.GlobexCompanyId);

        var page2 = await acmeClient.GetFromJsonAsync<PagedResponse<ExpenseResponse>>(
            "/api/expenses?fromDate=2026-11-15&toDate=2026-11-20&page=2&pageSize=2",
            JsonOptions);

        Assert.NotNull(page2);
        Assert.Single(page2.Items);
        Assert.Equal(idOlderApproved, page2.Items[0].Id);

        // Filter by Status=Approved
        var approvedOnly = await acmeClient.GetFromJsonAsync<PagedResponse<ExpenseResponse>>(
            "/api/expenses?status=Approved",
            JsonOptions);

        Assert.NotNull(approvedOnly);
        Assert.Single(approvedOnly.Items);
        Assert.Equal(idOlderApproved, approvedOnly.Items[0].Id);

        // Invalid pagination & date ranges return 400
        Assert.Equal(HttpStatusCode.BadRequest, (await acmeClient.GetAsync("/api/expenses?page=0")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await acmeClient.GetAsync("/api/expenses?pageSize=101")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await acmeClient.GetAsync("/api/expenses?fromDate=2026-11-21&toDate=2026-11-20")).StatusCode);
    }

    [Fact]
    public async Task CreateExpense_DuplicateDetection_AppliesWindowUserTenantAmountAnd060Threshold()
    {
        using var factory = new TeamExpenseApiFactory();
        await factory.InitializeAsync();

        using var acmeEmployee = factory.CreateAuthenticatedClient(TeamExpenseApiFactory.AcmeEmployeeKey);
        using var acmeApprover = factory.CreateAuthenticatedClient(TeamExpenseApiFactory.AcmeApproverKey);
        using var globexEmployee = factory.CreateAuthenticatedClient(TeamExpenseApiFactory.GlobexEmployeeKey);

        // Baseline expense
        var baseline = await PostExpenseAsync(
            acmeEmployee,
            125.50m,
            "2026-12-10",
            "Client lunch meeting downtown",
            "Meals");
        Assert.Empty(baseline.DuplicateWarnings);

        // +3 days boundary, punctuation/case/whitespace normalized -> similarity 1.0 -> warns, still returns 201 Created
        var plusThreeDays = await PostExpenseAsync(
            acmeEmployee,
            125.50m,
            "2026-12-13",
            "CLIENT,   lunch!! meeting   downtown.",
            "Meals");
        Assert.Single(plusThreeDays.DuplicateWarnings);
        Assert.Equal(baseline.Expense.Id, plusThreeDays.DuplicateWarnings[0].ExistingExpenseId);
        Assert.Equal(1.0, plusThreeDays.DuplicateWarnings[0].SimilarityScore);

        // -3 days boundary, 3/4 = 0.75 (>= 0.60) -> warns
        var minusThreeDays = await PostExpenseAsync(
            acmeEmployee,
            125.50m,
            "2026-12-07",
            "Client lunch meeting",
            "Meals");
        Assert.Contains(minusThreeDays.DuplicateWarnings, w => w.ExistingExpenseId == baseline.Expense.Id);

        // +4 days outside ±3-day window from 2026-12-13? Wait: 2026-12-17 is +4 days from 2026-12-13 and +7 from 2026-12-10 -> NO warning
        var outsideWindow = await PostExpenseAsync(
            acmeEmployee,
            125.50m,
            "2026-12-17",
            "Client lunch meeting downtown",
            "Meals");
        Assert.Empty(outsideWindow.DuplicateWarnings);

        // Different amount -> NO warning
        var differentAmount = await PostExpenseAsync(
            acmeEmployee,
            125.51m,
            "2026-12-10",
            "Client lunch meeting downtown",
            "Meals");
        Assert.Empty(differentAmount.DuplicateWarnings);

        // Similarity 0.50 (< 0.60) on isolated amount/date: {hotel, stay} vs {hotel, stay, austin, downtown} => 2/4 = 0.50 -> NO warning
        var hotelBaseline = await PostExpenseAsync(
            acmeEmployee,
            210.00m,
            "2026-12-20",
            "Hotel stay Austin downtown",
            "Travel");
        Assert.Empty(hotelBaseline.DuplicateWarnings);

        var lowSimilarity = await PostExpenseAsync(
            acmeEmployee,
            210.00m,
            "2026-12-20",
            "Hotel stay",
            "Travel");
        Assert.Empty(lowSimilarity.DuplicateWarnings);

        // Different user in SAME company -> NO warning
        var otherUserSameCompany = await PostExpenseAsync(
            acmeApprover,
            125.50m,
            "2026-12-10",
            "Client lunch meeting downtown",
            "Meals");
        Assert.Empty(otherUserSameCompany.DuplicateWarnings);

        // Different company -> NO warning
        var otherCompany = await PostExpenseAsync(
            globexEmployee,
            125.50m,
            "2026-12-10",
            "Client lunch meeting downtown",
            "Meals");
        Assert.Empty(otherCompany.DuplicateWarnings);

        // -4 days outside window from 2026-12-10 (also >3 days from 2026-12-07? 2026-12-03 is -4 days from 2026-12-07) -> NO warning
        var minusFourDays = await PostExpenseAsync(
            acmeEmployee,
            125.50m,
            "2026-12-03",
            "Client lunch meeting downtown",
            "Meals");
        Assert.Empty(minusFourDays.DuplicateWarnings);

        // Exact 0.60 boundary (3/5 = 0.60 -> warns) vs 0.5714 (4/7 -> does NOT warn)
        var thresholdBase = await PostExpenseAsync(
            acmeEmployee,
            310.00m,
            "2026-09-10",
            "Lunch team meeting",
            "Meals");
        Assert.Empty(thresholdBase.DuplicateWarnings);

        var exact060 = await PostExpenseAsync(
            acmeEmployee,
            310.00m,
            "2026-09-10",
            "Lunch team meeting downtown austin",
            "Meals");
        Assert.Single(exact060.DuplicateWarnings);
        Assert.Equal(0.60, exact060.DuplicateWarnings[0].SimilarityScore, precision: 4);

        var below060Base = await PostExpenseAsync(
            acmeEmployee,
            320.00m,
            "2026-09-10",
            "Quarterly partner review dinner",
            "Meals");
        Assert.Empty(below060Base.DuplicateWarnings);

        // {quarterly, partner, review, dinner} (4) vs {quarterly, partner, review, dinner, austin, downtown, hotel} (7) => 4/7 = 0.5714 (< 0.60)
        var justBelow060 = await PostExpenseAsync(
            acmeEmployee,
            320.00m,
            "2026-09-10",
            "Quarterly partner review dinner austin downtown hotel",
            "Meals");
        Assert.Empty(justBelow060.DuplicateWarnings);
    }

    [Fact]
    public async Task ListExpenses_UndefinedStatusEnumInteger_Returns400ProblemDetails()
    {
        using var client = _factory.CreateAuthenticatedClient(TeamExpenseApiFactory.AcmeEmployeeKey);
        var response = await client.GetAsync("/api/expenses?status=99");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
    }

    [Fact]
    public async Task Expenses_PreserveFinancialPrecision_AtMinMaxAndBinaryFloatTrapValues()
    {
        using var employee = _factory.CreateAuthenticatedClient(TeamExpenseApiFactory.AcmeEmployeeKey);
        using var approver = _factory.CreateAuthenticatedClient(TeamExpenseApiFactory.AcmeApproverKey);

        var min = await PostExpenseAsync(employee, 0.01m, "2026-08-01", "Minimum cent", "Supplies");
        var max = await PostExpenseAsync(employee, 1_000_000.00m, "2026-08-01", "Maximum amount", "Software");
        var p1 = await PostExpenseAsync(employee, 0.10m, "2026-08-02", "Float trap one", "Meals");
        var p2 = await PostExpenseAsync(employee, 0.20m, "2026-08-02", "Float trap two", "Meals");

        Assert.Equal(1L, min.Expense.AmountMinorUnits);
        Assert.Equal(100_000_000L, max.Expense.AmountMinorUnits);
        Assert.Equal(10L, p1.Expense.AmountMinorUnits);
        Assert.Equal(20L, p2.Expense.AmountMinorUnits);

        Assert.Equal(HttpStatusCode.OK, (await approver.PostAsync($"/api/expenses/{p1.Expense.Id}/approve", null)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await approver.PostAsync($"/api/expenses/{p2.Expense.Id}/approve", null)).StatusCode);

        var total = await employee.GetFromJsonAsync<MonthlyTotalResponse>(
            "/api/expenses/monthly-total?year=2026&month=8", JsonOptions);
        Assert.Equal(30L, total!.TotalMinorUnits);
        Assert.Equal(0.30m, total.TotalAmount);
    }

    [Fact]
    public async Task ExpensesEndpoints_WithoutApiKey_Return401ProblemDetails()
    {
        using var unauth = _factory.CreateClient();
        var randomId = Guid.NewGuid();

        Assert.Equal(HttpStatusCode.Unauthorized, (await unauth.PostAsJsonAsync("/api/expenses", new
        {
            amount = 10.00m,
            currency = "USD",
            expenseDate = "2026-12-01",
            description = "Test",
            category = "Meals"
        })).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await unauth.GetAsync("/api/expenses")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await unauth.GetAsync($"/api/expenses/{randomId}")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await unauth.GetAsync("/api/expenses/monthly-total")).StatusCode);
    }

    [Fact]
    public async Task ListExpenses_UsesCompositeIndexes_AndStaysFastWith100kRows()
    {
        using var factory = new TeamExpenseApiFactory();
        await factory.InitializeAsync();

        // Bulk insert 100,000 rows directly into the real SQLite database (50k Acme, 50k Globex).
        await using (var connection = new SqliteConnection(factory.ConnectionString))
        {
            await connection.OpenAsync();
            await using var transaction = await connection.BeginTransactionAsync();
            await using var cmd = connection.CreateCommand();
            cmd.Transaction = (SqliteTransaction)transaction;
            cmd.CommandText = """
                INSERT INTO Expenses
                (Id, CompanyId, SubmittedByUserId, AmountMinorUnits, Currency, ExpenseDate, Description, Category, Status, CreatedAtUtc, UpdatedAtUtc, ConcurrencyToken)
                VALUES
                ($id, $companyId, $userId, $amount, 'USD', $date, $desc, 'Travel', $status, $now, $now, $token);
                """;

            var pId = cmd.Parameters.Add("$id", SqliteType.Text);
            var pCompany = cmd.Parameters.Add("$companyId", SqliteType.Text);
            var pUser = cmd.Parameters.Add("$userId", SqliteType.Text);
            var pAmount = cmd.Parameters.Add("$amount", SqliteType.Integer);
            var pDate = cmd.Parameters.Add("$date", SqliteType.Text);
            var pDesc = cmd.Parameters.Add("$desc", SqliteType.Text);
            var pStatus = cmd.Parameters.Add("$status", SqliteType.Text);
            var pNow = cmd.Parameters.Add("$now", SqliteType.Text);
            var pToken = cmd.Parameters.Add("$token", SqliteType.Text);

            var baseDate = new DateOnly(2026, 1, 1);
            var nowStr = DateTime.UtcNow.ToString("O");
            var acmeCompany = DemoSeedIds.AcmeCompanyId.ToString().ToUpperInvariant();
            var acmeUser = DemoSeedIds.AcmeEmployeeId.ToString().ToUpperInvariant();
            var globexCompany = DemoSeedIds.GlobexCompanyId.ToString().ToUpperInvariant();
            var globexUser = DemoSeedIds.GlobexEmployeeId.ToString().ToUpperInvariant();

            for (var i = 0; i < 100_000; i++)
            {
                var isAcme = (i & 1) == 0;
                pId.Value = Guid.NewGuid().ToString().ToUpperInvariant();
                pCompany.Value = isAcme ? acmeCompany : globexCompany;
                pUser.Value = isAcme ? acmeUser : globexUser;
                pAmount.Value = 1000 + (i % 500);
                pDate.Value = baseDate.AddDays(i % 360).ToString("yyyy-MM-dd");
                pDesc.Value = $"Bulk expense {i}";
                pStatus.Value = ((i / 2) % 4) switch
                {
                    0 => "Pending",
                    1 => "Approved",
                    2 => "Rejected",
                    _ => "Paid"
                };
                pNow.Value = nowStr;
                pToken.Value = Guid.NewGuid().ToString().ToUpperInvariant();
                await cmd.ExecuteNonQueryAsync();
            }

            await transaction.CommitAsync();

            // Verify SQLite uses our composite index for filtered + sorted listing queries.
            await using var planCmd = connection.CreateCommand();
            planCmd.CommandText = """
                EXPLAIN QUERY PLAN
                SELECT Id, ExpenseDate FROM Expenses
                WHERE CompanyId = $c AND Status = 'Pending' AND ExpenseDate >= '2026-06-01' AND ExpenseDate <= '2026-06-30'
                ORDER BY ExpenseDate DESC, Id DESC
                LIMIT 20 OFFSET 0;
                """;
            planCmd.Parameters.AddWithValue("$c", acmeCompany);
            var planDetails = new List<string>();
            await using var reader = await planCmd.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                planDetails.Add(reader.GetString(3));
            }

            Assert.Contains(planDetails, line =>
                line.Contains("IX_Expenses_CompanyId_Status_ExpenseDate_Id", StringComparison.OrdinalIgnoreCase));
        }

        using var acmeClient = factory.CreateAuthenticatedClient(TeamExpenseApiFactory.AcmeEmployeeKey);

        var sw = Stopwatch.StartNew();
        var result = await acmeClient.GetFromJsonAsync<PagedResponse<ExpenseResponse>>(
            "/api/expenses?fromDate=2026-06-01&toDate=2026-06-30&status=Pending&page=1&pageSize=20",
            JsonOptions);
        sw.Stop();

        Assert.NotNull(result);
        Assert.Equal(20, result.Items.Count);
        Assert.True(result.TotalCount > 0);
        Assert.All(result.Items, item =>
        {
            Assert.Equal(DemoSeedIds.AcmeCompanyId, item.CompanyId);
            Assert.Equal(ExpenseStatus.Pending, item.Status);
            Assert.InRange(item.ExpenseDate, new DateOnly(2026, 6, 1), new DateOnly(2026, 6, 30));
        });
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(2), $"Expected fast 100k query, took {sw.Elapsed}");
    }

    private static async Task<CreateExpenseResponse> PostExpenseAsync(
        HttpClient client,
        decimal amount,
        string expenseDate,
        string description,
        string category)
    {
        var response = await client.PostAsJsonAsync("/api/expenses", new
        {
            amount,
            currency = "USD",
            expenseDate,
            description,
            category
        });

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<CreateExpenseResponse>(JsonOptions);
        Assert.NotNull(body);
        return body;
    }
}

