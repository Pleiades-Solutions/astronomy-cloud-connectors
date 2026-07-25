using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AstronomyCloud.ConnectorCore;

public enum TransferState
{
    Pending,
    Hashing,
    Preparing,
    Uploading,
    Finalizing,
    Retry,
    Paused,
    Completed,
    Failed,
    Superseded,
}

public sealed record UploadCandidate
{
    public required string FilePath { get; init; }

    public required string SourceKey { get; init; }

    public required string SourceType { get; init; }

    public required string RelativePath { get; init; }

    public required string Name { get; init; }

    public required long ByteSize { get; init; }

    public required DateTimeOffset ModifiedAt { get; init; }

    public string? MediaType { get; init; }

    public JsonElement? CaptureMetadata { get; init; }

    public string? TargetName { get; init; }

    public string? ProjectKind { get; init; }

    public DateTimeOffset? ObservedAt { get; init; }

    public string? FrameType { get; init; }

    public IReadOnlyDictionary<string, object?>? SidecarMetadata { get; init; }

    public ImportDestination? Destination { get; init; }

    public bool VerifyContentOnDuplicate { get; init; } = true;

    public bool CreateVerificationTransferOnDuplicate { get; init; } = true;

    [JsonIgnore]
    public string ImportMetadataKey => CreateImportMetadataKey(includeSidecar: true);

    [JsonIgnore]
    public string ImportMetadataKeyWithoutSidecar =>
        CreateImportMetadataKey(includeSidecar: false);

    [JsonIgnore]
    public bool HasAcquisitionSidecar =>
        SidecarMetadata?.Keys.Any(key =>
            !key.Equals("utcOffsetMinutes", StringComparison.OrdinalIgnoreCase)) == true;

    [JsonIgnore]
    public string RevisionKey
    {
        get
        {
            var source = string.Join(
                "\n",
                SourceType,
                SourceKey,
                ByteSize.ToString(System.Globalization.CultureInfo.InvariantCulture),
                ModifiedAt.UtcDateTime.Ticks.ToString(
                    System.Globalization.CultureInfo.InvariantCulture),
                ImportMetadataKey);
            return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(source)))
                .ToLowerInvariant();
        }
    }

    public static UploadCandidate FromFile(
        string filePath,
        string sourceKey,
        string sourceType,
        string? relativePath = null,
        ImportDestination? destination = null)
    {
        var fullPath = Path.GetFullPath(filePath);
        var file = new FileInfo(fullPath);
        if (!file.Exists)
        {
            throw new FileNotFoundException("The source file does not exist.", fullPath);
        }

        return new UploadCandidate
        {
            FilePath = fullPath,
            SourceKey = sourceKey,
            SourceType = sourceType,
            RelativePath = NormalizeRelativePath(relativePath ?? file.Name),
            Name = file.Name,
            ByteSize = file.Length,
            ModifiedAt = file.LastWriteTimeUtc,
            MediaType = MediaTypeFor(file.Extension),
            ObservedAt = file.LastWriteTimeUtc,
            Destination = destination,
        };
    }

    internal ImportSourceDescriptor ToSourceDescriptor(string checksumSha256) => new()
    {
        Key = SourceKey,
        Type = SourceType,
        RelativePath = NormalizeRelativePath(RelativePath),
        Name = Name,
        ByteSize = ByteSize.ToString(System.Globalization.CultureInfo.InvariantCulture),
        ModifiedAt = ModifiedAt,
        MediaType = MediaType,
        ChecksumSha256 = checksumSha256,
        CaptureMetadata = CaptureMetadata,
        TargetName = TargetName,
        ProjectKind = ProjectKind,
        ObservedAt = ObservedAt,
        FrameType = FrameType,
        SidecarMetadata = SidecarMetadata,
    };

    private static string NormalizeRelativePath(string value) =>
        value.Replace('\\', '/').TrimStart('/');

    private string CreateImportMetadataKey(bool includeSidecar)
    {
        var normalizedSidecar = !includeSidecar || SidecarMetadata is null
            ? null
            : SidecarMetadata
                .OrderBy(pair => pair.Key, StringComparer.Ordinal)
                .ToDictionary(
                    pair => pair.Key,
                    pair => pair.Value,
                    StringComparer.Ordinal);
        var payload = JsonSerializer.SerializeToUtf8Bytes(
            new
            {
                CaptureMetadata,
                TargetName,
                ProjectKind,
                ObservedAt = ObservedAt?.ToUniversalTime(),
                FrameType,
                SidecarMetadata = normalizedSidecar,
                Destination,
            },
            ConnectorJson.Options);
        return Convert.ToHexString(SHA256.HashData(payload)).ToLowerInvariant();
    }

    private static string? MediaTypeFor(string extension) =>
        extension.ToLowerInvariant() switch
        {
            ".avi" => "video/x-msvideo",
            ".ser" => "application/x-ser",
            ".tif" or ".tiff" => "image/tiff",
            ".fits" or ".fit" or ".fts" => "image/fits",
            ".xisf" => "application/x-xisf",
            _ => "application/octet-stream",
        };
}

public sealed record TransferRecord
{
    public required string Id { get; init; }

    public required string RevisionKey { get; init; }

    public required UploadCandidate Candidate { get; init; }

    public TransferState State { get; init; } = TransferState.Pending;

    public string? ChecksumSha256 { get; init; }

    public PreparedUpload? Upload { get; init; }

    public string? AssetId { get; init; }

    public string? InspectionJobId { get; init; }

    public int Attempts { get; init; }

    public DateTimeOffset? NextAttemptAt { get; init; }

    public string? ErrorCode { get; init; }

    public string? SafeErrorMessage { get; init; }

    public DateTimeOffset CreatedAt { get; init; }

    public DateTimeOffset UpdatedAt { get; init; }

    public long Version { get; init; }
}

public sealed record TransferStatus(
    int PendingCount,
    int UploadingCount,
    int FailedCount,
    int CompletedCount,
    bool Paused);

public sealed record TransferProgress(
    string TransferId,
    TransferState State,
    long UploadedBytes,
    long TotalBytes,
    string? ErrorCode = null);

public interface ITransferStore : IAsyncDisposable
{
    Task InitializeAsync(CancellationToken cancellationToken = default);

    Task<TransferRecord> EnqueueAsync(
        UploadCandidate candidate,
        CancellationToken cancellationToken = default);

    Task<TransferRecord?> ClaimNextAsync(CancellationToken cancellationToken = default);

    Task<TransferRecord> SaveAsync(
        TransferRecord transfer,
        CancellationToken cancellationToken = default);

    Task<TransferRecord?> GetAsync(
        string transferId,
        CancellationToken cancellationToken = default);

    Task<TransferRecord?> FindCompletedAsync(
        string sourceType,
        string sourceKey,
        string checksumSha256,
        string excludingTransferId,
        CancellationToken cancellationToken = default);

    Task<TransferStatus> GetStatusAsync(
        bool paused,
        CancellationToken cancellationToken = default);

    Task<int> RetryFailedAsync(CancellationToken cancellationToken = default);

    Task RecoverInterruptedAsync(CancellationToken cancellationToken = default);
}
