// Copyright (c) Honua, Inc. and contributors.
// Licensed under the Apache License, Version 2.0. See the LICENSE file in the repository root.

using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Honua.Sdk.Field.Records;
using MauiLocation = Microsoft.Maui.Devices.Sensors.Location;

namespace Honua.Mobile.Maui.Location;

/// <summary>Where a captured position came from.</summary>
public enum FieldLocationSourceKind
{
    /// <summary>The source is not known.</summary>
    Unknown,
    /// <summary>Receiver inside the device.</summary>
    BuiltInGps,
    /// <summary>Separate receiver that is connected to the device.</summary>
    ExternalGnss,
    /// <summary>Mobile or wireless network.</summary>
    Network,
    /// <summary>Position that the user entered.</summary>
    Manual,
    /// <summary>Simulated position.</summary>
    Simulator,
}

/// <summary>Details of the receiver that gave a position.</summary>
public sealed record FieldLocationReceiverMetadata
{
    /// <summary>Name of the receiver.</summary>
    public string? Name { get; init; }

    /// <summary>Maker of the receiver.</summary>
    public string? Manufacturer { get; init; }

    /// <summary>Model of the receiver.</summary>
    public string? Model { get; init; }

    /// <summary>Firmware version of the receiver.</summary>
    public string? FirmwareVersion { get; init; }

    /// <summary>Serial number of the receiver.</summary>
    public string? SerialNumber { get; init; }

    /// <summary>Whether the receiver is separate from the device.</summary>
    public bool IsExternal { get; init; }

    /// <summary>More details of the receiver.</summary>
    public Dictionary<string, string> Properties { get; init; } = new(StringComparer.OrdinalIgnoreCase);
}

/// <summary>Details that the app knows about a position and the platform does not report.</summary>
public sealed record FieldLocationCaptureMetadata
{
    /// <summary>Where the position came from.</summary>
    public FieldLocationSourceKind SourceKind { get; init; } = FieldLocationSourceKind.Unknown;

    /// <summary>Name of the location provider.</summary>
    public string? Provider { get; init; }

    /// <summary>Receiver that gave the position.</summary>
    public FieldLocationReceiverMetadata? Receiver { get; init; }

    /// <summary>More details to keep with the position.</summary>
    public Dictionary<string, string> Properties { get; init; } = new(StringComparer.OrdinalIgnoreCase);
}

/// <summary>Position with the details that show how it was captured, ready to store with a record.</summary>
public sealed record FieldLocationCaptureEvidence
{
    /// <summary>Degrees north of the equator.</summary>
    public required double Latitude { get; init; }

    /// <summary>Degrees east of Greenwich.</summary>
    public required double Longitude { get; init; }

    /// <summary>Height in metres.</summary>
    public double? AltitudeMeters { get; init; }

    /// <summary>Horizontal accuracy in metres.</summary>
    public double? HorizontalAccuracyMeters { get; init; }

    /// <summary>Vertical accuracy in metres.</summary>
    public double? VerticalAccuracyMeters { get; init; }

    /// <summary>Speed in metres per second.</summary>
    public double? SpeedMetersPerSecond { get; init; }

    /// <summary>Direction of travel in degrees clockwise from north.</summary>
    public double? HeadingDegrees { get; init; }

    /// <summary>Time of the position, in UTC.</summary>
    public DateTimeOffset CapturedAtUtc { get; init; } = DateTimeOffset.UtcNow;

    /// <summary>Where the position came from.</summary>
    public FieldLocationSourceKind SourceKind { get; init; } = FieldLocationSourceKind.Unknown;

    /// <summary>Name of the location provider.</summary>
    public string? Provider { get; init; }

    /// <summary>Whether the platform reports the position as simulated.</summary>
    public bool? IsMockProvider { get; init; }

    /// <summary>Whether the user allowed only an approximate position.</summary>
    public bool? ReducedAccuracy { get; init; }

    /// <summary>Name of the level that <see cref="AltitudeMeters"/> is measured from.</summary>
    public string? AltitudeReferenceSystem { get; init; }

    /// <summary>Receiver that gave the position.</summary>
    public FieldLocationReceiverMetadata? Receiver { get; init; }

    /// <summary>More details of the capture.</summary>
    public Dictionary<string, string> Properties { get; init; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Returns the position and its accuracy as a form value.</summary>
    public FieldGeoPoint ToFieldGeoPoint() => new(Latitude, Longitude, HorizontalAccuracyMeters);

    /// <summary>Returns the known values as attributes whose names start with <paramref name="prefix"/>.</summary>
    public Dictionary<string, object?> ToAttributes(string prefix)
    {
        var normalizedPrefix = FieldLocationMetadataMapper.SanitizeAttributeKey(prefix);
        var values = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
        {
            [$"{normalizedPrefix}_source"] = SourceKind.ToString(),
            [$"{normalizedPrefix}_source_label"] = FieldLocationMetadataMapper.FormatSource(SourceKind),
            [$"{normalizedPrefix}_captured_at_utc"] = CapturedAtUtc.UtcDateTime,
            [$"{normalizedPrefix}_latitude"] = Latitude,
            [$"{normalizedPrefix}_longitude"] = Longitude,
        };

        AddIfPresent(values, $"{normalizedPrefix}_accuracy_m", HorizontalAccuracyMeters);
        AddIfPresent(values, $"{normalizedPrefix}_vertical_accuracy_m", VerticalAccuracyMeters);
        AddIfPresent(values, $"{normalizedPrefix}_altitude_m", AltitudeMeters);
        AddIfPresent(values, $"{normalizedPrefix}_speed_mps", SpeedMetersPerSecond);
        AddIfPresent(values, $"{normalizedPrefix}_heading_deg", HeadingDegrees);
        AddIfPresent(values, $"{normalizedPrefix}_provider", Provider);
        AddIfPresent(values, $"{normalizedPrefix}_mock_provider", IsMockProvider);
        AddIfPresent(values, $"{normalizedPrefix}_reduced_accuracy", ReducedAccuracy);
        AddIfPresent(values, $"{normalizedPrefix}_altitude_reference", AltitudeReferenceSystem);

        if (Receiver is not null)
        {
            AddIfPresent(values, $"{normalizedPrefix}_receiver_name", Receiver.Name);
            AddIfPresent(values, $"{normalizedPrefix}_receiver_manufacturer", Receiver.Manufacturer);
            AddIfPresent(values, $"{normalizedPrefix}_receiver_model", Receiver.Model);
            AddIfPresent(values, $"{normalizedPrefix}_receiver_firmware", Receiver.FirmwareVersion);
            AddIfPresent(values, $"{normalizedPrefix}_receiver_serial", Receiver.SerialNumber);
            values[$"{normalizedPrefix}_receiver_external"] = Receiver.IsExternal;

            if (Receiver.Properties.Count > 0)
            {
                values[$"{normalizedPrefix}_receiver_properties_json"] =
                    JsonSerializer.Serialize(Receiver.Properties, FieldLocationJsonContext.Default.DictionaryStringString);
            }
        }

        if (Properties.Count > 0)
        {
            values[$"{normalizedPrefix}_properties_json"] =
                JsonSerializer.Serialize(Properties, FieldLocationJsonContext.Default.DictionaryStringString);
        }

        return values;
    }

    private static void AddIfPresent(Dictionary<string, object?> values, string key, object? value)
    {
        if (value is null)
        {
            return;
        }

        if (value is string text && string.IsNullOrWhiteSpace(text))
        {
            return;
        }

        values[key] = value;
    }
}

/// <summary>Position from the platform with the details that the app added.</summary>
public sealed record FieldLocationFix
{
    /// <summary>Position from the platform.</summary>
    public required MauiLocation Location { get; init; }

    /// <summary>Where the position came from.</summary>
    public FieldLocationSourceKind SourceKind { get; init; } = FieldLocationSourceKind.Unknown;

    /// <summary>Name of the location provider.</summary>
    public string? Provider { get; init; }

    /// <summary>Receiver that gave the position.</summary>
    public FieldLocationReceiverMetadata? Receiver { get; init; }

    /// <summary>More details of the capture.</summary>
    public Dictionary<string, string> Properties { get; init; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Time of the position in UTC, or the current time when the platform gives none.</summary>
    public DateTimeOffset CapturedAtUtc => Location.Timestamp == default
        ? DateTimeOffset.UtcNow
        : Location.Timestamp.ToUniversalTime();

    /// <summary>Returns the position in the form that is stored. Values that are not usable are left out.</summary>
    public FieldLocationCaptureEvidence ToEvidence()
    {
        return new FieldLocationCaptureEvidence
        {
            Latitude = Location.Latitude,
            Longitude = Location.Longitude,
            AltitudeMeters = FieldLocationMetadataMapper.NormalizeFinite(Location.Altitude),
            HorizontalAccuracyMeters = FieldLocationMetadataMapper.NormalizeNonNegative(Location.Accuracy),
            VerticalAccuracyMeters = FieldLocationMetadataMapper.NormalizeNonNegative(Location.VerticalAccuracy),
            SpeedMetersPerSecond = FieldLocationMetadataMapper.NormalizeNonNegative(Location.Speed),
            HeadingDegrees = FieldLocationMetadataMapper.NormalizeHeading(Location.Course),
            CapturedAtUtc = CapturedAtUtc,
            SourceKind = SourceKind,
            Provider = Provider,
            IsMockProvider = Location.IsFromMockProvider,
            ReducedAccuracy = Location.ReducedAccuracy,
            AltitudeReferenceSystem = Location.AltitudeReferenceSystem.ToString(),
            Receiver = Receiver,
            Properties = new Dictionary<string, string>(Properties, StringComparer.OrdinalIgnoreCase)
        };
    }
}

/// <summary>Converts captured positions to text, attributes and JSON.</summary>
public static class FieldLocationMetadataMapper
{
    /// <summary>Joins a position from the platform with the details that the app knows about it.</summary>
    public static FieldLocationFix FromMauiLocation(
        MauiLocation location,
        FieldLocationCaptureMetadata? metadata = null)
    {
        ArgumentNullException.ThrowIfNull(location);

        var properties = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (metadata?.Properties is { Count: > 0 })
        {
            foreach (var property in metadata.Properties)
            {
                if (!string.IsNullOrWhiteSpace(property.Key) && !string.IsNullOrWhiteSpace(property.Value))
                {
                    properties[property.Key.Trim()] = property.Value.Trim();
                }
            }
        }

        return new FieldLocationFix
        {
            Location = location,
            SourceKind = ResolveSourceKind(location, metadata),
            Provider = NormalizeText(metadata?.Provider) ?? ReadProperty(properties, "provider"),
            Receiver = metadata?.Receiver,
            Properties = properties
        };
    }

    /// <summary>Describes the source, accuracy and time of a position in one line of English.</summary>
    public static string FormatEvidence(FieldLocationCaptureEvidence? evidence)
    {
        if (evidence is null)
        {
            return "GPS not captured";
        }

        var parts = new List<string>
        {
            FormatSource(evidence.SourceKind)
        };

        if (evidence.HorizontalAccuracyMeters.HasValue)
        {
            parts.Add($"accuracy {evidence.HorizontalAccuracyMeters.Value:F1} m");
        }
        else
        {
            parts.Add("accuracy unknown");
        }

        if (evidence.VerticalAccuracyMeters.HasValue)
        {
            parts.Add($"vertical {evidence.VerticalAccuracyMeters.Value:F1} m");
        }

        if (!string.IsNullOrWhiteSpace(evidence.Provider))
        {
            parts.Add($"provider {evidence.Provider}");
        }

        if (evidence.Receiver?.IsExternal == true &&
            !string.IsNullOrWhiteSpace(evidence.Receiver.Name))
        {
            parts.Add($"receiver {evidence.Receiver.Name}");
        }

        parts.Add($"captured {evidence.CapturedAtUtc.UtcDateTime:u}");
        return string.Join("; ", parts);
    }

    /// <summary>Returns the English name of a source.</summary>
    public static string FormatSource(FieldLocationSourceKind sourceKind)
    {
        return sourceKind switch
        {
            FieldLocationSourceKind.BuiltInGps => "Built-in GPS",
            FieldLocationSourceKind.ExternalGnss => "External GNSS",
            FieldLocationSourceKind.Network => "Network location",
            FieldLocationSourceKind.Manual => "Manual location",
            FieldLocationSourceKind.Simulator => "Simulated location",
            _ => "Location source unknown"
        };
    }

    /// <summary>Adds the attributes of a position. Existing values stay unless <paramref name="overwrite"/> is on.</summary>
    public static void AddAttributes(
        IDictionary<string, object?> values,
        string prefix,
        FieldLocationCaptureEvidence? evidence,
        bool overwrite = false)
    {
        ArgumentNullException.ThrowIfNull(values);

        if (evidence is null)
        {
            return;
        }

        foreach (var attribute in evidence.ToAttributes(prefix))
        {
            if (overwrite || !values.ContainsKey(attribute.Key))
            {
                values[attribute.Key] = attribute.Value;
            }
        }
    }

    /// <summary>Returns the attribute prefix for the position of a form field.</summary>
    public static string BuildFieldEvidencePrefix(string valueKey)
    {
        return $"{SanitizeAttributeKey(valueKey)}_gps";
    }

    /// <summary>Whether a form value holds the captured position, within the tolerances.</summary>
    public static bool MatchesFieldLocation(
        FieldGeoPoint point,
        FieldLocationCaptureEvidence evidence,
        double coordinateTolerance = 0.0000001,
        double accuracyTolerance = 0.001)
    {
        ArgumentNullException.ThrowIfNull(point);
        ArgumentNullException.ThrowIfNull(evidence);

        if (!double.IsFinite(point.Latitude) ||
            !double.IsFinite(point.Longitude) ||
            !double.IsFinite(evidence.Latitude) ||
            !double.IsFinite(evidence.Longitude) ||
            !double.IsFinite(coordinateTolerance) ||
            coordinateTolerance < 0 ||
            !double.IsFinite(accuracyTolerance) ||
            accuracyTolerance < 0)
        {
            return false;
        }

        if (Math.Abs(point.Latitude - evidence.Latitude) > coordinateTolerance ||
            Math.Abs(point.Longitude - evidence.Longitude) > coordinateTolerance)
        {
            return false;
        }

        return NullableDoubleMatches(
            point.AccuracyMeters,
            evidence.HorizontalAccuracyMeters,
            accuracyTolerance);
    }

    /// <summary>Returns a photo description followed by the source, accuracy and time of its position.</summary>
    public static string ToAttachmentKeywords(
        string? description,
        FieldLocationCaptureEvidence? evidence)
    {
        var parts = new List<string>();
        if (!string.IsNullOrWhiteSpace(description))
        {
            parts.Add(description.Trim());
        }

        if (evidence is null)
        {
            return string.Join("; ", parts);
        }

        parts.Add($"honua.location.source={evidence.SourceKind}");
        AddKeyword(parts, "honua.location.accuracy_m", evidence.HorizontalAccuracyMeters);
        AddKeyword(parts, "honua.location.vertical_accuracy_m", evidence.VerticalAccuracyMeters);
        AddKeyword(parts, "honua.location.captured_at_utc", evidence.CapturedAtUtc.UtcDateTime.ToString("O", CultureInfo.InvariantCulture));
        AddKeyword(parts, "honua.location.provider", evidence.Provider);
        AddKeyword(parts, "honua.location.receiver", evidence.Receiver?.Name);
        AddKeyword(parts, "honua.location.receiver_model", evidence.Receiver?.Model);
        return string.Join("; ", parts);
    }

    /// <summary>Returns a position as JSON, or an empty string for <see langword="null"/>.</summary>
    public static string SerializeEvidence(FieldLocationCaptureEvidence? evidence)
    {
        return evidence is null ? string.Empty : JsonSerializer.Serialize(evidence, FieldLocationJsonContext.Default.FieldLocationCaptureEvidence);
    }

    /// <summary>Reads a position from JSON. Returns <see langword="null"/> when the text is empty or not valid.</summary>
    public static FieldLocationCaptureEvidence? DeserializeEvidence(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize(json, FieldLocationJsonContext.Default.FieldLocationCaptureEvidence);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    internal static double? NormalizeFinite(double? value)
    {
        return value.HasValue && double.IsFinite(value.Value) ? value.Value : null;
    }

    internal static double? NormalizeNonNegative(double? value)
    {
        return value.HasValue && double.IsFinite(value.Value) && value.Value >= 0
            ? value.Value
            : null;
    }

    internal static double? NormalizeHeading(double? value)
    {
        return value.HasValue && double.IsFinite(value.Value) && value.Value >= 0 && value.Value < 360
            ? value.Value
            : null;
    }

    internal static string SanitizeAttributeKey(string key)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            return "gps";
        }

        var builder = new StringBuilder(key.Length);
        foreach (var character in key.Trim())
        {
            builder.Append(char.IsLetterOrDigit(character) ? character : '_');
        }

        var sanitized = builder.ToString().Trim('_');
        return string.IsNullOrWhiteSpace(sanitized) ? "gps" : sanitized;
    }

    private static bool NullableDoubleMatches(double? left, double? right, double tolerance)
    {
        if (!left.HasValue || !right.HasValue)
        {
            return left.HasValue == right.HasValue;
        }

        if (!double.IsFinite(left.Value) || !double.IsFinite(right.Value))
        {
            return false;
        }

        return Math.Abs(left.Value - right.Value) <= tolerance;
    }

    private static FieldLocationSourceKind ResolveSourceKind(
        MauiLocation location,
        FieldLocationCaptureMetadata? metadata)
    {
        if (metadata?.SourceKind is { } sourceKind && sourceKind != FieldLocationSourceKind.Unknown)
        {
            return sourceKind;
        }

        if (location.IsFromMockProvider)
        {
            return FieldLocationSourceKind.Simulator;
        }

        var provider = NormalizeText(metadata?.Provider) ?? ReadProperty(metadata?.Properties, "provider");
        if (provider is null)
        {
            return FieldLocationSourceKind.BuiltInGps;
        }

        if (ContainsAny(provider, "external", "gnss", "nmea", "bluetooth", "rtk"))
        {
            return FieldLocationSourceKind.ExternalGnss;
        }

        if (ContainsAny(provider, "network", "wifi", "cell"))
        {
            return FieldLocationSourceKind.Network;
        }

        if (ContainsAny(provider, "mock", "sim"))
        {
            return FieldLocationSourceKind.Simulator;
        }

        return FieldLocationSourceKind.BuiltInGps;
    }

    private static void AddKeyword(List<string> parts, string key, double? value)
    {
        if (value.HasValue)
        {
            parts.Add($"{key}={value.Value.ToString("0.###", CultureInfo.InvariantCulture)}");
        }
    }

    private static void AddKeyword(List<string> parts, string key, string? value)
    {
        if (!string.IsNullOrWhiteSpace(value))
        {
            parts.Add($"{key}={value.Trim()}");
        }
    }

    private static string? ReadProperty(IReadOnlyDictionary<string, string>? properties, string key)
    {
        return properties is not null && properties.TryGetValue(key, out var value)
            ? NormalizeText(value)
            : null;
    }

    private static string? NormalizeText(string? value)
    {
        return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    }

    private static bool ContainsAny(string value, params string[] terms)
    {
        return terms.Any(term => value.Contains(term, StringComparison.OrdinalIgnoreCase));
    }
}

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    UseStringEnumConverter = true)]
[JsonSerializable(typeof(FieldLocationCaptureEvidence))]
[JsonSerializable(typeof(Dictionary<string, string>))]
internal sealed partial class FieldLocationJsonContext : JsonSerializerContext;
