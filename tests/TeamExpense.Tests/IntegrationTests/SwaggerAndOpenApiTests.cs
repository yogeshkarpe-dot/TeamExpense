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

        var bearerScheme = securitySchemes.GetProperty(OpenApiConfiguration.BearerSchemeId);
        Assert.Equal("http", bearerScheme.GetProperty("type").GetString());
        Assert.Equal("bearer", bearerScheme.GetProperty("scheme").GetString());
        Assert.Equal("JWT", bearerScheme.GetProperty("bearerFormat").GetString());

        var demoApiKey = securitySchemes.GetProperty(OpenApiConfiguration.DemoApiKeySchemeId);
        Assert.Equal("apiKey", demoApiKey.GetProperty("type").GetString());
        Assert.Equal("header", demoApiKey.GetProperty("in").GetString());
        Assert.Equal(ApiKeyAuthenticationHandler.HeaderName, demoApiKey.GetProperty("name").GetString());

        var webhookScheme = securitySchemes.GetProperty(OpenApiConfiguration.PaymentWebhookSchemeId);
        Assert.Equal("apiKey", webhookScheme.GetProperty("type").GetString());
        Assert.Equal("header", webhookScheme.GetProperty("in").GetString());
        Assert.Equal(WebhookOptions.SecretHeaderName, webhookScheme.GetProperty("name").GetString());

        var paths = root.GetProperty("paths");

        // Protected tenant endpoints support Bearer JWT and DemoApiKey
        foreach (var protectedOp in new[]
        {
            paths.GetProperty("/api/expenses").GetProperty("post"),
            paths.GetProperty("/api/expenses/{id}/approve").GetProperty("post"),
            paths.GetProperty("/api/companies/me").GetProperty("get"),
            paths.GetProperty("/api/companies/invitations").GetProperty("post"),
            paths.GetProperty("/api/auth/me").GetProperty("get")
        })
        {
            var sec = protectedOp.GetProperty("security");
            Assert.Contains(sec.EnumerateArray(), req => req.TryGetProperty(OpenApiConfiguration.BearerSchemeId, out _));
            Assert.Contains(sec.EnumerateArray(), req => req.TryGetProperty(OpenApiConfiguration.DemoApiKeySchemeId, out _));
        }

        // Registration, login, and health stay public (no JWT security requirement)
        foreach (var publicOp in new[]
        {
            paths.GetProperty("/health").GetProperty("get"),
            paths.GetProperty("/api/companies/register").GetProperty("post"),
            paths.GetProperty("/api/auth/register").GetProperty("post"),
            paths.GetProperty("/api/auth/login").GetProperty("post")
        })
        {
            Assert.False(publicOp.TryGetProperty("security", out var sec) && sec.GetArrayLength() > 0);
        }

        // Webhook endpoint uses PaymentWebhook
        var webhookSecurity = paths.GetProperty("/webhooks/payment").GetProperty("post").GetProperty("security");
        Assert.Contains(webhookSecurity.EnumerateArray(),
            req => req.TryGetProperty(OpenApiConfiguration.PaymentWebhookSchemeId, out _));

        // Suggest-category OpenAPI spec includes request and response examples
        var suggestPost = paths.GetProperty("/api/expenses/suggest-category").GetProperty("post");
        var suggestRequestMedia = suggestPost.GetProperty("requestBody").GetProperty("content").GetProperty("application/json");
        Assert.Equal("Taxi to client office", suggestRequestMedia.GetProperty("example").GetProperty("description").GetString());

        var suggestOkMedia = suggestPost.GetProperty("responses").GetProperty("200").GetProperty("content").GetProperty("application/json");
        var examples = suggestOkMedia.GetProperty("examples");
        Assert.Equal("Travel", examples.GetProperty("geminiSuccess").GetProperty("value").GetProperty("suggestedCategory").GetString());
        Assert.Equal("Gemini", examples.GetProperty("geminiSuccess").GetProperty("value").GetProperty("source").GetString());
        Assert.Equal("Mock", examples.GetProperty("mockSuccess").GetProperty("value").GetProperty("source").GetString());
        Assert.Equal("Fallback", examples.GetProperty("safeFallback").GetProperty("value").GetProperty("source").GetString());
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

