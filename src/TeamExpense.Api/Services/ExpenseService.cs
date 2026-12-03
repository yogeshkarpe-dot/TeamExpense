using System.Linq.Expressions;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using TeamExpense.Api.Auth;
using TeamExpense.Api.Data;
using TeamExpense.Api.Domain;
using TeamExpense.Api.Dtos;
using TeamExpense.Api.Exceptions;

namespace TeamExpense.Api.Services;

public static class OutboxEventTypes
{
    public const string ExpenseApproved = "ExpenseApproved";
}

public sealed record ExpenseApprovedEvent(
    Guid ExpenseId,
    Guid CompanyId,
    Guid SubmittedByUserId,
    Guid ReviewedByUserId,
    long AmountMinorUnits,
    string Currency,
    DateOnly ExpenseDate,
    DateTime ApprovedAtUtc);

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
    Task<ExpenseResponse> ApproveAsync(Guid id, CancellationToken cancellationToken);
    Task<ExpenseResponse> RejectAsync(Guid id, string? reason, CancellationToken cancellationToken);
    Task<MonthlyTotalResponse> GetMonthlyTotalAsync(int? year, int? month, CancellationToken cancellationToken);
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

    private readonly ITenantDbContextFactory _tenantDbFactory;
    private readonly ITenantContext _tenantContext;
    private readonly IDuplicateDetector _duplicateDetector;
    private readonly IMonthlyTotalCache _monthlyTotalCache;

    public ExpenseService(
        ITenantDbContextFactory tenantDbFactory,
        ITenantContext tenantContext,
        IDuplicateDetector duplicateDetector,
        IMonthlyTotalCache monthlyTotalCache)
    {
        _tenantDbFactory = tenantDbFactory;
        _tenantContext = tenantContext;
        _duplicateDetector = duplicateDetector;
        _monthlyTotalCache = monthlyTotalCache;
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

        await using var db = await _tenantDbFactory.CreateDbContextAsync(cancellationToken);
        db.Expenses.Add(expense);
        await _monthlyTotalCache.ExecuteWithInvalidationAsync(
            companyId,
            expenseDate,
            ct => db.SaveChangesAsync(ct),
            cancellationToken);

        return new CreateExpenseResponse(MapToResponse(expense), warnings);
    }

    public async Task<ExpenseResponse> GetByIdAsync(Guid id, CancellationToken cancellationToken)
    {
        var companyId = _tenantContext.CompanyId;
        await using var db = await _tenantDbFactory.CreateDbContextAsync(cancellationToken);

        // Tenant DB isolation + explicit CompanyId filter ensures foreign-tenant records are never returned.
        var expense = await db.Expenses
            .AsNoTracking()
            .Where(e => e.Id == id && e.CompanyId == companyId)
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

        if (status.HasValue && !Enum.IsDefined(status.Value))
        {
            throw new ValidationException("Invalid status filter value.");
        }

        var companyId = _tenantContext.CompanyId;
        await using var db = await _tenantDbFactory.CreateDbContextAsync(cancellationToken);

        var query = db.Expenses
            .AsNoTracking()
            .Where(e => e.CompanyId == companyId);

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

    public Task<ExpenseResponse> ApproveAsync(Guid id, CancellationToken cancellationToken) =>
        TransitionPendingExpenseAsync(id, ExpenseStatus.Approved, rejectionReason: null, cancellationToken);

    public Task<ExpenseResponse> RejectAsync(Guid id, string? reason, CancellationToken cancellationToken)
    {
        var normalizedReason = string.IsNullOrWhiteSpace(reason) ? null : reason.Trim();
        if (normalizedReason is { Length: > 500 })
        {
            throw new ValidationException("Rejection reason cannot exceed 500 characters.");
        }

        return TransitionPendingExpenseAsync(id, ExpenseStatus.Rejected, normalizedReason, cancellationToken);
    }

    public Task<MonthlyTotalResponse> GetMonthlyTotalAsync(
        int? year,
        int? month,
        CancellationToken cancellationToken)
    {
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var targetYear = year ?? today.Year;
        var targetMonth = month ?? today.Month;

        if (targetYear is < 1 or > 9999)
        {
            throw new ValidationException("Year must be between 1 and 9999.");
        }

        if (targetMonth is < 1 or > 12)
        {
            throw new ValidationException("Month must be between 1 and 12.");
        }

        return _monthlyTotalCache.GetMonthlyTotalAsync(
            _tenantContext.CompanyId,
            targetYear,
            targetMonth,
            cancellationToken);
    }

    private async Task<ExpenseResponse> TransitionPendingExpenseAsync(
        Guid id,
        ExpenseStatus targetStatus,
        string? rejectionReason,
        CancellationToken cancellationToken)
    {
        var companyId = _tenantContext.CompanyId;
        var currentUserId = _tenantContext.UserId;

        await using var db = await _tenantDbFactory.CreateDbContextAsync(cancellationToken);

        var expense = await db.Expenses
            .FirstOrDefaultAsync(e => e.Id == id && e.CompanyId == companyId, cancellationToken)
            ?? throw new NotFoundException($"Expense '{id}' was not found.");

        if (expense.SubmittedByUserId == currentUserId)
        {
            throw new ForbiddenException("Users cannot approve or reject their own expense.");
        }

        if (expense.Status != ExpenseStatus.Pending)
        {
            var action = targetStatus == ExpenseStatus.Approved ? "approved" : "rejected";
            throw new ConflictException(
                $"Only pending expenses can be {action}. Current status is '{expense.Status}'.");
        }

        var now = DateTime.UtcNow;
        expense.Status = targetStatus;
        expense.RejectionReason = rejectionReason;
        expense.ReviewedByUserId = currentUserId;
        expense.ReviewedAtUtc = now;
        expense.UpdatedAtUtc = now;
        expense.ConcurrencyToken = Guid.NewGuid();

        if (targetStatus == ExpenseStatus.Approved)
        {
            var payload = JsonSerializer.Serialize(new ExpenseApprovedEvent(
                expense.Id,
                expense.CompanyId,
                expense.SubmittedByUserId,
                currentUserId,
                expense.AmountMinorUnits,
                expense.Currency,
                expense.ExpenseDate,
                now));

            db.OutboxMessages.Add(new OutboxMessage
            {
                Id = Guid.NewGuid(),
                CompanyId = expense.CompanyId,
                ExpenseId = expense.Id,
                EventType = OutboxEventTypes.ExpenseApproved,
                PayloadJson = payload,
                CreatedAtUtc = now,
                Attempts = 0
            });
        }

        try
        {
            await _monthlyTotalCache.ExecuteWithInvalidationAsync(
                expense.CompanyId,
                expense.ExpenseDate,
                ct => db.SaveChangesAsync(ct),
                cancellationToken);
        }
        catch (DbUpdateConcurrencyException ex)
        {
            throw new ConflictException(
                "The expense was modified concurrently by another request. Please refresh and retry.",
                ex);
        }

        return MapToResponse(expense);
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
