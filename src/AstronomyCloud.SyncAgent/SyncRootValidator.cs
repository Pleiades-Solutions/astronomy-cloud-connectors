namespace AstronomyCloud.SyncAgent;

public static class SyncRootValidator
{
    public static string ValidateNewRoot(
        string candidatePath,
        IEnumerable<SyncRootConfiguration> existingRoots)
    {
        if (string.IsNullOrWhiteSpace(candidatePath))
        {
            throw new ArgumentException("A folder path is required.", nameof(candidatePath));
        }

        var candidate = Normalize(candidatePath);
        if (IsVolumeRoot(candidate))
        {
            throw new InvalidOperationException(
                "A filesystem volume root cannot be synchronized.");
        }

        var directory = new DirectoryInfo(candidate);
        if (!directory.Exists)
        {
            throw new DirectoryNotFoundException("The selected synchronization folder is unavailable.");
        }

        AssertNotSymbolicLink(directory);
        foreach (var root in existingRoots)
        {
            var existing = Normalize(root.Path);
            if (Contains(existing, candidate) || Contains(candidate, existing))
            {
                throw new InvalidOperationException(
                    "Synchronization roots cannot overlap.");
            }
        }

        return candidate;
    }

    public static bool IsSymbolicLink(FileSystemInfo value)
    {
        try
        {
            value.Refresh();
            return value.LinkTarget is not null
                || (value.Attributes & FileAttributes.ReparsePoint) != 0;
        }
        catch (IOException)
        {
            return true;
        }
        catch (UnauthorizedAccessException)
        {
            return true;
        }
    }

    public static bool PathUsesSymbolicLink(string path)
    {
        FileSystemInfo? current = Directory.Exists(path)
            ? new DirectoryInfo(Path.GetFullPath(path))
            : new FileInfo(Path.GetFullPath(path));
        while (current is not null)
        {
            if (IsSymbolicLink(current))
            {
                return true;
            }

            current = current switch
            {
                FileInfo file => file.Directory,
                DirectoryInfo directory => directory.Parent,
                _ => null,
            };
        }

        return false;
    }

    public static string Normalize(string path)
    {
        var fullPath = Path.GetFullPath(path);
        var volumeRoot = Path.GetPathRoot(fullPath);
        return volumeRoot is not null
            && fullPath.Equals(volumeRoot, PathComparison)
                ? volumeRoot
                : fullPath.TrimEnd(
                    Path.DirectorySeparatorChar,
                    Path.AltDirectorySeparatorChar);
    }

    public static bool IsVolumeRoot(string path)
    {
        var normalized = Normalize(path);
        var volumeRoot = Path.GetPathRoot(normalized);
        return volumeRoot is not null && normalized.Equals(volumeRoot, PathComparison);
    }

    public static bool RootsOverlap(string firstPath, string secondPath)
    {
        var first = Normalize(firstPath);
        var second = Normalize(secondPath);
        return Contains(first, second) || Contains(second, first);
    }

    private static void AssertNotSymbolicLink(DirectoryInfo directory)
    {
        for (var current = directory; current is not null; current = current.Parent)
        {
            if (IsSymbolicLink(current))
            {
                throw new InvalidOperationException(
                    "Symbolic-link synchronization roots are not allowed.");
            }
        }
    }

    private static bool Contains(string parent, string child)
    {
        if (parent.Equals(child, PathComparison))
        {
            return true;
        }

        return child.StartsWith($"{parent}{Path.DirectorySeparatorChar}", PathComparison)
            || child.StartsWith($"{parent}{Path.AltDirectorySeparatorChar}", PathComparison);
    }

    private static StringComparison PathComparison =>
        OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
}
