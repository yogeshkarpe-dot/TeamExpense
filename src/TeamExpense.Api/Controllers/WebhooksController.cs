using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using TeamExpense.Api.Dtos;
using TeamExpense.Api.Services;

namespace TeamExpense.Api.Controllers;

[ApiController]
[Route("webhooks")]
public sealed class WebhooksController : ControllerBase
{
    private readonly IPaymentWebhookService _paymentWebhookService;

    public WebhooksController(IPaymentWebhookService paymentWebhookService)
    {
        _paymentWebhookService = paymentWebhookService;
    }

    [HttpPost("payment")]
    [AllowAnonymous]
    [EndpointSummary("Process an idempotent payment webhook event")]
    [EndpointDescription("Authenticates via X-Webhook-Secret and enforces atomic single-execution idempotency using PaymentWebhookEvents unique EventId constraints.")]
    [ProducesResponseType<PaymentWebhookResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status409Conflict)]
    public async Task<ActionResult<PaymentWebhookResponse>> HandlePaymentAsync(
        [FromBody] PaymentWebhookRequest request,
        CancellationToken cancellationToken)
    {
        Request.Headers.TryGetValue(WebhookOptions.SecretHeaderName, out var secretHeader);
        var result = await _paymentWebhookService.ProcessPaymentAsync(
            secretHeader.ToString(),
            request,
            cancellationToken);

        return Ok(result);
    }
}

