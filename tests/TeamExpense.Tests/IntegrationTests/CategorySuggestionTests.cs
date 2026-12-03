using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using TeamExpense.Api.Dtos;
using TeamExpense.Api.Services;
using TeamExpense.Tests.Infrastructure;

namespace TeamExpense.Tests.IntegrationTests;

public sealed class CategorySuggestionTests
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };

    [Theory]
    [InlineData("Uber ride to airport", "Travel")]
    [InlineData("Team lunch at Chipotle", "Meals")]
    [InlineData("GitHub team subscription", "Software")]
    [InlineData("Hotel stay for conference", "Lodging")]
    [InlineData("Printer paper and pens", "Supplies")]
    [InlineData("Miscellaneous consulting fee", "Other")]
    public async Task SuggestCategory_ValidDescriptions_ReturnExpectedCategory(
        string description,
        string expectedCategory)
    {
        await using var factory = TeamExpenseApiFactory.Create(disableOutboxWorker: true);
        await factory.InitializeAsync();

        using var client = factory.CreateAuthenticatedClient(TeamExpenseApiFactory.AcmeEmployeeKey);
        var response = await client.PostAsJsonAsync("/api/expenses/suggest-category", new { description });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<SuggestCategoryResponse>(JsonOptions);
        Assert.NotNull(body);
        Assert.Equal(expectedCategory, body.SuggestedCategory);
        Assert.False(body.FallbackUsed);
        Assert.Null(body.FallbackReason);
    }

    [Theory]
    [InlineData("InvalidUnknownCategory")]
    [InlineData("")]
    [InlineData(null)]
    public async Task SuggestCategory_InvalidModelAnswer_FallsBackToOther(string? rawModelOutput)
    {
        await using var factory = TeamExpenseApiFactory.Create(
            disableOutboxWorker: true,
            configureTestServices: services =>
            {
                services.RemoveAll<ICategoryModel>();
                services.AddSingleton<ICategoryModel>(new StubCategoryModel(_ => Task.FromResult(rawModelOutput)));
            });
        await factory.InitializeAsync();

        using var client = factory.CreateAuthenticatedClient(TeamExpenseApiFactory.AcmeEmployeeKey);
        var response = await client.PostAsJsonAsync("/api/expenses/suggest-category", new { description = "Client dinner" });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<SuggestCategoryResponse>(JsonOptions);
        Assert.NotNull(body);
        Assert.Equal(ResilientCategorySuggester.FallbackCategory, body.SuggestedCategory);
        Assert.True(body.FallbackUsed);
        Assert.Contains("invalid", body.FallbackReason, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task SuggestCategory_ModelTimeout_FallsBackToOther()
    {
        await using var factory = TeamExpenseApiFactory.Create(
            disableOutboxWorker: true,
            configureTestServices: services =>
            {
                services.Configure<CategorySuggestionOptions>(o => o.TimeoutMs = 50);
                services.RemoveAll<ICategoryModel>();
                services.AddSingleton<ICategoryModel>(new StubCategoryModel(async ct =>
                {
                    await Task.Delay(TimeSpan.FromSeconds(5), ct);
                    return "Travel";
                }));
            });
        await factory.InitializeAsync();

        using var client = factory.CreateAuthenticatedClient(TeamExpenseApiFactory.AcmeEmployeeKey);
        var response = await client.PostAsJsonAsync("/api/expenses/suggest-category", new { description = "Flight ticket" });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<SuggestCategoryResponse>(JsonOptions);
        Assert.NotNull(body);
        Assert.Equal(ResilientCategorySuggester.FallbackCategory, body.SuggestedCategory);
        Assert.True(body.FallbackUsed);
        Assert.Contains("in time", body.FallbackReason, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task SuggestCategory_ModelException_FallsBackToOther()
    {
        await using var factory = TeamExpenseApiFactory.Create(
            disableOutboxWorker: true,
            configureTestServices: services =>
            {
                services.RemoveAll<ICategoryModel>();
                services.AddSingleton<ICategoryModel>(new StubCategoryModel(_ =>
                    throw new HttpRequestException("Upstream AI service unreachable.")));
            });
        await factory.InitializeAsync();

        using var client = factory.CreateAuthenticatedClient(TeamExpenseApiFactory.AcmeEmployeeKey);
        var response = await client.PostAsJsonAsync("/api/expenses/suggest-category", new { description = "Office supplies" });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<SuggestCategoryResponse>(JsonOptions);
        Assert.NotNull(body);
        Assert.Equal(ResilientCategorySuggester.FallbackCategory, body.SuggestedCategory);
        Assert.True(body.FallbackUsed);
        Assert.Contains("unavailable", body.FallbackReason, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task SuggestCategory_RequiresAuthAndValidDescription()
    {
        await using var factory = TeamExpenseApiFactory.Create(disableOutboxWorker: true);
        await factory.InitializeAsync();

        using var unauthClient = factory.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized,
            (await unauthClient.PostAsJsonAsync("/api/expenses/suggest-category", new { description = "Lunch" })).StatusCode);

        using var authClient = factory.CreateAuthenticatedClient(TeamExpenseApiFactory.AcmeEmployeeKey);
        Assert.Equal(HttpStatusCode.BadRequest,
            (await authClient.PostAsJsonAsync("/api/expenses/suggest-category", new { description = "   " })).StatusCode);
    }

    private sealed class StubCategoryModel(Func<CancellationToken, Task<string?>> handler) : ICategoryModel
    {
        public Task<string?> PredictCategoryAsync(string description, CancellationToken cancellationToken) =>
            handler(cancellationToken);
    }
}

