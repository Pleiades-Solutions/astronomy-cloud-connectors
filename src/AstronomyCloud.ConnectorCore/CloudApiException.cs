using System.Net;

namespace AstronomyCloud.ConnectorCore;

public sealed class CloudApiException : Exception
{
    public CloudApiException(
        HttpStatusCode statusCode,
        string? code,
        string message,
        TimeSpan? retryAfter = null)
        : base(message)
    {
        StatusCode = statusCode;
        Code = code;
        RetryAfter = retryAfter;
    }

    public HttpStatusCode StatusCode { get; }

    public string? Code { get; }

    public TimeSpan? RetryAfter { get; }

    public bool IsTransient =>
        StatusCode is HttpStatusCode.RequestTimeout
            or (HttpStatusCode)425
            or HttpStatusCode.TooManyRequests
        || (int)StatusCode >= 500
        || Code is "UPLOAD_BUSY"
            or "UPLOAD_FINALIZATION_BUSY"
            or "UPLOAD_FINALIZATION_CONFLICT"
            or "UPLOAD_FINALIZATION_INCOMPLETE"
            or "UPLOAD_LEASE_LOST"
            or "UPLOAD_NOT_COMPLETE"
            or "UPLOAD_OBJECT_MISSING"
            or "UPLOAD_PARTS_INCOMPLETE";
}
