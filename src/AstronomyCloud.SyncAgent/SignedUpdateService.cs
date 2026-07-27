using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AstronomyCloud.SyncAgent;

public sealed record SyncUpdateArtifact
{
    [JsonPropertyName("rid")]
    public required string RuntimeIdentifier { get; init; }

    [JsonPropertyName("url")]
    public required Uri Url { get; init; }

    [JsonPropertyName("sha256")]
    public required string Sha256 { get; init; }

    [JsonPropertyName("byteSize")]
    public required long ByteSize { get; init; }
}

public sealed record SyncUpdateManifest
{
    [JsonPropertyName("version")]
    public required string Version { get; init; }

    [JsonPropertyName("publishedAt")]
    public required DateTimeOffset PublishedAt { get; init; }

    [JsonPropertyName("artifacts")]
    public IReadOnlyList<SyncUpdateArtifact> Artifacts { get; init; } = [];
}

internal sealed record SignedUpdateEnvelope
{
    [JsonPropertyName("payload")]
    public required string PayloadBase64 { get; init; }

    [JsonPropertyName("signature")]
    public required string SignatureBase64 { get; init; }
}

internal sealed record GitHubUpdateRelease
{
    [JsonPropertyName("tag_name")]
    public required string TagName { get; init; }

    [JsonPropertyName("draft")]
    public bool Draft { get; init; }

    [JsonPropertyName("assets")]
    public IReadOnlyList<GitHubUpdateAsset> Assets { get; init; } = [];
}

internal sealed record GitHubUpdateAsset
{
    [JsonPropertyName("name")]
    public required string Name { get; init; }

    [JsonPropertyName("browser_download_url")]
    public required Uri DownloadUrl { get; init; }
}

public sealed class SignedUpdateService : IDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = true,
    };

    private readonly HttpClient httpClient;

    public SignedUpdateService(HttpMessageHandler? handler = null)
    {
        httpClient = handler is null
            ? new HttpClient()
            : new HttpClient(handler, disposeHandler: false);
        httpClient.Timeout = TimeSpan.FromMinutes(30);
        httpClient.DefaultRequestHeaders.UserAgent.ParseAdd(
            "AstronomyCloudSyncUpdater/1.0");
    }

    public async Task<SyncUpdateManifest> FetchVerifiedManifestAsync(
        Uri manifestUri,
        string publicKeyPem,
        CancellationToken cancellationToken = default)
    {
        RequireHttps(manifestUri);
        var resolved = await ResolveManifestUriAsync(
            manifestUri,
            cancellationToken).ConfigureAwait(false);
        using var response = await httpClient.GetAsync(
            resolved.Uri,
            HttpCompletionOption.ResponseHeadersRead,
            cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken)
            .ConfigureAwait(false);
        var envelope = await JsonSerializer.DeserializeAsync<SignedUpdateEnvelope>(
                stream,
                JsonOptions,
                cancellationToken)
            .ConfigureAwait(false)
            ?? throw new InvalidDataException("The update manifest envelope is empty.");
        byte[] payload;
        byte[] signature;
        try
        {
            payload = Convert.FromBase64String(envelope.PayloadBase64);
            signature = Convert.FromBase64String(envelope.SignatureBase64);
        }
        catch (FormatException exception)
        {
            throw new InvalidDataException("The update signature encoding is invalid.", exception);
        }

        using var verifier = ECDsa.Create();
        verifier.ImportFromPem(publicKeyPem);
        if (!verifier.VerifyData(
                payload,
                signature,
                HashAlgorithmName.SHA256,
                DSASignatureFormat.Rfc3279DerSequence))
        {
            throw new CryptographicException("The update manifest signature is invalid.");
        }

        var manifest = JsonSerializer.Deserialize<SyncUpdateManifest>(payload, JsonOptions)
            ?? throw new InvalidDataException("The signed update manifest is empty.");
        _ = ParseReleaseVersion(manifest.Version);
        if (resolved.Version is not null
            && !manifest.Version.Equals(resolved.Version, StringComparison.Ordinal))
        {
            throw new InvalidDataException(
                "The signed update version does not match the selected release.");
        }
        foreach (var artifact in manifest.Artifacts)
        {
            RequireHttps(artifact.Url);
            if (artifact.ByteSize <= 0
                || !IsSha256(artifact.Sha256)
                || string.IsNullOrWhiteSpace(artifact.RuntimeIdentifier))
            {
                throw new InvalidDataException("The signed update manifest is invalid.");
            }
        }

        return manifest;
    }

    public async Task<string> StageCurrentPlatformAsync(
        SyncUpdateManifest manifest,
        string destinationDirectory,
        CancellationToken cancellationToken = default)
    {
        var runtimeIdentifier = CurrentRuntimeIdentifier();
        var artifact = manifest.Artifacts.SingleOrDefault(candidate =>
            candidate.RuntimeIdentifier.Equals(
                runtimeIdentifier,
                StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidOperationException(
                "The update does not contain an artifact for this platform.");
        Directory.CreateDirectory(destinationDirectory);
        var destination = Path.Combine(
            Path.GetFullPath(destinationDirectory),
            $"astronomy-cloud-sync-{manifest.Version}-{runtimeIdentifier}"
            + UpdateArtifactExtension(runtimeIdentifier, artifact.Url));
        var temporary = $"{destination}.{Guid.NewGuid():N}.tmp";
        try
        {
            using var response = await httpClient.GetAsync(
                artifact.Url,
                HttpCompletionOption.ResponseHeadersRead,
                cancellationToken).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            await using var input = await response.Content.ReadAsStreamAsync(cancellationToken)
                .ConfigureAwait(false);
            await using var output = new FileStream(
                temporary,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                1024 * 1024,
                FileOptions.Asynchronous | FileOptions.SequentialScan | FileOptions.WriteThrough);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var buffer = new byte[1024 * 1024];
            long byteSize = 0;
            int read;
            while ((read = await input.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
            {
                await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken)
                    .ConfigureAwait(false);
                hash.AppendData(buffer, 0, read);
                checked
                {
                    byteSize += read;
                }
            }

            await output.FlushAsync(cancellationToken).ConfigureAwait(false);
            var checksum = Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
            if (byteSize != artifact.ByteSize
                || !checksum.Equals(artifact.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                throw new CryptographicException(
                    "The downloaded update does not match the signed manifest.");
            }

            File.Move(temporary, destination, overwrite: true);
            if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
            {
                File.SetUnixFileMode(
                    destination,
                    UnixFileMode.UserRead
                    | UnixFileMode.UserWrite
                    | UnixFileMode.UserExecute);
            }

            return destination;
        }
        finally
        {
            if (File.Exists(temporary))
            {
                File.Delete(temporary);
            }
        }
    }

    public void Dispose() => httpClient.Dispose();

    public static bool IsNewerVersion(string candidate, string current) =>
        ParseReleaseVersion(candidate) > ParseReleaseVersion(current);

    private static string CurrentRuntimeIdentifier()
    {
        var os = OperatingSystem.IsWindows()
            ? "win"
            : OperatingSystem.IsMacOS()
                ? "osx"
                : OperatingSystem.IsLinux()
                    ? "linux"
                    : throw new PlatformNotSupportedException();
        var architecture = RuntimeInformation.ProcessArchitecture switch
        {
            Architecture.X64 => "x64",
            Architecture.Arm64 => "arm64",
            _ => throw new PlatformNotSupportedException(
                "Only x64 and arm64 update artifacts are supported."),
        };
        return $"{os}-{architecture}";
    }

    private static bool IsSha256(string value) =>
        value.Length == 64 && value.All(Uri.IsHexDigit);

    private async Task<(Uri Uri, string? Version)> ResolveManifestUriAsync(
        Uri manifestUri,
        CancellationToken cancellationToken)
    {
        if (!manifestUri.Host.Equals(
                "api.github.com",
                StringComparison.OrdinalIgnoreCase)
            || !manifestUri.AbsolutePath.Equals(
                "/repos/Pleiades-Solutions/astronomy-cloud-connectors/releases",
                StringComparison.Ordinal))
        {
            return (manifestUri, null);
        }

        using var response = await httpClient.GetAsync(
            manifestUri,
            HttpCompletionOption.ResponseHeadersRead,
            cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync(
            cancellationToken).ConfigureAwait(false);
        var releases = await JsonSerializer.DeserializeAsync<
                IReadOnlyList<GitHubUpdateRelease>>(
                stream,
                JsonOptions,
                cancellationToken)
            .ConfigureAwait(false)
            ?? throw new InvalidDataException("The update release feed is empty.");
        foreach (var candidate in releases
                     .Where(release => !release.Draft)
                     .Select(release => (
                         Release: release,
                         Version: TryParseReleaseTag(release.TagName)))
                     .Where(candidate => candidate.Version is not null)
                     .OrderByDescending(candidate => candidate.Version))
        {
            var version = candidate.Version!.ToString(3);
            var asset = candidate.Release.Assets.SingleOrDefault(item =>
                item.Name.Equals(
                    "update-manifest.json",
                    StringComparison.Ordinal));
            if (asset is null)
            {
                continue;
            }

            var expected = new Uri(
                $"https://github.com/Pleiades-Solutions/astronomy-cloud-connectors/releases/download/v{version}/update-manifest.json");
            if (asset.DownloadUrl != expected)
            {
                throw new InvalidDataException(
                    "The update release feed contains an unexpected manifest URL.");
            }

            return (asset.DownloadUrl, version);
        }

        throw new InvalidDataException(
            "No published Astronomy Cloud update manifest is available.");
    }

    private static Version ParseReleaseVersion(string value)
    {
        if (!Version.TryParse(value, out var version)
            || version.Major < 0
            || version.Minor < 0
            || version.Build < 0
            || version.Revision >= 0)
        {
            throw new InvalidDataException(
                "Update versions must contain exactly three numeric parts.");
        }

        return version;
    }

    private static Version? TryParseReleaseTag(string value) =>
        value.StartsWith('v')
        && Version.TryParse(value[1..], out var version)
        && version.Build >= 0
        && version.Revision < 0
            ? version
            : null;

    private static string UpdateArtifactExtension(string runtimeIdentifier, Uri uri)
    {
        var expected = runtimeIdentifier.StartsWith("win-", StringComparison.Ordinal)
            ? ".msi"
            : runtimeIdentifier.StartsWith("osx-", StringComparison.Ordinal)
                ? ".dmg"
                : runtimeIdentifier.StartsWith("linux-", StringComparison.Ordinal)
                    ? ".deb"
                    : throw new PlatformNotSupportedException();
        if (!Path.GetExtension(uri.AbsolutePath).Equals(
                expected,
                StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException(
                "The update artifact format does not match the current platform.");
        }

        return expected;
    }

    private static void RequireHttps(Uri uri)
    {
        if (!uri.IsAbsoluteUri
            || !uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("Update resources must use HTTPS.");
        }
    }
}
