using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ModelBinding;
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
    private readonly ICategorySuggester _categorySuggester;

    public ExpensesController(
        IExpenseService expenseService,
        ICategorySuggester categorySuggester)
    {
        _expenseService = expenseService;
        _categorySuggester = categorySuggester;
    }

    [HttpPost]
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
    [Authorize(Policy = ApiKeyAuthenticationHandler.ApproverPermission)]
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
    [Authorize(Policy = ApiKeyAuthenticationHandler.ApproverPermission)]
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
    [ProducesResponseType<SuggestCategoryResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
    public async Task<ActionResult<SuggestCategoryResponse>> SuggestCategoryAsync(
        [FromBody] SuggestCategoryRequest request,
        CancellationToken cancellationToken)
    {
        var suggestion = await _categorySuggester.SuggestAsync(request.Description, cancellationToken);
        return Ok(suggestion);
    }
}
