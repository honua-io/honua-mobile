// Copyright (c) Honua, Inc. and contributors.
// Licensed under the Apache License, Version 2.0. See the LICENSE file in the repository root.

namespace Honua.Mobile.Maui.Annotations;

/// <summary>
/// Axis-aligned geographic bounding box for annotation queries.
/// </summary>
public readonly record struct HonuaAnnotationBounds
{
    /// <summary>Creates a box from its edges in degrees. Each minimum must not exceed its maximum.</summary>
    public HonuaAnnotationBounds(
        double minLongitude,
        double minLatitude,
        double maxLongitude,
        double maxLatitude)
    {
        if (minLongitude > maxLongitude)
        {
            throw new ArgumentException("Minimum longitude must be less than or equal to maximum longitude.");
        }

        if (minLatitude > maxLatitude)
        {
            throw new ArgumentException("Minimum latitude must be less than or equal to maximum latitude.");
        }

        _ = new HonuaMapCoordinate(minLatitude, minLongitude);
        _ = new HonuaMapCoordinate(maxLatitude, maxLongitude);

        MinLongitude = minLongitude;
        MinLatitude = minLatitude;
        MaxLongitude = maxLongitude;
        MaxLatitude = maxLatitude;
    }

    /// <summary>Western edge in degrees.</summary>
    public double MinLongitude { get; }

    /// <summary>Southern edge in degrees.</summary>
    public double MinLatitude { get; }

    /// <summary>Eastern edge in degrees.</summary>
    public double MaxLongitude { get; }

    /// <summary>Northern edge in degrees.</summary>
    public double MaxLatitude { get; }

    /// <summary>Whether a coordinate lies inside the box or on its edge.</summary>
    public bool Contains(HonuaMapCoordinate coordinate) =>
        coordinate.Longitude >= MinLongitude
        && coordinate.Longitude <= MaxLongitude
        && coordinate.Latitude >= MinLatitude
        && coordinate.Latitude <= MaxLatitude;

    /// <summary>Whether two boxes overlap or touch.</summary>
    public bool Intersects(HonuaAnnotationBounds other) =>
        MinLongitude <= other.MaxLongitude
        && MaxLongitude >= other.MinLongitude
        && MinLatitude <= other.MaxLatitude
        && MaxLatitude >= other.MinLatitude;

    /// <summary>Returns the smallest box that holds every coordinate. At least one is required.</summary>
    public static HonuaAnnotationBounds FromCoordinates(IEnumerable<HonuaMapCoordinate> coordinates)
    {
        ArgumentNullException.ThrowIfNull(coordinates);

        var materialized = coordinates as IReadOnlyCollection<HonuaMapCoordinate> ?? coordinates.ToArray();
        if (materialized.Count == 0)
        {
            throw new ArgumentException("At least one coordinate is required.", nameof(coordinates));
        }

        return new HonuaAnnotationBounds(
            materialized.Min(coordinate => coordinate.Longitude),
            materialized.Min(coordinate => coordinate.Latitude),
            materialized.Max(coordinate => coordinate.Longitude),
            materialized.Max(coordinate => coordinate.Latitude));
    }
}
