using System.Globalization;
using System.Text.Json;
using Geospatial.V1;
using Honua.Sdk.Geometry;
using Microsoft.AspNetCore.Http;
using Coordinate = NetTopologySuite.Geometries.Coordinate;

namespace Honua.Mobile.TestSupport;

/// <summary>Where a feature is, in degrees.</summary>
public sealed record FeaturePosition(double Latitude, double Longitude)
{
    internal const int Wgs84 = 4326;
    internal const string Crs84 = "http://www.opengis.net/def/crs/OGC/1.3/CRS84";

    private static readonly HonuaCoordinateTransformer Transformer = new();

    internal Coordinate Project(int epsg)
    {
        var degrees = new Coordinate(Longitude, Latitude);
        return epsg == Wgs84
            ? degrees
            : Transformer.Transform(degrees, HonuaSpatialReference.Wgs84, HonuaSpatialReference.FromWkid(epsg));
    }

    /// <summary>Gives the coordinates in the axis order of an OGC coordinate system identifier.</summary>
    internal double[] ToOgcCoordinates(string crs)
    {
        var projected = Project(crs == Crs84 ? Wgs84 : int.Parse(crs[(crs.LastIndexOfAny(['/', ':']) + 1)..], CultureInfo.InvariantCulture));
        return IsLatitudeFirst(crs) ? [projected.Y, projected.X] : [projected.X, projected.Y];
    }

    internal bool IsIn(SpatialFilter filter)
    {
        var corners = filter.Geometry.Polygon.Rings[0].Coords;
        return IsBetween(
            Project(filter.SpatialReference?.Wkid ?? Wgs84),
            corners.Min(corner => corner.X), corners.Min(corner => corner.Y), corners.Max(corner => corner.X), corners.Max(corner => corner.Y));
    }

    internal bool IsInGeoServicesBox(IQueryCollection query)
    {
        using var box = JsonDocument.Parse(query["geometry"].ToString());
        var epsg = int.TryParse(query["inSR"], CultureInfo.InvariantCulture, out var inSr) ? inSr : Wgs84;
        return IsBetween(Project(epsg), Read("xmin"), Read("ymin"), Read("xmax"), Read("ymax"));

        double Read(string edge) => box.RootElement.GetProperty(edge).GetDouble();
    }

    internal bool IsIn(OgcBox box)
    {
        var isEastOfWest = Longitude >= box.West;
        var isWestOfEast = Longitude <= box.East;
        return Latitude >= box.South && Latitude <= box.North
            && (box.CrossesTheAntimeridian ? isEastOfWest || isWestOfEast : isEastOfWest && isWestOfEast);
    }

    private static bool IsLatitudeFirst(string crs) => crs.EndsWith("4326", StringComparison.Ordinal);

    private static bool IsBetween(Coordinate point, double minX, double minY, double maxX, double maxY)
        => point.X >= minX && point.X <= maxX && point.Y >= minY && point.Y <= maxY;

    /// <summary>A box in degrees. A west edge that is greater than the east edge means a box across the antimeridian.</summary>
    internal sealed record OgcBox(double West, double South, double East, double North)
    {
        public bool CrossesTheAntimeridian => West > East;

        public bool IsInRange => new[] { South, North }.All(latitude => latitude is >= -90 and <= 90)
            && new[] { West, East }.All(longitude => longitude is >= -180 and <= 180);

        public static OgcBox Parse(string bbox, string crs)
        {
            var edges = bbox.Split(',').Select(value => double.Parse(value, CultureInfo.InvariantCulture)).ToArray();
            return IsLatitudeFirst(crs)
                ? new OgcBox(edges[1], edges[0], edges[3], edges[2])
                : new OgcBox(edges[0], edges[1], edges[2], edges[3]);
        }
    }
}
