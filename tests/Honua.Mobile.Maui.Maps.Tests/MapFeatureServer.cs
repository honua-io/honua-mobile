// Copyright (c) Honua, Inc. and contributors.
// Licensed under the Apache License, Version 2.0. See the LICENSE file in the repository root.

using System.Buffers.Binary;
using System.Globalization;
using System.Text.Json;
using Geospatial.V1;
using Google.Protobuf;
using Honua.Mobile.Maui.Annotations;
using Honua.Sdk.Geometry;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.AspNetCore.WebUtilities;
using NtsCoordinate = NetTopologySuite.Geometries.Coordinate;

namespace Honua.Mobile.Maui.Maps.Tests;

internal sealed record MapFeatureServerOptions
{
    public int FeatureCount { get; init; } = 3;

    /// <summary>Largest number of features in one answer on every transport.</summary>
    public int PageCap { get; init; } = 1000;

    /// <summary>Refuses every feature query with this status.</summary>
    public int? QueryFailure { get; init; }

    /// <summary>EPSG code of the coordinates in every answer, whatever the client asks for.</summary>
    public int? AnswersOnlyIn { get; init; }

    /// <summary>OGC API Features answers link to a next page, which is empty after the last feature.</summary>
    public bool AlwaysLinksToNextPage { get; init; }

    /// <summary>Every OGC API Features answer after the first links to itself as the next page.</summary>
    public bool RepeatsNextLink { get; init; }

    /// <summary>Answers every page with the first features on the REST transports.</summary>
    public bool IgnoresOffset { get; init; }

    /// <summary>
    /// Positions of the features, when they are not near each other. Queries then return only the features in their box,
    /// and gRPC and GeoServices REST take the box as it is.
    /// </summary>
    public IReadOnlyList<HonuaMapCoordinate>? Positions { get; init; }
}

/// <summary>
/// An in-process feature server with one point layer on gRPC, GeoServices REST and OGC API Features. Like the Honua
/// server, it cuts long answers into pages, reads the axis order of every OGC coordinate system identifier and states
/// the coordinate system of what it returns.
/// </summary>
internal sealed class MapFeatureServer : IAsyncDisposable
{
    public const string ServiceId = "field";
    public const int LayerId = 0;
    public const string CollectionId = "hydrants";

    private const string Crs84 = "http://www.opengis.net/def/crs/OGC/1.3/CRS84";
    private const string EpsgCrsPrefix = "http://www.opengis.net/def/crs/EPSG/0/";
    private const int Wgs84 = 4326;
    private const int GrpcFrameHeaderLength = 5;

    private static readonly HonuaCoordinateTransformer Transformer = new();

    private readonly MapFeatureServerOptions _options;
    private RecordingOriginServer _http = null!;
    private RecordingOriginServer _grpc = null!;

    private MapFeatureServer(MapFeatureServerOptions options)
    {
        _options = options;
    }

    public Uri BaseUri => _http.BaseUri;

    public Uri GrpcUri => _grpc.BaseUri;

    public int QueryCount => _http.ReceivedRequests.Count + _grpc.ReceivedRequests.Count;

    public static async Task<MapFeatureServer> StartAsync(MapFeatureServerOptions? options = null)
    {
        var server = new MapFeatureServer(options ?? new MapFeatureServerOptions());
        server._http = await RecordingOriginServer.StartAsync(HttpProtocols.Http1, server.AnswerHttpAsync);
        server._grpc = await RecordingOriginServer.StartAsync(HttpProtocols.Http2, server.AnswerGrpcAsync);
        return server;
    }

    /// <summary>Position of the feature with this number, which starts at one.</summary>
    public static HonuaMapCoordinate PositionOf(int featureNumber)
        => new(21.3 + (((featureNumber - 1) / 100) * 0.0001), -157.86 + (((featureNumber - 1) % 100) * 0.0001));

    public async ValueTask DisposeAsync()
    {
        await _http.DisposeAsync();
        await _grpc.DisposeAsync();
    }

    private Task AnswerHttpAsync(HttpContext context)
    {
        if (_options.QueryFailure is { } status)
        {
            return RefuseAsync(context, status, "the layer is not available");
        }

        return context.Request.Path.Value!.Split('/', StringSplitOptions.RemoveEmptyEntries) switch
        {
            [.., ServiceId, "FeatureServer", "0", "query"] => AnswerGeoServicesAsync(context),
            [.., "collections", CollectionId, "items"] => AnswerOgcAsync(context),
            _ => RefuseAsync(context, StatusCodes.Status404NotFound, "no such layer"),
        };
    }

    private async Task AnswerGeoServicesAsync(HttpContext context)
    {
        var query = context.Request.Query.ToDictionary(pair => pair.Key, pair => pair.Value.ToString());
        var found = FindInGeoServicesBox(query);
        var (features, hasMore) = ReadPage(found, _options.IgnoresOffset ? 0 : ReadInt(query, "resultOffset"), ReadInt(query, "resultRecordCount"));
        var epsg = _options.AnswersOnlyIn ?? ReadInt(query, "outSR") ?? Wgs84;
        await context.Response.WriteAsJsonAsync(new
        {
            objectIdFieldName = "objectid",
            spatialReference = new { wkid = epsg },
            exceededTransferLimit = hasMore,
            features = features.Select(number =>
            {
                var position = Project(FindPosition(number), epsg);
                return new { attributes = new { objectid = number }, geometry = new { x = position.X, y = position.Y } };
            }),
        });
    }

    private async Task AnswerOgcAsync(HttpContext context)
    {
        var query = context.Request.Query.ToDictionary(pair => pair.Key, pair => pair.Value.ToString());
        if (query.TryGetValue("bbox", out var bbox) && !IsBoxInRange(bbox, query.GetValueOrDefault("bbox-crs", Crs84)))
        {
            await RefuseAsync(context, StatusCodes.Status400BadRequest, "bbox coordinates are out of range");
            return;
        }

        var offset = ReadInt(query, "offset") ?? 0;
        var (features, hasMore) = ReadPage(FindInOgcBox(bbox), _options.IgnoresOffset ? 0 : offset, ReadInt(query, "limit") ?? 10);
        var crs = _options.AnswersOnlyIn is { } epsg
            ? $"{EpsgCrsPrefix}{epsg}"
            : query.GetValueOrDefault("crs", Crs84);
        context.Response.Headers["Content-Crs"] = $"<{crs}>";
        var nextOffset = _options.RepeatsNextLink && offset > 0 ? offset : offset + features.Length;
        query["offset"] = nextOffset.ToString(CultureInfo.InvariantCulture);
        var next = QueryHelpers.AddQueryString(
            $"{context.Request.Scheme}://{context.Request.Host}{context.Request.Path}",
            query.ToDictionary(pair => pair.Key, pair => (string?)pair.Value));
        object[] links = hasMore || (_options.AlwaysLinksToNextPage && features.Length > 0) ? [new { rel = "next", href = next }] : [];
        await context.Response.WriteAsJsonAsync(new
        {
            type = "FeatureCollection",
            numberReturned = features.Length,
            links,
            features = features.Select(number => new
            {
                type = "Feature",
                id = number,
                geometry = new { type = "Point", coordinates = ToOgcCoordinates(FindPosition(number), crs) },
                properties = new { objectid = number },
            }),
        });
    }

    private async Task AnswerGrpcAsync(HttpContext context)
    {
        context.Response.ContentType = "application/grpc";
        using var body = new MemoryStream();
        await context.Request.Body.CopyToAsync(body);
        var request = QueryFeaturesRequest.Parser.ParseFrom(body.ToArray()[GrpcFrameHeaderLength..]);
        var failure = _options.QueryFailure switch
        {
            StatusCodes.Status400BadRequest => Grpc.Core.StatusCode.InvalidArgument,
            StatusCodes.Status401Unauthorized => Grpc.Core.StatusCode.Unauthenticated,
            not null => Grpc.Core.StatusCode.Internal,
            null when (request.ServiceId, request.LayerId) != (ServiceId, LayerId) => Grpc.Core.StatusCode.NotFound,
            null => Grpc.Core.StatusCode.OK,
        };
        if (failure != Grpc.Core.StatusCode.OK)
        {
            context.Response.Headers["grpc-status"] = ((int)failure).ToString(CultureInfo.InvariantCulture);
            context.Response.Headers["grpc-message"] = Uri.EscapeDataString("the layer is not available");
            return;
        }

        var found = FindInGrpcBox(request);
        var limit = request.ResultRecordCountLong > 0 ? (int)request.ResultRecordCountLong : (int?)null;
        var epsg = _options.AnswersOnlyIn ?? (request.OutSr is { Wkid: > 0 } outSr ? outSr.Wkid : Wgs84);
        if (context.Request.Path.Value!.EndsWith("/QueryFeatures", StringComparison.Ordinal))
        {
            var (features, hasMore) = ReadPage(found, 0, limit);
            var response = new QueryFeaturesResponse
            {
                ObjectIdFieldName = "objectid",
                ExceededTransferLimit = hasMore,
                SpatialReference = new SpatialReference { Wkid = epsg },
            };
            response.Features.Add(features.Select(number => ToGrpcFeature(number, epsg)));
            await WriteGrpcMessageAsync(context, response);
        }
        else
        {
            var total = Math.Min(limit ?? int.MaxValue, found.Length);
            for (var offset = 0; offset == 0 || offset < total; offset += _options.PageCap)
            {
                var (features, _) = ReadPage(found, offset, total - offset);
                var page = new FeaturePage
                {
                    ObjectIdFieldName = "objectid",
                    IsLastPage = offset + features.Length >= total,
                    SpatialReference = new SpatialReference { Wkid = epsg },
                };
                page.Features.Add(features.Select(number => ToGrpcFeature(number, epsg)));
                await WriteGrpcMessageAsync(context, page);
            }
        }

        context.Response.AppendTrailer("grpc-status", "0");
    }

    private (int[] FeatureNumbers, bool HasMore) ReadPage(int[] found, int? offset, int? limit)
    {
        var page = found.Skip(offset ?? 0).Take(Math.Min(limit ?? _options.PageCap, _options.PageCap)).ToArray();
        return (page, (offset ?? 0) + page.Length < found.Length);
    }

    private HonuaMapCoordinate FindPosition(int featureNumber)
        => _options.Positions is { } positions ? positions[featureNumber - 1] : PositionOf(featureNumber);

    private int[] FindInBox(Func<HonuaMapCoordinate, bool> isInBox)
        => _options.Positions is { } positions
            ? [.. Enumerable.Range(1, positions.Count).Where(number => isInBox(positions[number - 1]))]
            : [.. Enumerable.Range(1, _options.FeatureCount)];

    private int[] FindInGrpcBox(QueryFeaturesRequest request) => FindInBox(position =>
    {
        var filter = request.SpatialFilter;
        var corners = filter.Geometry.Polygon.Rings[0].Coords;
        var point = Project(position, filter.SpatialReference?.Wkid ?? Wgs84);
        return point.X >= corners.Min(corner => corner.X) && point.X <= corners.Max(corner => corner.X)
            && point.Y >= corners.Min(corner => corner.Y) && point.Y <= corners.Max(corner => corner.Y);
    });

    private int[] FindInGeoServicesBox(IReadOnlyDictionary<string, string> query) => FindInBox(position =>
    {
        using var box = JsonDocument.Parse(query["geometry"]);
        var point = Project(position, ReadInt(query, "inSR") ?? Wgs84);
        return point.X >= Read("xmin") && point.X <= Read("xmax") && point.Y >= Read("ymin") && point.Y <= Read("ymax");

        double Read(string edge) => box.RootElement.GetProperty(edge).GetDouble();
    });

    /// <summary>A west edge that is greater than the east edge means a box across the antimeridian.</summary>
    private int[] FindInOgcBox(string? bbox) => FindInBox(position =>
    {
        var edges = bbox!.Split(',').Select(value => double.Parse(value, CultureInfo.InvariantCulture)).ToArray();
        var isInLatitudes = position.Latitude >= edges[1] && position.Latitude <= edges[3];
        var isEastOfWest = position.Longitude >= edges[0];
        var isWestOfEast = position.Longitude <= edges[2];
        return isInLatitudes && (edges[0] <= edges[2] ? isEastOfWest && isWestOfEast : isEastOfWest || isWestOfEast);
    });

    private static bool IsBoxInRange(string bbox, string crs)
    {
        var corners = bbox.Split(',').Select(value => double.Parse(value, CultureInfo.InvariantCulture)).ToArray();
        var (longitudes, latitudes) = IsLatitudeFirst(crs)
            ? (new[] { corners[1], corners[3] }, new[] { corners[0], corners[2] })
            : ([corners[0], corners[2]], [corners[1], corners[3]]);
        return latitudes.All(latitude => latitude is >= -90 and <= 90)
            && longitudes.All(longitude => longitude is >= -180 and <= 180);
    }

    private static double[] ToOgcCoordinates(HonuaMapCoordinate position, string crs)
    {
        var separator = crs.LastIndexOfAny(['/', ':']);
        var projected = Project(position, crs == Crs84 ? Wgs84 : int.Parse(crs[(separator + 1)..], CultureInfo.InvariantCulture));
        return IsLatitudeFirst(crs) ? [projected.Y, projected.X] : [projected.X, projected.Y];
    }

    private static bool IsLatitudeFirst(string crs) => crs.EndsWith("4326", StringComparison.Ordinal);

    private static NtsCoordinate Project(HonuaMapCoordinate position, int epsg)
    {
        var coordinate = new NtsCoordinate(position.Longitude, position.Latitude);
        return epsg == Wgs84
            ? coordinate
            : Transformer.Transform(coordinate, HonuaSpatialReference.Wgs84, HonuaSpatialReference.FromWkid(epsg));
    }

    private Feature ToGrpcFeature(int number, int epsg)
    {
        var position = Project(FindPosition(number), epsg);
        var feature = new Feature
        {
            Id = number,
            Geometry = new Geometry { Point = new PointGeometry { X = position.X, Y = position.Y } },
        };
        feature.Attributes["objectid"] = new AttributeValue { Int64Value = number };
        return feature;
    }

    private static async Task WriteGrpcMessageAsync(HttpContext context, IMessage message)
    {
        var payload = message.ToByteArray();
        var frame = new byte[payload.Length + GrpcFrameHeaderLength];
        BinaryPrimitives.WriteInt32BigEndian(frame.AsSpan(1), payload.Length);
        payload.CopyTo(frame, GrpcFrameHeaderLength);
        await context.Response.Body.WriteAsync(frame);
    }

    private static Task RefuseAsync(HttpContext context, int status, string reason)
    {
        context.Response.StatusCode = status;
        return context.Response.WriteAsJsonAsync(new { status, detail = reason });
    }

    private static int? ReadInt(IReadOnlyDictionary<string, string> query, string name)
        => query.TryGetValue(name, out var value) ? int.Parse(value, CultureInfo.InvariantCulture) : null;
}
