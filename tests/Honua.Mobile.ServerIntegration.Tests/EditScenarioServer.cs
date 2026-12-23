using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Geospatial.V1;
using Google.Protobuf;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Primitives;

namespace Honua.Mobile.ServerIntegration.Tests;

internal enum EditReply
{
    Accept,
    DropConnection,
    DropReplyAfterSave,
    BadRequest,
    Unauthorized,
    Forbidden,
    Conflict,
    FirstAttemptStillRunning,
    ServerError,
    Unavailable,
}

internal sealed record ReceivedEdit(long ObjectId, string Note);

/// <summary>The exact bytes of an edit request that arrived.</summary>
internal sealed record ReceivedWrite(string Method, string Path, string Body, string? IdempotencyKey);

/// <summary>
/// Loopback server that answers feature edits on every transport on fixed ports, so a test can take it away and bring it back.
/// Like the Honua server, it replays the stored answer for a repeated key on GeoServices REST and gRPC edits and ignores
/// the key on OGC API Features items.
/// </summary>
internal sealed class EditScenarioServer : IAsyncDisposable
{
    private const int GrpcFrameHeaderLength = 5;
    private const string StillRunningMessage =
        "A concurrent request with the same Idempotency-Key is already being processed. Retry after a brief delay.";

    private static readonly object AttachmentSaved = new { objectId = 5, success = true };
    private readonly ConcurrentQueue<ReceivedEdit> _receivedEdits = new();
    private readonly ConcurrentDictionary<long, string> _notes = new();
    private readonly ConcurrentDictionary<long, bool> _deletedObjectIds = new();
    private readonly ConcurrentQueue<ReceivedWrite> _receivedWrites = new();
    private readonly ConcurrentDictionary<string, byte[]> _answersByKey = new();
    private long _lastAssignedObjectId = 1000;
    private readonly Socket _restPort = ReserveLoopbackPort();
    private readonly Socket _grpcPort = ReserveLoopbackPort();
    private WebApplication? _app;
    private int _downloads;
    private int _lastPageNumber;

    public EditScenarioServer()
    {
        RestUri = GetUri(_restPort);
        GrpcUri = GetUri(_grpcPort);
    }

    public Uri RestUri { get; }

    public Uri GrpcUri { get; }

    public Func<ReceivedEdit, EditReply> ReplyTo { get; set; } = _ => EditReply.Accept;

    /// <summary>Answers every request in place of the server.</summary>
    public Func<HttpContext, Task>? AnswerInstead { get; set; }

    /// <summary>Gives the HTTP status of the answer to an OGC API Features query.</summary>
    public Func<Task<int>> ReplyToOgcQuery { get; set; } = () => Task.FromResult(StatusCodes.Status200OK);

    /// <summary>Every edit that arrived, whatever the answer was.</summary>
    public IReadOnlyList<ReceivedEdit> ReceivedEdits => _receivedEdits.ToArray();

    public IReadOnlyList<ReceivedWrite> ReceivedWrites => _receivedWrites.ToArray();

    /// <summary>The value of each feature on the server.</summary>
    public IReadOnlyDictionary<long, string> Notes => _notes;

    /// <summary>Whole-layer downloads that started. The pages after the first one do not count.</summary>
    public int Downloads => Volatile.Read(ref _downloads);

    /// <summary>The number of features after which every page is empty, although more features follow.</summary>
    public int ReadableRows { get; set; } = int.MaxValue;

    /// <summary>Decides, from the zero-based number of the page, whether a download loses its connection there.</summary>
    public Func<int, bool> InterruptsDownloadAt { get; set; } = _ => false;

    /// <summary>Whether a query for features by their IDs loses its connection.</summary>
    public bool InterruptsQueriesById { get; set; }

    /// <summary>Whether a query for features by their IDs gets an empty page, although more features follow.</summary>
    public bool HoldsBackFeaturesById { get; set; }

    /// <summary>
    /// What comes before the object ID in the ID of an OGC API Features item. When it is a text, a query for an ID in
    /// another format is refused.
    /// </summary>
    public string ItemIdPrefix { get; set; } = string.Empty;

    public async Task StartAsync()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(kestrel =>
        {
            kestrel.Listen(IPAddress.Loopback, RestUri.Port, listen => listen.Protocols = HttpProtocols.Http1);
            kestrel.Listen(IPAddress.Loopback, GrpcUri.Port, listen => listen.Protocols = HttpProtocols.Http2);
        });
        _app = builder.Build();
        ReleasePorts();
        _app.Run(context => (AnswerInstead ?? HandleAsync)(context));
        await _app.StartAsync();
    }

    public async ValueTask DisposeAsync()
    {
        ReleasePorts();
        if (_app is not null)
        {
            await _app.DisposeAsync();
        }
    }

    /// <summary>
    /// Keeps a port from other tests until the server starts. A bound socket that does not listen refuses connections.
    /// </summary>
    private static Socket ReserveLoopbackPort()
    {
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        socket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        return socket;
    }

    private static Uri GetUri(Socket port) => new($"http://127.0.0.1:{((IPEndPoint)port.LocalEndPoint!).Port}");

    private void ReleasePorts()
    {
        _restPort.Dispose();
        _grpcPort.Dispose();
    }

    /// <summary>Puts a feature on the server without an edit.</summary>
    public void Seed(long objectId, string note) => _notes[objectId] = note;

    /// <summary>Takes a feature off the server without an edit.</summary>
    public void Remove(long objectId) => _notes.TryRemove(objectId, out _);

    private Task HandleAsync(HttpContext context)
        => context.Request.Path.Value!.Split('/') switch
        {
            [.., "applyEdits"] => HandleRestEditAsync(context),
            [.., "ApplyEdits"] => HandleGrpcEditAsync(context),
            [.., "DownloadReplicaPage"] => HandleReplicaDownloadAsync(context),
            [.., "QueryFeatures"] => HandleGrpcQueryAsync(context),
            [.., "QueryFeaturesStream"] => WriteGrpcMessageAsync(context, CreateGrpcFeaturePage()),
            [.., "UploadAttachment"] => HandleGrpcAttachmentUploadAsync(context),
            [.., "DeleteAttachment"] => HandleGrpcAttachmentDeleteAsync(context),
            [.., "addAttachment"] => HandleRestAttachmentAsync(context, new { addAttachmentResult = AttachmentSaved }),
            [.., "updateAttachment"] => HandleRestAttachmentAsync(context, new { updateAttachmentResult = AttachmentSaved }),
            [.., "deleteAttachments"] => HandleRestAttachmentAsync(context, new { deleteAttachmentResults = new[] { AttachmentSaved } }),
            [.., "query"] => HandleRestQueryAsync(context),
            [.., "items"] when HttpMethods.IsGet(context.Request.Method) => HandleOgcQueryAsync(context),
            [.., "items"] => HandleOgcEditAsync(context, itemId: null),
            [.., "items", var itemId] => HandleOgcEditAsync(context, itemId),
            _ => context.Response.WriteAsJsonAsync(new { objectIdField = "objectid" }),
        };

    private async Task HandleRestEditAsync(HttpContext context)
    {
        var body = await ReadBodyAsync(context);
        var key = context.Request.Headers["Idempotency-Key"].SingleOrDefault();
        RecordWrite(context, body, key);
        var form = QueryHelpers.ParseQuery(Encoding.UTF8.GetString(body));
        var answer = ApplyOnce(key, () =>
        {
            var adds = ReadFeatures(form, "adds").Select(feature => ApplyAdd(ReadNote(feature))).ToArray();
            var updates = ReadFeatures(form, "updates")
                .Select(feature => ApplyUpdate(ReadAttributes(feature).GetProperty("objectid").GetInt64(), ReadNote(feature)))
                .ToArray();
            var deletes = form.TryGetValue("deletes", out var ids)
                ? ids.ToString().Split(',', StringSplitOptions.RemoveEmptyEntries)
                    .Select(id => ApplyDelete(long.Parse(id, CultureInfo.InvariantCulture)))
                    .ToArray()
                : [];
            return new AppliedEdits(adds, updates, deletes);
        }, applied => JsonSerializer.SerializeToUtf8Bytes(new
        {
            addResults = applied.Adds.Select(edit => new { objectId = edit.ObjectId, success = true }),
            updateResults = applied.Updates.Select(edit => new { objectId = edit.ObjectId, success = true }),
            deleteResults = applied.Deletes.Select(edit => new { objectId = edit.ObjectId, success = true }),
        }));
        await WriteHttpAnswerAsync(context, answer, StatusCodes.Status200OK);
    }

    private async Task HandleOgcEditAsync(HttpContext context, string? itemId)
    {
        var body = await ReadBodyAsync(context);
        RecordWrite(context, body, context.Request.Headers["Idempotency-Key"].SingleOrDefault());
        if (HttpMethods.IsDelete(context.Request.Method) && _deletedObjectIds.ContainsKey(ParseItemId(itemId!)))
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        var answer = ApplyOnce(key: null, () =>
        {
            if (HttpMethods.IsDelete(context.Request.Method))
            {
                return new AppliedEdits([], [], [ApplyDelete(ParseItemId(itemId!))]);
            }

            using var document = JsonDocument.Parse(body);
            var note = document.RootElement.GetProperty("properties").GetProperty("note").GetString()!;
            return itemId is null
                ? new AppliedEdits([ApplyAdd(note)], [], [])
                : new AppliedEdits([], [ApplyUpdate(ParseItemId(itemId), note)], []);
        }, applied => applied.Adds.Concat(applied.Updates).FirstOrDefault() is { } saved
            ? JsonSerializer.SerializeToUtf8Bytes(ToOgcFeature(saved.ObjectId, saved.Note))
            : []);
        await WriteHttpAnswerAsync(context, answer, itemId is null ? StatusCodes.Status201Created : StatusCodes.Status200OK);
    }

    private static async Task WriteHttpAnswerAsync(HttpContext context, EditAnswer answer, int successStatus)
    {
        switch (answer.Reply)
        {
            case EditReply.Accept:
                context.Response.StatusCode = successStatus;
                context.Response.ContentType = "application/json";
                await context.Response.Body.WriteAsync(answer.Body);
                break;
            case EditReply.DropConnection or EditReply.DropReplyAfterSave:
                context.Abort();
                break;
            case EditReply.BadRequest:
                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                break;
            case EditReply.Unauthorized:
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                break;
            case EditReply.Forbidden:
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                break;
            case EditReply.Conflict:
                context.Response.StatusCode = StatusCodes.Status409Conflict;
                break;
            case EditReply.FirstAttemptStillRunning:
                context.Response.StatusCode = StatusCodes.Status409Conflict;
                await context.Response.WriteAsJsonAsync(new { error = new { code = 409, message = StillRunningMessage } });
                break;
            case EditReply.Unavailable:
                context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                break;
            default:
                context.Response.StatusCode = StatusCodes.Status500InternalServerError;
                break;
        }
    }

    private async Task HandleGrpcEditAsync(HttpContext context)
    {
        var body = (await ReadBodyAsync(context))[GrpcFrameHeaderLength..];
        var request = ApplyEditsRequest.Parser.ParseFrom(body);
        var key = string.IsNullOrEmpty(request.IdempotencyKey) ? null : request.IdempotencyKey;
        RecordWrite(context, body, key);
        var answer = ApplyOnce(key, () => new AppliedEdits(
            request.Adds.Select(feature => ApplyAdd(feature.Attributes["note"].StringValue)).ToArray(),
            request.Updates.Select(feature => ApplyUpdate(feature.Id, feature.Attributes["note"].StringValue)).ToArray(),
            request.Deletes.Select(ApplyDelete).ToArray()), applied =>
        {
            var response = new ApplyEditsResponse();
            response.AddResults.Add(applied.Adds.Select(ToGrpcResult));
            response.UpdateResults.Add(applied.Updates.Select(ToGrpcResult));
            response.DeleteResults.Add(applied.Deletes.Select(ToGrpcResult));
            return response.ToByteArray();
        });
        switch (answer.Reply)
        {
            case EditReply.Accept:
                await WriteGrpcMessageAsync(context, answer.Body);
                break;
            case EditReply.DropConnection or EditReply.DropReplyAfterSave:
                context.Abort();
                break;
            case EditReply.BadRequest:
                WriteGrpcFailure(context, Grpc.Core.StatusCode.InvalidArgument, "note is not valid");
                break;
            case EditReply.Unauthorized:
                WriteGrpcFailure(context, Grpc.Core.StatusCode.Unauthenticated, "token expired");
                break;
            case EditReply.Forbidden:
                WriteGrpcFailure(context, Grpc.Core.StatusCode.PermissionDenied, "edit is not permitted");
                break;
            case EditReply.Conflict:
                WriteGrpcFailure(context, Grpc.Core.StatusCode.AlreadyExists, "a newer version exists");
                break;
            default:
                WriteGrpcFailure(context, Grpc.Core.StatusCode.Internal, "edit failed");
                break;
        }
    }

    private async Task HandleRestAttachmentAsync(HttpContext context, object answer)
    {
        RecordWrite(context, await ReadBodyAsync(context), context.Request.Headers["Idempotency-Key"].SingleOrDefault());
        await context.Response.WriteAsJsonAsync(answer);
    }

    private async Task HandleGrpcAttachmentUploadAsync(HttpContext context)
    {
        var body = (await ReadBodyAsync(context))[GrpcFrameHeaderLength..];
        RecordWrite(context, body, UploadAttachmentRequest.Parser.ParseFrom(body).Upload.IdempotencyKey);
        await WriteGrpcMessageAsync(context, new UploadAttachmentResponse { Attachment = new AttachmentDescriptor { AttachmentId = 5 } });
    }

    private async Task HandleGrpcAttachmentDeleteAsync(HttpContext context)
    {
        var body = (await ReadBodyAsync(context))[GrpcFrameHeaderLength..];
        RecordWrite(context, body, DeleteAttachmentRequest.Parser.ParseFrom(body).IdempotencyKey);
        await WriteGrpcMessageAsync(context, new DeleteAttachmentResponse { AttachmentId = 5 });
    }

    /// <summary>Applies the edits of one request, or repeats the first answer when its key was already used.</summary>
    private EditAnswer ApplyOnce(string? key, Func<AppliedEdits> apply, Func<AppliedEdits, byte[]> toBody)
    {
        if (key is not null && _answersByKey.TryGetValue(key, out var stored))
        {
            return new EditAnswer(EditReply.Accept, stored);
        }

        try
        {
            var applied = apply();
            var body = toBody(applied);
            if (key is not null)
            {
                _answersByKey[key] = body;
            }

            var isReplyLost = applied.All.Any(edit => edit.Reply == EditReply.DropReplyAfterSave);
            return new EditAnswer(isReplyLost ? EditReply.DropReplyAfterSave : EditReply.Accept, body);
        }
        catch (EditRefusedException refusal)
        {
            return new EditAnswer(refusal.Reply, []);
        }
    }

    private async Task HandleReplicaDownloadAsync(HttpContext context)
    {
        var request = DownloadReplicaPageRequest.Parser.ParseFrom((await ReadBodyAsync(context))[GrpcFrameHeaderLength..]);
        var page = ReadPage(ParseCount(request.PageToken) ?? 0, request.PageSize);
        if (IsInterrupted(context, page))
        {
            return;
        }

        var response = new DownloadReplicaPageResponse();
        response.Upserts.Add(page.Rows.Select(ToGrpcFeature));
        if (page.HasMore)
        {
            response.NextPageToken = page.NextOffset.ToString(CultureInfo.InvariantCulture);
        }
        else
        {
            response.Checkpoint = Downloads.ToString(CultureInfo.InvariantCulture);
        }

        await WriteGrpcMessageAsync(context, response);
    }

    private async Task HandleGrpcQueryAsync(HttpContext context)
    {
        var request = QueryFeaturesRequest.Parser.ParseFrom((await ReadBodyAsync(context))[GrpcFrameHeaderLength..]);
        var page = ReadPage((int)request.ResultOffsetLong, (int)request.ResultRecordCountLong, request.ObjectIds);
        if (IsInterrupted(context, page))
        {
            return;
        }

        var response = new QueryFeaturesResponse { ObjectIdFieldName = "objectid", ExceededTransferLimit = page.HasMore };
        response.Features.Add(page.Rows.Select(ToGrpcFeature));
        await WriteGrpcMessageAsync(context, response);
    }

    private async Task HandleRestQueryAsync(HttpContext context)
    {
        var page = ReadPage(ReadCount(context, "resultOffset") ?? 0, ReadCount(context, "resultRecordCount"), ReadIds(context.Request.Query["objectIds"]));
        if (IsInterrupted(context, page))
        {
            return;
        }

        await context.Response.WriteAsJsonAsync(new
        {
            objectIdFieldName = "objectid",
            features = page.Rows.Select(row => new { attributes = new { objectid = row.Key, note = row.Value } }),
            exceededTransferLimit = page.HasMore,
        });
    }

    private async Task HandleOgcQueryAsync(HttpContext context)
    {
        context.Response.StatusCode = await ReplyToOgcQuery();
        if (context.Response.StatusCode != StatusCodes.Status200OK)
        {
            return;
        }

        var limit = ReadCount(context, "limit");
        var ids = context.Request.Query["ids"].ToString();
        if (!long.TryParse($"{ItemIdPrefix}0", out _) && ids.Length > 0 && !ids.Split(',').All(id => id.StartsWith(ItemIdPrefix, StringComparison.Ordinal)))
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }

        var objectIds = ids.Split(',').Where(id => id.StartsWith(ItemIdPrefix, StringComparison.Ordinal)).Select(id => id[ItemIdPrefix.Length..]);
        var page = ids.Length > 0 && !objectIds.Any()
            ? new DownloadPage([], 0, HasMore: false, IsQueryById: true)
            : ReadPage(ReadCount(context, "offset") ?? 0, limit, ReadIds(string.Join(',', objectIds)));
        if (IsInterrupted(context, page))
        {
            return;
        }

        var next = new { rel = "next", href = $"{RestUri}{context.Request.Path.Value!.TrimStart('/')}?limit={limit}&offset={page.NextOffset}&ids={ids}" };
        await context.Response.WriteAsJsonAsync(new
        {
            type = "FeatureCollection",
            features = page.Rows.Select(row => ToOgcFeature(row.Key, row.Value)),
            links = page.HasMore ? new[] { next } : [],
        });
    }

    /// <summary>
    /// Reads one page of the layer, or of the features with the given IDs, in the order of the object IDs. A page without
    /// a size has every feature.
    /// </summary>
    private DownloadPage ReadPage(int offset, int? size, IReadOnlyCollection<long>? objectIds = null)
    {
        var isQueryById = objectIds is { Count: > 0 };
        if (offset == 0 && !isQueryById)
        {
            Interlocked.Increment(ref _downloads);
            _lastPageNumber = -1;
        }

        var remaining = Notes.Where(row => !isQueryById || objectIds!.Contains(row.Key)).OrderBy(row => row.Key).Skip(offset).ToArray();
        var rows = size is > 0 ? remaining.Take(size.Value).ToArray() : remaining;
        rows = isQueryById && HoldsBackFeaturesById ? [] : rows.Take(Math.Max(0, ReadableRows - offset)).ToArray();
        return new DownloadPage(rows, offset + rows.Length, HasMore: rows.Length < remaining.Length, isQueryById);
    }

    private bool IsInterrupted(HttpContext context, DownloadPage page)
    {
        if (page.IsQueryById ? !InterruptsQueriesById : !InterruptsDownloadAt(Interlocked.Increment(ref _lastPageNumber)))
        {
            return false;
        }

        context.Abort();
        return true;
    }

    private static long[] ReadIds(StringValues ids)
        => ids.ToString().Split(',', StringSplitOptions.RemoveEmptyEntries).Select(id => long.Parse(id, CultureInfo.InvariantCulture)).ToArray();

    private static int? ReadCount(HttpContext context, string parameter) => ParseCount(context.Request.Query[parameter]);

    private static int? ParseCount(string? value)
        => int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var count) ? count : null;

    private FeaturePage CreateGrpcFeaturePage()
    {
        var page = new FeaturePage { ObjectIdFieldName = "objectid", IsLastPage = true };
        page.Features.Add(Notes.Select(ToGrpcFeature));
        return page;
    }

    private static Feature ToGrpcFeature(KeyValuePair<long, string> row)
    {
        var feature = new Feature { Id = row.Key };
        feature.Attributes["objectid"] = new AttributeValue { Int64Value = row.Key };
        feature.Attributes["note"] = new AttributeValue { StringValue = row.Value };
        return feature;
    }

    private object ToOgcFeature(long objectId, string note)
        => new
        {
            type = "Feature",
            id = $"{ItemIdPrefix}{objectId}",
            geometry = (object?)null,
            properties = new { objectid = objectId, note },
        };

    private AppliedEdit ApplyAdd(string note)
    {
        var reply = Receive(new ReceivedEdit(0, note));
        var objectId = Interlocked.Increment(ref _lastAssignedObjectId);
        _notes[objectId] = note;
        return new AppliedEdit(objectId, note, reply);
    }

    private AppliedEdit ApplyUpdate(long objectId, string note)
    {
        var reply = Receive(new ReceivedEdit(objectId, note));
        _notes[objectId] = note;
        return new AppliedEdit(objectId, note, reply);
    }

    private AppliedEdit ApplyDelete(long objectId)
    {
        var reply = Receive(new ReceivedEdit(objectId, string.Empty));
        _notes.TryRemove(objectId, out _);
        _deletedObjectIds[objectId] = true;
        return new AppliedEdit(objectId, string.Empty, reply);
    }

    private EditReply Receive(ReceivedEdit edit)
    {
        _receivedEdits.Enqueue(edit);
        var reply = ReplyTo(edit);
        return reply is EditReply.Accept or EditReply.DropReplyAfterSave ? reply : throw new EditRefusedException(reply);
    }

    private void RecordWrite(HttpContext context, byte[] body, string? key)
        => _receivedWrites.Enqueue(new ReceivedWrite(
            context.Request.Method, context.Request.Path + context.Request.QueryString, Convert.ToBase64String(body), key));

    private static JsonElement[] ReadFeatures(Dictionary<string, StringValues> form, string field)
    {
        if (!form.TryGetValue(field, out var json))
        {
            return [];
        }

        using var document = JsonDocument.Parse(json.ToString());
        return document.RootElement.EnumerateArray().Select(feature => feature.Clone()).ToArray();
    }

    private static JsonElement ReadAttributes(JsonElement feature) => feature.GetProperty("attributes");

    private static string ReadNote(JsonElement feature) => ReadAttributes(feature).GetProperty("note").GetString()!;

    private long ParseItemId(string itemId) => long.Parse(itemId[ItemIdPrefix.Length..], CultureInfo.InvariantCulture);

    private static EditResult ToGrpcResult(AppliedEdit edit) => new() { ObjectId = edit.ObjectId, Success = true };

    private static async Task<byte[]> ReadBodyAsync(HttpContext context)
    {
        using var body = new MemoryStream();
        await context.Request.Body.CopyToAsync(body);
        return body.ToArray();
    }

    private static Task WriteGrpcMessageAsync(HttpContext context, IMessage message)
        => WriteGrpcMessageAsync(context, message.ToByteArray());

    private static async Task WriteGrpcMessageAsync(HttpContext context, byte[] payload)
    {
        context.Response.ContentType = "application/grpc";
        await WriteGrpcFrameAsync(context, payload);
        context.Response.AppendTrailer("grpc-status", "0");
    }

    private static async Task WriteGrpcFrameAsync(HttpContext context, byte[] payload)
    {
        var frame = new byte[payload.Length + GrpcFrameHeaderLength];
        BinaryPrimitives.WriteInt32BigEndian(frame.AsSpan(1), payload.Length);
        payload.CopyTo(frame, GrpcFrameHeaderLength);
        await context.Response.Body.WriteAsync(frame);
    }

    private static void WriteGrpcFailure(HttpContext context, Grpc.Core.StatusCode status, string message)
    {
        context.Response.ContentType = "application/grpc";
        context.Response.Headers["grpc-status"] = ((int)status).ToString(CultureInfo.InvariantCulture);
        context.Response.Headers["grpc-message"] = Uri.EscapeDataString(message);
    }

    private sealed record AppliedEdit(long ObjectId, string Note, EditReply Reply);

    private sealed record AppliedEdits(AppliedEdit[] Adds, AppliedEdit[] Updates, AppliedEdit[] Deletes)
    {
        public IEnumerable<AppliedEdit> All => Adds.Concat(Updates).Concat(Deletes);
    }

    private sealed record DownloadPage(KeyValuePair<long, string>[] Rows, int NextOffset, bool HasMore, bool IsQueryById);

    private sealed record EditAnswer(EditReply Reply, byte[] Body);

    private sealed class EditRefusedException(EditReply reply) : Exception
    {
        public EditReply Reply { get; } = reply;
    }
}
