using AstronomyCloud.ConnectorCore;

namespace AstronomyCloud.SyncAgent;

public sealed record FolderPreview(
    long FileCount,
    long TotalBytes,
    long SkippedFileCount,
    int UnreadableDirectoryCount);

public static class FolderPreviewScanner
{
    public static Task<FolderPreview> ScanAsync(
        string rootPath,
        ImportCapabilities capabilities,
        CancellationToken cancellationToken = default) =>
        Task.Run(
            () => Scan(rootPath, capabilities, cancellationToken),
            cancellationToken);

    internal static IEnumerable<string> EnumerateEligibleFiles(
        string rootPath,
        ImportCapabilities capabilities,
        Action? unreadableDirectory,
        CancellationToken cancellationToken)
    {
        var pending = new Stack<DirectoryInfo>();
        pending.Push(new DirectoryInfo(rootPath));
        while (pending.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var directory = pending.Pop();
            if (SyncRootValidator.IsSymbolicLink(directory))
            {
                continue;
            }

            FileSystemInfo[] entries;
            try
            {
                entries = directory.GetFileSystemInfos();
            }
            catch (Exception exception) when (
                exception is IOException or UnauthorizedAccessException)
            {
                unreadableDirectory?.Invoke();
                continue;
            }

            foreach (var entry in entries)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (SyncRootValidator.IsSymbolicLink(entry))
                {
                    continue;
                }

                if (entry is DirectoryInfo child)
                {
                    pending.Push(child);
                }
                else if (entry is FileInfo file && IsEligible(file, capabilities))
                {
                    yield return file.FullName;
                }
            }
        }
    }

    public static bool IsEligible(FileInfo file, ImportCapabilities capabilities)
    {
        var extension = file.Extension.TrimStart('.');
        return file.Exists
            && file.Length > 0
            && capabilities.SupportedExtensions.Contains(extension)
            && (capabilities.MaximumFileBytes is null
                || file.Length <= capabilities.MaximumFileBytes.Value);
    }

    private static FolderPreview Scan(
        string rootPath,
        ImportCapabilities capabilities,
        CancellationToken cancellationToken)
    {
        var normalized = SyncRootValidator.ValidateNewRoot(rootPath, []);
        long count = 0;
        long totalBytes = 0;
        var unreadable = 0;
        foreach (var path in EnumerateEligibleFiles(
                     normalized,
                     capabilities,
                     () => unreadable++,
                     cancellationToken))
        {
            var file = new FileInfo(path);
            checked
            {
                count++;
                totalBytes += file.Length;
            }
        }

        return new FolderPreview(count, totalBytes, 0, unreadable);
    }
}
