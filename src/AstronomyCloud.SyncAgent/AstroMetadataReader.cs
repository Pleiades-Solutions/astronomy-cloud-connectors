using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;

namespace AstronomyCloud.SyncAgent;

public sealed record AstroFileMetadata(
    JsonElement? CaptureMetadata,
    string? TargetName,
    string? ProjectKind,
    DateTimeOffset? ObservedAt,
    string? FrameType,
    IReadOnlyDictionary<string, object?>? SidecarMetadata);

public static class AstroMetadataReader
{
    private const int MaximumFitsHeaderBytes = 2 * 1024 * 1024;
    private const int MaximumXisfHeaderBytes = 8 * 1024 * 1024;

    public static async Task<AstroFileMetadata> ReadAsync(
        string filePath,
        string relativePath,
        DateTimeOffset fallbackObservedAt,
        CancellationToken cancellationToken = default)
    {
        var extension = Path.GetExtension(filePath).ToLowerInvariant();
        IReadOnlyDictionary<string, string> values;
        try
        {
            values = extension switch
            {
                ".fit" or ".fits" or ".fts" =>
                    await ReadFitsAsync(filePath, cancellationToken).ConfigureAwait(false),
                ".xisf" => await ReadXisfAsync(filePath, cancellationToken).ConfigureAwait(false),
                _ => new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
            };
        }
        catch (Exception exception) when (
            exception is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        }

        var pathHints = InferFromPath(relativePath);
        var target = First(values, "OBJECT", "Observation:ObjectName")
            ?? pathHints.TargetName;
        var frame = extension is ".avi" or ".ser"
            ? "VIDEO"
            : NormalizeFrameType(
                First(values, "IMAGETYP", "FRAME", "ImageType") ?? pathHints.FrameType);
        var observedAt = ParseDate(
                First(values, "DATE-OBS", "DATE-BEG", "Observation:Time:Start"))
            ?? fallbackObservedAt;
        var projectKind = InferProjectKind(target, frame);
        JsonElement? captureMetadata = values.Count == 0
            ? null
            : JsonSerializer.SerializeToElement(
                new
                {
                    cameraModel = First(values, "INSTRUME", "CAMERA", "Instrument:Camera:Name"),
                    bayerPattern = NormalizeBayer(First(values, "BAYERPAT", "BAYERPATTERN")),
                    colorFormat = First(values, "COLORTYP", "COLORFORMAT"),
                    exposureSeconds = ParseDouble(First(values, "EXPTIME", "EXPOSURE")),
                    gain = ParseDouble(First(values, "GAIN", "EGAIN")),
                    temperatureCelsius = ParseDouble(First(values, "CCD-TEMP", "SENSOR_TEMP")),
                    binning = Binning(values),
                    capturedAt = observedAt.UtcDateTime.ToString(
                        "O",
                        CultureInfo.InvariantCulture),
                    captureSoftware = First(values, "SWCREATE", "PROGRAM", "CREATOR"),
                    cameraOffset = ParseDouble(First(values, "OFFSET")),
                    readMode = First(values, "READMODE"),
                    sensorMode = (string?)null,
                    bitDepth = ParseInteger(First(values, "BITDEPTH")),
                    fitsBitpix = ParseFitsBitpix(First(values, "BITPIX")),
                    masterDarkBiasState = (string?)null,
                });
        IReadOnlyDictionary<string, string>? fileSidecar = null;
        if (extension == ".avi")
        {
            try
            {
                fileSidecar = await ReadAsiairSidecarAsync(
                        filePath,
                        fallbackObservedAt,
                        cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (Exception exception) when (
                exception is IOException or UnauthorizedAccessException)
            {
            }
        }
        var sidecar = fileSidecar?.ToDictionary(
                pair => pair.Key,
                pair => CanonicalSidecarValue(pair.Key, pair.Value),
                StringComparer.Ordinal)
            ?? new Dictionary<string, object?>(StringComparer.Ordinal);
        sidecar["utcOffsetMinutes"] = fallbackObservedAt.Offset.TotalMinutes;

        return new AstroFileMetadata(
            captureMetadata,
            CleanTarget(target),
            projectKind,
            observedAt,
            frame,
            sidecar);
    }

    private static async Task<IReadOnlyDictionary<string, string>> ReadFitsAsync(
        string filePath,
        CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(
            filePath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete,
            2880,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        var buffer = new byte[2880];
        var cards = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var firstCard = true;
        for (var total = 0; total < MaximumFitsHeaderBytes; total += buffer.Length)
        {
            await stream.ReadExactlyAsync(buffer, cancellationToken).ConfigureAwait(false);
            for (var offset = 0; offset < buffer.Length; offset += 80)
            {
                var card = Encoding.ASCII.GetString(buffer, offset, 80);
                var keyword = card[..8].Trim();
                if (firstCard)
                {
                    firstCard = false;
                    if (keyword is not ("SIMPLE" or "XTENSION"))
                    {
                        throw new InvalidDataException("The FITS signature is invalid.");
                    }
                }

                if (keyword == "END")
                {
                    return cards;
                }

                if (keyword.Length == 0 || card[8] != '=')
                {
                    continue;
                }

                var parsed = ParseFitsValue(card[10..]);
                if (parsed is not null && !cards.ContainsKey(keyword))
                {
                    cards[keyword] = parsed;
                }
            }
        }

        throw new InvalidDataException("The FITS header exceeds the supported size.");
    }

    private static async Task<IReadOnlyDictionary<string, string>> ReadXisfAsync(
        string filePath,
        CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(
            filePath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete,
            64 * 1024,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        var prefix = new byte[16];
        await stream.ReadExactlyAsync(prefix, cancellationToken).ConfigureAwait(false);
        if (!Encoding.ASCII.GetString(prefix, 0, 8).Equals(
                "XISF0100",
                StringComparison.Ordinal))
        {
            throw new InvalidDataException("The XISF signature is invalid.");
        }

        var headerLength = BinaryPrimitives.ReadUInt32LittleEndian(prefix.AsSpan(8, 4));
        if (headerLength == 0 || headerLength > MaximumXisfHeaderBytes)
        {
            throw new InvalidDataException("The XISF header length is invalid.");
        }

        var header = new byte[headerLength];
        await stream.ReadExactlyAsync(header, cancellationToken).ConfigureAwait(false);
        var document = XDocument.Parse(
            Encoding.UTF8.GetString(header),
            LoadOptions.None);
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var element in document.Descendants())
        {
            var localName = element.Name.LocalName;
            if (localName.Equals("FITSKeyword", StringComparison.OrdinalIgnoreCase))
            {
                var name = element.Attribute("name")?.Value;
                var value = element.Attribute("value")?.Value;
                if (!string.IsNullOrWhiteSpace(name) && !string.IsNullOrWhiteSpace(value))
                {
                    values.TryAdd(name, ParseFitsValue(value) ?? value.Trim());
                }
            }
            else if (localName.Equals("Property", StringComparison.OrdinalIgnoreCase))
            {
                var id = element.Attribute("id")?.Value;
                var value = element.Attribute("value")?.Value ?? element.Value;
                if (!string.IsNullOrWhiteSpace(id) && !string.IsNullOrWhiteSpace(value))
                {
                    values.TryAdd(id, value.Trim());
                }
            }
        }

        return values;
    }

    private static async Task<IReadOnlyDictionary<string, string>?> ReadAsiairSidecarAsync(
        string aviPath,
        DateTimeOffset fallbackObservedAt,
        CancellationToken cancellationToken)
    {
        var sidecarPath = $"{aviPath}.txt";
        var file = new FileInfo(sidecarPath);
        if (!file.Exists || file.Length is <= 0 or > 1024 * 1024)
        {
            return null;
        }

        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var line in await File.ReadAllLinesAsync(sidecarPath, cancellationToken)
                     .ConfigureAwait(false))
        {
            var separator = line.IndexOfAny(['=', ':']);
            if (separator <= 0)
            {
                continue;
            }

            var key = line[..separator].Trim();
            var value = line[(separator + 1)..].Trim();
            if (key.Length is > 0 and <= 64
                && value.Length is > 0 and <= 1024
                && key.All(character =>
                    char.IsLetterOrDigit(character) || character is ' ' or '_' or '-' or '.'))
            {
                values.TryAdd(key, value);
                if (values.Count >= 128)
                {
                    break;
                }
            }
        }

        if (values.Count == 0)
        {
            return null;
        }

        AddCanonicalString(
            values,
            "cameraModel",
            "Camera",
            "CameraName",
            "Camera Model",
            "CameraModel",
            "Instrument");
        AddCanonicalTimestamp(
            values,
            "capturedAt",
            fallbackObservedAt,
            "StartCapture",
            "Start Capture",
            "StartTime",
            "Start Time",
            "DATE-OBS",
            "DateTime",
            "Date");
        AddCanonicalNumber(
            values,
            "exposureSeconds",
            exposure: true,
            "Exposure",
            "ExposureTime",
            "Exposure Time",
            "Exp");
        AddCanonicalNumber(values, "gain", exposure: false, "Gain", "CameraGain");
        AddCanonicalNumber(
            values,
            "temperatureCelsius",
            exposure: false,
            "Temperature",
            "SensorTemperature",
            "Sensor Temperature",
            "CCD-TEMP");
        AddCanonicalString(values, "binning", "Bin", "Binning");
        AddCanonicalNumber(
            values,
            "cameraOffset",
            exposure: false,
            "Offset",
            "CameraOffset");
        AddCanonicalString(values, "readMode", "ReadMode", "Read Mode");
        AddCanonicalNumber(
            values,
            "bitDepth",
            exposure: false,
            "BitDepth",
            "Bit Depth",
            "Depth");
        return values;
    }

    private static void AddCanonicalString(
        IDictionary<string, string> values,
        string canonicalKey,
        params string[] aliases)
    {
        foreach (var alias in new[] { canonicalKey }.Concat(aliases))
        {
            if (TryGetSidecarValue(values, alias, out var value)
                && !string.IsNullOrWhiteSpace(value))
            {
                values[canonicalKey] = canonicalKey == "binning"
                    ? NormalizeBinning(value)
                    : value.Trim();
                return;
            }
        }
    }

    private static void AddCanonicalTimestamp(
        IDictionary<string, string> values,
        string canonicalKey,
        DateTimeOffset fallback,
        params string[] aliases)
    {
        foreach (var alias in new[] { canonicalKey }.Concat(aliases))
        {
            if (!TryGetSidecarValue(values, alias, out var value)
                || !DateTime.TryParse(
                    value,
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.AllowWhiteSpaces,
                    out var parsed))
            {
                continue;
            }

            var timestamp = parsed.Kind == DateTimeKind.Utc
                ? new DateTimeOffset(parsed)
                : new DateTimeOffset(
                    DateTime.SpecifyKind(parsed, DateTimeKind.Unspecified),
                    fallback.Offset);
            values[canonicalKey] = timestamp.UtcDateTime.ToString(
                "O",
                CultureInfo.InvariantCulture);
            return;
        }
    }

    private static void AddCanonicalNumber(
        IDictionary<string, string> values,
        string canonicalKey,
        bool exposure,
        params string[] aliases)
    {
        foreach (var alias in new[] { canonicalKey }.Concat(aliases))
        {
            if (!TryGetSidecarValue(values, alias, out var raw)
                || !TryParseSidecarNumber(raw, exposure, out var number))
            {
                continue;
            }

            values[canonicalKey] = number.ToString("R", CultureInfo.InvariantCulture);
            return;
        }
    }

    private static bool TryParseSidecarNumber(
        string raw,
        bool exposure,
        out double value)
    {
        var match = System.Text.RegularExpressions.Regex.Match(
            raw,
            @"[-+]?(?:\d+(?:[.,]\d*)?|[.,]\d+)",
            System.Text.RegularExpressions.RegexOptions.CultureInvariant);
        if (!match.Success
            || !double.TryParse(
                match.Value.Replace(',', '.'),
                NumberStyles.Float,
                CultureInfo.InvariantCulture,
                out value)
            || !double.IsFinite(value))
        {
            value = 0;
            return false;
        }

        if (exposure)
        {
            if (raw.Contains("ms", StringComparison.OrdinalIgnoreCase))
            {
                value /= 1_000;
            }
            else if (raw.Contains("us", StringComparison.OrdinalIgnoreCase)
                || raw.Contains("µs", StringComparison.OrdinalIgnoreCase)
                || raw.Contains("μs", StringComparison.OrdinalIgnoreCase))
            {
                value /= 1_000_000;
            }
        }

        return value >= 0 || !exposure;
    }

    private static string NormalizeBinning(string value)
    {
        var trimmed = value.Trim();
        return int.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out var bin)
            && bin > 0
            ? $"{bin}x{bin}"
            : trimmed.Replace('X', 'x');
    }

    private static object? CanonicalSidecarValue(string key, string value)
    {
        if (key is "exposureSeconds" or "gain" or "temperatureCelsius"
            or "cameraOffset" or "bitDepth"
            && double.TryParse(
                value,
                NumberStyles.Float,
                CultureInfo.InvariantCulture,
                out var number))
        {
            return number;
        }

        return value;
    }

    private static bool TryGetSidecarValue(
        IEnumerable<KeyValuePair<string, string>> values,
        string alias,
        out string value)
    {
        foreach (var pair in values)
        {
            if (pair.Key.Equals(alias, StringComparison.OrdinalIgnoreCase))
            {
                value = pair.Value;
                return true;
            }
        }

        value = string.Empty;
        return false;
    }

    private static (string? TargetName, string? FrameType) InferFromPath(string relativePath)
    {
        var segments = relativePath.Replace('\\', '/')
            .Split('/', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        string? frame = null;
        var frameIndex = -1;
        for (var index = 0; index < segments.Length; index++)
        {
            frame = NormalizeFrameType(segments[index]);
            if (frame is not null)
            {
                frameIndex = index;
                break;
            }
        }

        string? target = null;
        var startIndex = frameIndex > 0 ? frameIndex - 1 : segments.Length - 2;
        for (var index = startIndex; index >= 0; index--)
        {
            if (!LooksLikeDate(segments[index])
                && !IsGenericFolder(segments[index])
                && NormalizeFrameType(segments[index]) is null)
            {
                target = segments[index];
                break;
            }
        }

        return (CleanTarget(target), frame);
    }

    private static string? ParseFitsValue(string value)
    {
        var trimmed = value.Trim();
        if (trimmed.Length == 0)
        {
            return null;
        }

        if (trimmed[0] == '\'')
        {
            var builder = new StringBuilder();
            for (var index = 1; index < trimmed.Length; index++)
            {
                if (trimmed[index] == '\''
                    && index + 1 < trimmed.Length
                    && trimmed[index + 1] == '\'')
                {
                    builder.Append('\'');
                    index++;
                }
                else if (trimmed[index] == '\'')
                {
                    break;
                }
                else
                {
                    builder.Append(trimmed[index]);
                }
            }

            return builder.ToString().Trim();
        }

        var comment = trimmed.IndexOf('/');
        return (comment >= 0 ? trimmed[..comment] : trimmed).Trim();
    }

    private static string? First(
        IReadOnlyDictionary<string, string> values,
        params string[] keys)
    {
        foreach (var key in keys)
        {
            if (values.TryGetValue(key, out var value) && !string.IsNullOrWhiteSpace(value))
            {
                return value;
            }
        }

        return null;
    }

    private static double? ParseDouble(string? value) =>
        double.TryParse(
            value,
            NumberStyles.Float,
            CultureInfo.InvariantCulture,
            out var parsed)
            ? parsed
            : null;

    private static int? ParseInteger(string? value) =>
        int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
            ? parsed
            : null;

    private static int? ParseFitsBitpix(string? value)
    {
        var parsed = ParseInteger(value);
        return parsed is -64 or -32 or 8 or 16 or 32 or 64 ? parsed : null;
    }

    private static DateTimeOffset? ParseDate(string? value) =>
        DateTimeOffset.TryParse(
            value,
            CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
            out var parsed)
            ? parsed
            : null;

    private static string? NormalizeBayer(string? value)
    {
        var normalized = value?.Trim().ToUpperInvariant();
        return normalized is "RGGB" or "GRBG" or "GBRG" or "BGGR" ? normalized : null;
    }

    private static string? Binning(IReadOnlyDictionary<string, string> values)
    {
        var x = First(values, "XBINNING", "BINX");
        var y = First(values, "YBINNING", "BINY");
        return x is null ? null : y is null ? x : $"{x}x{y}";
    }

    private static string? NormalizeFrameType(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var normalized = value.Trim().ToUpperInvariant();
        if (normalized.Contains("MASTER", StringComparison.Ordinal)
            && normalized.Contains("DARK", StringComparison.Ordinal)
            && normalized.Contains("FLAT", StringComparison.Ordinal))
        {
            return "MASTER_DARK_FLAT";
        }

        if (normalized.Contains("MASTER", StringComparison.Ordinal)
            && normalized.Contains("DARK", StringComparison.Ordinal))
        {
            return "MASTER_DARK";
        }

        if (normalized.Contains("MASTER", StringComparison.Ordinal)
            && normalized.Contains("FLAT", StringComparison.Ordinal))
        {
            return "MASTER_FLAT";
        }

        if (normalized.Contains("MASTER", StringComparison.Ordinal)
            && (normalized.Contains("BIAS", StringComparison.Ordinal)
                || normalized.Contains("OFFSET", StringComparison.Ordinal)))
        {
            return "MASTER_OFFSET";
        }

        if (normalized.Contains("DARK", StringComparison.Ordinal)
            && normalized.Contains("FLAT", StringComparison.Ordinal))
        {
            return "DARK_FLAT";
        }

        if (normalized.Contains("DARK", StringComparison.Ordinal))
        {
            return "DARK";
        }

        if (normalized.Contains("FLAT", StringComparison.Ordinal))
        {
            return "FLAT";
        }

        if (normalized.Contains("BIAS", StringComparison.Ordinal)
            || normalized.Contains("OFFSET", StringComparison.Ordinal))
        {
            return "OFFSET";
        }

        return normalized.Contains("LIGHT", StringComparison.Ordinal)
            ? "LIGHT"
            : null;
    }

    private static string? InferProjectKind(string? target, string? frame)
    {
        if (frame is "DARK" or "DARK_FLAT" or "FLAT" or "OFFSET"
            or "MASTER_DARK" or "MASTER_DARK_FLAT" or "MASTER_FLAT" or "MASTER_OFFSET")
        {
            return null;
        }

        var normalized = target?.Trim().ToUpperInvariant();
        if (normalized is null)
        {
            return null;
        }

        if (normalized.Contains("MOON", StringComparison.Ordinal)
            || normalized.Contains("LUNE", StringComparison.Ordinal)
            || normalized.Contains("LUNA", StringComparison.Ordinal))
        {
            return "LUNAR";
        }

        if (normalized.Contains("SUN", StringComparison.Ordinal)
            || normalized.Contains("SOLEIL", StringComparison.Ordinal)
            || normalized.Contains("SOLAR", StringComparison.Ordinal))
        {
            return "SOLAR";
        }

        if (new[] { "MERCURY", "VENUS", "MARS", "JUPITER", "SATURN", "URANUS", "NEPTUNE" }
            .Any(planet => normalized.Contains(planet, StringComparison.Ordinal)))
        {
            return "PLANETARY";
        }

        if (normalized.Contains("COMET", StringComparison.Ordinal)
            || normalized.Contains("COMETE", StringComparison.Ordinal))
        {
            return "COMET";
        }

        if (normalized.Contains("ASTEROID", StringComparison.Ordinal))
        {
            return "ASTEROID";
        }

        return "DEEP_SKY";
    }

    private static string? CleanTarget(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var cleaned = value.Trim().Trim('\'', '"');
        return cleaned.Length is > 0 and <= 255 ? cleaned : null;
    }

    private static bool LooksLikeDate(string value) =>
        DateOnly.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.None, out _)
        || System.Text.RegularExpressions.Regex.IsMatch(
            value,
            @"^\d{4}[-_]?\d{2}[-_]?\d{2}$",
            System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    private static bool IsGenericFolder(string value) =>
        System.Text.RegularExpressions.Regex.IsMatch(
            value.Trim(),
            @"^(?:images?|captures?|lights?|sessions?|nights?|sequences?|calibrations?|dofs?|masters?|raw|data|acquisitions?)(?:[\s_-]*\d+)?$",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase
            | System.Text.RegularExpressions.RegexOptions.CultureInvariant);
}
