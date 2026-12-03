using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.AspNetCore.RateLimiting;
using TeamExpense.Api.Auth;
using TeamExpense.Api.Domain;
using TeamExpense.Api.Dtos;
using TeamExpense.Api.Services;

namespace TeamExpense.Api.Controllers;

[ApiController]
[Authorize]
[Route("api/expenses")]
public sealed class ExpensesController : ControllerBase
{
    private readonly IExpenseService _expenseService;
    private readonly ICategorySuggestionService _categorySuggestionService;

    public ExpensesController(
        IExpenseService expenseService,
        ICategorySuggestionService categorySuggestionService)
    {
        _expenseService = expenseService;
        _categorySuggestionService = categorySuggestionService;
    }

    [HttpPost]
    [EndpointSummary("Submit a new expense")]
    [EndpointDescription("Creates a Pending expense scoped to the authenticated user's company and checks for potential duplicates within ±3 days.")]
    [ProducesResponseType<CreateExpenseResponse>(StatusCodes.Status201Created)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
    public async Task<ActionResult<CreateExpenseResponse>> CreateAsync(
        [FromBody] CreateExpenseRequest request,
        CancellationToken cancellationToken)
    {
        var result = await _expenseService.CreateAsync(request, cancellationToken);
        return CreatedAtAction(
            actionName: nameof(GetByIdAsync),
            routeValues: new { id = result.Expense.Id },
            value: result);
    }

    [HttpGet("{id:guid}")]
    [ActionName(nameof(GetByIdAsync))]
    [EndpointSummary("Get an expense by ID")]
    [EndpointDescription("Retrieves a single tenant-isolated expense. Returns 404 for nonexistent or cross-tenant IDs.")]
    [ProducesResponseType<ExpenseResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<ExpenseResponse>> GetByIdAsync(
        Guid id,
        CancellationToken cancellationToken)
    {
        var expense = await _expenseService.GetByIdAsync(id, cancellationToken);
        return Ok(expense);
    }

    [HttpGet]
    [EndpointSummary("List tenant expenses with filters and pagination")]
    [EndpointDescription("Lists tenant-scoped expenses filtered by inclusive dates and status, sorted deterministically by ExpenseDate DESC, Id DESC.")]
    [ProducesResponseType<PagedResponse<ExpenseResponse>>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
    public async Task<ActionResult<PagedResponse<ExpenseResponse>>> ListAsync(
        [FromQuery] DateOnly? fromDate,
        [FromQuery] DateOnly? toDate,
        [FromQuery] ExpenseStatus? status,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 20,
        CancellationToken cancellationToken = default)
    {
        var result = await _expenseService.ListAsync(
            fromDate,
            toDate,
            status,
            page,
            pageSize,
            cancellationToken);

        return Ok(result);
    }

    [HttpGet("monthly-total")]
    [EndpointSummary("Get cached approved monthly expense total")]
    [EndpointDescription("Returns the tenant-scoped monthly sum of Approved expenses for the requested year and month using IMemoryCache.")]
    [ProducesResponseType<MonthlyTotalResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
    public async Task<ActionResult<MonthlyTotalResponse>> GetMonthlyTotalAsync(
        [FromQuery] int? year,
        [FromQuery] int? month,
        CancellationToken cancellationToken)
    {
        var total = await _expenseService.GetMonthlyTotalAsync(year, month, cancellationToken);
        return Ok(total);
    }

    [HttpPost("{id:guid}/approve")]
    [Authorize(Policy = AppPermissions.Approver)]
    [EndpointSummary("Approve a pending expense")]
    [EndpointDescription("Requires Approver permission, forbids self-approval, enforces optimistic concurrency, and atomically writes an ExpenseApproved outbox notification.")]
    [ProducesResponseType<ExpenseResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status409Conflict)]
    public async Task<ActionResult<ExpenseResponse>> ApproveAsync(
        Guid id,
        CancellationToken cancellationToken)
    {
        var expense = await _expenseService.ApproveAsync(id, cancellationToken);
        return Ok(expense);
    }

    [HttpPost("{id:guid}/reject")]
    [Authorize(Policy = AppPermissions.Approver)]
    [EndpointSummary("Reject a pending expense")]
    [EndpointDescription("Requires Approver permission, forbids self-rejection, enforces optimistic concurrency, and records rejection reason without creating an outbox notification.")]
    [ProducesResponseType<ExpenseResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status409Conflict)]
    public async Task<ActionResult<ExpenseResponse>> RejectAsync(
        Guid id,
        [FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Allow)] RejectExpenseRequest? request,
        CancellationToken cancellationToken)
    {
        var expense = await _expenseService.RejectAsync(id, request?.Reason, cancellationToken);
        return Ok(expense);
    }

    [HttpPost("suggest-category")]
    [EnableRateLimiting(RateLimitingPolicies.CategorySuggestion)]
    [EndpointSummary("Suggest an expense category from description")]
    [EndpointDescription("Uses Gemini (source='Gemini') when Gemini is enabled with a configured API key, or deterministic local keyword matching (source='Mock') when disabled/unconfigured. Returns a safe HTTP 200 Fallback (source='Fallback', isFallback=true) if Gemini fails, times out, or returns an invalid category. Never reads or modifies expenses.")]
    [ProducesResponseType<SuggestCategoryResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status429TooManyRequests)]
    public async Task<ActionResult<SuggestCategoryResponse>> SuggestCategoryAsync(
        [FromBody] SuggestCategoryRequest request,
        CancellationToken cancellationToken)
    {
        var suggestion = await _categorySuggestionService.SuggestAsync(request.Description, cancellationToken);
        return Ok(suggestion);
    }
}
