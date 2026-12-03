using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.OpenApi;
using TeamExpense.Api.Auth;
using TeamExpense.Api.Dtos;
using TeamExpense.Api.Services;

namespace TeamExpense.Api.OpenApi;

public static class OpenApiConfiguration
{
    public const string BearerSchemeId = JwtBearerDefaults.AuthenticationScheme;
    public const string DemoApiKeySchemeId = "DemoApiKey";
    public const string PaymentWebhookSchemeId = "PaymentWebhook";

    public static IServiceCollection AddTeamExpenseOpenApi(this IServiceCollection services)
    {
        services.AddOpenApi(options =>
        {
            options.AddDocumentTransformer((document, _, _) =>
            {
                document.Info.Title = "Team Expense API";
                document.Info.Description =
                    "Multi-tenant Team Expense API supporting dynamic company onboarding, single-use user invitations, " +
                    "JWT Bearer authentication, optional Google Gemini category suggestion, and Development-only demo API keys.";

                document.Components ??= new OpenApiComponents();
                document.Components.SecuritySchemes ??= new Dictionary<string, IOpenApiSecurityScheme>();

                document.Components.SecuritySchemes[BearerSchemeId] = new OpenApiSecurityScheme
                {
                    Type = SecuritySchemeType.Http,
                    Scheme = "bearer",
                    BearerFormat = "JWT",
                    In = ParameterLocation.Header,
                    Description =
                        "JWT Bearer token from POST /api/companies/register, POST /api/auth/register, or POST /api/auth/login."
                };

                document.Components.SecuritySchemes[DemoApiKeySchemeId] = new OpenApiSecurityScheme
                {
                    Type = SecuritySchemeType.ApiKey,
                    Name = ApiKeyAuthenticationHandler.HeaderName,
                    In = ParameterLocation.Header,
                    Description =
                        "Development/Test-only demo API key via X-Api-Key header " +
                        "(e.g. demo-acme-employee-key, demo-acme-approver-key). Disabled in Production."
                };

                document.Components.SecuritySchemes[PaymentWebhookSchemeId] = new OpenApiSecurityScheme
                {
                    Type = SecuritySchemeType.ApiKey,
                    Name = WebhookOptions.SecretHeaderName,
                    In = ParameterLocation.Header,
                    Description =
                        "Payment webhook shared secret via X-Webhook-Secret header " +
                        "(demo-payment-webhook-secret in Development)."
                };

                return Task.CompletedTask;
            });

            options.AddOperationTransformer((operation, context, _) =>
            {
                var metadata = context.Description.ActionDescriptor.EndpointMetadata;
                var allowsAnonymous = metadata.OfType<IAllowAnonymous>().Any();
                var requiresAuthorize = metadata.OfType<IAuthorizeData>().Any();

                if (requiresAuthorize && !allowsAnonymous)
                {
                    operation.Security ??= [];
                    operation.Security.Add(new OpenApiSecurityRequirement
                    {
                        [new OpenApiSecuritySchemeReference(BearerSchemeId, context.Document)] = []
                    });
                    operation.Security.Add(new OpenApiSecurityRequirement
                    {
                        [new OpenApiSecuritySchemeReference(DemoApiKeySchemeId, context.Document)] = []
                    });
                }
                else if (context.Description.RelativePath?.StartsWith("webhooks/", StringComparison.OrdinalIgnoreCase) == true)
                {
                    operation.Security ??= [];
                    operation.Security.Add(new OpenApiSecurityRequirement
                    {
                        [new OpenApiSecuritySchemeReference(PaymentWebhookSchemeId, context.Document)] = []
                    });
                }

                if (string.Equals(context.Description.RelativePath, "api/expenses/suggest-category", StringComparison.OrdinalIgnoreCase))
                {
                    ApplySuggestCategoryExamples(operation);
                }

                return Task.CompletedTask;
            });
        });

        return services;
    }

    private static void ApplySuggestCategoryExamples(OpenApiOperation operation)
    {
        if (operation.RequestBody?.Content is not null &&
            operation.RequestBody.Content.TryGetValue("application/json", out var requestMedia))
        {
            requestMedia.Example = new JsonObject
            {
                ["description"] = "Taxi to client office"
            };
        }

        if (operation.Responses is not null &&
            operation.Responses.TryGetValue("200", out var okResponse) &&
            okResponse.Content is not null &&
            okResponse.Content.TryGetValue("application/json", out var okMedia))
        {
            okMedia.Example = new JsonObject
            {
                ["suggestedCategory"] = "Travel",
                ["source"] = "Gemini",
                ["isFallback"] = false
            };

            okMedia.Examples = new Dictionary<string, IOpenApiExample>
            {
                ["geminiSuccess"] = new OpenApiExample
                {
                    Summary = "Real Gemini AI suggestion",
                    Description = "Returned when Gemini is enabled, configured with an API key, and returns a valid supported category.",
                    Value = new JsonObject
                    {
                        ["suggestedCategory"] = "Travel",
                        ["source"] = CategorySuggestionSources.Gemini,
                        ["isFallback"] = false
                    }
                },
                ["mockSuccess"] = new OpenApiExample
                {
                    Summary = "Deterministic local Mock suggestion",
                    Description = "Returned when Gemini integration is disabled or no Gemini API key is configured, using deterministic keyword matching.",
                    Value = new JsonObject
                    {
                        ["suggestedCategory"] = "Travel",
                        ["source"] = CategorySuggestionSources.Mock,
                        ["isFallback"] = false
                    }
                },
                ["safeFallback"] = new OpenApiExample
                {
                    Summary = "Safe fallback when Gemini fails or returns invalid output",
                    Description = "Returned as HTTP 200 without failing requests when Gemini errors, times out, blocks the prompt, or returns invalid/unsupported output.",
                    Value = new JsonObject
                    {
                        ["suggestedCategory"] = "Other",
                        ["source"] = CategorySuggestionSources.Fallback,
                        ["isFallback"] = true,
                        ["message"] = CategorySuggestionService.FallbackMessage
                    }
                }
            };
        }
    }
}
