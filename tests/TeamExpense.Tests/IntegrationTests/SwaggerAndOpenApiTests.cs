using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using TeamExpense.Api.Auth;
using TeamExpense.Api.OpenApi;
using TeamExpense.Api.Services;
using TeamExpense.Tests.Infrastructure;

namespace TeamExpense.Tests.IntegrationTests;

public sealed class SwaggerAndOpenApiTests : IClassFixture<TeamExpenseApiFactory>
{
    private readonly TeamExpenseApiFactory _factory;

    public SwaggerAndOpenApiTests(TeamExpenseApiFactory factory)
    {
        _factory = factory;
    }

    [Fact]
    public async Task SwaggerUi_LoadsAtSwaggerIndexHtml_WithConfiguredTitleAndOpenApiUrl()
    {
        using var client = _factory.CreateClient();

        var response = await client.GetAsync("/swagger/index.html");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var html = await response.Content.ReadAsStringAsync();
        Assert.Contains("Team Expense API", html, StringComparison.Ordinal);

        // Swashbuckle.AspNetCore.SwaggerUI 11+ serves configured endpoints via /swagger/index.js.
        var indexJsResp = await client.GetAsync("/swagger/index.js");
        Assert.Equal(HttpStatusCode.OK, indexJsResp.StatusCode);

        var indexJs = await indexJsResp.Content.ReadAsStringAsync();
        Assert.Contains("/openapi/v1.json", indexJs, StringComparison.Ordinal);
        Assert.Contains("Team Expense API v1", indexJs, StringComparison.Ordinal);
    }

    [Fact]
    public async Task OpenApiDocument_DefinesTitleSecuritySchemes_AndPerEndpointSecurityRequirements()
    {
        using var client = _factory.CreateClient();

        var response = await client.GetAsync("/openapi/v1.json");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var root = doc.RootElement;

        Assert.Equal("Team Expense API", root.GetProperty("info").GetProperty("title").GetString());

        var securitySchemes = root.GetProperty("components").GetProperty("securitySchemes");

        var demoApiKey = securitySchemes.GetProperty(OpenApiConfiguration.DemoApiKeySchemeId);
        Assert.Equal("apiKey", demoApiKey.GetProperty("type").GetString());
        Assert.Equal("header", demoApiKey.GetProperty("in").GetString());
        Assert.Equal(ApiKeyAuthenticationHandler.HeaderName, demoApiKey.GetProperty("name").GetString());

        var webhookScheme = securitySchemes.GetProperty(OpenApiConfiguration.PaymentWebhookSchemeId);
        Assert.Equal("apiKey", webhookScheme.GetProperty("type").GetString());
        Assert.Equal("header", webhookScheme.GetProperty("in").GetString());
        Assert.Equal(WebhookOptions.SecretHeaderName, webhookScheme.GetProperty("name").GetString());

        var paths = root.GetProperty("paths");

        // Protected tenant endpoints use DemoApiKey
        var expensesPostSecurity = paths.GetProperty("/api/expenses").GetProperty("post").GetProperty("security");
        Assert.Contains(expensesPostSecurity.EnumerateArray(),
            req => req.TryGetProperty(OpenApiConfiguration.DemoApiKeySchemeId, out _));

        var approvePostSecurity = paths.GetProperty("/api/expenses/{id}/approve").GetProperty("post").GetProperty("security");
        Assert.Contains(approvePostSecurity.EnumerateArray(),
            req => req.TryGetProperty(OpenApiConfiguration.DemoApiKeySchemeId, out _));

        // Webhook endpoint uses PaymentWebhook
        var webhookSecurity = paths.GetProperty("/webhooks/payment").GetProperty("post").GetProperty("security");
        Assert.Contains(webhookSecurity.EnumerateArray(),
            req => req.TryGetProperty(OpenApiConfiguration.PaymentWebhookSchemeId, out _));

        // Health endpoint stays public (no security requirement)
        var healthGet = paths.GetProperty("/health").GetProperty("get");
        Assert.False(healthGet.TryGetProperty("security", out var healthSecurity) && healthSecurity.GetArrayLength() > 0);
    }

    [Fact]
    public async Task SwaggerAndOpenApi_AreDisabledOutsideDevelopment()
    {
        await using var prodFactory = _factory.WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Production");
        });

        using var client = prodFactory.CreateClient();

        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/swagger/index.html")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/openapi/v1.json")).StatusCode);
    }
}

