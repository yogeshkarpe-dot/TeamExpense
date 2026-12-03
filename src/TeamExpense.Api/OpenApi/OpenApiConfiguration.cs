using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.OpenApi;
using TeamExpense.Api.Auth;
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
                    "JWT Bearer authentication, and optional Development-only demo API keys.";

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

                return Task.CompletedTask;
            });
        });

        return services;
    }
}
