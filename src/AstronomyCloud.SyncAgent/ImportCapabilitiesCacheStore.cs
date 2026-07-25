using System.Text.Json;
using System.Text.Json.Serialization;
using AstronomyCloud.ConnectorCore;

namespace AstronomyCloud.SyncAgent;

internal sealed class ImportCapabilitiesCacheStore
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly string path;
    private readonly SemaphoreSlim gate = new(1, 1);

    public ImportCapabilitiesCacheStore(string? path = null)
    {
        this.path = Path.GetFullPath(path ?? AgentPaths.ImportCapabilitiesPath);
    }

    public async Task<ImportCapabilities?> LoadAsync(
        Uri baseUri,
        CancellationToken cancellationToken = default)
    {
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!File.Exists(path))
            {
                return null;
            }

            try
            {
                await using var stream = File.OpenRead(path);
                var cached = await JsonSerializer.DeserializeAsync<CachedImportCapabilities>(
                        stream,
                        JsonOptions,
                        cancellationToken)
                    .ConfigureAwait(false);
                if (cached is null
                    || !string.Equals(
                        cached.Endpoint,
                        EndpointKey(baseUri),
                        StringComparison.OrdinalIgnoreCase))
                {
                    return null;
                }

                var extensions = NormalizeExtensions(cached.SupportedExtensions);
                if (extensions.Count == 0
                    || cached.MaximumFileBytes is <= 0)
                {
                    return null;
                }

                return new ImportCapabilities(extensions, cached.MaximumFileBytes);
            }
            catch (Exception exception) when (
                exception is IOException or JsonException or UnauthorizedAccessException)
            {
                return null;
            }
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task SaveAsync(
        Uri baseUri,
        ImportCapabilities capabilities,
        CancellationToken cancellationToken = default)
    {
        var extensions = NormalizeExtensions(capabilities.SupportedExtensions);
        if (extensions.Count == 0)
        {
            throw new InvalidDataException(
                "Import capabilities cannot be cached without supported extensions.");
        }

        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            Directory.CreateDirectory(
                Path.GetDirectoryName(path)
                ?? throw new InvalidOperationException(
                    "The import capabilities cache has no parent directory."));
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
                            new CachedImportCapabilities
                            {
                                Endpoint = EndpointKey(baseUri),
                                SupportedExtensions = extensions.Order().ToArray(),
                                MaximumFileBytes = capabilities.MaximumFileBytes,
                                RefreshedAt = DateTimeOffset.UtcNow,
                            },
                            JsonOptions,
                            cancellationToken)
                        .ConfigureAwait(false);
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
        finally
        {
            gate.Release();
        }
    }

    private static HashSet<string> NormalizeExtensions(IEnumerable<string> extensions) =>
        new(
            extensions
                .Where(extension => !string.IsNullOrWhiteSpace(extension))
                .Select(extension => extension.Trim().TrimStart('.').ToLowerInvariant())
                .Where(extension => extension.Length > 0),
            StringComparer.OrdinalIgnoreCase);

    private static string EndpointKey(Uri baseUri) =>
        $"{baseUri.GetLeftPart(UriPartial.Authority)}{baseUri.AbsolutePath.TrimEnd('/')}";

    private static void RestrictPermissions(string filePath)
    {
        if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
        {
            File.SetUnixFileMode(
                filePath,
                UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
    }

    private sealed record CachedImportCapabilities
    {
        public required string Endpoint { get; init; }

        public IReadOnlyList<string> SupportedExtensions { get; init; } = [];

        public long? MaximumFileBytes { get; init; }

        public DateTimeOffset RefreshedAt { get; init; }
    }
}
