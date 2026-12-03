using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using TeamExpense.Api.Auth;
using TeamExpense.Api.Dtos;
using TeamExpense.Api.Services;

namespace TeamExpense.Api.Controllers;

[ApiController]
[Route("api/companies")]
public sealed class CompaniesController : ControllerBase
{
    private readonly ICompanyOnboardingService _onboardingService;

    public CompaniesController(ICompanyOnboardingService onboardingService)
    {
        _onboardingService = onboardingService;
    }

    [HttpPost("register")]
    [AllowAnonymous]
    [EnableRateLimiting(RateLimitingPolicies.Registration)]
    [EndpointSummary("Register a new company and initial administrator")]
    [EndpointDescription("Dynamically provisions a new tenant company and its initial CompanyAdmin/Approver user with a hashed password and signed JWT access token.")]
    [ProducesResponseType<RegisterCompanyResponse>(StatusCodes.Status201Created)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status409Conflict)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status429TooManyRequests)]
    public async Task<ActionResult<RegisterCompanyResponse>> RegisterAsync(
        [FromBody] RegisterCompanyRequest request,
        CancellationToken cancellationToken)
    {
        var response = await _onboardingService.RegisterCompanyAsync(request, cancellationToken);
        return CreatedAtAction(nameof(GetCurrentCompanyAsync), routeValues: null, value: response);
    }

    [HttpGet("me")]
    [Authorize]
    [ActionName(nameof(GetCurrentCompanyAsync))]
    [EndpointSummary("Get the authenticated caller's company profile")]
    [EndpointDescription("Returns the tenant company derived strictly from authenticated token or API-key claims.")]
    [ProducesResponseType<CompanyResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<CompanyResponse>> GetCurrentCompanyAsync(CancellationToken cancellationToken)
    {
        var company = await _onboardingService.GetCurrentCompanyAsync(cancellationToken);
        return Ok(company);
    }

    [HttpPost("invitations")]
    [Authorize(Policy = AppPermissions.CompanyAdmin)]
    [EndpointSummary("Create a single-use company user invitation")]
    [EndpointDescription("Restricted to CompanyAdmin users. Generates a cryptographically random 24-hour single-use invitation code for Employee or Approver onboarding in the caller's company.")]
    [ProducesResponseType<CreateInvitationResponse>(StatusCodes.Status201Created)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status409Conflict)]
    public async Task<ActionResult<CreateInvitationResponse>> CreateInvitationAsync(
        [FromBody] CreateInvitationRequest request,
        CancellationToken cancellationToken)
    {
        var invitation = await _onboardingService.CreateInvitationAsync(request, cancellationToken);
        return StatusCode(StatusCodes.Status201Created, invitation);
    }
}

