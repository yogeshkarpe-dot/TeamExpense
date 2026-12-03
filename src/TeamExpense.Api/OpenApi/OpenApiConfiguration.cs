using Microsoft.AspNetCore.Authorization;
using Microsoft.OpenApi;
using TeamExpense.Api.Auth;
using TeamExpense.Api.Services;

namespace TeamExpense.Api.OpenApi;

public static class OpenApiConfiguration
{
    public const string DemoApiKeySchemeId = "DemoApiKey";
    public const string PaymentWebhookSchemeId = "PaymentWebhook";

    public static IServiceCollection AddTeamExpenseOpenApi(this IServiceCollection services)
    {
        services.AddOpenApi(options =>
        {
            options.AddDocumentTransformer((document, _, _) =>
            {
                document.Info.Title = "Team Expense API";
                document.Components ??= new OpenApiComponents();
                document.Components.SecuritySchemes ??= new Dictionary<string, IOpenApiSecurityScheme>();

                // Matches ApiKeyAuthenticationHandler, which reads the X-Api-Key header directly (not Bearer).
                document.Components.SecuritySchemes[DemoApiKeySchemeId] = new OpenApiSecurityScheme
                {
                    Type = SecuritySchemeType.ApiKey,
                    Name = ApiKeyAuthenticationHandler.HeaderName,
                    In = ParameterLocation.Header,
                    Description = "Demo API key via X-Api-Key header (e.g. demo-acme-employee-key, demo-acme-approver-key)."
                };

                // Matches PaymentWebhookService, which validates the X-Webhook-Secret header directly.
                document.Components.SecuritySchemes[PaymentWebhookSchemeId] = new OpenApiSecurityScheme
                {
                    Type = SecuritySchemeType.ApiKey,
                    Name = WebhookOptions.SecretHeaderName,
                    In = ParameterLocation.Header,
                    Description = "Payment webhook secret via X-Webhook-Secret header (demo-payment-webhook-secret)."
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

