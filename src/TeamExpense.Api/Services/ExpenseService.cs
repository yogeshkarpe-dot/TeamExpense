using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using TeamExpense.Api.Auth;
using TeamExpense.Api.Data;
using TeamExpense.Api.Domain;
using TeamExpense.Api.Dtos;
using TeamExpense.Api.Exceptions;

namespace TeamExpense.Api.Services;

public interface IExpenseService
{
    Task<CreateExpenseResponse> CreateAsync(CreateExpenseRequest request, CancellationToken cancellationToken);
    Task<ExpenseResponse> GetByIdAsync(Guid id, CancellationToken cancellationToken);
    Task<PagedResponse<ExpenseResponse>> ListAsync(
        DateOnly? fromDate,
        DateOnly? toDate,
        ExpenseStatus? status,
        int page,
        int pageSize,
        CancellationToken cancellationToken);
}

public sealed class ExpenseService : IExpenseService
{
    public const int MaxPageSize = 100;

    private static readonly Expression<Func<Expense, ExpenseResponse>> ProjectToResponse =
        e => new ExpenseResponse(
            e.Id,
            e.CompanyId,
            e.SubmittedByUserId,
            e.AmountMinorUnits,
            e.AmountMinorUnits / 100m,
            e.Currency,
            e.ExpenseDate,
            e.Description,
            e.Category,
            e.Status,
            e.RejectionReason,
            e.ReviewedByUserId,
            e.ReviewedAtUtc,
            e.PaidAtUtc,
            e.CreatedAtUtc,
            e.UpdatedAtUtc);

    private readonly AppDbContext _db;
    private readonly ITenantContext _tenantContext;
    private readonly IDuplicateDetector _duplicateDetector;

    public ExpenseService(
        AppDbContext db,
        ITenantContext tenantContext,
        IDuplicateDetector duplicateDetector)
    {
        _db = db;
        _tenantContext = tenantContext;
        _duplicateDetector = duplicateDetector;
    }

    public async Task<CreateExpenseResponse> CreateAsync(
        CreateExpenseRequest request,
        CancellationToken cancellationToken)
    {
        var companyId = _tenantContext.CompanyId;
        var userId = _tenantContext.UserId;

        var amountMinorUnits = ConvertToMinorUnits(request.Amount);
        var currency = NormalizeCurrency(request.Currency);
        var description = NormalizeRequiredText(request.Description, nameof(request.Description), 500);
        var category = NormalizeRequiredText(request.Category, nameof(request.Category), 100);

        if (!request.ExpenseDate.HasValue || request.ExpenseDate.Value == default)
        {
            throw new ValidationException("ExpenseDate is required.");
        }

        var expenseDate = request.ExpenseDate.Value;

        var warnings = await _duplicateDetector.FindPotentialDuplicatesAsync(
            companyId,
            userId,
            amountMinorUnits,
            expenseDate,
            description,
            cancellationToken);

        var now = DateTime.UtcNow;
        var expense = new Expense
        {
            Id = Guid.NewGuid(),
            CompanyId = companyId,
            SubmittedByUserId = userId,
            AmountMinorUnits = amountMinorUnits,
            Currency = currency,
            ExpenseDate = expenseDate,
            Description = description,
            Category = category,
            Status = ExpenseStatus.Pending,
            CreatedAtUtc = now,
            UpdatedAtUtc = now,
            ConcurrencyToken = Guid.NewGuid()
        };

        _db.Expenses.Add(expense);
        await _db.SaveChangesAsync(cancellationToken);

        return new CreateExpenseResponse(MapToResponse(expense), warnings);
    }

    public async Task<ExpenseResponse> GetByIdAsync(Guid id, CancellationToken cancellationToken)
    {
        // Global query filter ensures only expenses belonging to _tenantContext.CompanyId are visible.
        var expense = await _db.Expenses
            .AsNoTracking()
            .Where(e => e.Id == id)
            .Select(ProjectToResponse)
            .FirstOrDefaultAsync(cancellationToken);

        return expense ?? throw new NotFoundException($"Expense '{id}' was not found.");
    }

    public async Task<PagedResponse<ExpenseResponse>> ListAsync(
        DateOnly? fromDate,
        DateOnly? toDate,
        ExpenseStatus? status,
        int page,
        int pageSize,
        CancellationToken cancellationToken)
    {
        if (page < 1)
        {
            throw new ValidationException("Page must be greater than or equal to 1.");
        }

        if (pageSize is < 1 or > MaxPageSize)
        {
            throw new ValidationException($"PageSize must be between 1 and {MaxPageSize}.");
        }

        if (fromDate.HasValue && toDate.HasValue && fromDate.Value > toDate.Value)
        {
            throw new ValidationException("fromDate cannot be later than toDate.");
        }

        var query = _db.Expenses.AsNoTracking();

        if (fromDate.HasValue)
        {
            query = query.Where(e => e.ExpenseDate >= fromDate.Value);
        }

        if (toDate.HasValue)
        {
            query = query.Where(e => e.ExpenseDate <= toDate.Value);
        }

        if (status.HasValue)
        {
            query = query.Where(e => e.Status == status.Value);
        }

        var totalCount = await query.CountAsync(cancellationToken);
        var totalPages = totalCount == 0 ? 0 : (int)Math.Ceiling(totalCount / (double)pageSize);

        var items = await query
            .OrderByDescending(e => e.ExpenseDate)
            .ThenByDescending(e => e.Id)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .Select(ProjectToResponse)
            .ToListAsync(cancellationToken);

        return new PagedResponse<ExpenseResponse>(items, page, pageSize, totalCount, totalPages);
    }

    private static long ConvertToMinorUnits(decimal amount)
    {
        if (amount < CreateExpenseRequest.MinAmount || amount > CreateExpenseRequest.MaxAmount)
        {
            throw new ValidationException(
                $"Amount must be between {CreateExpenseRequest.MinAmount:0.00} and {CreateExpenseRequest.MaxAmount:0.00}.");
        }

        if (decimal.Round(amount, 2) != amount)
        {
            throw new ValidationException("Amount must have at most 2 decimal places.");
        }

        return checked((long)(amount * 100m));
    }

    private static string NormalizeCurrency(string currency)
    {
        var trimmed = currency?.Trim().ToUpperInvariant() ?? string.Empty;
        if (trimmed.Length != 3 || !trimmed.All(char.IsAsciiLetterUpper))
        {
            throw new ValidationException("Currency must be a 3-letter uppercase ISO code.");
        }

        return trimmed;
    }

    private static string NormalizeRequiredText(string value, string fieldName, int maxLength)
    {
        var trimmed = value?.Trim() ?? string.Empty;
        if (trimmed.Length == 0 || trimmed.Length > maxLength)
        {
            throw new ValidationException($"{fieldName} must be between 1 and {maxLength} characters.");
        }

        return trimmed;
    }

    internal static ExpenseResponse MapToResponse(Expense e) =>
        new(
            e.Id,
            e.CompanyId,
            e.SubmittedByUserId,
            e.AmountMinorUnits,
            e.AmountMinorUnits / 100m,
            e.Currency,
            e.ExpenseDate,
            e.Description,
            e.Category,
            e.Status,
            e.RejectionReason,
            e.ReviewedByUserId,
            e.ReviewedAtUtc,
            e.PaidAtUtc,
            e.CreatedAtUtc,
            e.UpdatedAtUtc);
}
