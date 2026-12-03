namespace TeamExpense.Api.Exceptions;

public abstract class AppException : Exception
{
    protected AppException(int statusCode, string title, string message, Exception? innerException = null)
        : base(message, innerException)
    {
        StatusCode = statusCode;
        Title = title;
    }

    public int StatusCode { get; }
    public string Title { get; }
}

public sealed class NotFoundException(string message)
    : AppException(StatusCodes.Status404NotFound, "Resource Not Found", message);

public sealed class ConflictException : AppException
{
    public ConflictException(string message, Exception? innerException = null)
        : base(StatusCodes.Status409Conflict, "Conflict", message, innerException)
    {
    }
}

public sealed class ValidationException(string message)
    : AppException(StatusCodes.Status400BadRequest, "Validation Error", message);

public sealed class ForbiddenException(string message)
    : AppException(StatusCodes.Status403Forbidden, "Forbidden", message);

public sealed class ServiceUnavailableException(string message, Exception? innerException = null)
    : AppException(StatusCodes.Status503ServiceUnavailable, "Service Unavailable", message, innerException);
