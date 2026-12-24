// Copyright (c) Honua, Inc. and contributors.
// Licensed under the Apache License, Version 2.0. See the LICENSE file in the repository root.

using System.ComponentModel;
using System.Globalization;

namespace Honua.Mobile.Maui.Annotations;

/// <summary>
/// Geographic coordinate in WGS84 latitude/longitude order.
/// </summary>
[TypeConverter(typeof(HonuaMapCoordinateTypeConverter))]
public readonly record struct HonuaMapCoordinate
{
    /// <summary>Creates a coordinate from degrees. Latitude is from -90 to 90 and longitude from -180 to 180.</summary>
    public HonuaMapCoordinate(double latitude, double longitude)
    {
        if (double.IsNaN(latitude) || double.IsInfinity(latitude) || latitude is < -90 or > 90)
        {
            throw new ArgumentOutOfRangeException(nameof(latitude), "Latitude must be between -90 and 90 degrees.");
        }

        if (double.IsNaN(longitude) || double.IsInfinity(longitude) || longitude is < -180 or > 180)
        {
            throw new ArgumentOutOfRangeException(nameof(longitude), "Longitude must be between -180 and 180 degrees.");
        }

        Latitude = latitude;
        Longitude = longitude;
    }

    /// <summary>Degrees north of the equator.</summary>
    public double Latitude { get; }

    /// <summary>Degrees east of Greenwich.</summary>
    public double Longitude { get; }

    /// <summary>
    /// Parses a comma-separated WGS84 coordinate string in <c>"latitude,longitude"</c> order using invariant culture.
    /// </summary>
    /// <param name="value">String literal such as <c>"47.6062,-122.3321"</c>.</param>
    /// <returns>The parsed <see cref="HonuaMapCoordinate"/>.</returns>
    /// <exception cref="FormatException">Thrown when <paramref name="value"/> is not a valid <c>"lat,lon"</c> literal.</exception>
    /// <exception cref="ArgumentOutOfRangeException">Thrown when latitude or longitude falls outside WGS84 bounds.</exception>
    public static HonuaMapCoordinate Parse(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new FormatException("Coordinate value cannot be null or whitespace. Expected 'latitude,longitude'.");
        }

        var span = value.AsSpan().Trim();
        var commaIndex = span.IndexOf(',');
        if (commaIndex <= 0 || commaIndex == span.Length - 1 || span[(commaIndex + 1)..].IndexOf(',') >= 0)
        {
            throw new FormatException($"Invalid coordinate literal '{value}'. Expected 'latitude,longitude'.");
        }

        var latSpan = span[..commaIndex].Trim();
        var lonSpan = span[(commaIndex + 1)..].Trim();

        if (!double.TryParse(latSpan, NumberStyles.Float, CultureInfo.InvariantCulture, out var latitude)
            || !double.TryParse(lonSpan, NumberStyles.Float, CultureInfo.InvariantCulture, out var longitude))
        {
            throw new FormatException($"Invalid coordinate literal '{value}'. Expected numeric 'latitude,longitude'.");
        }

        return new HonuaMapCoordinate(latitude, longitude);
    }

    /// <summary>
    /// Attempts to parse a comma-separated WGS84 coordinate string in <c>"latitude,longitude"</c> order using invariant culture.
    /// </summary>
    /// <param name="value">String literal such as <c>"47.6062,-122.3321"</c>.</param>
    /// <param name="coordinate">When successful, contains the parsed coordinate.</param>
    /// <returns><see langword="true"/> if parsing and range validation succeeded; otherwise <see langword="false"/>.</returns>
    public static bool TryParse(string? value, out HonuaMapCoordinate coordinate)
    {
        coordinate = default;
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        var span = value.AsSpan().Trim();
        var commaIndex = span.IndexOf(',');
        if (commaIndex <= 0 || commaIndex == span.Length - 1 || span[(commaIndex + 1)..].IndexOf(',') >= 0)
        {
            return false;
        }

        var latSpan = span[..commaIndex].Trim();
        var lonSpan = span[(commaIndex + 1)..].Trim();

        if (!double.TryParse(latSpan, NumberStyles.Float, CultureInfo.InvariantCulture, out var latitude)
            || !double.TryParse(lonSpan, NumberStyles.Float, CultureInfo.InvariantCulture, out var longitude))
        {
            return false;
        }

        if (!double.IsFinite(latitude) || latitude is < -90 or > 90
            || !double.IsFinite(longitude) || longitude is < -180 or > 180)
        {
            return false;
        }

        coordinate = new HonuaMapCoordinate(latitude, longitude);
        return true;
    }

    /// <summary>
    /// Formats the coordinate as an invariant-culture <c>"latitude,longitude"</c> string.
    /// </summary>
    public string ToInvariantString()
        => string.Create(CultureInfo.InvariantCulture, $"{Latitude:R},{Longitude:R}");
}
