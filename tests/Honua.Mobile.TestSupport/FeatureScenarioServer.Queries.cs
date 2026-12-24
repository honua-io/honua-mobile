using System.Globalization;
using Geospatial.V1;
using Google.Protobuf;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Primitives;

namespace Honua.Mobile.TestSupport;

public sealed partial class FeatureScenarioServer
{
    /// <summary>Ends the page tokens of a replica download that updates an earlier one, whose last page lists the deletes.</summary>
    private const char UpdateTokenMark = '+';

    /// <summary>The largest number of features in one answer on every transport, also when a client asks for more.</summary>
    public int PageCap { get; set; } = int.MaxValue;

    /// <summary>When set, the server has only the layer with this ID and does not find the others.</summary>
    public int? OnlyLayerId { get; set; }

    /// <summary>Gives the HTTP status of the answer to a query, which gRPC clients get as the matching gRPC status.</summary>
    public Func<Task<int>> ReplyToQuery { get; set; } = () => Task.FromResult(StatusCodes.Status200OK);

    /// <summary>Whole-layer downloads that started. The pages after the first one do not count.</summary>
    public int Downloads => Volatile.Read(ref _downloads);

    /// <summary>The number of features after which every page is empty, although more features follow.</summary>
    public int ReadableRows { get; set; } = int.MaxValue;

    /// <summary>
    /// Runs before each page of a download, from its zero-based number. A client that must keep the pages before a lost
    /// connection has to read them before this ends.
    /// </summary>
    public Func<int, Task> BeforePage { get; set; } = _ => Task.CompletedTask;

    /// <summary>Decides, from the zero-based number of the page, whether a download loses its connection there.</summary>
    public Func<int, bool> InterruptsDownloadAt { get; set; } = _ => false;

    /// <summary>Whether every gRPC query loses its connection, while the REST transports work.</summary>
    public bool InterruptsGrpcQueries { get; set; }

    /// <summary>When set, a gRPC query that asks for more features at once than this is refused.</summary>
    public int? GrpcRecordLimit { get; set; }

    /// <summary>Whether a query for features by their IDs loses its connection.</summary>
    public bool InterruptsQueriesById { get; set; }

    /// <summary>When set, the HTTP status that refuses every query for features by their IDs.</summary>
    public int? RefusesQueriesByIdWith { get; set; }

    /// <summary>Whether a query for features by their IDs gets an empty page, although more features follow.</summary>
    public bool HoldsBackFeaturesById { get; set; }

    /// <summary>Whether every requested page has the first features, whatever offset the client asks for.</summary>
    public bool IgnoresOffset { get; set; }

    /// <summary>Whether every OGC API Features page with features links to a next page, also after the last feature.</summary>
    public bool AlwaysLinksToNextPage { get; set; }

    /// <summary>Whether every OGC API Features page after the first links to itself as the next page.</summary>
    public bool RepeatsNextLink { get; set; }

    /// <summary>EPSG code of the coordinates in every answer, whatever the client asks for.</summary>
    public int? AnswersOnlyIn { get; set; }

    /// <summary>
    /// What comes before the object ID in the ID of an OGC API Features item. When it is a text, a query for an ID in
    /// another format is refused.
    /// </summary>
    public string ItemIdPrefix { get; set; } = string.Empty;

    private async Task HandleReplicaDownloadAsync(HttpContext context)
    {
        var request = DownloadReplicaPageRequest.Parser.ParseFrom((await ReadBodyAsync(context))[GrpcFrameHeaderLength..]);
        var isUpdate = request.Checkpoint.Length > 0 || request.PageToken.EndsWith(UpdateTokenMark);
        var page = ReadPage(FindFeatures(), ParseCount(request.PageToken.TrimEnd(UpdateTokenMark)) ?? 0, request.PageSize);
        if (await IsInterruptedAsync(context, page))
        {
            return;
        }

        var response = new DownloadReplicaPageResponse { SpatialReference = new SpatialReference { Wkid = FeaturePosition.Wgs84 } };
        response.Upserts.Add(page.Rows.Select(row => ToGrpcFeature(row, FeaturePosition.Wgs84)));
        if (page.HasMore)
        {
            response.NextPageToken = page.NextOffset.ToString(CultureInfo.InvariantCulture) + (isUpdate ? UpdateTokenMark : null);
        }
        else
        {
            response.Checkpoint = Downloads.ToString(CultureInfo.InvariantCulture);
            if (isUpdate)
            {
                response.DeletedObjectIds.Add(_removedObjectIds.Keys.Where(objectId => !_notes.ContainsKey(objectId)));
            }
        }

        await WriteGrpcMessageAsync(context, response);
    }

    private async Task HandleGrpcQueryAsync(HttpContext context)
    {
        if (await ReadGrpcQueryAsync(context) is not { } query)
        {
            return;
        }

        var page = ReadPage(query.Found, IgnoresOffset ? 0 : query.Offset, query.Limit);
        if (await IsInterruptedAsync(context, page))
        {
            return;
        }

        var response = new QueryFeaturesResponse
        {
            ObjectIdFieldName = "objectid",
            ExceededTransferLimit = page.HasMore,
            SpatialReference = new SpatialReference { Wkid = query.Epsg },
        };
        response.Features.Add(page.Rows.Select(row => query.IsDistinct ? ToDistinctRow(row.Value) : ToGrpcFeature(row, query.Epsg)));
        await WriteGrpcMessageAsync(context, response);
    }

    private async Task HandleGrpcStreamAsync(HttpContext context)
    {
        if (await ReadGrpcQueryAsync(context) is not { } query)
        {
            return;
        }

        context.Response.ContentType = GrpcContentType;
        var remaining = query.Limit;
        var offset = query.Offset;
        DownloadPage page;
        do
        {
            page = ReadPage(query.Found, offset, remaining);
            if (await IsInterruptedAsync(context, page))
            {
                return;
            }

            offset = page.NextOffset;
            remaining -= page.Rows.Length;
            var message = new FeaturePage
            {
                ObjectIdFieldName = "objectid",
                IsLastPage = IsLast(),
                SpatialReference = new SpatialReference { Wkid = query.Epsg },
            };
            message.Features.Add(page.Rows.Select(row => ToGrpcFeature(row, query.Epsg)));
            await WriteGrpcFrameAsync(context, message.ToByteArray());
        }
        while (!IsLast());

        context.Response.AppendTrailer("grpc-status", "0");

        bool IsLast() => !page.HasMore || remaining <= 0 || page.Rows.Length == 0;
    }

    /// <summary>Reads a query and finds its features, or fails it.</summary>
    private async Task<GrpcQuery?> ReadGrpcQueryAsync(HttpContext context)
    {
        var request = QueryFeaturesRequest.Parser.ParseFrom((await ReadBodyAsync(context))[GrpcFrameHeaderLength..]);
        if (InterruptsGrpcQueries)
        {
            context.Abort();
            return null;
        }

        if (await IsRefusedAsync(context, request.LayerId))
        {
            return null;
        }

        if (request.ResultRecordCountLong > GrpcRecordLimit)
        {
            Refuse(context, StatusCodes.Status400BadRequest, "the limit is above the record limit of the layer");
            return null;
        }

        return new GrpcQuery(
            FindFeatures(request.ObjectIds, request.SpatialFilter is { } filter ? position => position.IsIn(filter) : null),
            (int)request.ResultOffsetLong,
            request.ResultRecordCountLong > 0 ? (int)request.ResultRecordCountLong : null,
            AnswersOnlyIn ?? (request.OutSr is { Wkid: > 0 } outSr ? outSr.Wkid : FeaturePosition.Wgs84),
            request.ReturnDistinct);
    }

    private async Task HandleRestQueryAsync(HttpContext context)
    {
        var query = context.Request.Query;
        if (await IsRefusedAsync(context, ParseCount(context.Request.Path.Value!.Split('/')[^2])))
        {
            return;
        }

        var found = FindFeatures(ReadIds(query["objectIds"]), query.ContainsKey("geometry") ? position => position.IsInGeoServicesBox(query) : null);
        var page = ReadPage(found, IgnoresOffset ? 0 : ReadCount(context, "resultOffset") ?? 0, ReadCount(context, "resultRecordCount"));
        if (await IsInterruptedAsync(context, page))
        {
            return;
        }

        var epsg = AnswersOnlyIn ?? ReadCount(context, "outSR") ?? FeaturePosition.Wgs84;
        await context.Response.WriteAsJsonAsync(new
        {
            objectIdFieldName = "objectid",
            spatialReference = new { wkid = epsg },
            features = page.Rows.Select(row => new
            {
                attributes = new { objectid = row.Key, note = row.Value },
                geometry = FindPosition(row.Key)?.Project(epsg) is { } point ? new { x = point.X, y = point.Y } : null,
            }),
            exceededTransferLimit = page.HasMore,
        });
    }

    private async Task HandleOgcQueryAsync(HttpContext context)
    {
        if (await IsRefusedAsync(context, layerId: null))
        {
            return;
        }

        var ids = context.Request.Query["ids"].ToString();
        if (!long.TryParse($"{ItemIdPrefix}0", out _) && ids.Length > 0 && !ids.Split(',').All(id => id.StartsWith(ItemIdPrefix, StringComparison.Ordinal)))
        {
            Refuse(context, StatusCodes.Status400BadRequest, "ids are not in the format of the layer");
            return;
        }

        var bbox = context.Request.Query["bbox"].ToString();
        var box = bbox.Length > 0
            ? FeaturePosition.OgcBox.Parse(bbox, ReadText(context, "bbox-crs") ?? FeaturePosition.Crs84)
            : null;
        if (box is { IsInRange: false })
        {
            Refuse(context, StatusCodes.Status400BadRequest, "bbox coordinates are out of range");
            return;
        }

        var objectIds = ids.Split(',').Where(id => id.StartsWith(ItemIdPrefix, StringComparison.Ordinal)).Select(id => id[ItemIdPrefix.Length..]);
        var offset = ReadCount(context, "offset") ?? 0;
        var page = ids.Length > 0 && !objectIds.Any()
            ? new DownloadPage([], 0, HasMore: false, IsQueryById: true)
            : ReadPage(
                FindFeatures(ReadIds(string.Join(',', objectIds)), box is null ? null : position => position.IsIn(box)),
                IgnoresOffset ? 0 : offset,
                ReadCount(context, "limit"));
        if (await IsInterruptedAsync(context, page))
        {
            return;
        }

        var crs = AnswersOnlyIn is { } epsg
            ? $"http://www.opengis.net/def/crs/EPSG/0/{epsg}"
            : ReadText(context, "crs") ?? FeaturePosition.Crs84;
        context.Response.Headers["Content-Crs"] = $"<{crs}>";
        var nextQuery = context.Request.Query.ToDictionary(pair => pair.Key, pair => (string?)pair.Value.ToString());
        var nextOffset = RepeatsNextLink && offset > 0 ? offset : offset + page.Rows.Length;
        nextQuery["offset"] = nextOffset.ToString(CultureInfo.InvariantCulture);
        var next = QueryHelpers.AddQueryString($"{context.Request.Scheme}://{context.Request.Host}{context.Request.Path}", nextQuery);
        await context.Response.WriteAsJsonAsync(new
        {
            type = "FeatureCollection",
            numberReturned = page.Rows.Length,
            features = page.Rows.Select(row => ToOgcFeature(row.Key, row.Value, crs)),
            links = page.HasMore || (AlwaysLinksToNextPage && page.Rows.Length > 0) ? new[] { new { rel = "next", href = next } } : [],
        });
    }

    private async Task<bool> IsRefusedAsync(HttpContext context, int? layerId)
    {
        var status = await ReplyToQuery();
        if (status == StatusCodes.Status200OK && OnlyLayerId is not null && layerId is not null && layerId != OnlyLayerId)
        {
            status = StatusCodes.Status404NotFound;
        }

        if (status == StatusCodes.Status200OK)
        {
            return false;
        }

        Refuse(context, status, "the layer is not available");
        return true;
    }

    /// <summary>
    /// Finds the features with the given IDs, or every feature, in the order of the object IDs. A feature without a
    /// position is in every area.
    /// </summary>
    private FoundFeatures FindFeatures(IReadOnlyCollection<long>? objectIds = null, Func<FeaturePosition, bool>? isInArea = null)
    {
        var isQueryById = objectIds is { Count: > 0 };
        return new FoundFeatures(
            [
                .. Notes
                    .Where(row => !isQueryById || objectIds!.Contains(row.Key))
                    .Where(row => isInArea is null || FindPosition(row.Key) is not { } position || isInArea(position))
                    .OrderBy(row => row.Key),
            ],
            isQueryById);
    }

    /// <summary>Takes one page of the features. A page without a size has as many features as the server allows.</summary>
    private DownloadPage ReadPage(FoundFeatures found, int offset, int? size)
    {
        if (offset == 0 && !found.IsQueryById)
        {
            Interlocked.Increment(ref _downloads);
            _lastPageNumber = -1;
        }

        var remaining = found.Rows.Skip(offset).ToArray();
        var rows = remaining.Take(size is > 0 ? Math.Min(size.Value, PageCap) : PageCap).ToArray();
        rows = found.IsQueryById && HoldsBackFeaturesById ? [] : rows.Take(Math.Max(0, ReadableRows - offset)).ToArray();
        return new DownloadPage(rows, offset + rows.Length, HasMore: rows.Length < remaining.Length, found.IsQueryById);
    }

    private async Task<bool> IsInterruptedAsync(HttpContext context, DownloadPage page)
    {
        if (page.IsQueryById)
        {
            if (RefusesQueriesByIdWith is { } status)
            {
                Refuse(context, status, "the query is refused");
                return true;
            }

            if (!InterruptsQueriesById)
            {
                return false;
            }
        }
        else
        {
            var pageNumber = Interlocked.Increment(ref _lastPageNumber);
            await BeforePage(pageNumber);
            if (!InterruptsDownloadAt(pageNumber))
            {
                return false;
            }
        }

        context.Abort();
        return true;
    }

    private static long[] ReadIds(StringValues ids)
        => ids.ToString().Split(',', StringSplitOptions.RemoveEmptyEntries).Select(id => long.Parse(id, CultureInfo.InvariantCulture)).ToArray();

    private static int? ReadCount(HttpContext context, string parameter) => ParseCount(context.Request.Query[parameter]);

    private static string? ReadText(HttpContext context, string parameter)
        => context.Request.Query.TryGetValue(parameter, out var value) ? value.ToString() : null;

    private static int? ParseCount(string? value)
        => int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var count) ? count : null;

    private FeaturePosition? FindPosition(long objectId) => _positions.GetValueOrDefault(objectId);

    private Feature ToGrpcFeature(KeyValuePair<long, string> row, int epsg)
    {
        var feature = new Feature { Id = row.Key };
        feature.Attributes["objectid"] = new AttributeValue { Int64Value = row.Key };
        feature.Attributes["note"] = new AttributeValue { StringValue = row.Value };
        if (FindPosition(row.Key)?.Project(epsg) is { } point)
        {
            feature.Geometry = new Geometry { Point = new PointGeometry { X = point.X, Y = point.Y } };
        }

        return feature;
    }

    /// <summary>A row of distinct values stands for no single feature, so the server gives every one the identifier zero.</summary>
    private static Feature ToDistinctRow(string note)
    {
        var row = new Feature { Id = 0 };
        row.Attributes["note"] = new AttributeValue { StringValue = note };
        return row;
    }

    private object ToOgcFeature(long objectId, string note, string crs)
        => new
        {
            type = "Feature",
            id = $"{ItemIdPrefix}{objectId}",
            geometry = FindPosition(objectId)?.ToOgcCoordinates(crs) is { } coordinates ? new { type = "Point", coordinates } : null,
            properties = new { objectid = objectId, note },
        };

    private sealed record FoundFeatures(KeyValuePair<long, string>[] Rows, bool IsQueryById);

    private sealed record DownloadPage(KeyValuePair<long, string>[] Rows, int NextOffset, bool HasMore, bool IsQueryById);

    private sealed record GrpcQuery(FoundFeatures Found, int Offset, int? Limit, int Epsg, bool IsDistinct);
}
