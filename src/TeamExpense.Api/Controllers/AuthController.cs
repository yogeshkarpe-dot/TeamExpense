using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using TeamExpense.Api.Auth;
using TeamExpense.Api.Dtos;
using TeamExpense.Api.Services;

namespace TeamExpense.Api.Controllers;

[ApiController]
[Route("api/auth")]
public sealed class AuthController : ControllerBase
{
    private readonly IAuthService _authService;

    public AuthController(IAuthService authService)
    {
        _authService = authService;
    }

    [HttpPost("register")]
    [AllowAnonymous]
    [EnableRateLimiting(RateLimitingPolicies.Registration)]
    [EndpointSummary("Complete employee or approver registration with an invitation code")]
    [EndpointDescription("Validates and atomically consumes a single-use company invitation matching the submitted email, creates the user, and returns a signed JWT access token.")]
    [ProducesResponseType<AuthResponse>(StatusCodes.Status201Created)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status409Conflict)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status429TooManyRequests)]
    public async Task<ActionResult<AuthResponse>> RegisterAsync(
        [FromBody] RegisterWithInvitationRequest request,
        CancellationToken cancellationToken)
    {
        var response = await _authService.RegisterWithInvitationAsync(request, cancellationToken);
        return CreatedAtAction(nameof(GetCurrentUserAsync), routeValues: null, value: response);
    }

    [HttpPost("login")]
    [AllowAnonymous]
    [EnableRateLimiting(RateLimitingPolicies.Login)]
    [EndpointSummary("Authenticate with email and password")]
    [EndpointDescription("Authenticates an active user across tenants by email and password and issues a 1-hour signed JWT Bearer token.")]
    [ProducesResponseType<AuthResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status429TooManyRequests)]
    public async Task<ActionResult<AuthResponse>> LoginAsync(
        [FromBody] LoginRequest request,
        CancellationToken cancellationToken)
    {
        var response = await _authService.LoginAsync(request, cancellationToken);
        return Ok(response);
    }

    [HttpGet("me")]
    [Authorize]
    [ActionName(nameof(GetCurrentUserAsync))]
    [EndpointSummary("Get the authenticated user's identity and permissions")]
    [EndpointDescription("Returns the current user's server-verified identity, tenant ID, role, and permission claims.")]
    [ProducesResponseType<CurrentUserResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<CurrentUserResponse>> GetCurrentUserAsync(CancellationToken cancellationToken)
    {
        var me = await _authService.GetCurrentUserAsync(User, cancellationToken);
        return Ok(me);
    }
}

