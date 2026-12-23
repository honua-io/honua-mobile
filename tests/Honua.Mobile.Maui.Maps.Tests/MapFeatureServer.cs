// Copyright (c) Honua, Inc. and contributors.
// Licensed under the Apache License, Version 2.0. See the LICENSE file in the repository root.

using System.Buffers.Binary;
using System.Globalization;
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
        var (features, hasMore) = ReadPage(ReadInt(query, "resultOffset"), ReadInt(query, "resultRecordCount"));
        var epsg = _options.AnswersOnlyIn ?? ReadInt(query, "outSR") ?? Wgs84;
        await context.Response.WriteAsJsonAsync(new
        {
            objectIdFieldName = "objectid",
            spatialReference = new { wkid = epsg },
            exceededTransferLimit = hasMore,
            features = features.Select(number =>
            {
                var position = Project(PositionOf(number), epsg);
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
        var (features, hasMore) = ReadPage(offset, ReadInt(query, "limit") ?? 10);
        var crs = _options.AnswersOnlyIn is { } epsg
            ? $"{EpsgCrsPrefix}{epsg}"
            : query.GetValueOrDefault("crs", Crs84);
        context.Response.Headers["Content-Crs"] = $"<{crs}>";
        query["offset"] = (offset + features.Length).ToString(CultureInfo.InvariantCulture);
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
                geometry = new { type = "Point", coordinates = ToOgcCoordinates(PositionOf(number), crs) },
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

        var limit = request.ResultRecordCountLong > 0 ? (int)request.ResultRecordCountLong : (int?)null;
        var epsg = _options.AnswersOnlyIn ?? (request.OutSr is { Wkid: > 0 } outSr ? outSr.Wkid : Wgs84);
        if (context.Request.Path.Value!.EndsWith("/QueryFeatures", StringComparison.Ordinal))
        {
            var (features, hasMore) = ReadPage(0, limit);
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
            var total = Math.Min(limit ?? int.MaxValue, _options.FeatureCount);
            for (var offset = 0; offset == 0 || offset < total; offset += _options.PageCap)
            {
                var (features, _) = ReadPage(offset, total - offset);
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

    private (int[] FeatureNumbers, bool HasMore) ReadPage(int? offset, int? limit)
    {
        var first = offset ?? 0;
        var count = Math.Clamp(_options.FeatureCount - first, 0, Math.Min(limit ?? _options.PageCap, _options.PageCap));
        return ([.. Enumerable.Range(first + 1, count)], first + count < _options.FeatureCount);
    }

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

    private static Feature ToGrpcFeature(int number, int epsg)
    {
        var position = Project(PositionOf(number), epsg);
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
