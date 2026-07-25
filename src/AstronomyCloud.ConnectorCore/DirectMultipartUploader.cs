using System.Net;
using System.Net.Http.Headers;

namespace AstronomyCloud.ConnectorCore;

internal sealed class DirectMultipartUploader
{
    private const long MinimumPartBytes = 5L * 1024 * 1024;
    private const int MaximumParts = 10_000;
    private readonly CloudConnectorClient client;
    private readonly BandwidthLimiter limiter;
    private readonly int requestAttempts;

    public DirectMultipartUploader(
        CloudConnectorClient client,
        BandwidthLimiter limiter,
        int requestAttempts)
    {
        this.client = client;
        this.limiter = limiter;
        this.requestAttempts = requestAttempts;
    }

    public async Task UploadAsync(
        TransferRecord transfer,
        PreparedUpload upload,
        SourceFileSnapshot snapshot,
        Action<long> progress,
        CancellationToken cancellationToken)
    {
        var state = await client.GetMultipartStateAsync(upload, cancellationToken)
            .ConfigureAwait(false);
        ValidateState(state, snapshot.ByteSize);
        var completed = state.Parts
            .Where(part => IsValidCompletedPart(part, state, snapshot.ByteSize))
            .GroupBy(part => part.PartNumber)
            .ToDictionary(group => group.Key, group => group.First());
        var uploadedBytes = completed.Values.Sum(part => part.ByteSize);
        progress(uploadedBytes);
        if (!state.StorageComplete)
        {
            for (var partNumber = 1; partNumber <= state.PartCount; partNumber++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (completed.ContainsKey(partNumber))
                {
                    continue;
                }

                var offset = (partNumber - 1L) * state.PartSize;
                var byteSize = Math.Min(state.PartSize, snapshot.ByteSize - offset);
                await UploadPartAsync(
                    transfer.Candidate.FilePath,
                    upload,
                    partNumber,
                    offset,
                    byteSize,
                    read =>
                    {
                        uploadedBytes += read;
                        progress(Math.Min(snapshot.ByteSize, uploadedBytes));
                    },
                    cancellationToken).ConfigureAwait(false);
                snapshot.AssertUnchanged(transfer.Candidate.FilePath);
            }
        }

        await client.CompleteMultipartAsync(upload, cancellationToken).ConfigureAwait(false);
        progress(snapshot.ByteSize);
    }

    private async Task UploadPartAsync(
        string filePath,
        PreparedUpload upload,
        int partNumber,
        long offset,
        long byteSize,
        Action<int> progress,
        CancellationToken cancellationToken)
    {
        CloudApiException? lastException = null;
        for (var signedUrlAttempt = 0; signedUrlAttempt < 4; signedUrlAttempt++)
        {
            var signedUrl = await client.CreateMultipartPartUrlAsync(
                upload,
                partNumber,
                byteSize,
                cancellationToken).ConfigureAwait(false);
            var response = await RetryPolicy.SendAsync(
                client.UploadHttpClient,
                () =>
                {
                    var segment = new FileSegmentStream(filePath, offset, byteSize);
                    var content = new StreamContent(
                        new ProgressReadStream(segment, limiter, progress),
                        1024 * 1024);
                    content.Headers.ContentLength = byteSize;
                    content.Headers.ContentType =
                        new MediaTypeHeaderValue("application/octet-stream");
                    return new HttpRequestMessage(HttpMethod.Put, signedUrl)
                    {
                        Content = content,
                    };
                },
                requestAttempts,
                cancellationToken).ConfigureAwait(false);
            using (response)
            {
                if (response.IsSuccessStatusCode)
                {
                    return;
                }

                lastException = new CloudApiException(
                    response.StatusCode,
                    "UPLOAD_PART_FAILED",
                    $"The storage upload returned HTTP {(int)response.StatusCode}.",
                    RetryPolicy.RetryAfter(response));
                if (response.StatusCode != HttpStatusCode.Forbidden
                    && !lastException.IsTransient)
                {
                    throw lastException;
                }
            }

            await Task.Delay(
                RetryPolicy.ApplyJitter(lastException.RetryAfter ?? RetryPolicy.Backoff(signedUrlAttempt)),
                cancellationToken).ConfigureAwait(false);
        }

        throw (Exception?)lastException
            ?? new HttpRequestException("The storage upload could not be completed.");
    }

    private static void ValidateState(MultipartState state, long expectedBytes)
    {
        if (state.PartSize < MinimumPartBytes
            || state.PartCount is < 1 or > MaximumParts
            || (expectedBytes + state.PartSize - 1) / state.PartSize != state.PartCount)
        {
            throw new InvalidDataException("The server returned an invalid multipart layout.");
        }
    }

    private static bool IsValidCompletedPart(
        MultipartPart part,
        MultipartState state,
        long expectedBytes)
    {
        if (part.PartNumber < 1 || part.PartNumber > state.PartCount)
        {
            return false;
        }

        var offset = (part.PartNumber - 1L) * state.PartSize;
        return part.ByteSize == Math.Min(state.PartSize, expectedBytes - offset);
    }
}
