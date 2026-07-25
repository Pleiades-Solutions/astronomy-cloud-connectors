using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace AstronomyCloud.ConnectorCore;

public sealed class RestrictedFileCredentialStore : ISecureCredentialStore
{
    private readonly string path;
    private readonly SemaphoreSlim gate = new(1, 1);

    public RestrictedFileCredentialStore(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            throw new ArgumentException("A credential file path is required.", nameof(path));
        }

        this.path = Path.GetFullPath(path);
    }

    public async Task<string?> ReadAsync(
        string key,
        CancellationToken cancellationToken = default)
    {
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var values = await ReadAllAsync(cancellationToken).ConfigureAwait(false);
            return values.GetValueOrDefault(KeyHash(key));
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task WriteAsync(
        string key,
        string value,
        CancellationToken cancellationToken = default)
    {
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var values = await ReadAllAsync(cancellationToken).ConfigureAwait(false);
            values[KeyHash(key)] = value;
            await WriteAllAsync(values, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task DeleteAsync(
        string key,
        CancellationToken cancellationToken = default)
    {
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var values = await ReadAllAsync(cancellationToken).ConfigureAwait(false);
            if (values.Remove(KeyHash(key)))
            {
                await WriteAllAsync(values, cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<Dictionary<string, string>> ReadAllAsync(
        CancellationToken cancellationToken)
    {
        if (!File.Exists(path))
        {
            return new Dictionary<string, string>(StringComparer.Ordinal);
        }

        await using var stream = new FileStream(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            16 * 1024,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        return await JsonSerializer.DeserializeAsync<Dictionary<string, string>>(
                stream,
                ConnectorJson.Options,
                cancellationToken)
            .ConfigureAwait(false)
            ?? new Dictionary<string, string>(StringComparer.Ordinal);
    }

    private async Task WriteAllAsync(
        Dictionary<string, string> values,
        CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(
            Path.GetDirectoryName(path)
            ?? throw new InvalidOperationException("The credential file has no parent directory."));
        var temporaryPath = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            await using (var stream = new FileStream(
                             temporaryPath,
                             FileMode.CreateNew,
                             FileAccess.Write,
                             FileShare.None,
                             16 * 1024,
                             FileOptions.Asynchronous | FileOptions.WriteThrough))
            {
                await JsonSerializer.SerializeAsync(
                    stream,
                    values,
                    ConnectorJson.Options,
                    cancellationToken).ConfigureAwait(false);
                await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
            }

            RestrictPermissions(temporaryPath);
            File.Move(temporaryPath, path, overwrite: true);
            RestrictPermissions(path);
        }
        finally
        {
            if (File.Exists(temporaryPath))
            {
                File.Delete(temporaryPath);
            }
        }
    }

    private static string KeyHash(string key) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key))).ToLowerInvariant();

    private static void RestrictPermissions(string filePath)
    {
        if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
        {
            File.SetUnixFileMode(
                filePath,
                UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
    }
}

public sealed class EnvironmentSeededCredentialStore : ISecureCredentialStore
{
    private readonly ISecureCredentialStore inner;
    private readonly string environmentVariable;

    public EnvironmentSeededCredentialStore(
        ISecureCredentialStore inner,
        string environmentVariable = "ASTRONOMY_CLOUD_CREDENTIALS_JSON")
    {
        this.inner = inner;
        this.environmentVariable = environmentVariable;
    }

    public async Task<string?> ReadAsync(
        string key,
        CancellationToken cancellationToken = default)
    {
        var persisted = await inner.ReadAsync(key, cancellationToken).ConfigureAwait(false);
        if (persisted is not null)
        {
            return persisted;
        }

        var seeded = Environment.GetEnvironmentVariable(environmentVariable);
        if (string.IsNullOrWhiteSpace(seeded))
        {
            return null;
        }

        await inner.WriteAsync(key, seeded, cancellationToken).ConfigureAwait(false);
        return seeded;
    }

    public Task WriteAsync(
        string key,
        string value,
        CancellationToken cancellationToken = default) =>
        inner.WriteAsync(key, value, cancellationToken);

    public Task DeleteAsync(
        string key,
        CancellationToken cancellationToken = default) =>
        inner.DeleteAsync(key, cancellationToken);
}
