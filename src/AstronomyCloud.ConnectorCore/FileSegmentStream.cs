namespace AstronomyCloud.ConnectorCore;

internal sealed class FileSegmentStream : Stream
{
    private readonly FileStream stream;
    private readonly long length;
    private long position;

    public FileSegmentStream(string filePath, long offset, long length)
    {
        if (offset < 0 || length <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(offset));
        }

        stream = new FileStream(
            filePath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete,
            1024 * 1024,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        if (offset + length > stream.Length)
        {
            stream.Dispose();
            throw new SourceChangedException();
        }

        stream.Position = offset;
        this.length = length;
    }

    public override bool CanRead => true;

    public override bool CanSeek => false;

    public override bool CanWrite => false;

    public override long Length => length;

    public override long Position
    {
        get => position;
        set => throw new NotSupportedException();
    }

    public override int Read(byte[] buffer, int offset, int count)
    {
        var remaining = length - position;
        if (remaining <= 0)
        {
            return 0;
        }

        var read = stream.Read(buffer, offset, (int)Math.Min(count, remaining));
        position += read;
        return read;
    }

    public override async ValueTask<int> ReadAsync(
        Memory<byte> buffer,
        CancellationToken cancellationToken = default)
    {
        var remaining = length - position;
        if (remaining <= 0)
        {
            return 0;
        }

        var read = await stream.ReadAsync(
            buffer[..(int)Math.Min(buffer.Length, remaining)],
            cancellationToken).ConfigureAwait(false);
        position += read;
        return read;
    }

    public override void Flush()
    {
    }

    public override Task FlushAsync(CancellationToken cancellationToken) =>
        Task.CompletedTask;

    public override long Seek(long offset, SeekOrigin origin) =>
        throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) =>
        throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            stream.Dispose();
        }

        base.Dispose(disposing);
    }

    public override async ValueTask DisposeAsync()
    {
        await stream.DisposeAsync().ConfigureAwait(false);
        await base.DisposeAsync().ConfigureAwait(false);
    }
}

internal sealed class ProgressReadStream : Stream
{
    private readonly Stream inner;
    private readonly BandwidthLimiter limiter;
    private readonly Action<int> onRead;

    public ProgressReadStream(Stream inner, BandwidthLimiter limiter, Action<int> onRead)
    {
        this.inner = inner;
        this.limiter = limiter;
        this.onRead = onRead;
    }

    public override bool CanRead => inner.CanRead;

    public override bool CanSeek => false;

    public override bool CanWrite => false;

    public override long Length => inner.Length;

    public override long Position
    {
        get => inner.Position;
        set => throw new NotSupportedException();
    }

    public override int Read(byte[] buffer, int offset, int count)
    {
        var read = inner.Read(buffer, offset, count);
        if (read > 0)
        {
            limiter.WaitAsync(read, CancellationToken.None).AsTask().GetAwaiter().GetResult();
            onRead(read);
        }

        return read;
    }

    public override async ValueTask<int> ReadAsync(
        Memory<byte> buffer,
        CancellationToken cancellationToken = default)
    {
        var read = await inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
        if (read > 0)
        {
            await limiter.WaitAsync(read, cancellationToken).ConfigureAwait(false);
            onRead(read);
        }

        return read;
    }

    public override void Flush() => inner.Flush();

    public override Task FlushAsync(CancellationToken cancellationToken) =>
        inner.FlushAsync(cancellationToken);

    public override long Seek(long offset, SeekOrigin origin) =>
        throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) =>
        throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            inner.Dispose();
        }

        base.Dispose(disposing);
    }

    public override async ValueTask DisposeAsync()
    {
        await inner.DisposeAsync().ConfigureAwait(false);
        await base.DisposeAsync().ConfigureAwait(false);
    }
}
