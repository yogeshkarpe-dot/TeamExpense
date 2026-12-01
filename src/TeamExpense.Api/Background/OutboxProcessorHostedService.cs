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
/// Processes pending transactional outbox messages in bounded batches using privileged system DB access.
/// Guarantees at-least-once delivery: if the process crashes after logging/sending a notification but before
/// committing ProcessedAtUtc, the message remains pending and is retried on startup.
/// </summary>
public sealed class OutboxProcessor : IOutboxProcessor
{
    private readonly ISystemDbContextFactory _systemDbFactory;
    private readonly IApprovalNotificationSender _notificationSender;
    private readonly IOptionsMonitor<OutboxOptions> _options;
    private readonly ILogger<OutboxProcessor> _logger;

    public OutboxProcessor(
        ISystemDbContextFactory systemDbFactory,
        IApprovalNotificationSender notificationSender,
        IOptionsMonitor<OutboxOptions> options,
        ILogger<OutboxProcessor> logger)
    {
        _systemDbFactory = systemDbFactory;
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

        await using var db = _systemDbFactory.CreateDbContext();
        var now = DateTime.UtcNow;

        // Background outbox worker runs across all tenants and intentionally bypasses HTTP tenant filters.
        var pendingMessages = await db.OutboxMessages
            .IgnoreQueryFilters()
            .Where(m => m.ProcessedAtUtc == null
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
                    "Failed to process outbox message {OutboxMessageId} (attempt {Attempt}/{MaxAttempts}, nextRetrySeconds={DelaySeconds}).",
                    message.Id,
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
/// to drain persistent outbox messages with at-least-once delivery semantics.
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
        // Recover any unprocessed outbox messages left in SQLite after a crash or restart.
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
            _logger.LogError(ex, "Unexpected error while polling persistent outbox.");
        }
    }
}
