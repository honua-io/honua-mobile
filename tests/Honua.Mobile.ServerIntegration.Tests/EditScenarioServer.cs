using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using Geospatial.V1;
using Google.Protobuf;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.Logging;

namespace Honua.Mobile.ServerIntegration.Tests;

internal enum EditReply
{
    Accept,
    DropConnection,
    BadRequest,
    Unauthorized,
    Forbidden,
    Conflict,
    ServerError,
}

internal sealed record ReceivedEdit(long ObjectId, string Note);

/// <summary>
/// Loopback server that answers feature edits over REST and gRPC on fixed ports, so a test can take it away and bring it back.
/// </summary>
internal sealed class EditScenarioServer : IAsyncDisposable
{
    private readonly ConcurrentQueue<ReceivedEdit> _receivedEdits = new();
    private readonly ConcurrentDictionary<long, string> _notes = new();
    private WebApplication? _app;
    private int _downloads;

    public Uri RestUri { get; } = ReserveLoopbackUri();

    public Uri GrpcUri { get; } = ReserveLoopbackUri();

    public Func<ReceivedEdit, EditReply> ReplyTo { get; set; } = _ => EditReply.Accept;

    /// <summary>Every edit that arrived, whatever the answer was.</summary>
    public IReadOnlyList<ReceivedEdit> ReceivedEdits => _receivedEdits.ToArray();

    /// <summary>The value of each feature on the server.</summary>
    public IReadOnlyDictionary<long, string> Notes => _notes;

    public int Downloads => Volatile.Read(ref _downloads);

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
        _app.Run(HandleAsync);
        await _app.StartAsync();
    }

    public async ValueTask DisposeAsync()
    {
        if (_app is not null)
        {
            await _app.DisposeAsync();
        }
    }

    private static Uri ReserveLoopbackUri()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return new Uri($"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}");
    }

    private Task HandleAsync(HttpContext context)
        => context.Request.Path.Value!.Split('/')[^1] switch
        {
            "applyEdits" => HandleRestEditAsync(context),
            "ApplyEdits" => HandleGrpcEditAsync(context),
            "DownloadReplicaPage" => HandleReplicaDownloadAsync(context),
            "QueryFeatures" => HandleGrpcQueryAsync(context, new QueryFeaturesResponse { ObjectIdFieldName = "objectid" }),
            "QueryFeaturesStream" => HandleGrpcQueryAsync(context, new FeaturePage { ObjectIdFieldName = "objectid", IsLastPage = true }),
            "query" => HandleRestQueryAsync(context),
            _ => context.Response.WriteAsJsonAsync(new { objectIdField = "objectid" }),
        };

    private async Task HandleRestEditAsync(HttpContext context)
    {
        var form = await context.Request.ReadFormAsync();
        using var updates = JsonDocument.Parse(form["updates"].ToString());
        var attributes = updates.RootElement[0].GetProperty("attributes");
        var edit = new ReceivedEdit(attributes.GetProperty("objectid").GetInt64(), attributes.GetProperty("note").GetString()!);
        switch (Receive(edit))
        {
            case EditReply.Accept:
                await context.Response.WriteAsJsonAsync(new { updateResults = new[] { new { objectId = edit.ObjectId, success = true } } });
                break;
            case EditReply.DropConnection:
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
            default:
                context.Response.StatusCode = StatusCodes.Status500InternalServerError;
                break;
        }
    }

    private async Task HandleGrpcEditAsync(HttpContext context)
    {
        var request = ApplyEditsRequest.Parser.ParseFrom(await ReadGrpcMessageAsync(context));
        var update = request.Updates.Single();
        var edit = new ReceivedEdit(update.Id, update.Attributes["note"].StringValue);
        switch (Receive(edit))
        {
            case EditReply.Accept:
                var response = new ApplyEditsResponse();
                response.UpdateResults.Add(new EditResult { ObjectId = edit.ObjectId, Success = true });
                await WriteGrpcMessageAsync(context, response);
                break;
            case EditReply.DropConnection:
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

    private Task HandleReplicaDownloadAsync(HttpContext context)
    {
        Interlocked.Increment(ref _downloads);
        return WriteGrpcMessageAsync(context, new DownloadReplicaPageResponse
        {
            Checkpoint = Downloads.ToString(CultureInfo.InvariantCulture),
        });
    }

    private Task HandleGrpcQueryAsync(HttpContext context, IMessage response)
    {
        Interlocked.Increment(ref _downloads);
        return WriteGrpcMessageAsync(context, response);
    }

    private Task HandleRestQueryAsync(HttpContext context)
    {
        Interlocked.Increment(ref _downloads);
        return context.Response.WriteAsJsonAsync(new { objectIdFieldName = "objectid", features = Array.Empty<object>() });
    }

    private EditReply Receive(ReceivedEdit edit)
    {
        _receivedEdits.Enqueue(edit);
        var reply = ReplyTo(edit);
        if (reply == EditReply.Accept)
        {
            _notes[edit.ObjectId] = edit.Note;
        }

        return reply;
    }

    private static async Task<byte[]> ReadGrpcMessageAsync(HttpContext context)
    {
        using var body = new MemoryStream();
        await context.Request.Body.CopyToAsync(body);
        return body.ToArray()[5..];
    }

    private static async Task WriteGrpcMessageAsync(HttpContext context, IMessage message)
    {
        context.Response.ContentType = "application/grpc";
        var payload = message.ToByteArray();
        var frame = new byte[payload.Length + 5];
        BinaryPrimitives.WriteInt32BigEndian(frame.AsSpan(1), payload.Length);
        payload.CopyTo(frame, 5);
        await context.Response.Body.WriteAsync(frame);
        context.Response.AppendTrailer("grpc-status", "0");
    }

    private static void WriteGrpcFailure(HttpContext context, Grpc.Core.StatusCode status, string message)
    {
        context.Response.ContentType = "application/grpc";
        context.Response.Headers["grpc-status"] = ((int)status).ToString(CultureInfo.InvariantCulture);
        context.Response.Headers["grpc-message"] = Uri.EscapeDataString(message);
    }
}
