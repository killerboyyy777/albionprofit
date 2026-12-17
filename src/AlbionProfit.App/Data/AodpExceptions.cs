using System.Net;

namespace AlbionProfit.App.Data;

public class AodpException : Exception
{
    public AodpException(string message) : base(message) { }

    public AodpException(string message, Exception innerException) : base(message, innerException) { }

    public AodpException(HttpStatusCode statusCode, string message) : base(message) => StatusCode = statusCode;

    public HttpStatusCode? StatusCode { get; }
}

/// <summary>A network error or 5xx that survived all retries; a stale cache value may still be served.</summary>
public sealed class AodpTransientException : AodpException
{
    public AodpTransientException(string message) : base(message) { }

    public AodpTransientException(string message, Exception innerException) : base(message, innerException) { }
}

public sealed class AodpRateLimitException : AodpException
{
    public AodpRateLimitException(TimeSpan retryAfter, string message) : base(message) => RetryAfter = retryAfter;

    public TimeSpan RetryAfter { get; }
}
