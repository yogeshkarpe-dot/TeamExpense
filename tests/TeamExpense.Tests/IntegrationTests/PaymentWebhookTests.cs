using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using TeamExpense.Api.Dtos;
using TeamExpense.Api.Services;
using TeamExpense.Tests.Infrastructure;

namespace TeamExpense.Tests.IntegrationTests;

public sealed class PaymentWebhookTests
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };

    [Fact]
    public async Task PaymentWebhook_MissingOrInvalidSecret_Returns401_AndInvalidEventId_Returns400()
    {
        await using var factory = TeamExpenseApiFactory.Create(disableOutboxWorker: true);
        await factory.InitializeAsync();

        using var unauthClient = factory.CreateClient();
        var missingSecret = await unauthClient.PostAsJsonAsync("/webhooks/payment", new { eventId = "evt-unauth-1" });
        Assert.Equal(HttpStatusCode.Unauthorized, missingSecret.StatusCode);

        // Employee API key is NOT accepted as the webhook secret
        unauthClient.DefaultRequestHeaders.Add(WebhookOptions.SecretHeaderName, TeamExpenseApiFactory.AcmeEmployeeKey);
        var employeeKeyAsSecret = await unauthClient.PostAsJsonAsync("/webhooks/payment", new { eventId = "evt-unauth-2" });
        Assert.Equal(HttpStatusCode.Unauthorized, employeeKeyAsSecret.StatusCode);

        using var validClient = factory.CreateClient();
        validClient.DefaultRequestHeaders.Add(WebhookOptions.SecretHeaderName, TeamExpenseApiFactory.WebhookSecret);
        var emptyEventId = await validClient.PostAsJsonAsync("/webhooks/payment", new { eventId = "   " });
        Assert.Equal(HttpStatusCode.BadRequest, emptyEventId.StatusCode);
        var problem = await emptyEventId.Content.ReadFromJsonAsync<ProblemDetails>(JsonOptions);
        Assert.Equal(400, problem?.Status);
    }

    [Fact]
    public async Task PaymentWebhook_DuplicateEvents_FirstReturnsProcessedTrue_AndRepeatReturnsProcessedFalse()
    {
        await using var factory = TeamExpenseApiFactory.Create(disableOutboxWorker: true);
        await factory.InitializeAsync();

        using var webhookClient = factory.CreateClient();
        webhookClient.DefaultRequestHeaders.Add(WebhookOptions.SecretHeaderName, TeamExpenseApiFactory.WebhookSecret);

        var firstResponse = await webhookClient.PostAsJsonAsync("/webhooks/payment", new { eventId = "evt-pay-100" });
        Assert.Equal(HttpStatusCode.OK, firstResponse.StatusCode);

        var firstBody = await firstResponse.Content.ReadFromJsonAsync<PaymentWebhookResponse>(JsonOptions);
        Assert.NotNull(firstBody);
        Assert.Equal("evt-pay-100", firstBody.EventId);
        Assert.True(firstBody.Processed);

        // Repeat delivery -> HTTP 200 with processed = false
        var repeatResponse = await webhookClient.PostAsJsonAsync("/webhooks/payment", new { eventId = "evt-pay-100" });
        Assert.Equal(HttpStatusCode.OK, repeatResponse.StatusCode);

        var repeatBody = await repeatResponse.Content.ReadFromJsonAsync<PaymentWebhookResponse>(JsonOptions);
        Assert.NotNull(repeatBody);
        Assert.Equal("evt-pay-100", repeatBody.EventId);
        Assert.False(repeatBody.Processed);
        Assert.Equal(firstBody.ProcessedAtUtc, repeatBody.ProcessedAtUtc);

        await using var masterDb = factory.CreateMasterDbContext();
        var count = await masterDb.PaymentWebhookEvents.AsNoTracking().CountAsync(w => w.EventId == "evt-pay-100");
        Assert.Equal(1, count);
    }

    [Fact]
    public async Task PaymentWebhook_ConcurrentDuplicateDeliveries_ProduceExactlyOnePersistedRecord()
    {
        await using var factory = TeamExpenseApiFactory.Create(disableOutboxWorker: true);
        await factory.InitializeAsync();

        const string eventId = "evt-concurrent-race-1";

        var tasks = Enumerable.Range(0, 8).Select(async _ =>
        {
            using var client = factory.CreateClient();
            client.DefaultRequestHeaders.Add(WebhookOptions.SecretHeaderName, TeamExpenseApiFactory.WebhookSecret);
            var response = await client.PostAsJsonAsync("/webhooks/payment", new { eventId });
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            return (await response.Content.ReadFromJsonAsync<PaymentWebhookResponse>(JsonOptions))!;
        });

        var results = await Task.WhenAll(tasks);

        Assert.Single(results, r => r.Processed);
        Assert.Equal(7, results.Count(r => !r.Processed));

        await using var masterDb = factory.CreateMasterDbContext();
        Assert.Equal(1, await masterDb.PaymentWebhookEvents.AsNoTracking().CountAsync(w => w.EventId == eventId));
    }

    [Fact]
    public async Task PaymentWebhook_IdempotencyPersistsAcrossApplicationInstancesAndRestarts()
    {
        var sharedTempDir = Path.Combine(Path.GetTempPath(), "teamexpense-webhook-restart", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(sharedTempDir);

        try
        {
            const string eventId = "evt-restart-persist-1";
            DateTime firstProcessedAt;

            // Instance 1 handles first delivery
            await using (var app1 = TeamExpenseApiFactory.Create(existingRootDirectory: sharedTempDir, disableOutboxWorker: true))
            {
                await app1.InitializeAsync();
                using var client1 = app1.CreateClient();
                client1.DefaultRequestHeaders.Add(WebhookOptions.SecretHeaderName, TeamExpenseApiFactory.WebhookSecret);

                var resp1 = await client1.PostAsJsonAsync("/webhooks/payment", new { eventId });
                Assert.Equal(HttpStatusCode.OK, resp1.StatusCode);
                var body1 = (await resp1.Content.ReadFromJsonAsync<PaymentWebhookResponse>(JsonOptions))!;
                Assert.True(body1.Processed);
                firstProcessedAt = body1.ProcessedAtUtc;
            }

            // Instance 2 boots against the SAME Master SQLite directory and receives duplicate delivery
            await using (var app2 = TeamExpenseApiFactory.Create(existingRootDirectory: sharedTempDir, disableOutboxWorker: true))
            {
                await app2.InitializeAsync();
                using var client2 = app2.CreateClient();
                client2.DefaultRequestHeaders.Add(WebhookOptions.SecretHeaderName, TeamExpenseApiFactory.WebhookSecret);

                var resp2 = await client2.PostAsJsonAsync("/webhooks/payment", new { eventId });
                Assert.Equal(HttpStatusCode.OK, resp2.StatusCode);
                var body2 = (await resp2.Content.ReadFromJsonAsync<PaymentWebhookResponse>(JsonOptions))!;
                Assert.False(body2.Processed);
                Assert.Equal(firstProcessedAt, body2.ProcessedAtUtc);

                await using var masterDb = app2.CreateMasterDbContext();
                Assert.Equal(1, await masterDb.PaymentWebhookEvents.AsNoTracking().CountAsync(w => w.EventId == eventId));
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
}
