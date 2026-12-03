using System.Data.Common;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using TeamExpense.Api.Background;
using TeamExpense.Api.Data;
using TeamExpense.Api.Domain;
using TeamExpense.Api.Dtos;
using TeamExpense.Api.Services;
using TeamExpense.Tests.Infrastructure;

namespace TeamExpense.Tests.IntegrationTests;

public sealed class ApprovalAndOutboxTests
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };

    [Fact]
    public async Task ApproveAndReject_RequireAuthenticationAndApproverPermission_AndCreateNoOutboxOnFailure()
    {
        await using var factory = TeamExpenseApiFactory.Create(disableOutboxWorker: true);
        await factory.InitializeAsync();

        var expenseId = await CreateExpenseAsync(factory, TeamExpenseApiFactory.AcmeEmployeeKey, 45.00m);

        using var unauthClient = factory.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await unauthClient.PostAsync($"/api/expenses/{expenseId}/approve", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await unauthClient.PostAsync($"/api/expenses/{expenseId}/reject", null)).StatusCode);

        // Employee lacks Approver policy -> 403 Forbidden
        using var employeeClient = factory.CreateAuthenticatedClient(TeamExpenseApiFactory.AcmeEmployeeKey);
        var approveForbidden = await employeeClient.PostAsync($"/api/expenses/{expenseId}/approve", null);
        Assert.Equal(HttpStatusCode.Forbidden, approveForbidden.StatusCode);

        var rejectForbidden = await employeeClient.PostAsJsonAsync($"/api/expenses/{expenseId}/reject", new { reason = "Nope" });
        Assert.Equal(HttpStatusCode.Forbidden, rejectForbidden.StatusCode);

        await using var sysDb = factory.CreateSystemDbContext();
        var expense = await sysDb.Expenses.IgnoreQueryFilters().SingleAsync(e => e.Id == expenseId);
        Assert.Equal(ExpenseStatus.Pending, expense.Status);
        Assert.Equal(0, await sysDb.OutboxMessages.IgnoreQueryFilters().CountAsync(m => m.ExpenseId == expenseId));
    }

    [Fact]
    public async Task ApproveAndReject_PreventSelfApprovalAndSelfRejection_With403AndNoOutbox()
    {
        await using var factory = TeamExpenseApiFactory.Create(disableOutboxWorker: true);
        await factory.InitializeAsync();

        // Approver submits their own expense
        var ownExpenseId = await CreateExpenseAsync(factory, TeamExpenseApiFactory.AcmeApproverKey, 80.00m);

        using var approverClient = factory.CreateAuthenticatedClient(TeamExpenseApiFactory.AcmeApproverKey);

        var selfApprove = await approverClient.PostAsync($"/api/expenses/{ownExpenseId}/approve", null);
        Assert.Equal(HttpStatusCode.Forbidden, selfApprove.StatusCode);
        var problem = await selfApprove.Content.ReadFromJsonAsync<ProblemDetails>(JsonOptions);
        Assert.Equal(403, problem?.Status);

        var selfReject = await approverClient.PostAsJsonAsync($"/api/expenses/{ownExpenseId}/reject", new { reason = "Self reject" });
        Assert.Equal(HttpStatusCode.Forbidden, selfReject.StatusCode);

        await using var sysDb = factory.CreateSystemDbContext();
        var expense = await sysDb.Expenses.IgnoreQueryFilters().SingleAsync(e => e.Id == ownExpenseId);
        Assert.Equal(ExpenseStatus.Pending, expense.Status);
        Assert.Equal(0, await sysDb.OutboxMessages.IgnoreQueryFilters().CountAsync(m => m.ExpenseId == ownExpenseId));
    }

    [Fact]
    public async Task ApproveAndReject_Return404ForForeignTenantExpense()
    {
        await using var factory = TeamExpenseApiFactory.Create(disableOutboxWorker: true);
        await factory.InitializeAsync();

        var acmeExpenseId = await CreateExpenseAsync(factory, TeamExpenseApiFactory.AcmeEmployeeKey, 65.00m);

        using var globexApprover = factory.CreateAuthenticatedClient(TeamExpenseApiFactory.GlobexApproverKey);
        var foreignApprove = await globexApprover.PostAsync($"/api/expenses/{acmeExpenseId}/approve", null);
        Assert.Equal(HttpStatusCode.NotFound, foreignApprove.StatusCode);

        var foreignReject = await globexApprover.PostAsync($"/api/expenses/{acmeExpenseId}/reject", null);
        Assert.Equal(HttpStatusCode.NotFound, foreignReject.StatusCode);

        await using var sysDb = factory.CreateSystemDbContext();
        var expense = await sysDb.Expenses.IgnoreQueryFilters().SingleAsync(e => e.Id == acmeExpenseId);
        Assert.Equal(ExpenseStatus.Pending, expense.Status);
        Assert.Equal(0, await sysDb.OutboxMessages.IgnoreQueryFilters().CountAsync(m => m.ExpenseId == acmeExpenseId));
    }

    [Fact]
    public async Task ApproveExpense_UpdatesStateRecordsTimestampAndCreatesOutboxAtomically_AndRejectsRepeatedTransitions()
    {
        await using var factory = TeamExpenseApiFactory.Create(disableOutboxWorker: true);
        await factory.InitializeAsync();

        var expenseId = await CreateExpenseAsync(factory, TeamExpenseApiFactory.AcmeEmployeeKey, 120.25m);
        using var approverClient = factory.CreateAuthenticatedClient(TeamExpenseApiFactory.AcmeApproverKey);

        var before = DateTime.UtcNow.AddSeconds(-1);
        var approveResponse = await approverClient.PostAsync($"/api/expenses/{expenseId}/approve", null);
        var after = DateTime.UtcNow.AddSeconds(1);

        Assert.Equal(HttpStatusCode.OK, approveResponse.StatusCode);
        var approved = await approveResponse.Content.ReadFromJsonAsync<ExpenseResponse>(JsonOptions);
        Assert.NotNull(approved);
        Assert.Equal(ExpenseStatus.Approved, approved.Status);
        Assert.Equal(DemoSeedIds.AcmeApproverId, approved.ReviewedByUserId);
        Assert.NotNull(approved.ReviewedAtUtc);
        Assert.InRange(approved.ReviewedAtUtc.Value, before, after);

        // Verify transactional outbox message created
        await using (var sysDb = factory.CreateSystemDbContext())
        {
            var outboxMessages = await sysDb.OutboxMessages
                .IgnoreQueryFilters()
                .Where(m => m.ExpenseId == expenseId)
                .ToListAsync();

            var message = Assert.Single(outboxMessages);
            Assert.Equal(OutboxEventTypes.ExpenseApproved, message.EventType);
            Assert.Equal(DemoSeedIds.AcmeCompanyId, message.CompanyId);
            Assert.Null(message.ProcessedAtUtc);

            var payload = JsonSerializer.Deserialize<ExpenseApprovedEvent>(message.PayloadJson);
            Assert.NotNull(payload);
            Assert.Equal(expenseId, payload.ExpenseId);
            Assert.Equal(12025L, payload.AmountMinorUnits);
            Assert.Equal(DemoSeedIds.AcmeApproverId, payload.ReviewedByUserId);
        }

        // Approved is terminal for approve/reject transitions -> 409 Conflict, no duplicate outbox message
        var repeatedApprove = await approverClient.PostAsync($"/api/expenses/{expenseId}/approve", null);
        Assert.Equal(HttpStatusCode.Conflict, repeatedApprove.StatusCode);

        var rejectAfterApprove = await approverClient.PostAsJsonAsync(
            $"/api/expenses/{expenseId}/reject",
            new { reason = "Too late" });
        Assert.Equal(HttpStatusCode.Conflict, rejectAfterApprove.StatusCode);

        await using (var sysDb = factory.CreateSystemDbContext())
        {
            Assert.Equal(1, await sysDb.OutboxMessages.IgnoreQueryFilters().CountAsync(m => m.ExpenseId == expenseId));
        }
    }

    [Fact]
    public async Task RejectExpense_UpdatesStateRecordsReason_IsTerminal_AndCreatesNoOutboxMessage()
    {
        await using var factory = TeamExpenseApiFactory.Create(disableOutboxWorker: true);
        await factory.InitializeAsync();

        var expenseId = await CreateExpenseAsync(factory, TeamExpenseApiFactory.AcmeEmployeeKey, 55.00m);
        using var approverClient = factory.CreateAuthenticatedClient(TeamExpenseApiFactory.AcmeApproverKey);

        var rejectResponse = await approverClient.PostAsJsonAsync(
            $"/api/expenses/{expenseId}/reject",
            new { reason = "Missing itemized receipt" });

        Assert.Equal(HttpStatusCode.OK, rejectResponse.StatusCode);
        var rejected = await rejectResponse.Content.ReadFromJsonAsync<ExpenseResponse>(JsonOptions);
        Assert.NotNull(rejected);
        Assert.Equal(ExpenseStatus.Rejected, rejected.Status);
        Assert.Equal("Missing itemized receipt", rejected.RejectionReason);
        Assert.Equal(DemoSeedIds.AcmeApproverId, rejected.ReviewedByUserId);
        Assert.NotNull(rejected.ReviewedAtUtc);

        // Rejected is terminal -> repeated approve or reject returns 409
        Assert.Equal(HttpStatusCode.Conflict, (await approverClient.PostAsync($"/api/expenses/{expenseId}/approve", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await approverClient.PostAsync($"/api/expenses/{expenseId}/reject", null)).StatusCode);

        await using var sysDb = factory.CreateSystemDbContext();
        Assert.Equal(0, await sysDb.OutboxMessages.IgnoreQueryFilters().CountAsync(m => m.ExpenseId == expenseId));
    }

    [Fact]
    public async Task ConcurrentApprovals_AllowOnlyOneSuccess_Return409ForLoser_AndPersistOnlyOneOutbox()
    {
        await using var factory = TeamExpenseApiFactory.Create(disableOutboxWorker: true);
        await factory.InitializeAsync();

        var expenseId = await CreateExpenseAsync(factory, TeamExpenseApiFactory.AcmeEmployeeKey, 99.00m);

        using var approverClient1 = factory.CreateAuthenticatedClient(TeamExpenseApiFactory.AcmeApproverKey);
        using var approverClient2 = factory.CreateAuthenticatedClient(TeamExpenseApiFactory.AcmeApproverKey);

        var responses = await Task.WhenAll(
            approverClient1.PostAsync($"/api/expenses/{expenseId}/approve", null),
            approverClient2.PostAsync($"/api/expenses/{expenseId}/approve", null));

        Assert.Single(responses, r => r.StatusCode == HttpStatusCode.OK);
        Assert.Single(responses, r => r.StatusCode == HttpStatusCode.Conflict);

        await using var sysDb = factory.CreateSystemDbContext();
        var outboxCount = await sysDb.OutboxMessages.IgnoreQueryFilters().CountAsync(m => m.ExpenseId == expenseId);
        Assert.Equal(1, outboxCount);
    }

    [Fact]
    public async Task StatusConcurrencyToken_CatchesDbUpdateConcurrencyException_Returns409_AndWritesNoOutbox()
    {
        var raceInterceptor = new SimulateConcurrentStatusChangeInterceptor();

        await using var factory = TeamExpenseApiFactory.Create(
            disableOutboxWorker: true,
            configureTestServices: services =>
            {
                services.RemoveAll<DbContextOptions<AppDbContext>>();
                services.AddDbContext<AppDbContext>((sp, options) =>
                {
                    options.UseSqlite($"Data Source={raceInterceptor.DatabasePath}");
                    options.AddInterceptors(
                        sp.GetRequiredService<SqlitePragmaInterceptor>(),
                        raceInterceptor);
                }, optionsLifetime: ServiceLifetime.Singleton);
            });

        raceInterceptor.DatabasePath = factory.DatabasePath;
        await factory.InitializeAsync();

        var expenseId = await CreateExpenseAsync(factory, TeamExpenseApiFactory.AcmeEmployeeKey, 75.00m);
        raceInterceptor.ArmForExpense(expenseId);

        using var approverClient = factory.CreateAuthenticatedClient(TeamExpenseApiFactory.AcmeApproverKey);
        var response = await approverClient.PostAsync($"/api/expenses/{expenseId}/approve", null);

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<ProblemDetails>(JsonOptions);
        Assert.Equal(409, problem?.Status);
        Assert.Contains("concurrently", problem?.Detail, StringComparison.OrdinalIgnoreCase);

        await using var sysDb = factory.CreateSystemDbContext();
        Assert.Equal(0, await sysDb.OutboxMessages.IgnoreQueryFilters().CountAsync(m => m.ExpenseId == expenseId));
    }

    [Fact]
    public async Task Approve_EmployeeWithForgedRoleAndCompanyHeaders_StillReturns403()
    {
        await using var factory = TeamExpenseApiFactory.Create(disableOutboxWorker: true);
        await factory.InitializeAsync();

        var expenseId = await CreateExpenseAsync(factory, TeamExpenseApiFactory.AcmeEmployeeKey, 35.00m);

        using var spoofedClient = factory.CreateAuthenticatedClient(TeamExpenseApiFactory.AcmeEmployeeKey);
        spoofedClient.DefaultRequestHeaders.Add("X-Role", "Approver");
        spoofedClient.DefaultRequestHeaders.Add("X-Permissions", "Approver");
        spoofedClient.DefaultRequestHeaders.Add("X-Company-Id", DemoSeedIds.GlobexCompanyId.ToString());

        var response = await spoofedClient.PostAsync($"/api/expenses/{expenseId}/approve", null);
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task ConcurrentApproveAndReject_AllowOnlyOneTransition_WithConsistentOutbox()
    {
        await using var factory = TeamExpenseApiFactory.Create(disableOutboxWorker: true);
        await factory.InitializeAsync();

        var expenseId = await CreateExpenseAsync(factory, TeamExpenseApiFactory.AcmeEmployeeKey, 88.00m);

        using var client1 = factory.CreateAuthenticatedClient(TeamExpenseApiFactory.AcmeApproverKey);
        using var client2 = factory.CreateAuthenticatedClient(TeamExpenseApiFactory.AcmeApproverKey);

        var approveTask = client1.PostAsync($"/api/expenses/{expenseId}/approve", null);
        var rejectTask = client2.PostAsJsonAsync($"/api/expenses/{expenseId}/reject", new { reason = "Race reject" });
        await Task.WhenAll(approveTask, rejectTask);

        var approveResp = await approveTask;
        var rejectResp = await rejectTask;

        Assert.True(
            (approveResp.StatusCode == HttpStatusCode.OK && rejectResp.StatusCode == HttpStatusCode.Conflict) ||
            (approveResp.StatusCode == HttpStatusCode.Conflict && rejectResp.StatusCode == HttpStatusCode.OK),
            $"Expected one 200 and one 409, got Approve={approveResp.StatusCode}, Reject={rejectResp.StatusCode}");

        await using var sysDb = factory.CreateSystemDbContext();
        var expense = await sysDb.Expenses.IgnoreQueryFilters().SingleAsync(e => e.Id == expenseId);
        var outboxCount = await sysDb.OutboxMessages.IgnoreQueryFilters().CountAsync(m => m.ExpenseId == expenseId);

        if (approveResp.StatusCode == HttpStatusCode.OK)
        {
            Assert.Equal(ExpenseStatus.Approved, expense.Status);
            Assert.Equal(1, outboxCount);
        }
        else
        {
            Assert.Equal(ExpenseStatus.Rejected, expense.Status);
            Assert.Equal(0, outboxCount);
        }
    }

    [Fact]
    public async Task Approve_WhenOutboxInsertFails_RollsBackExpenseStatusToPending()
    {
        var failOutboxInterceptor = new FailOutboxInsertInterceptor();

        await using var factory = TeamExpenseApiFactory.Create(
            disableOutboxWorker: true,
            configureTestServices: services =>
            {
                services.RemoveAll<DbContextOptions<AppDbContext>>();
                services.AddDbContext<AppDbContext>((sp, options) =>
                {
                    options.UseSqlite($"Data Source={failOutboxInterceptor.DatabasePath}");
                    options.AddInterceptors(
                        sp.GetRequiredService<SqlitePragmaInterceptor>(),
                        failOutboxInterceptor);
                }, optionsLifetime: ServiceLifetime.Singleton);
            });

        failOutboxInterceptor.DatabasePath = factory.DatabasePath;
        await factory.InitializeAsync();

        var expenseId = await CreateExpenseAsync(factory, TeamExpenseApiFactory.AcmeEmployeeKey, 60.00m);
        failOutboxInterceptor.Arm();

        using var approver = factory.CreateAuthenticatedClient(TeamExpenseApiFactory.AcmeApproverKey);
        var response = await approver.PostAsync($"/api/expenses/{expenseId}/approve", null);
        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);

        await using var sysDb = factory.CreateSystemDbContext();
        var expense = await sysDb.Expenses.IgnoreQueryFilters().AsNoTracking().SingleAsync(e => e.Id == expenseId);
        Assert.Equal(ExpenseStatus.Pending, expense.Status);
        Assert.Null(expense.ReviewedByUserId);
        Assert.Equal(0, await sysDb.OutboxMessages.IgnoreQueryFilters().CountAsync(m => m.ExpenseId == expenseId));
    }

    [Fact]
    public async Task OutboxWorker_RecoversPendingMessagesAfterApplicationRestart_AndLogsUniqueMessageId()
    {
        var sharedTempDir = Path.Combine(Path.GetTempPath(), "teamexpense-outbox-recovery", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(sharedTempDir);
        var sharedDbPath = Path.Combine(sharedTempDir, "recovery.db");

        try
        {
            Guid expenseId;
            Guid outboxMessageId;

            // Phase 1: App 1 commits approval + outbox row while worker is inactive (simulating crash before worker runs).
            await using (var app1 = TeamExpenseApiFactory.Create(sharedDbPath, disableOutboxWorker: true))
            {
                await app1.InitializeAsync();
                expenseId = await CreateExpenseAsync(app1, TeamExpenseApiFactory.AcmeEmployeeKey, 150.00m);

                using var approverClient = app1.CreateAuthenticatedClient(TeamExpenseApiFactory.AcmeApproverKey);
                var approve = await approverClient.PostAsync($"/api/expenses/{expenseId}/approve", null);
                Assert.Equal(HttpStatusCode.OK, approve.StatusCode);

                await using var sysDb = app1.CreateSystemDbContext();
                var outbox = await sysDb.OutboxMessages.IgnoreQueryFilters().SingleAsync(m => m.ExpenseId == expenseId);
                Assert.Null(outbox.ProcessedAtUtc);
                outboxMessageId = outbox.Id;
            }

            // Phase 2: App 2 starts against the SAME persistent SQLite database with the BackgroundService enabled.
            await using (var app2 = TeamExpenseApiFactory.Create(sharedDbPath, disableOutboxWorker: false))
            {
                await app2.InitializeAsync();
                using var _ = app2.CreateClient(); // Start host + BackgroundService

                OutboxMessage? processed = null;
                var deadline = DateTime.UtcNow.AddSeconds(5);
                while (DateTime.UtcNow < deadline)
                {
                    await using var sysDb = app2.CreateSystemDbContext();
                    processed = await sysDb.OutboxMessages
                        .IgnoreQueryFilters()
                        .AsNoTracking()
                        .SingleAsync(m => m.Id == outboxMessageId);

                    if (processed.ProcessedAtUtc.HasValue)
                    {
                        break;
                    }

                    await Task.Delay(50);
                }

                Assert.NotNull(processed);
                Assert.NotNull(processed!.ProcessedAtUtc);
                Assert.Equal(1, processed.Attempts);
                Assert.Null(processed.LastError);

                Assert.Contains(app2.CapturedLogs, log =>
                    log.Contains(outboxMessageId.ToString(), StringComparison.OrdinalIgnoreCase) &&
                    log.Contains("Notification sent", StringComparison.OrdinalIgnoreCase));
            }
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            if (Directory.Exists(sharedTempDir))
            {
                Directory.Delete(sharedTempDir, recursive: true);
            }
        }
    }

    [Fact]
    public async Task OutboxProcessor_RecordsFailureWithBoundedBackoff_AndRecoversUsingNewProcessorScope()
    {
        var sender = new FlakyApprovalNotificationSender { ShouldFail = true };

        await using var factory = TeamExpenseApiFactory.Create(
            disableOutboxWorker: true,
            configureTestServices: services =>
            {
                services.RemoveAll<IApprovalNotificationSender>();
                services.AddSingleton<IApprovalNotificationSender>(sender);
            });

        await factory.InitializeAsync();
        var expenseId = await CreateExpenseAsync(factory, TeamExpenseApiFactory.AcmeEmployeeKey, 42.00m);

        using var approverClient = factory.CreateAuthenticatedClient(TeamExpenseApiFactory.AcmeApproverKey);
        Assert.Equal(HttpStatusCode.OK, (await approverClient.PostAsync($"/api/expenses/{expenseId}/approve", null)).StatusCode);

        // First scope attempt fails -> records error, increments Attempts, schedules NextAttemptAtUtc, leaves ProcessedAtUtc null.
        using (var scope1 = factory.Services.CreateScope())
        {
            var processor = scope1.ServiceProvider.GetRequiredService<IOutboxProcessor>();
            var count = await processor.ProcessPendingBatchAsync(CancellationToken.None);
            Assert.Equal(0, count);
        }

        Guid messageId;
        await using (var sysDb = factory.CreateSystemDbContext())
        {
            var msg = await sysDb.OutboxMessages.IgnoreQueryFilters().SingleAsync(m => m.ExpenseId == expenseId);
            messageId = msg.Id;
            Assert.Null(msg.ProcessedAtUtc);
            Assert.Equal(1, msg.Attempts);
            Assert.Contains("Simulated delivery failure", msg.LastError);
            Assert.NotNull(msg.NextAttemptAtUtc);
            Assert.True(msg.NextAttemptAtUtc > DateTime.UtcNow.AddSeconds(-1));
        }

        // Before backoff expires, a new processor scope must NOT immediately re-attempt it.
        sender.ShouldFail = false;
        using (var scope2 = factory.Services.CreateScope())
        {
            var processor = scope2.ServiceProvider.GetRequiredService<IOutboxProcessor>();
            var count = await processor.ProcessPendingBatchAsync(CancellationToken.None);
            Assert.Equal(0, count);
        }

        // Simulate backoff elapsed, then a new processor scope processes and marks it processed.
        await using (var sysDb = factory.CreateSystemDbContext())
        {
            var msg = await sysDb.OutboxMessages.IgnoreQueryFilters().SingleAsync(m => m.Id == messageId);
            msg.NextAttemptAtUtc = DateTime.UtcNow.AddSeconds(-1);
            await sysDb.SaveChangesAsync();
        }

        using (var scope3 = factory.Services.CreateScope())
        {
            var processor = scope3.ServiceProvider.GetRequiredService<IOutboxProcessor>();
            var count = await processor.ProcessPendingBatchAsync(CancellationToken.None);
            Assert.Equal(1, count);
        }

        await using (var sysDb = factory.CreateSystemDbContext())
        {
            var msg = await sysDb.OutboxMessages.IgnoreQueryFilters().SingleAsync(m => m.Id == messageId);
            Assert.NotNull(msg.ProcessedAtUtc);
            Assert.Equal(2, msg.Attempts);
            Assert.Null(msg.LastError);
            Assert.Null(msg.NextAttemptAtUtc);
        }

        // Verify bounded exponential backoff formula directly.
        Assert.Equal(2, OutboxProcessor.ComputeBoundedBackoffSeconds(1, baseDelaySeconds: 2, maxDelaySeconds: 60));
        Assert.Equal(4, OutboxProcessor.ComputeBoundedBackoffSeconds(2, baseDelaySeconds: 2, maxDelaySeconds: 60));
        Assert.Equal(60, OutboxProcessor.ComputeBoundedBackoffSeconds(10, baseDelaySeconds: 2, maxDelaySeconds: 60));
    }

    private static async Task<Guid> CreateExpenseAsync(TeamExpenseApiFactory factory, string apiKey, decimal amount)
    {
        using var client = factory.CreateAuthenticatedClient(apiKey);
        var response = await client.PostAsJsonAsync("/api/expenses", new
        {
            amount,
            currency = "USD",
            expenseDate = "2026-12-01",
            description = "Approval test expense",
            category = "Travel"
        });

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var created = await response.Content.ReadFromJsonAsync<CreateExpenseResponse>(JsonOptions);
        return created!.Expense.Id;
    }

    private sealed class FlakyApprovalNotificationSender : IApprovalNotificationSender
    {
        public bool ShouldFail { get; set; }

        public Task SendAsync(OutboxMessage message, CancellationToken cancellationToken)
        {
            if (ShouldFail)
            {
                throw new InvalidOperationException("Simulated delivery failure.");
            }

            return Task.CompletedTask;
        }
    }

    /// <summary>
    /// Simulates a competing writer updating Expense.Status in SQLite right after EF Core reads the Pending row
    /// (before SaveChangesAsync starts a write transaction), forcing EF Core's Status concurrency token check
    /// to throw DbUpdateConcurrencyException.
    /// </summary>
    private sealed class SimulateConcurrentStatusChangeInterceptor : DbCommandInterceptor
    {
        private Guid? _targetExpenseId;
        private int _armed;

        public string DatabasePath { get; set; } = string.Empty;

        public void ArmForExpense(Guid expenseId)
        {
            _targetExpenseId = expenseId;
            Interlocked.Exchange(ref _armed, 1);
        }

        public override async ValueTask<DbDataReader> ReaderExecutedAsync(
            DbCommand command,
            CommandExecutedEventData eventData,
            DbDataReader result,
            CancellationToken cancellationToken = default)
        {
            if (_armed == 1 &&
                _targetExpenseId.HasValue &&
                command.CommandText.Contains("FROM \"Expenses\"", StringComparison.Ordinal) &&
                command.CommandText.Contains("LIMIT 1", StringComparison.Ordinal) &&
                Interlocked.Exchange(ref _armed, 0) == 1)
            {
                await using var rawConn = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={DatabasePath}");
                await rawConn.OpenAsync(cancellationToken);
                await using var rawCmd = rawConn.CreateCommand();
                rawCmd.CommandText = "UPDATE Expenses SET Status = 'Approved' WHERE Id = $id;";
                rawCmd.Parameters.AddWithValue("$id", _targetExpenseId.Value.ToString().ToUpperInvariant());
                await rawCmd.ExecuteNonQueryAsync(cancellationToken);
            }

            return await base.ReaderExecutedAsync(command, eventData, result, cancellationToken);
        }
    }

    private sealed class FailOutboxInsertInterceptor : DbCommandInterceptor
    {
        private int _armed;

        public string DatabasePath { get; set; } = string.Empty;

        public void Arm() => Interlocked.Exchange(ref _armed, 1);

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            if (_armed == 1 &&
                command.CommandText.Contains("INSERT INTO \"OutboxMessages\"", StringComparison.Ordinal) &&
                Interlocked.Exchange(ref _armed, 0) == 1)
            {
                throw new InvalidOperationException("Simulated OutboxMessages persistence failure.");
            }

            return base.NonQueryExecutingAsync(command, eventData, result, cancellationToken);
        }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            if (_armed == 1 &&
                command.CommandText.Contains("INSERT INTO \"OutboxMessages\"", StringComparison.Ordinal) &&
                Interlocked.Exchange(ref _armed, 0) == 1)
            {
                throw new InvalidOperationException("Simulated OutboxMessages persistence failure.");
            }

            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }
}
