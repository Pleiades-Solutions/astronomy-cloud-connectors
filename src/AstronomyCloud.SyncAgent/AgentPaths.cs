namespace AstronomyCloud.SyncAgent;

public static class AgentPaths
{
    public static string StateDirectory
    {
        get
        {
            var explicitDirectory = Environment.GetEnvironmentVariable(
                "ASTRONOMY_CLOUD_SYNC_STATE_DIR");
            if (!string.IsNullOrWhiteSpace(explicitDirectory))
            {
                return Path.GetFullPath(explicitDirectory);
            }

            var localData = Environment.GetFolderPath(
                Environment.SpecialFolder.LocalApplicationData);
            if (string.IsNullOrWhiteSpace(localData))
            {
                localData = AppContext.BaseDirectory;
            }

            return Path.Combine(localData, "AstronomyCloud", "Sync");
        }
    }

    public static string ConfigurationPath =>
        Path.Combine(StateDirectory, "configuration.json");

    public static string QueueDatabasePath =>
        Path.Combine(StateDirectory, "transfers.sqlite3");

    public static string ImportCapabilitiesPath =>
        Path.Combine(StateDirectory, "import-capabilities.json");

    public static string EngineLockPath =>
        Path.Combine(StateDirectory, "sync-engine.lock");

    public static string PairingMarkerPath =>
        Path.Combine(StateDirectory, "paired");
}

public static class AgentPairingState
{
    public static async Task MarkPairedAsync(
        CancellationToken cancellationToken = default)
    {
        Directory.CreateDirectory(AgentPaths.StateDirectory);
        await File.WriteAllTextAsync(
                AgentPaths.PairingMarkerPath,
                "paired",
                cancellationToken)
            .ConfigureAwait(false);
        if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
        {
            File.SetUnixFileMode(
                AgentPaths.PairingMarkerPath,
                UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
    }

    public static void Clear()
    {
        if (File.Exists(AgentPaths.PairingMarkerPath))
        {
            File.Delete(AgentPaths.PairingMarkerPath);
        }
    }
}
