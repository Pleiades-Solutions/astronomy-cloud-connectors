using System.Net;

namespace AstronomyCloud.ConnectorCore;

internal static class RetryPolicy
{
    public static async Task<HttpResponseMessage> SendAsync(
        HttpClient client,
        Func<HttpRequestMessage> requestFactory,
        int maximumAttempts,
        CancellationToken cancellationToken)
    {
        Exception? lastException = null;
        for (var attempt = 0; attempt < Math.Max(1, maximumAttempts); attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                using var request = requestFactory();
                var response = await client.SendAsync(
                    request,
                    HttpCompletionOption.ResponseHeadersRead,
                    cancellationToken).ConfigureAwait(false);
                if (!IsTransient(response.StatusCode) || attempt + 1 >= maximumAttempts)
                {
                    return response;
                }

                var retryAfter = RetryAfter(response) ?? Backoff(attempt);
                response.Dispose();
                await Task.Delay(ApplyJitter(retryAfter), cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException exception) when (
                !cancellationToken.IsCancellationRequested)
            {
                lastException = new TimeoutException(
                    "The network request timed out.",
                    exception);
                if (attempt + 1 >= maximumAttempts)
                {
                    throw lastException;
                }

                await Task.Delay(ApplyJitter(Backoff(attempt)), cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (Exception exception) when (
                exception is HttpRequestException or IOException or TimeoutException)
            {
                lastException = exception;
                if (attempt + 1 >= maximumAttempts)
                {
                    throw;
                }

                await Task.Delay(ApplyJitter(Backoff(attempt)), cancellationToken)
                    .ConfigureAwait(false);
            }
        }

        throw lastException ?? new HttpRequestException("The request could not be completed.");
    }

    public static TimeSpan? RetryAfter(HttpResponseMessage response)
    {
        var retryAfter = response.Headers.RetryAfter;
        if (retryAfter?.Delta is { } delta)
        {
            return Clamp(delta);
        }

        if (retryAfter?.Date is { } date)
        {
            return Clamp(date - DateTimeOffset.UtcNow);
        }

        return null;
    }

    public static TimeSpan Backoff(int attempt) =>
        TimeSpan.FromSeconds(Math.Min(300, Math.Pow(2, Math.Min(8, attempt))));

    public static TimeSpan ApplyJitter(TimeSpan delay)
    {
        var factor = 0.75 + Random.Shared.NextDouble() * 0.5;
        return TimeSpan.FromMilliseconds(Math.Max(100, delay.TotalMilliseconds * factor));
    }

    private static bool IsTransient(HttpStatusCode statusCode) =>
        statusCode is HttpStatusCode.RequestTimeout
            or (HttpStatusCode)425
            or HttpStatusCode.TooManyRequests
        || (int)statusCode >= 500;

    private static TimeSpan Clamp(TimeSpan value) =>
        TimeSpan.FromSeconds(Math.Clamp(value.TotalSeconds, 1, 900));
}
