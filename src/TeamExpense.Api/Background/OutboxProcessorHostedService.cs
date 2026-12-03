using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using TeamExpense.Api.Data;
using TeamExpense.Api.Domain;
using TeamExpense.Api.Services;

namespace TeamExpense.Api.Background;

public sealed class OutboxOptions
{
    public const string SectionName = "Outbox";

    public int PollingIntervalMs { get; set; } = 500;
    public int BatchSize { get; set; } = 20;
    public int MaxAttempts { get; set; } = 5;
    public int BaseRetryDelaySeconds { get; set; } = 2;
    public int MaxRetryDelaySeconds { get; set; } = 60;
}

public interface IApprovalNotificationSender
{
    Task SendAsync(OutboxMessage message, CancellationToken cancellationToken);
}

public sealed class LoggingApprovalNotificationSender : IApprovalNotificationSender
{
    private readonly ILogger<LoggingApprovalNotificationSender> _logger;

    public LoggingApprovalNotificationSender(ILogger<LoggingApprovalNotificationSender> logger)
    {
        _logger = logger;
    }

    public Task SendAsync(OutboxMessage message, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (!string.Equals(message.EventType, OutboxEventTypes.ExpenseApproved, StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"Unsupported outbox event type '{message.EventType}'.");
        }

        var payload = JsonSerializer.Deserialize<ExpenseApprovedEvent>(message.PayloadJson)
            ?? throw new InvalidOperationException("Outbox ExpenseApproved payload deserialized to null.");

        _logger.LogInformation(
            "Notification sent [MessageId={OutboxMessageId}, EventType={EventType}]: Expense {ExpenseId} for Company {CompanyId} (Amount={AmountMinorUnits} {Currency}, SubmittedBy={SubmittedByUserId}, ApprovedBy={ReviewedByUserId}).",
            message.Id,
            message.EventType,
            payload.ExpenseId,
            payload.CompanyId,
            payload.AmountMinorUnits,
            payload.Currency,
            payload.SubmittedByUserId,
            payload.ReviewedByUserId);

        return Task.CompletedTask;
    }
}

public interface IOutboxProcessor
{
    Task<int> ProcessPendingBatchAsync(CancellationToken cancellationToken);
}

/// <summary>
/// Discovers active tenants from MasterDbContext and processes bounded batches of pending outbox messages
/// across each tenant database using ISystemTenantDbContextFactory (independent of HttpContext).
/// Guarantees at-least-once delivery and isolates per-tenant failures so one tenant never stalls others.
/// </summary>
public sealed class OutboxProcessor : IOutboxProcessor
{
    private readonly IDbContextFactory<MasterDbContext> _masterDbFactory;
    private readonly ISystemTenantDbContextFactory _systemTenantDbFactory;
    private readonly IApprovalNotificationSender _notificationSender;
    private readonly IOptionsMonitor<OutboxOptions> _options;
    private readonly ILogger<OutboxProcessor> _logger;

    public OutboxProcessor(
        IDbContextFactory<MasterDbContext> masterDbFactory,
        ISystemTenantDbContextFactory systemTenantDbFactory,
        IApprovalNotificationSender notificationSender,
        IOptionsMonitor<OutboxOptions> options,
        ILogger<OutboxProcessor> logger)
    {
        _masterDbFactory = masterDbFactory;
        _systemTenantDbFactory = systemTenantDbFactory;
        _notificationSender = notificationSender;
        _options = options;
        _logger = logger;
    }

    public async Task<int> ProcessPendingBatchAsync(CancellationToken cancellationToken)
    {
        var settings = _options.CurrentValue;
        var batchSize = Math.Clamp(settings.BatchSize, 1, 500);
        var maxAttempts = Math.Clamp(settings.MaxAttempts, 1, 20);
        var baseDelaySeconds = Math.Max(1, settings.BaseRetryDelaySeconds);
        var maxDelaySeconds = Math.Max(baseDelaySeconds, settings.MaxRetryDelaySeconds);

        await using var masterDb = await _masterDbFactory.CreateDbContextAsync(cancellationToken);

        var activeTenants = await masterDb.Companies
            .AsNoTracking()
            .Where(c => c.IsActive && c.ProvisioningStatus == TenantProvisioningStatus.Active)
            .OrderBy(c => c.CreatedAtUtc)
            .Select(c => new { c.Id, c.DatabaseName })
            .ToListAsync(cancellationToken);

        if (activeTenants.Count == 0)
        {
            return 0;
        }

        var totalProcessed = 0;

        foreach (var tenant in activeTenants)
        {
            cancellationToken.ThrowIfCancellationRequested();

            try
            {
                totalProcessed += await ProcessTenantOutboxAsync(
                    tenant.Id,
                    tenant.DatabaseName,
                    batchSize,
                    maxAttempts,
                    baseDelaySeconds,
                    maxDelaySeconds,
                    cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                // Isolate tenant failures so remaining active tenants continue processing uninterrupted.
                _logger.LogError(
                    ex,
                    "Failed processing outbox for tenant {CompanyId} (Database={DatabaseName}). Continuing with remaining tenants.",
                    tenant.Id,
                    tenant.DatabaseName);
            }
        }

        return totalProcessed;
    }

    private async Task<int> ProcessTenantOutboxAsync(
        Guid companyId,
        string databaseName,
        int batchSize,
        int maxAttempts,
        int baseDelaySeconds,
        int maxDelaySeconds,
        CancellationToken cancellationToken)
    {
        await using var db = _systemTenantDbFactory.CreateExistingDbContext(companyId, databaseName);
        var now = DateTime.UtcNow;

        var pendingMessages = await db.OutboxMessages
            .Where(m => m.CompanyId == companyId
                     && m.ProcessedAtUtc == null
                     && m.Attempts < maxAttempts
                     && (m.NextAttemptAtUtc == null || m.NextAttemptAtUtc <= now))
            .OrderBy(m => m.CreatedAtUtc)
            .Take(batchSize)
            .ToListAsync(cancellationToken);

        if (pendingMessages.Count == 0)
        {
            return 0;
        }

        var processedCount = 0;
        foreach (var message in pendingMessages)
        {
            cancellationToken.ThrowIfCancellationRequested();

            try
            {
                await _notificationSender.SendAsync(message, cancellationToken);

                message.Attempts++;
                message.ProcessedAtUtc = DateTime.UtcNow;
                message.NextAttemptAtUtc = null;
                message.LastError = null;
                processedCount++;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                message.Attempts++;
                message.LastError = ex.Message.Length > 1000
                    ? ex.Message[..1000]
                    : ex.Message;

                var delaySeconds = ComputeBoundedBackoffSeconds(message.Attempts, baseDelaySeconds, maxDelaySeconds);
                message.NextAttemptAtUtc = message.Attempts >= maxAttempts
                    ? null
                    : DateTime.UtcNow.AddSeconds(delaySeconds);

                _logger.LogError(
                    ex,
                    "Failed to process outbox message {OutboxMessageId} for company {CompanyId} (attempt {Attempt}/{MaxAttempts}, nextRetrySeconds={DelaySeconds}).",
                    message.Id,
                    companyId,
                    message.Attempts,
                    maxAttempts,
                    message.Attempts >= maxAttempts ? 0 : delaySeconds);
            }

            await db.SaveChangesAsync(cancellationToken);
        }

        return processedCount;
    }

    public static int ComputeBoundedBackoffSeconds(int attempt, int baseDelaySeconds, int maxDelaySeconds)
    {
        var exponent = Math.Clamp(attempt - 1, 0, 10);
        var scaled = baseDelaySeconds * (1L << exponent);
        return (int)Math.Min(maxDelaySeconds, scaled);
    }
}

/// <summary>
/// Single-instance background worker that resolves scoped IOutboxProcessor instances via IServiceScopeFactory
/// to drain persistent outbox messages across all active tenant databases with at-least-once semantics.
/// </summary>
public sealed class OutboxProcessorHostedService : BackgroundService
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IOptionsMonitor<OutboxOptions> _options;
    private readonly ILogger<OutboxProcessorHostedService> _logger;

    public OutboxProcessorHostedService(
        IServiceScopeFactory scopeFactory,
        IOptionsMonitor<OutboxOptions> options,
        ILogger<OutboxProcessorHostedService> logger)
    {
        _scopeFactory = scopeFactory;
        _options = options;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await ProcessScopeSafelyAsync(stoppingToken);

        var intervalMs = Math.Max(50, _options.CurrentValue.PollingIntervalMs);
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(intervalMs));

        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            await ProcessScopeSafelyAsync(stoppingToken);
        }
    }

    private async Task ProcessScopeSafelyAsync(CancellationToken stoppingToken)
    {
        try
        {
            await using var scope = _scopeFactory.CreateAsyncScope();
            var processor = scope.ServiceProvider.GetRequiredService<IOutboxProcessor>();
            await processor.ProcessPendingBatchAsync(stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Graceful host shutdown.
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Unexpected error while polling multi-tenant persistent outbox.");
        }
    }
}
