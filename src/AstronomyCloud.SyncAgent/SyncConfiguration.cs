using System.Reflection;
using System.Text.Json.Serialization;
using AstronomyCloud.ConnectorCore;

namespace AstronomyCloud.SyncAgent;

public sealed record SyncRootConfiguration
{
    public required string Id { get; init; }

    public required string Path { get; init; }

    public bool Enabled { get; init; } = true;

    public ImportDestination? Destination { get; init; }

    public IReadOnlyList<string> IncludedExtensions { get; init; } = [];

    public IReadOnlyList<string> ExcludedExtensions { get; init; } = [];
}

public sealed record SyncAgentConfiguration
{
    public int SchemaVersion { get; init; } = 1;

    public Uri BaseUri { get; init; } = new("https://cloud.astronomy.store");

    public string DeviceName { get; init; } = Environment.MachineName;

    [JsonConverter(typeof(JsonStringEnumConverter))]
    public ConnectorConnectionType ConnectionType { get; init; } =
        ConnectorConnectionType.SyncAgent;

    public string? ClientVersion { get; init; }

    public long BandwidthBytesPerSecond { get; init; }

    public int UploadWorkerCount { get; init; } = 2;

    public TimeSpan StabilityWindow { get; init; } = TimeSpan.FromSeconds(15);

    public TimeSpan ReconciliationInterval { get; init; } = TimeSpan.FromMinutes(5);

    public Uri? UpdateManifestUri { get; init; } = SyncReleaseDefaults.UpdateManifestUri;

    public string? UpdatePublicKeyPem { get; init; } = SyncReleaseDefaults.UpdatePublicKeyPem;

    public IReadOnlyList<SyncRootConfiguration> Roots { get; init; } = [];
}

internal static class SyncReleaseDefaults
{
    private const string PublicKeyResourceName =
        "AstronomyCloud.SyncAgent.connector-update-public-key.pem";

    public static Uri UpdateManifestUri { get; } = ReadUpdateManifestUri();

    public static string? UpdatePublicKeyPem { get; } = ReadEmbeddedPublicKey();

    private static Uri ReadUpdateManifestUri()
    {
        var value = typeof(SyncReleaseDefaults).Assembly
            .GetCustomAttributes<AssemblyMetadataAttribute>()
            .SingleOrDefault(metadata =>
                metadata.Key.Equals(
                    "ConnectorUpdateManifestUrl",
                    StringComparison.Ordinal))
            ?.Value;
        return Uri.TryCreate(value, UriKind.Absolute, out var configured)
            && configured.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
                ? configured
                : new Uri(
                    "https://github.com/Pleiades-Solutions/astronomy-cloud-connectors/releases/latest/download/update-manifest.json");
    }

    private static string? ReadEmbeddedPublicKey()
    {
        using var stream = typeof(SyncReleaseDefaults).Assembly.GetManifestResourceStream(
            PublicKeyResourceName);
        if (stream is null)
        {
            return null;
        }

        using var reader = new StreamReader(stream);
        var value = reader.ReadToEnd().Trim();
        return value.Length == 0 ? null : value;
    }
}

internal static class SyncExtensionFilters
{
    public static IReadOnlyList<string> Normalize(IEnumerable<string>? extensions) =>
        (extensions ?? [])
        .Where(extension => !string.IsNullOrWhiteSpace(extension))
        .Select(extension => extension.Trim().TrimStart('.').ToLowerInvariant())
        .Where(extension => extension.Length > 0)
        .Distinct(StringComparer.OrdinalIgnoreCase)
        .Order(StringComparer.OrdinalIgnoreCase)
        .ToArray();

    public static ImportCapabilities Apply(
        ImportCapabilities capabilities,
        IEnumerable<string>? includedExtensions,
        IEnumerable<string>? excludedExtensions,
        bool validate)
    {
        var included = Normalize(includedExtensions);
        var excluded = Normalize(excludedExtensions);
        if (included.Intersect(excluded, StringComparer.OrdinalIgnoreCase).Any())
        {
            throw new InvalidDataException(
                "An extension cannot be both included and excluded.");
        }

        if (validate)
        {
            if (capabilities.SupportedExtensions.Count == 0
                && (included.Count > 0 || excluded.Count > 0))
            {
                throw new InvalidOperationException(
                    "Server import capabilities are unavailable.");
            }

            var unsupported = included
                .Concat(excluded)
                .Where(extension =>
                    !capabilities.SupportedExtensions.Contains(extension))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            if (unsupported.Length > 0)
            {
                throw new InvalidDataException(
                    "Every extension filter must be supported by Astronomy Cloud.");
            }
        }

        var selected = included.Count == 0
            ? capabilities.SupportedExtensions
            : new HashSet<string>(
                included.Where(capabilities.SupportedExtensions.Contains),
                StringComparer.OrdinalIgnoreCase);
        return new ImportCapabilities(
            new HashSet<string>(
                selected.Except(excluded, StringComparer.OrdinalIgnoreCase),
                StringComparer.OrdinalIgnoreCase),
            capabilities.MaximumFileBytes);
    }
}
