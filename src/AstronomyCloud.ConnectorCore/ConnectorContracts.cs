using System.Text.Json;
using System.Text.Json.Serialization;

namespace AstronomyCloud.ConnectorCore;

public enum ConnectorConnectionType
{
    NinaPlugin,
    SyncAgent,
    Cli,
    Docker,
    PythonPackage,
    AstropyPackage,
    JupyterExtension,
    Ds9Plugin,
    CartaPlugin,
    SirilPlugin,
    PixInsightPlugin,
}

public static class ConnectorConnectionTypeExtensions
{
    public static string ToWireValue(this ConnectorConnectionType connectionType) =>
        connectionType switch
        {
            ConnectorConnectionType.NinaPlugin => "NINA_PLUGIN",
            ConnectorConnectionType.SyncAgent => "SYNC_AGENT",
            ConnectorConnectionType.Cli => "CLI",
            ConnectorConnectionType.Docker => "DOCKER",
            ConnectorConnectionType.PythonPackage => "PYTHON_PACKAGE",
            ConnectorConnectionType.AstropyPackage => "ASTROPY_PACKAGE",
            ConnectorConnectionType.JupyterExtension => "JUPYTER_EXTENSION",
            ConnectorConnectionType.Ds9Plugin => "DS9_PLUGIN",
            ConnectorConnectionType.CartaPlugin => "CARTA_PLUGIN",
            ConnectorConnectionType.SirilPlugin => "SIRIL_PLUGIN",
            ConnectorConnectionType.PixInsightPlugin => "PIXINSIGHT_PLUGIN",
            _ => throw new ArgumentOutOfRangeException(nameof(connectionType)),
        };
}

public static class ConnectorApiRoutes
{
    public const string ApiPrefix = "/api/cloud";
    public const string DeviceAuthorizations = $"{ApiPrefix}/connections/device-authorizations";
    public const string Token = $"{ApiPrefix}/connections/token";
    public const string Connections = $"{ApiPrefix}/connections";
    public const string Heartbeat = $"{ApiPrefix}/connections/heartbeat";
    public const string ImportsPrepare = $"{ApiPrefix}/imports/prepare";
    public const string IngestionBatches = $"{ApiPrefix}/ingestion-batches";
    public const string Projects = $"{ApiPrefix}/projects";
    public const string Capabilities = $"{ApiPrefix}/capabilities";

    public static string MultipartState(string tusUrl) => $"{tusUrl.TrimEnd('/')}/multipart";

    public static string MultipartPart(string tusUrl, int partNumber) =>
        $"{tusUrl.TrimEnd('/')}/multipart/parts/{partNumber}";

    public static string MultipartComplete(string tusUrl) =>
        $"{tusUrl.TrimEnd('/')}/multipart/complete";

    public static string FinalizeUpload(string tusUrl) => $"{tusUrl.TrimEnd('/')}/finalize";

    public static string CloseIngestionBatch(string batchId) =>
        $"{IngestionBatches}/{Uri.EscapeDataString(batchId)}/close";
}

public sealed record ConnectorClientOptions
{
    public required Uri BaseUri { get; init; }

    public ConnectorConnectionType ConnectionType { get; init; } =
        ConnectorConnectionType.SyncAgent;

    public required string DeviceName { get; init; }

    public string? Platform { get; init; } =
        System.Runtime.InteropServices.RuntimeInformation.OSDescription;

    public string? ClientVersion { get; init; }

    public string CredentialKey { get; init; } = "default";

    public ISecureCredentialStore? CredentialStore { get; init; }

    public HttpMessageHandler? HttpMessageHandler { get; init; }

    public TimeSpan RequestTimeout { get; init; } = TimeSpan.FromMinutes(2);

    public int MaximumRequestAttempts { get; init; } = 5;
}

public sealed record DeviceAuthorization
{
    [JsonPropertyName("deviceCode")]
    public required string DeviceCode { get; init; }

    [JsonPropertyName("userCode")]
    public required string UserCode { get; init; }

    [JsonPropertyName("verificationUri")]
    public required string VerificationUri { get; init; }

    [JsonPropertyName("verificationUriComplete")]
    public string? VerificationUriComplete { get; init; }

    [JsonPropertyName("expiresAt")]
    public required DateTimeOffset ExpiresAt { get; init; }

    [JsonPropertyName("intervalSeconds")]
    public int IntervalSeconds { get; init; } = 5;
}

public sealed record DeviceAuthorizationFlow(
    DeviceAuthorization Authorization,
    DateTimeOffset ExpiresAt);

public sealed record ConnectorCredentials
{
    [JsonPropertyName("accessToken")]
    public required string AccessToken { get; init; }

    [JsonPropertyName("tokenType")]
    public string TokenType { get; init; } = "Bearer";

    [JsonPropertyName("refreshToken")]
    public required string RefreshToken { get; init; }

    [JsonPropertyName("scope")]
    public string Scope { get; init; } = string.Empty;

    [JsonPropertyName("expiresAt")]
    public required DateTimeOffset ExpiresAt { get; init; }
}

internal sealed record ConnectorTokenResponse
{
    [JsonPropertyName("accessToken")]
    public required string AccessToken { get; init; }

    [JsonPropertyName("tokenType")]
    public string TokenType { get; init; } = "Bearer";

    [JsonPropertyName("expiresIn")]
    public int ExpiresIn { get; init; } = 3600;

    [JsonPropertyName("refreshToken")]
    public required string RefreshToken { get; init; }

    [JsonPropertyName("scope")]
    public string Scope { get; init; } = string.Empty;

    public ConnectorCredentials ToCredentials(DateTimeOffset now) => new()
    {
        AccessToken = AccessToken,
        TokenType = TokenType,
        RefreshToken = RefreshToken,
        Scope = Scope,
        ExpiresAt = now.AddSeconds(Math.Max(30, ExpiresIn)),
    };
}

public sealed record ImportDestination
{
    [JsonPropertyName("projectId")]
    public string? ProjectId { get; init; }

    [JsonPropertyName("sessionId")]
    public string? SessionId { get; init; }
}

public sealed record ImportSourceDescriptor
{
    [JsonPropertyName("key")]
    public required string Key { get; init; }

    [JsonPropertyName("type")]
    public required string Type { get; init; }

    [JsonPropertyName("relativePath")]
    public required string RelativePath { get; init; }

    [JsonPropertyName("name")]
    public required string Name { get; init; }

    [JsonPropertyName("byteSize")]
    public required string ByteSize { get; init; }

    [JsonPropertyName("modifiedAt")]
    public DateTimeOffset? ModifiedAt { get; init; }

    [JsonPropertyName("mediaType")]
    public string? MediaType { get; init; }

    [JsonPropertyName("checksumSha256")]
    public required string ChecksumSha256 { get; init; }

    [JsonPropertyName("captureMetadata")]
    public JsonElement? CaptureMetadata { get; init; }

    [JsonPropertyName("targetName")]
    public string? TargetName { get; init; }

    [JsonPropertyName("projectKind")]
    public string? ProjectKind { get; init; }

    [JsonPropertyName("observedAt")]
    public DateTimeOffset? ObservedAt { get; init; }

    [JsonPropertyName("frameType")]
    public string? FrameType { get; init; }

    [JsonPropertyName("sidecarMetadata")]
    public IReadOnlyDictionary<string, object?>? SidecarMetadata { get; init; }
}

public sealed record PrepareImportRequest
{
    [JsonPropertyName("source")]
    public required ImportSourceDescriptor Source { get; init; }

    [JsonPropertyName("destination")]
    public ImportDestination? Destination { get; init; }

    [JsonPropertyName("ingestion")]
    public IngestionSelection? Ingestion { get; init; }
}

public sealed record IngestionSelection
{
    [JsonPropertyName("batchId")]
    public string? BatchId { get; init; }

    [JsonPropertyName("streamKey")]
    public string? StreamKey { get; init; }
}

public sealed record PreparedUpload
{
    [JsonPropertyName("assetId")]
    public required string AssetId { get; init; }

    [JsonPropertyName("uploadId")]
    public required string UploadId { get; init; }

    [JsonPropertyName("tusUrl")]
    public required string TusUrl { get; init; }

    [JsonPropertyName("expectedBytes")]
    public required string ExpectedBytes { get; init; }

    [JsonPropertyName("expiresAt")]
    public required DateTimeOffset ExpiresAt { get; init; }

    [JsonPropertyName("uploadToken")]
    public required string UploadToken { get; init; }

    [JsonPropertyName("ingestionBatchId")]
    public string? IngestionBatchId { get; init; }

    [JsonPropertyName("headers")]
    public IReadOnlyDictionary<string, string> Headers { get; init; } =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
}

public sealed record ImportPreparation
{
    [JsonPropertyName("state")]
    public required string State { get; init; }

    [JsonPropertyName("deduplicated")]
    public bool Deduplicated { get; init; }

    [JsonPropertyName("destination")]
    public ImportDestination? Destination { get; init; }

    [JsonPropertyName("source")]
    public JsonElement? Source { get; init; }

    [JsonPropertyName("upload")]
    public PreparedUpload? Upload { get; init; }

    [JsonPropertyName("assetId")]
    public string? AssetId { get; init; }

    [JsonPropertyName("ingestionBatchId")]
    public string? IngestionBatchId { get; init; }
}

internal sealed record PrepareImportResponse
{
    [JsonPropertyName("preparation")]
    public required ImportPreparation Preparation { get; init; }
}

public sealed record MultipartPart
{
    [JsonPropertyName("partNumber")]
    public int PartNumber { get; init; }

    [JsonPropertyName("etag")]
    public string Etag { get; init; } = string.Empty;

    [JsonPropertyName("byteSize")]
    public long ByteSize { get; init; }
}

public sealed record MultipartState
{
    [JsonPropertyName("partSize")]
    public long PartSize { get; init; }

    [JsonPropertyName("partCount")]
    public int PartCount { get; init; }

    [JsonPropertyName("parts")]
    public IReadOnlyList<MultipartPart> Parts { get; init; } = [];

    [JsonPropertyName("storageComplete")]
    public bool StorageComplete { get; init; }

    [JsonPropertyName("expiresAt")]
    public DateTimeOffset ExpiresAt { get; init; }
}

internal sealed record MultipartStateResponse
{
    [JsonPropertyName("state")]
    public required MultipartState State { get; init; }
}

internal sealed record UploadPartUrlResponse
{
    [JsonPropertyName("url")]
    public required string Url { get; init; }

    [JsonPropertyName("expiresAt")]
    public DateTimeOffset ExpiresAt { get; init; }
}

public sealed record UploadFinalization
{
    [JsonPropertyName("assetId")]
    public required string AssetId { get; init; }

    [JsonPropertyName("inspectionJobId")]
    public string? InspectionJobId { get; init; }
}

public sealed record CloudProjectSummary
{
    [JsonPropertyName("id")]
    public required string Id { get; init; }

    [JsonPropertyName("name")]
    public required string Name { get; init; }

    [JsonPropertyName("kind")]
    public required string Kind { get; init; }

    [JsonPropertyName("targetName")]
    public string? TargetName { get; init; }

    [JsonPropertyName("systemRole")]
    public string? SystemRole { get; init; }
}

internal sealed record ProjectsResponse
{
    [JsonPropertyName("projects")]
    public IReadOnlyList<CloudProjectSummary> Projects { get; init; } = [];
}

public sealed record ImportCapabilities(
    IReadOnlySet<string> SupportedExtensions,
    long? MaximumFileBytes);

public sealed record ConnectorHeartbeat
{
    [JsonPropertyName("clientVersion")]
    public string? ClientVersion { get; init; }

    [JsonPropertyName("state")]
    public JsonElement? State { get; init; }
}
