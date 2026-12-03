using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using TeamExpense.Api.Data;
using TeamExpense.Api.Dtos;
using TeamExpense.Api.Exceptions;

namespace TeamExpense.Api.Services;

public sealed class WebhookOptions
{
    public const string SectionName = "Webhook";
    public const string SecretHeaderName = "X-Webhook-Secret";

    public string Secret { get; set; } = string.Empty;
}

public interface IPaymentWebhookService
{
    Task<PaymentWebhookResponse> ProcessPaymentAsync(
        string? providedSecret,
        PaymentWebhookRequest request,
        CancellationToken cancellationToken);
}

/// <summary>
/// Processes external payment webhooks idempotently via an atomic SQLite INSERT ... ON CONFLICT(EventId) DO NOTHING
/// against PaymentWebhookEvents, using a dedicated webhook secret separate from tenant employee credentials.
/// </summary>
public sealed class PaymentWebhookService : IPaymentWebhookService
{
    private readonly IDbContextFactory<MasterDbContext> _masterDbFactory;
    private readonly IOptionsMonitor<WebhookOptions> _webhookOptions;
    private readonly ILogger<PaymentWebhookService> _logger;

    public PaymentWebhookService(
        IDbContextFactory<MasterDbContext> masterDbFactory,
        IOptionsMonitor<WebhookOptions> webhookOptions,
        ILogger<PaymentWebhookService> logger)
    {
        _masterDbFactory = masterDbFactory;
        _webhookOptions = webhookOptions;
        _logger = logger;
    }

    public async Task<PaymentWebhookResponse> ProcessPaymentAsync(
        string? providedSecret,
        PaymentWebhookRequest request,
        CancellationToken cancellationToken)
    {
        ValidateWebhookSecret(providedSecret);

        var eventId = request.EventId?.Trim() ?? string.Empty;
        if (eventId.Length == 0 || eventId.Length > 128)
        {
            throw new ValidationException("EventId must be between 1 and 128 non-whitespace characters.");
        }

        await using var db = await _masterDbFactory.CreateDbContextAsync(cancellationToken);

        var id = Guid.NewGuid();
        var now = DateTime.UtcNow;

        // Atomic database-enforced idempotency using PaymentWebhookEvents unique index on EventId.
        var rowsAffected = await db.Database.ExecuteSqlInterpolatedAsync(
            $"""
            INSERT INTO PaymentWebhookEvents (Id, EventId, ProcessedAtUtc)
            VALUES ({id}, {eventId}, {now})
            ON CONFLICT(EventId) DO NOTHING;
            """,
            cancellationToken);

        if (rowsAffected == 1)
        {
            _logger.LogInformation("Processed payment webhook event {EventId}.", eventId);
            return new PaymentWebhookResponse(eventId, Processed: true, now);
        }

        var existing = await db.PaymentWebhookEvents
            .AsNoTracking()
            .SingleAsync(w => w.EventId == eventId, cancellationToken);

        _logger.LogInformation("Duplicate payment webhook event {EventId} ignored idempotently.", eventId);
        return new PaymentWebhookResponse(existing.EventId, Processed: false, existing.ProcessedAtUtc);
    }

    private void ValidateWebhookSecret(string? providedSecret)
    {
        var configuredSecret = _webhookOptions.CurrentValue.Secret;
        if (string.IsNullOrWhiteSpace(configuredSecret))
        {
            throw new UnauthorizedAccessException("Webhook authentication secret is not configured.");
        }

        if (string.IsNullOrWhiteSpace(providedSecret))
        {
            throw new UnauthorizedAccessException("Missing webhook secret header.");
        }

        var expectedBytes = Encoding.UTF8.GetBytes(configuredSecret);
        var providedBytes = Encoding.UTF8.GetBytes(providedSecret.Trim());

        if (!CryptographicOperations.FixedTimeEquals(expectedBytes, providedBytes))
        {
            throw new UnauthorizedAccessException("Invalid webhook secret.");
        }
    }
}
