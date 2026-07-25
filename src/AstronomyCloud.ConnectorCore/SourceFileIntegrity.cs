using System.Buffers;
using System.Security.Cryptography;

namespace AstronomyCloud.ConnectorCore;

internal sealed record SourceFileSnapshot(long ByteSize, DateTime LastWriteTimeUtc)
{
    public static SourceFileSnapshot Capture(string filePath)
    {
        var file = new FileInfo(filePath);
        if (!file.Exists)
        {
            throw new FileNotFoundException("The queued source file is unavailable.", filePath);
        }

        if ((file.Attributes & FileAttributes.ReparsePoint) != 0 || file.LinkTarget is not null)
        {
            throw new InvalidDataException("Symbolic links cannot be uploaded.");
        }

        return new SourceFileSnapshot(file.Length, file.LastWriteTimeUtc);
    }

    public void AssertUnchanged(string filePath)
    {
        var current = Capture(filePath);
        if (current != this)
        {
            throw new SourceChangedException();
        }
    }
}

public sealed class SourceChangedException : IOException
{
    public SourceChangedException()
        : base("The source changed while it was being read.")
    {
    }
}

internal static class SourceFileIntegrity
{
    private const int BufferBytes = 1024 * 1024;

    public static async Task<string> ComputeSha256Async(
        string filePath,
        SourceFileSnapshot snapshot,
        CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(
            filePath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete,
            BufferBytes,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        if (stream.Length != snapshot.ByteSize)
        {
            throw new SourceChangedException();
        }

        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = ArrayPool<byte>.Shared.Rent(BufferBytes);
        try
        {
            int read;
            while ((read = await stream.ReadAsync(
                       buffer.AsMemory(0, buffer.Length),
                       cancellationToken).ConfigureAwait(false)) > 0)
            {
                hash.AppendData(buffer, 0, read);
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(buffer.AsSpan());
            ArrayPool<byte>.Shared.Return(buffer);
        }

        snapshot.AssertUnchanged(filePath);
        return Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
    }
}
