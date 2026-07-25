using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using NINA.Image.ImageData;
using NINA.WPF.Base.Interfaces.Mediator;

namespace AstronomyCloud.NinaPlugin;

internal sealed record NinaCaptureDescriptor(
    string LocalPath,
    string SourceKey,
    string? SuggestedTarget,
    string? SuggestedFrameType,
    string SuggestedProjectKind,
    string SuggestedNight,
    DateTimeOffset CapturedAt,
    string CaptureMetadataJson,
    IReadOnlyDictionary<string, object?> SidecarMetadata);

internal static class NinaCaptureMetadata
{
    private const int MaximumSidecarValueLength = 2_048;
    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    public static NinaCaptureDescriptor FromEvent(ImageSavedEventArgs image)
    {
        ArgumentNullException.ThrowIfNull(image);

        var localPath = image.PathToImage?.LocalPath;
        if (string.IsNullOrWhiteSpace(localPath))
        {
            throw new InvalidOperationException("N.I.N.A. did not provide a saved image path.");
        }

        var metadata = image.MetaData;
        var captureTime = ResolveCaptureTime(metadata);
        var suggestedTarget = Clean(metadata?.Target?.Name);
        var suggestedFrameType = NormalizeFrameType(metadata?.Image?.ImageType, localPath);
        var suggestedProjectKind = InferProjectKind(
            suggestedTarget,
            suggestedFrameType,
            localPath);
        var suggestedNight = captureTime
            .AddHours(-12)
            .ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var captureMetadata = new
        {
            cameraModel = Clean(metadata?.Camera?.Name),
            bayerPattern = BayerPattern(metadata),
            colorFormat = ColorFormat(metadata, image.IsBayered),
            exposureSeconds = NonNegative(metadata?.Image?.ExposureTime)
                ?? NonNegative(image.Duration),
            gain = ValidNonNegative(metadata?.Camera?.Gain),
            temperatureCelsius = Finite(metadata?.Camera?.Temperature),
            binning = ResolveBinning(metadata),
            capturedAt = captureTime.UtcDateTime,
            captureSoftware = "N.I.N.A.",
            cameraOffset = ValidNonNegative(metadata?.Camera?.Offset),
            readMode = Clean(metadata?.Camera?.ReadoutModeName),
            sensorMode = SensorMode(metadata, image.IsBayered),
            bitDepth = ValidBitDepth(image.Statistics?.BitDepth)
        };

        return new NinaCaptureDescriptor(
            localPath,
            CreateSourceKey(localPath),
            suggestedTarget,
            suggestedFrameType,
            suggestedProjectKind,
            suggestedNight,
            captureTime,
            JsonSerializer.Serialize(captureMetadata, SerializerOptions),
            BuildSidecar(image, metadata, suggestedNight, captureTime));
    }

    private static IReadOnlyDictionary<string, object?> BuildSidecar(
        ImageSavedEventArgs image,
        ImageMetaData? metadata,
        string suggestedNight,
        DateTimeOffset captureTime)
    {
        var values = new Dictionary<string, object?>(StringComparer.Ordinal);
        var targetCoordinates = metadata?.Target?.Coordinates;
        var telescopeCoordinates = metadata?.Telescope?.Coordinates;
        var rms = metadata?.Image?.RecordedRMS;
        var statistics = image.Statistics;
        var stars = image.StarDetectionAnalysis;

        Add(values, "astronomyNight", suggestedNight);
        Add(values, "utcOffsetMinutes", (int)captureTime.Offset.TotalMinutes);
        Add(values, "nina.fileType", image.FileType.ToString());
        Add(values, "nina.isBayered", image.IsBayered);
        Add(values, "nina.width", image.Image?.PixelWidth);
        Add(values, "nina.height", image.Image?.PixelHeight);
        Add(values, "nina.exposureNumber", ValidNonNegative(metadata?.Image?.ExposureNumber));
        Add(values, "nina.imageType", Clean(metadata?.Image?.ImageType));
        Add(values, "nina.filter", Clean(metadata?.FilterWheel?.Filter) ?? Clean(image.Filter));
        Add(values, "nina.exposureMidPoint", ValidDate(metadata?.Image?.ExposureMidPoint));

        Add(values, "nina.target.name", Clean(metadata?.Target?.Name));
        Add(values, "nina.target.raJ2000Hours", Finite(targetCoordinates?.RA));
        Add(values, "nina.target.decJ2000Degrees", Finite(targetCoordinates?.Dec));
        Add(values, "nina.target.positionAngleDegrees", Finite(metadata?.Target?.PositionAngle));

        Add(values, "nina.camera.id", Clean(metadata?.Camera?.Id));
        Add(values, "nina.camera.binX", ValidPositive(metadata?.Camera?.BinX));
        Add(values, "nina.camera.binY", ValidPositive(metadata?.Camera?.BinY));
        Add(values, "nina.camera.pixelSizeMicrons", Finite(metadata?.Camera?.PixelSize));
        Add(values, "nina.camera.coolingSetPointCelsius", Finite(metadata?.Camera?.SetPoint));
        Add(values, "nina.camera.electronsPerAdu", Finite(metadata?.Camera?.ElectronsPerADU));
        Add(values, "nina.camera.readoutModeIndex", metadata?.Camera?.ReadoutModeIndex);
        Add(values, "nina.camera.bayerPattern", metadata?.Camera?.BayerPattern.ToString());
        Add(values, "nina.camera.sensorType", metadata?.Camera?.SensorType.ToString());
        Add(values, "nina.camera.usbLimit", ValidNonNegative(metadata?.Camera?.USBLimit));

        Add(values, "nina.telescope.name", Clean(metadata?.Telescope?.Name));
        Add(values, "nina.telescope.focalLengthMillimeters", Finite(metadata?.Telescope?.FocalLength));
        Add(values, "nina.telescope.focalRatio", Finite(metadata?.Telescope?.FocalRatio));
        Add(values, "nina.telescope.altitudeDegrees", Finite(metadata?.Telescope?.Altitude));
        Add(values, "nina.telescope.azimuthDegrees", Finite(metadata?.Telescope?.Azimuth));
        Add(values, "nina.telescope.airmass", Finite(metadata?.Telescope?.Airmass));
        Add(values, "nina.telescope.sideOfPier", metadata?.Telescope?.SideOfPier.ToString());
        Add(values, "nina.telescope.raJ2000Hours", Finite(telescopeCoordinates?.RA));
        Add(values, "nina.telescope.decJ2000Degrees", Finite(telescopeCoordinates?.Dec));

        Add(values, "nina.filterWheel.name", Clean(metadata?.FilterWheel?.Name));
        Add(values, "nina.focuser.name", Clean(metadata?.Focuser?.Name));
        Add(values, "nina.focuser.position", metadata?.Focuser?.Position);
        Add(values, "nina.focuser.temperatureCelsius", Finite(metadata?.Focuser?.Temperature));
        Add(values, "nina.focuser.stepSize", Finite(metadata?.Focuser?.StepSize));
        Add(values, "nina.rotator.name", Clean(metadata?.Rotator?.Name));
        Add(values, "nina.rotator.positionDegrees", Finite(metadata?.Rotator?.Position));
        Add(
            values,
            "nina.rotator.mechanicalPositionDegrees",
            Finite(metadata?.Rotator?.MechanicalPosition));
        Add(values, "nina.rotator.stepSizeDegrees", Finite(metadata?.Rotator?.StepSize));

        Add(values, "nina.observer.name", Clean(metadata?.Observer?.Name));
        Add(values, "nina.observer.observatory", Clean(metadata?.Observer?.Observatory));
        Add(values, "nina.observer.site", Clean(metadata?.Observer?.Site));
        Add(values, "nina.observer.latitudeDegrees", Finite(metadata?.Observer?.Latitude));
        Add(values, "nina.observer.longitudeDegrees", Finite(metadata?.Observer?.Longitude));
        Add(values, "nina.observer.elevationMeters", Finite(metadata?.Observer?.Elevation));

        Add(values, "nina.weather.temperatureCelsius", Finite(metadata?.WeatherData?.Temperature));
        Add(values, "nina.weather.humidityPercent", Finite(metadata?.WeatherData?.Humidity));
        Add(values, "nina.weather.dewPointCelsius", Finite(metadata?.WeatherData?.DewPoint));
        Add(values, "nina.weather.pressureHpa", Finite(metadata?.WeatherData?.Pressure));
        Add(values, "nina.weather.cloudCoverPercent", Finite(metadata?.WeatherData?.CloudCover));
        Add(values, "nina.weather.skyQuality", Finite(metadata?.WeatherData?.SkyQuality));
        Add(values, "nina.weather.skyBrightness", Finite(metadata?.WeatherData?.SkyBrightness));
        Add(
            values,
            "nina.weather.skyTemperatureCelsius",
            Finite(metadata?.WeatherData?.SkyTemperature));
        Add(values, "nina.weather.starFwhm", Finite(metadata?.WeatherData?.StarFWHM));
        Add(values, "nina.weather.windSpeed", Finite(metadata?.WeatherData?.WindSpeed));
        Add(values, "nina.weather.windGust", Finite(metadata?.WeatherData?.WindGust));
        Add(
            values,
            "nina.weather.windDirectionDegrees",
            Finite(metadata?.WeatherData?.WindDirection));

        if (rms is not null)
        {
            Add(values, "nina.guiding.rmsRa", Finite(rms.RA));
            Add(values, "nina.guiding.rmsDec", Finite(rms.Dec));
            Add(values, "nina.guiding.rmsTotal", Finite(rms.Total));
            Add(values, "nina.guiding.peakRa", Finite(rms.PeakRA));
            Add(values, "nina.guiding.peakDec", Finite(rms.PeakDec));
            Add(values, "nina.guiding.dataPoints", rms.DataPoints);
        }

        if (statistics is not null)
        {
            Add(values, "nina.statistics.mean", Finite(statistics.Mean));
            Add(values, "nina.statistics.median", Finite(statistics.Median));
            Add(values, "nina.statistics.standardDeviation", Finite(statistics.StDev));
            Add(
                values,
                "nina.statistics.medianAbsoluteDeviation",
                Finite(statistics.MedianAbsoluteDeviation));
            Add(values, "nina.statistics.minimum", statistics.Min);
            Add(values, "nina.statistics.maximum", statistics.Max);
        }

        if (stars is not null)
        {
            Add(values, "nina.statistics.halfFluxRadius", Finite(stars.HFR));
            Add(
                values,
                "nina.statistics.halfFluxRadiusStandardDeviation",
                Finite(stars.HFRStDev));
            Add(values, "nina.statistics.detectedStars", stars.DetectedStars);
        }

        Add(values, "nina.sequence.title", Clean(metadata?.Sequence?.Title));
        AddGenericHeaders(values, metadata);
        return values;
    }

    private static void AddGenericHeaders(
        IDictionary<string, object?> values,
        ImageMetaData? metadata)
    {
        if (metadata?.GenericHeaders is not { Count: > 0 })
        {
            return;
        }

        foreach (var header in metadata.GenericHeaders)
        {
            var key = SafeHeaderKey(header.Key);
            if (key.Length == 0)
            {
                continue;
            }

            Add(values, $"nina.header.{key}", GetHeaderValue(header));
            Add(values, $"nina.header.{key}.comment", Clean(header.Comment));
        }
    }

    private static object? GetHeaderValue(IGenericMetaDataHeader header) => header switch
    {
        IGenericMetaDataHeader<string> value => value.Value,
        IGenericMetaDataHeader<int> value => value.Value,
        IGenericMetaDataHeader<uint> value => value.Value,
        IGenericMetaDataHeader<double> value => Finite(value.Value),
        IGenericMetaDataHeader<bool> value => value.Value,
        IGenericMetaDataHeader<DateTime> value => value.Value,
        _ => null
    };

    private static void Add(
        IDictionary<string, object?> values,
        string key,
        object? value)
    {
        object? normalized = value switch
        {
            null => (object?)null,
            DateTimeOffset timestamp => timestamp.ToString("O", CultureInfo.InvariantCulture),
            DateTime timestamp => timestamp.ToString("O", CultureInfo.InvariantCulture),
            string text => BoundedText(text),
            bool boolean => boolean,
            byte number => number,
            sbyte number => number,
            short number => number,
            ushort number => number,
            int number => number,
            uint number => number,
            long number => number,
            float number when float.IsFinite(number) => number,
            double number when double.IsFinite(number) => number,
            decimal number => number,
            IFormattable formattable => BoundedText(
                formattable.ToString(null, CultureInfo.InvariantCulture)),
            _ => BoundedText(value.ToString())
        };
        if (normalized is null)
        {
            return;
        }

        values[key] = normalized;
    }

    private static string? BoundedText(string? value)
    {
        var text = value?.Trim();
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        return text.Length <= MaximumSidecarValueLength
            ? text
            : text[..MaximumSidecarValueLength];
    }

    private static DateTimeOffset ResolveCaptureTime(ImageMetaData? metadata)
    {
        var exposureStart = metadata?.Image?.ExposureStart;
        return ValidDate(exposureStart) ?? DateTimeOffset.Now;
    }

    private static string CreateSourceKey(string path)
    {
        var normalized = Path.GetFullPath(path)
            .Replace(Path.AltDirectorySeparatorChar, Path.DirectorySeparatorChar)
            .ToUpperInvariant();
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalized)))
            .ToLowerInvariant();
    }

    private static string? NormalizeFrameType(string? frameType, string localPath)
    {
        if (Path.GetExtension(localPath).Equals(".ser", StringComparison.OrdinalIgnoreCase)
            || Path.GetExtension(localPath).Equals(".avi", StringComparison.OrdinalIgnoreCase))
        {
            return "VIDEO";
        }

        var normalized = Clean(frameType)?
            .ToUpperInvariant()
            .Replace('-', '_')
            .Replace(' ', '_');
        return normalized switch
        {
            null => null,
            "BIAS" or "OFFSET" => "OFFSET",
            "DARK" => "DARK",
            "DARKFLAT" or "DARK_FLAT" => "DARK_FLAT",
            "FLAT" => "FLAT",
            "LIGHT" or "SNAPSHOT" => "LIGHT",
            "MASTER_DARK" or "MASTERDARK" => "MASTER_DARK",
            "MASTER_DARK_FLAT" or "MASTERDARKFLAT" => "MASTER_DARK_FLAT",
            "MASTER_FLAT" or "MASTERFLAT" => "MASTER_FLAT",
            "MASTER_BIAS" or "MASTER_OFFSET" or "MASTERBIAS" or "MASTEROFFSET" =>
                "MASTER_OFFSET",
            _ => "UNKNOWN"
        };
    }

    private static string InferProjectKind(
        string? targetName,
        string? frameType,
        string localPath)
    {
        var target = ClassificationText(targetName);
        var words = target.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (ContainsAny(
                words,
                "sun",
                "solar",
                "soleil",
                "sole",
                "sol",
                "sonne",
                "sonce",
                "solen",
                "aurinko",
                "paike",
                "nap",
                "saule",
                "zon",
                "slunce",
                "slonce",
                "slnko",
                "soare",
                "الشمس"))
        {
            return "SOLAR";
        }

        if (ContainsAny(
                words,
                "moon",
                "lunar",
                "luna",
                "lune",
                "lluna",
                "lua",
                "mond",
                "maan",
                "mane",
                "manen",
                "kuu",
                "hold",
                "menulis",
                "ksiezyc",
                "mesic",
                "mesiac",
                "القمر"))
        {
            return "LUNAR";
        }

        if (ContainsAny(
                words,
                "mercury",
                "mercure",
                "mercurio",
                "merkur",
                "merkury",
                "venus",
                "mars",
                "jupiter",
                "saturn",
                "saturne",
                "saturno",
                "uranus",
                "neptune",
                "neptun",
                "pluto",
                "pluton",
                "plutone"))
        {
            return "PLANETARY";
        }

        if (ContainsAny(
                words,
                "comet",
                "comete",
                "cometa",
                "komet",
                "kometa",
                "komeet",
                "komeetta",
                "ustokos",
                "مذنب")
            || System.Text.RegularExpressions.Regex.IsMatch(
                target,
                @"(?:^|\s)(?:[cpd]|\d+[pd])/[a-z0-9]",
                System.Text.RegularExpressions.RegexOptions.CultureInvariant))
        {
            return "COMET";
        }

        if (ContainsAny(
                words,
                "asteroid",
                "asteroida",
                "asteroide",
                "asteroidi",
                "planetoid",
                "planetoide",
                "kisbolygo")
            || target.Contains("minor planet", StringComparison.Ordinal)
            || System.Text.RegularExpressions.Regex.IsMatch(
                targetName ?? string.Empty,
                @"^\s*\(\d{1,7}\)",
                System.Text.RegularExpressions.RegexOptions.CultureInvariant)
            || ContainsAny(words, "ceres", "vesta", "pallas", "hygiea"))
        {
            return "ASTEROID";
        }

        return frameType == "VIDEO"
            || Path.GetExtension(localPath).Equals(".ser", StringComparison.OrdinalIgnoreCase)
            || Path.GetExtension(localPath).Equals(".avi", StringComparison.OrdinalIgnoreCase)
                ? "PLANETARY"
                : "DEEP_SKY";
    }

    private static bool ContainsAny(
        IEnumerable<string> words,
        params string[] candidates)
    {
        var values = words.ToHashSet(StringComparer.Ordinal);
        return candidates.Any(values.Contains);
    }

    private static string ClassificationText(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        var decomposed = value.Normalize(NormalizationForm.FormD);
        var characters = decomposed
            .Where(character =>
                CharUnicodeInfo.GetUnicodeCategory(character) != UnicodeCategory.NonSpacingMark)
            .Select(character =>
                char.IsLetterOrDigit(character) || character == '/'
                    ? char.ToLowerInvariant(character)
                    : ' ')
            .ToArray();
        return string.Join(
            ' ',
            new string(characters).Split(' ', StringSplitOptions.RemoveEmptyEntries));
    }

    private static string ResolveBinning(ImageMetaData? metadata)
    {
        if (!string.IsNullOrWhiteSpace(metadata?.Image?.Binning))
        {
            return metadata.Image.Binning;
        }

        return metadata?.Camera is { BinX: > 0, BinY: > 0 } camera
            ? $"{camera.BinX}x{camera.BinY}"
            : "1x1";
    }

    private static string? BayerPattern(ImageMetaData? metadata)
    {
        var pattern = metadata?.Camera?.BayerPattern.ToString().ToUpperInvariant();
        return pattern is "RGGB" or "GRBG" or "GBRG" or "BGGR" ? pattern : null;
    }

    private static string? ColorFormat(ImageMetaData? metadata, bool isBayered) =>
        isBayered
            ? BayerPattern(metadata) ?? "BAYER"
            : Clean(metadata?.Camera?.SensorType.ToString());

    private static string SensorMode(ImageMetaData? metadata, bool isBayered)
    {
        if (isBayered)
        {
            return "RAW_MOSAIC";
        }

        var sensorType = metadata?.Camera?.SensorType.ToString();
        if (sensorType?.Contains("mono", StringComparison.OrdinalIgnoreCase) == true)
        {
            return "MONO";
        }

        if (sensorType?.Contains("color", StringComparison.OrdinalIgnoreCase) == true)
        {
            return "COLOR";
        }

        return "UNKNOWN";
    }

    private static DateTimeOffset? ValidDate(DateTime? value)
    {
        if (value is null || value == DateTime.MinValue || value == DateTime.MaxValue)
        {
            return null;
        }

        return value.Value.Kind switch
        {
            DateTimeKind.Utc => new DateTimeOffset(value.Value, TimeSpan.Zero),
            DateTimeKind.Local => new DateTimeOffset(value.Value),
            _ => new DateTimeOffset(DateTime.SpecifyKind(value.Value, DateTimeKind.Local))
        };
    }

    private static double? Finite(double? value) =>
        value is not null && double.IsFinite(value.Value) ? value.Value : null;

    private static double? NonNegative(double? value)
    {
        var finite = Finite(value);
        return finite is >= 0 ? finite : null;
    }

    private static int? ValidPositive(int? value) => value is > 0 ? value : null;

    private static int? ValidNonNegative(int? value) => value is >= 0 ? value : null;

    private static int? ValidBitDepth(int? value) => value is >= 1 and <= 64 ? value : null;

    private static string SafeHeaderKey(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        var safe = string.Concat(
            value.Trim().Take(64).Where(character =>
                char.IsLetterOrDigit(character) || character is '_' or '-' or '.'));
        return safe;
    }

    private static string? Clean(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
