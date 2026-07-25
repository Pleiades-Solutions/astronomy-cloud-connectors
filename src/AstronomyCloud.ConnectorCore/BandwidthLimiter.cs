namespace AstronomyCloud.ConnectorCore;

public sealed class BandwidthLimiter
{
    private readonly long bytesPerSecond;
    private readonly SemaphoreSlim gate = new(1, 1);
    private DateTimeOffset scheduledAt = DateTimeOffset.MinValue;

    public BandwidthLimiter(long bytesPerSecond)
    {
        if (bytesPerSecond < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(bytesPerSecond));
        }

        this.bytesPerSecond = bytesPerSecond;
    }

    public bool IsLimited => bytesPerSecond > 0;

    public async ValueTask WaitAsync(int bytes, CancellationToken cancellationToken)
    {
        if (bytesPerSecond == 0 || bytes <= 0)
        {
            return;
        }

        TimeSpan wait;
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var now = DateTimeOffset.UtcNow;
            var start = scheduledAt > now ? scheduledAt : now;
            wait = start - now;
            scheduledAt = start.AddSeconds(bytes / (double)bytesPerSecond);
        }
        finally
        {
            gate.Release();
        }

        if (wait > TimeSpan.Zero)
        {
            await Task.Delay(wait, cancellationToken).ConfigureAwait(false);
        }
    }
}
