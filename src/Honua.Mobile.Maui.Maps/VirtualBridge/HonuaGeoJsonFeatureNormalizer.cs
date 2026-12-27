// Copyright (c) Honua, Inc. and contributors.
// Licensed under the Apache License, Version 2.0. See the LICENSE file in the repository root.

using System.Buffers;
using System.Globalization;
using System.Text.Json;
using Honua.Sdk.Geometry;
using NetTopologySuite.Geometries;

namespace Honua.Mobile.Maui.Maps.VirtualBridge;

/// <summary>
/// Normalizes stored GeoPackage feature JSON payloads (GeoJSON or GeoServices JSON, in EPSG:4326 or projected CRS)
/// into a canonical RFC 7946 EPSG:4326 GeoJSON <c>FeatureCollection</c> using <c>Honua.Sdk.Geometry</c> (NTS + ProjNET).
/// </summary>
public sealed class HonuaGeoJsonFeatureNormalizer
{
    /// <summary>
    /// The feature property that carries the exact id to the map host, which reads the same name. The map engine turns
    /// GeoJSON ids into numbers.
    /// </summary>
    internal const string ExactIdProperty = "honua:id";

    private static readonly HonuaFeatureReprojector DefaultReprojector = new();
    private readonly HonuaFeatureReprojector _reprojector;

    /// <summary>Initializes a new <see cref="HonuaGeoJsonFeatureNormalizer"/>.</summary>
    public HonuaGeoJsonFeatureNormalizer(HonuaFeatureReprojector? reprojector = null)
    {
        _reprojector = reprojector ?? DefaultReprojector;
    }

    /// <summary>
    /// Converts raw feature JSON payloads into canonical RFC 7946 EPSG:4326 UTF-8 GeoJSON bytes.
    /// </summary>
    /// <param name="featureJsons">Raw feature JSON strings from <c>IGeoPackageSyncStore.GetFeaturesAsync</c>.</param>
    /// <param name="defaultSourceCrs">Optional default source CRS identifier (for example <c>EPSG:3857</c> or <c>EPSG:4326</c>).</param>
    public byte[] NormalizeToFeatureCollectionUtf8(
        IReadOnlyList<string> featureJsons,
        string? defaultSourceCrs = null)
    {
        ArgumentNullException.ThrowIfNull(featureJsons);

        var defaultSr = ResolveSpatialReference(defaultSourceCrs) ?? HonuaSpatialReference.Wgs84;
        var buffer = new ArrayBufferWriter<byte>(Math.Max(256, featureJsons.Count * 128));

        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("type", "FeatureCollection");
            writer.WritePropertyName("features");
            writer.WriteStartArray();

            foreach (var rawFeatureJson in featureJsons)
            {
                if (string.IsNullOrWhiteSpace(rawFeatureJson))
                {
                    continue;
                }

                using var doc = JsonDocument.Parse(rawFeatureJson);
                if (doc.RootElement.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                WriteNormalizedFeature(writer, doc.RootElement, defaultSr);
            }

            writer.WriteEndArray();
            writer.WriteEndObject();
        }

        return buffer.WrittenSpan.ToArray();
    }

    private void WriteNormalizedFeature(
        Utf8JsonWriter writer,
        JsonElement featureRoot,
        HonuaSpatialReference defaultSourceSr)
    {
        writer.WriteStartObject();
        writer.WriteString("type", "Feature");

        if (TryGetFeatureId(featureRoot, out var idElement))
        {
            writer.WritePropertyName("id");
            idElement.WriteTo(writer);
        }

        writer.WritePropertyName("geometry");
        if (featureRoot.TryGetProperty("geometry", out var geometryElement)
            && geometryElement.ValueKind == JsonValueKind.Object)
        {
            var featureSr = TryExtractSpatialReference(geometryElement)
                ?? TryExtractSpatialReference(featureRoot)
                ?? defaultSourceSr;

            var normalizedGeometry = NormalizeAndReprojectGeometry(geometryElement, featureSr);
            if (normalizedGeometry is not null)
            {
                normalizedGeometry.Value.WriteTo(writer);
            }
            else
            {
                writer.WriteNullValue();
            }
        }
        else
        {
            writer.WriteNullValue();
        }

        writer.WritePropertyName("properties");
        writer.WriteStartObject();
        if ((featureRoot.TryGetProperty("properties", out var properties) && properties.ValueKind == JsonValueKind.Object)
            || (featureRoot.TryGetProperty("attributes", out properties) && properties.ValueKind == JsonValueKind.Object))
        {
            foreach (var property in properties.EnumerateObject().Where(property => !property.NameEquals(ExactIdProperty)))
            {
                property.WriteTo(writer);
            }
        }

        if (idElement.ValueKind != JsonValueKind.Undefined)
        {
            writer.WriteString(ExactIdProperty, idElement.ToString());
        }

        writer.WriteEndObject();
        writer.WriteEndObject();
    }

    /// <summary>
    /// Normalizes a single GeoJSON or GeoServices geometry object and reprojects it to WGS84 (EPSG:4326) when needed.
    /// </summary>
    /// <param name="geometryElement">Raw GeoJSON or GeoServices geometry JSON object.</param>
    /// <param name="defaultSourceCrs">Optional fallback CRS identifier when the geometry does not embed a spatial reference.</param>
    /// <returns>Canonical RFC 7946 EPSG:4326 GeoJSON geometry element, or <see langword="null"/> if parsing fails.</returns>
    public JsonElement? NormalizeGeometryToWgs84(JsonElement geometryElement, string? defaultSourceCrs = null)
    {
        if (geometryElement.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        if (TryGetStatedCrs(geometryElement) is { } crs && ResolveSpatialReference(crs) is null)
        {
            throw new NotSupportedException($"The coordinate system '{crs}' is not supported.");
        }

        var sourceSr = TryExtractSpatialReference(geometryElement)
            ?? ResolveSpatialReference(defaultSourceCrs)
            ?? HonuaSpatialReference.Wgs84;

        return NormalizeAndReprojectGeometry(geometryElement, sourceSr);
    }

    private JsonElement? NormalizeAndReprojectGeometry(
        JsonElement geometryElement,
        HonuaSpatialReference sourceSr)
    {
        Geometry? ntsGeometry = null;

        if (geometryElement.TryGetProperty("type", out var typeProp) && typeProp.ValueKind == JsonValueKind.String)
        {
            ntsGeometry = GeoJsonGeometryConverter.ReadGeometry(geometryElement);
            if (HasLatitudeFirst(geometryElement))
            {
                ntsGeometry?.Apply(new AxisOrderSwap());
            }
        }
        else
        {
            ntsGeometry = GeoServicesGeometryConverter.ReadGeometry(geometryElement);
        }

        if (ntsGeometry is null)
        {
            return null;
        }

        var wgs84Geometry = HonuaFeatureReprojector.AreEquivalent(sourceSr, HonuaSpatialReference.Wgs84)
            ? ntsGeometry
            : _reprojector.Reproject(ntsGeometry, sourceSr, HonuaSpatialReference.Wgs84);

        return GeoJsonGeometryConverter.WriteGeometry(wgs84Geometry);
    }

    private static bool TryGetFeatureId(JsonElement root, out JsonElement idElement)
    {
        if (root.TryGetProperty("id", out idElement)
            && idElement.ValueKind is JsonValueKind.String or JsonValueKind.Number)
        {
            return true;
        }

        if (root.TryGetProperty("attributes", out var attrs) && attrs.ValueKind == JsonValueKind.Object)
        {
            foreach (var candidateName in new[] { "objectid", "OBJECTID", "ObjectId", "fid", "FID", "id" })
            {
                if (attrs.TryGetProperty(candidateName, out idElement)
                    && idElement.ValueKind is JsonValueKind.String or JsonValueKind.Number)
                {
                    return true;
                }
            }
        }

        idElement = default;
        return false;
    }

    private static HonuaSpatialReference? TryExtractSpatialReference(JsonElement element)
    {
        if (element.TryGetProperty("spatialReference", out var srElement) && srElement.ValueKind == JsonValueKind.Object)
        {
            if (srElement.TryGetProperty("latestWkid", out var latestWkidProp) &&
                latestWkidProp.ValueKind == JsonValueKind.Number &&
                latestWkidProp.TryGetInt32(out var latestWkid) &&
                latestWkid > 0)
            {
                return HonuaSpatialReference.FromWkid(latestWkid);
            }

            if (srElement.TryGetProperty("wkid", out var wkidProp) &&
                wkidProp.ValueKind == JsonValueKind.Number &&
                wkidProp.TryGetInt32(out var wkid) &&
                wkid > 0)
            {
                return HonuaSpatialReference.FromWkid(wkid);
            }

            if (srElement.TryGetProperty("wkt", out var wktProp) && wktProp.ValueKind == JsonValueKind.String)
            {
                var wkt = wktProp.GetString();
                if (!string.IsNullOrWhiteSpace(wkt))
                {
                    return HonuaSpatialReference.FromWkt(wkt);
                }
            }
        }

        return ResolveSpatialReference(TryGetStatedCrs(element));
    }

    private static string? TryGetStatedCrs(JsonElement element)
        => element.TryGetProperty("crs", out var crs) && crs.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(crs.GetString())
            ? crs.GetString()
            : null;

    /// <summary>
    /// The OGC identifier of EPSG code 4326 has the axis order of the registry, which is latitude first. The short form
    /// means longitude first here. The device cannot convert other geographic coordinate systems.
    /// </summary>
    private static bool HasLatitudeFirst(JsonElement geometry)
        => TryGetStatedCrs(geometry)?.Trim() is { } crs
            && (crs.StartsWith("http", StringComparison.OrdinalIgnoreCase) || crs.StartsWith("urn:", StringComparison.OrdinalIgnoreCase))
            && ResolveSpatialReference(crs) is { Code: 4326 }
            && !IsCrs84(crs);

    /// <summary>CRS84h is CRS84 with a height.</summary>
    private static bool IsCrs84(string crs) => crs[(crs.LastIndexOfAny(['/', ':']) + 1)..].ToUpperInvariant() is "CRS84" or "CRS84H";

    internal static HonuaSpatialReference? ResolveSpatialReference(string? crs)
    {
        if (string.IsNullOrWhiteSpace(crs))
        {
            return null;
        }

        var trimmed = crs.Trim();
        if (IsCrs84(trimmed))
        {
            return HonuaSpatialReference.Wgs84;
        }

        if (int.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out var rawWkid))
        {
            return rawWkid > 0 ? HonuaSpatialReference.FromWkid(rawWkid) : null;
        }

        return HonuaSpatialReference.TryParse(trimmed, out var parsed) ? parsed : null;
    }

    private sealed class AxisOrderSwap : ICoordinateSequenceFilter
    {
        public bool Done => false;

        public bool GeometryChanged => true;

        public void Filter(CoordinateSequence sequence, int index)
        {
            var x = sequence.GetX(index);
            sequence.SetX(index, sequence.GetY(index));
            sequence.SetY(index, x);
        }
    }
}
