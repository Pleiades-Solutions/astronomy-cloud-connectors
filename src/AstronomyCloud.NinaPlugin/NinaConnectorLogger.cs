using AstronomyCloud.ConnectorCore;
using NINA.Core.Utility;

namespace AstronomyCloud.NinaPlugin;

internal sealed class NinaConnectorLogger : IConnectorLogger
{
    private static readonly IReadOnlySet<string> AllowedProperties =
        new HashSet<string>(
            [
                "attempt",
                "byteSize",
                "connectionType",
                "delaySeconds",
                "extension",
                "httpStatus",
                "pendingCount",
                "state",
                "transferId",
                "uploadedBytes"
            ],
            StringComparer.Ordinal);

    public void Write(
        ConnectorLogLevel level,
        string eventName,
        IReadOnlyDictionary<string, object?>? safeProperties = null)
    {
        var safeEventName = string.Concat(
            eventName.Where(character =>
                char.IsLetterOrDigit(character) || character is '_' or '-' or '.'));
        var properties = safeProperties is null
            ? string.Empty
            : string.Join(
                " ",
                safeProperties
                    .Where(pair => AllowedProperties.Contains(pair.Key))
                    .Select(pair => $"{pair.Key}={pair.Value}"));
        var message =
            $"[Astronomy Cloud] {safeEventName}{(properties.Length == 0 ? string.Empty : $" {properties}")}";

        switch (level)
        {
            case ConnectorLogLevel.Debug:
                Logger.Debug(message);
                break;
            case ConnectorLogLevel.Information:
                Logger.Info(message);
                break;
            case ConnectorLogLevel.Warning:
                Logger.Warning(message);
                break;
            case ConnectorLogLevel.Error:
                Logger.Error(message);
                break;
            default:
                Logger.Info(message);
                break;
        }
    }
}
