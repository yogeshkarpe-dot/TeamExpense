namespace TeamExpense.Api.Exceptions;

public abstract class AppException(int statusCode, string title, string message) : Exception(message)
{
    public int StatusCode { get; } = statusCode;
    public string Title { get; } = title;
}

public sealed class NotFoundException(string message)
    : AppException(StatusCodes.Status404NotFound, "Resource Not Found", message);

public sealed class ConflictException(string message)
    : AppException(StatusCodes.Status409Conflict, "Conflict", message);

public sealed class ValidationException(string message)
    : AppException(StatusCodes.Status400BadRequest, "Validation Error", message);

public sealed class ForbiddenException(string message)
    : AppException(StatusCodes.Status403Forbidden, "Forbidden", message);

