// Copyright (c) Honua, Inc. and contributors.
// Licensed under the Apache License, Version 2.0. See the LICENSE file in the repository root.

using Honua.Mobile.Maui.Annotations;
using Honua.Sdk.Geometry;
using NetTopologySuite.Geometries;
using NetTopologySuite.Geometries.Utilities;

namespace Honua.Mobile.Maui.Location;

/// <summary>
/// Judges positions against the real shape of one geofence. The SDK evaluator measures in the units of the
/// coordinates, so shape and positions are first scaled to meters around the center of the wake-up circle.
/// </summary>
internal sealed class GeofenceRegionEvaluator
{
    private const double MetersPerDegreeLatitude = 111_320d;

    private static readonly GeometryFactory LocalPlane = new();
    private static readonly Coordinate LocalCenter = new(0, 0);

    private readonly AffineTransformation _toLocalMeters;
    private readonly double _centerLongitude;
    private readonly HonuaGeofenceEvaluator _evaluator;
    private readonly HonuaGeofenceEvaluationState _state = new();
    private readonly Coordinate _beyondWakeRegion;

    public GeofenceRegionEvaluator(HonuaSdkGeofenceRegionBinding binding, HonuaGeofenceRegion wakeRegion)
    {
        Binding = binding;
        _centerLongitude = wakeRegion.Center.Longitude;
        _toLocalMeters = CreateLocalMetersTransformation(wakeRegion.Center);
        _beyondWakeRegion = new Coordinate(0, 2 * wakeRegion.RadiusMeters);
        _evaluator = new HonuaGeofenceEvaluator(
        [
            new HonuaGeofenceDefinition
            {
                GeofenceId = binding.GeofenceId,
                Geometry = LocalPlane.CreateGeometry(_toLocalMeters.Transform(binding.Definition.Geometry)),
                BufferDistance = binding.Definition.BufferDistance,
                ProximityDistance = binding.Definition.ProximityDistance,
            },
        ]);
    }

    public HonuaSdkGeofenceRegionBinding Binding { get; }

    public static double GetRadiusMeters(Geometry shape, HonuaMapCoordinate center)
    {
        var envelope = CreateLocalMetersTransformation(center)
            .Transform(shape.Factory.ToGeometry(shape.EnvelopeInternal))
            .EnvelopeInternal;
        return double.Hypot(
            Math.Max(Math.Abs(envelope.MinX), Math.Abs(envelope.MaxX)),
            Math.Max(Math.Abs(envelope.MinY), Math.Abs(envelope.MaxY)));
    }

    public HonuaGeofenceEvaluation Evaluate(HonuaMapCoordinate position) => EvaluateLocal(ToLocalMeters(position));

    /// <summary>Records that the device left the circle that encloses the shape and its distances.</summary>
    public HonuaGeofenceEvaluation EvaluateBeyondWakeRegion() => EvaluateLocal(_beyondWakeRegion);

    /// <summary>Whether the device is so far away that the operating system will report its next arrival.</summary>
    public bool IsFarBeyondWakeRegion(HonuaMapCoordinate position)
        => ToLocalMeters(position).Distance(LocalCenter) >= _beyondWakeRegion.Distance(LocalCenter);

    private Coordinate ToLocalMeters(HonuaMapCoordinate position)
    {
        var deltaLon = position.Longitude - _centerLongitude;
        if (deltaLon > 180d || deltaLon < -180d)
        {
            deltaLon -= 360d * Math.Round(deltaLon / 360d);
        }

        return _toLocalMeters.Transform(new Coordinate(_centerLongitude + deltaLon, position.Latitude), new Coordinate());
    }

    private HonuaGeofenceEvaluation EvaluateLocal(Coordinate position)
        => _evaluator.Evaluate(new HonuaGeofencePosition { Location = LocalPlane.CreatePoint(position) }, _state)[0];

    private static AffineTransformation CreateLocalMetersTransformation(HonuaMapCoordinate center)
        => AffineTransformation.TranslationInstance(-center.Longitude, -center.Latitude)
            .Scale(MetersPerDegreeLatitude * Math.Cos(double.DegreesToRadians(center.Latitude)), MetersPerDegreeLatitude);
}
