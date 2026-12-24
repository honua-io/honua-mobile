using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Geospatial.V1;
using Google.Protobuf;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Primitives;

namespace Honua.Mobile.TestSupport;

/// <summary>What the server does with one edit.</summary>
public enum EditReply
{
    Accept,

    /// <summary>Refuses the edit inside a successful answer, next to the results of the other edits.</summary>
    RejectItem,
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

/// <summary>One edit that arrived. An add has the object ID zero.</summary>
public sealed record ReceivedEdit(long ObjectId, string Note);

/// <summary>The exact bytes of an edit request that arrived.</summary>
public sealed record ReceivedWrite(string Method, string Path, string Body, string? IdempotencyKey);

/// <summary>
/// Loopback server with one layer in memory that GeoServices REST, OGC API Features and gRPC clients read and edit. Its
/// ports are fixed before it starts, so a test can take it away and bring it back.
/// Like the Honua server, it replays the stored answer for a repeated key on GeoServices REST and gRPC edits and ignores
/// the key on OGC API Features items.
/// </summary>
public sealed partial class FeatureScenarioServer : IAsyncDisposable
{
    private const int GrpcFrameHeaderLength = 5;
    private const string GrpcContentType = "application/grpc";
    private const string StillRunningMessage =
        "A concurrent request with the same Idempotency-Key is already being processed. Retry after a brief delay.";

    private const int RejectedItemCode = 1000;
    private const string RejectedItemMessage = "note is not valid";
    private static readonly object ItemError = new { code = RejectedItemCode, description = RejectedItemMessage };
    private static readonly object AttachmentSaved = new { objectId = 5, success = true };
    private readonly ConcurrentQueue<ReceivedEdit> _receivedEdits = new();
    private readonly ConcurrentDictionary<long, string> _notes = new();
    private readonly ConcurrentDictionary<long, FeaturePosition> _positions = new();
    private readonly ConcurrentDictionary<long, bool> _deletedObjectIds = new();
    private readonly ConcurrentDictionary<long, bool> _removedObjectIds = new();
    private readonly ConcurrentQueue<ReceivedWrite> _receivedWrites = new();
    private readonly ConcurrentDictionary<string, byte[]> _answersByKey = new();
    private long _lastAssignedObjectId = 1000;
    private readonly Socket _restPort = ReserveLoopbackPort();
    private readonly Socket _grpcPort = ReserveLoopbackPort();
    private readonly int _restPortNumber;
    private readonly int _grpcPortNumber;
    private WebApplication? _app;
    private int _requestCount;
    private int _downloads;
    private int _lastPageNumber;

    public FeatureScenarioServer()
    {
        _restPortNumber = GetPortNumber(_restPort);
        _grpcPortNumber = GetPortNumber(_grpcPort);
    }

    public Uri RestUri => GetUri(_restPortNumber);

    public Uri GrpcUri => GetUri(_grpcPortNumber);

    public Func<ReceivedEdit, EditReply> ReplyTo { get; set; } = _ => EditReply.Accept;

    /// <summary>Answers every request in place of the server.</summary>
    public Func<HttpContext, Task>? AnswerInstead { get; set; }

    /// <summary>Requests that arrived, whatever the answer was.</summary>
    public int RequestCount => Volatile.Read(ref _requestCount);

    /// <summary>Runs before the answer to each request, for example to delay it. The token ends when the client goes away.</summary>
    public Func<CancellationToken, Task> BeforeAnswer { get; set; } = _ => Task.CompletedTask;

    /// <summary>When set, every request without this bearer token is refused as not signed in.</summary>
    public string? AcceptedToken { get; set; }

    /// <summary>Proves who the server is, on both ports. Without a certificate the server speaks plain HTTP.</summary>
    public X509Certificate2? Certificate { get; init; }

    /// <summary>Every edit that arrived, whatever the answer was.</summary>
    public IReadOnlyList<ReceivedEdit> ReceivedEdits => _receivedEdits.ToArray();

    public IReadOnlyList<ReceivedWrite> ReceivedWrites => _receivedWrites.ToArray();

    /// <summary>The value of each feature on the server.</summary>
    public IReadOnlyDictionary<long, string> Notes => _notes;

    public async Task StartAsync()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(kestrel =>
        {
            Listen(_restPortNumber, HttpProtocols.Http1);
            Listen(_grpcPortNumber, HttpProtocols.Http2);

            void Listen(int port, HttpProtocols protocols) => kestrel.Listen(IPAddress.Loopback, port, listen =>
            {
                listen.Protocols = protocols;
                if (Certificate is not null)
                {
                    listen.UseHttps(Certificate);
                }
            });
        });
        _app = builder.Build();
        ReleasePorts();
        _app.Run(context => (AnswerInstead ?? AnswerAsync)(context));
        await _app.StartAsync();
    }

    /// <summary>Waits until the process is asked to stop.</summary>
    public Task WaitForShutdownAsync() => _app!.WaitForShutdownAsync();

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

    private static int GetPortNumber(Socket port) => ((IPEndPoint)port.LocalEndPoint!).Port;

    private Uri GetUri(int port) => Certificate is null ? new($"http://127.0.0.1:{port}") : new($"https://localhost:{port}");

    private void ReleasePorts()
    {
        _restPort.Dispose();
        _grpcPort.Dispose();
    }

    /// <summary>Puts a feature on the server without an edit.</summary>
    public void Seed(long objectId, string note, FeaturePosition? position = null)
    {
        _notes[objectId] = note;
        if (position is not null)
        {
            _positions[objectId] = position;
        }
    }

    /// <summary>Puts features with the object IDs from one on the server.</summary>
    public void SeedLayer(int featureCount)
    {
        for (var objectId = 1; objectId <= featureCount; objectId++)
        {
            Seed(objectId, $"feature {objectId}");
        }
    }

    /// <summary>Takes a feature off the server without an edit.</summary>
    public void Remove(long objectId)
    {
        _notes.TryRemove(objectId, out _);
        _removedObjectIds[objectId] = true;
    }

    private async Task AnswerAsync(HttpContext context)
    {
        Interlocked.Increment(ref _requestCount);
        await BeforeAnswer(context.RequestAborted);
        if (AcceptedToken is not null && context.Request.Headers.Authorization != $"Bearer {AcceptedToken}")
        {
            Refuse(context, StatusCodes.Status401Unauthorized, "token expired");
            return;
        }

        await HandleAsync(context);
    }

    private Task HandleAsync(HttpContext context)
        => context.Request.Path.Value!.Split('/') switch
        {
            [.., "applyEdits"] => HandleRestEditAsync(context),
            [.., "ApplyEdits"] => HandleGrpcEditAsync(context),
            [.., "DownloadReplicaPage"] => HandleReplicaDownloadAsync(context),
            [.., "QueryFeatures"] => HandleGrpcQueryAsync(context),
            [.., "QueryFeaturesStream"] => HandleGrpcStreamAsync(context),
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
            addResults = applied.Adds.Select(edit => new { objectId = edit.ObjectId, success = edit.IsSaved, error = edit.IsSaved ? null : ItemError }),
            updateResults = applied.Updates.Select(edit => new { objectId = edit.ObjectId, success = edit.IsSaved, error = edit.IsSaved ? null : ItemError }),
            deleteResults = applied.Deletes.Select(edit => new { objectId = edit.ObjectId, success = edit.IsSaved, error = edit.IsSaved ? null : ItemError }),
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
        }, applied => applied.All.Single() switch
        {
            { IsSaved: false } => throw new EditRefusedException(EditReply.BadRequest),
            _ when applied.Deletes.Length > 0 => [],
            var saved => JsonSerializer.SerializeToUtf8Bytes(ToOgcFeature(saved.ObjectId, saved.Note, FeaturePosition.Crs84)),
        });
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
                WriteGrpcFailure(context, Grpc.Core.StatusCode.InvalidArgument, RejectedItemMessage);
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

    private AppliedEdit ApplyAdd(string note)
    {
        var reply = Receive(new ReceivedEdit(0, note));
        if (reply == EditReply.RejectItem)
        {
            return new AppliedEdit(0, note, reply);
        }

        var objectId = Interlocked.Increment(ref _lastAssignedObjectId);
        _notes[objectId] = note;
        return new AppliedEdit(objectId, note, reply);
    }

    private AppliedEdit ApplyUpdate(long objectId, string note)
    {
        var reply = Receive(new ReceivedEdit(objectId, note));
        if (reply != EditReply.RejectItem)
        {
            _notes[objectId] = note;
        }

        return new AppliedEdit(objectId, note, reply);
    }

    private AppliedEdit ApplyDelete(long objectId)
    {
        var reply = Receive(new ReceivedEdit(objectId, string.Empty));
        if (reply != EditReply.RejectItem)
        {
            Remove(objectId);
            _deletedObjectIds[objectId] = true;
        }

        return new AppliedEdit(objectId, string.Empty, reply);
    }

    private EditReply Receive(ReceivedEdit edit)
    {
        _receivedEdits.Enqueue(edit);
        var reply = ReplyTo(edit);
        return reply is EditReply.Accept or EditReply.RejectItem or EditReply.DropReplyAfterSave ? reply : throw new EditRefusedException(reply);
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

    private static EditResult ToGrpcResult(AppliedEdit edit) => new()
    {
        ObjectId = edit.ObjectId,
        Success = edit.IsSaved,
        Error = edit.IsSaved ? null : new ErrorDetail { Code = RejectedItemCode, Message = RejectedItemMessage },
    };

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
        context.Response.ContentType = GrpcContentType;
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

    /// <summary>Refuses a request in the way of its transport.</summary>
    private static void Refuse(HttpContext context, int httpStatus, string message)
    {
        if (context.Request.ContentType?.StartsWith(GrpcContentType, StringComparison.Ordinal) != true)
        {
            context.Response.StatusCode = httpStatus;
            return;
        }

        WriteGrpcFailure(context, httpStatus switch
        {
            StatusCodes.Status400BadRequest => Grpc.Core.StatusCode.InvalidArgument,
            StatusCodes.Status401Unauthorized => Grpc.Core.StatusCode.Unauthenticated,
            StatusCodes.Status404NotFound => Grpc.Core.StatusCode.NotFound,
            StatusCodes.Status503ServiceUnavailable => Grpc.Core.StatusCode.Unavailable,
            _ => Grpc.Core.StatusCode.Internal,
        }, message);
    }

    private static void WriteGrpcFailure(HttpContext context, Grpc.Core.StatusCode status, string message)
    {
        context.Response.ContentType = GrpcContentType;
        context.Response.Headers["grpc-status"] = ((int)status).ToString(CultureInfo.InvariantCulture);
        context.Response.Headers["grpc-message"] = Uri.EscapeDataString(message);
    }

    private sealed record AppliedEdit(long ObjectId, string Note, EditReply Reply)
    {
        public bool IsSaved => Reply != EditReply.RejectItem;
    }

    private sealed record AppliedEdits(AppliedEdit[] Adds, AppliedEdit[] Updates, AppliedEdit[] Deletes)
    {
        public IEnumerable<AppliedEdit> All => Adds.Concat(Updates).Concat(Deletes);
    }

    private sealed record EditAnswer(EditReply Reply, byte[] Body);

    private sealed class EditRefusedException(EditReply reply) : Exception
    {
        public EditReply Reply { get; } = reply;
    }
}
