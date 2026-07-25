namespace AstronomyCloud.ConnectorCore;

public enum ConnectorLogLevel
{
    Debug,
    Information,
    Warning,
    Error,
}

public interface IConnectorLogger
{
    void Write(
        ConnectorLogLevel level,
        string eventName,
        IReadOnlyDictionary<string, object?>? safeProperties = null);
}

public sealed class NullConnectorLogger : IConnectorLogger
{
    public static NullConnectorLogger Instance { get; } = new();

    private NullConnectorLogger()
    {
    }

    public void Write(
        ConnectorLogLevel level,
        string eventName,
        IReadOnlyDictionary<string, object?>? safeProperties = null)
    {
    }
}

public sealed class ConsoleConnectorLogger : IConnectorLogger
{
    private static readonly HashSet<string> AllowedProperties = new(StringComparer.Ordinal)
    {
        "attempt",
        "byteSize",
        "connectionType",
        "delaySeconds",
        "extension",
        "httpStatus",
        "pendingCount",
        "state",
        "transferId",
        "uploadedBytes",
    };

    private readonly object gate = new();

    public void Write(
        ConnectorLogLevel level,
        string eventName,
        IReadOnlyDictionary<string, object?>? safeProperties = null)
    {
        var properties = safeProperties is null
            ? string.Empty
            : string.Join(
                " ",
                safeProperties
                    .Where(pair => AllowedProperties.Contains(pair.Key))
                    .Select(pair => $"{pair.Key}={pair.Value}"));

        lock (gate)
        {
            Console.Error.WriteLine(
                $"{DateTimeOffset.UtcNow:O} {level} {SanitizeEventName(eventName)}{(properties.Length > 0 ? $" {properties}" : string.Empty)}");
        }
    }

    private static string SanitizeEventName(string value) =>
        string.Concat(value.Where(character =>
            char.IsLetterOrDigit(character) || character is '_' or '-' or '.'));
}
