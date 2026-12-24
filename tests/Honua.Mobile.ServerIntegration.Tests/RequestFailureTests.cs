using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using Honua.Mobile.Offline.GeoPackage;
using Honua.Mobile.Offline.MapAreas;
using Honua.Mobile.Offline.ScenePackages;
using Honua.Mobile.Sdk;
using Honua.Sdk.Abstractions;
using Honua.Sdk.Abstractions.Features;
using Honua.Sdk.Abstractions.Scenes;
using Honua.Sdk.OgcFeatures.Models;
using Microsoft.AspNetCore.Http;
using BoundingBox = Honua.Sdk.Geometry.GeographicBoundingBox;

namespace Honua.Mobile.ServerIntegration.Tests;

/// <summary>An app handles a failed request in the same way on every transport.</summary>
public sealed class RequestFailureTests : IDisposable
{
    private const string Reason = "the layer is closed for maintenance";
    private static readonly FeatureSource Layer = new() { ServiceId = "field", LayerId = 0 };
    private static readonly FeatureSource Collection = new() { CollectionId = "field" };
    private static readonly JsonElement Item = JsonSerializer.SerializeToElement(
        new { type = "Feature", properties = new { note = "new" }, geometry = (object?)null });

    private static readonly Dictionary<string, (string Transport, Func<HonuaMobileClient, CancellationToken, Task> Send)> Requests = new()
    {
        ["query"] = ("feature service", (client, ct) => client.QueryAsync(new FeatureQueryRequest { Source = Layer }, ct)),
        ["query pages"] = ("feature service", ReadEveryPageAsync),
        ["edit"] = ("feature service", (client, ct) => client.ApplyEditsAsync(new FeatureEditRequest { Source = Layer, DeleteObjectIds = [7] }, ct)),
        ["edit with a key"] = ("feature service", (client, ct) => client.ApplyEditsAsync(new FeatureEditRequest { Source = Layer, DeleteObjectIds = [7] }, "key-1", ct)),
        ["edit through the shared contract"] = ("feature service", (client, ct) =>
            new Sdk.Features.HonuaMobileSdkFeatureClient(client).ApplyEditsAsync(new FeatureEditRequest { Source = Layer, DeleteObjectIds = [7] }, ct)),
        ["list attachments"] = ("feature service", (client, ct) => client.ListAttachmentsAsync(new FeatureAttachmentListRequest { Source = Layer, ObjectId = 7 }, ct)),
        ["add an attachment"] = ("feature service", (client, ct) => client.AddAttachmentAsync(CreatePhoto(), ct)),
        ["add an attachment through the shared contract"] = ("feature service", (client, ct) =>
            new Sdk.Features.HonuaMobileSdkFeatureClient(client).AddAttachmentAsync(CreatePhoto(), ct)),
        ["delete an attachment"] = ("feature service", (client, ct) =>
            client.DeleteAttachmentAsync(new FeatureAttachmentDeleteRequest { Source = Layer, ObjectId = 7, AttachmentId = 1 }, "key-1", ct)),
        ["query collection"] = ("OGC", (client, ct) => client.QueryAsync(new FeatureQueryRequest { Source = Collection }, ct)),
        ["list collections"] = ("OGC", (client, ct) => client.GetOgcCollectionsAsync(ct)),
        ["read items"] = ("OGC", (client, ct) => client.GetOgcItemsAsync(new OgcItemsRequest { CollectionId = "field" }, ct)),
        ["create an item"] = ("OGC", (client, ct) => client.CreateOgcItemAsync(new OgcCreateItemRequest { CollectionId = "field", Feature = Item }, ct)),
        ["replace an item"] = ("OGC", (client, ct) =>
            client.ReplaceOgcItemAsync(new OgcReplaceItemRequest { CollectionId = "field", FeatureId = "7", Feature = Item }, ct)),
        ["patch an item"] = ("OGC", (client, ct) =>
            client.PatchOgcItemAsync(new OgcPatchItemRequest { CollectionId = "field", FeatureId = "7", Patch = Item }, ct)),
        ["delete an item"] = ("OGC", (client, ct) => client.DeleteOgcItemAsync(new OgcDeleteItemRequest { CollectionId = "field", FeatureId = "7" }, ct)),
    };

    private static readonly Dictionary<string, (int GrpcStatus, HonuaFailureKind Kind, bool Retryable)> Refusals = new()
    {
        ["400"] = (3, HonuaFailureKind.Validation, false),
        ["401"] = (16, HonuaFailureKind.Authentication, false),
        ["403"] = (7, HonuaFailureKind.Authorization, false),
        ["404"] = (5, HonuaFailureKind.NotFound, false),
        ["409"] = (6, HonuaFailureKind.Conflict, false),
        ["429"] = (8, HonuaFailureKind.Throttled, true),
        ["500"] = (13, HonuaFailureKind.Unavailable, true),
    };

    private static readonly string[] UnansweredCauses = ["timeout", "refused connection", "lost connection"];

    private readonly string _directory = Directory.CreateTempSubdirectory("honua-request-failures-").FullName;

    public static TheoryData<string, string, string> RefusedRequests => CombineWith(Refusals.Keys);

    public static TheoryData<string, string, string> UnansweredRequests => CombineWith(UnansweredCauses, "list scenes");

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    [Theory]
    [MemberData(nameof(RefusedRequests))]
    public async Task Refusal_ThrowsTheReasonOfTheServer(string transport, string request, string status)
    {
        var expected = Refusals[status];
        await using var server = new FeatureScenarioServer { AnswerInstead = context => RefuseAsync(context, status) };
        await server.StartAsync();

        var error = await Assert.ThrowsAnyAsync<HonuaException>(() => SendAsync(server, transport, request, TimeSpan.FromSeconds(30)));

        Assert.IsNotType<HonuaTransportException>(error);
        Assert.Equal(expected.Kind, error.FailureKind);
        Assert.Equal(expected.Retryable, error.Retryable);
        Assert.Equal(transport == "gRPC" ? null : int.Parse(status), error.HttpStatus);
        Assert.Equal(status == "429" ? TimeSpan.FromSeconds(7) : null, error.RetryAfter);
        Assert.False(string.IsNullOrEmpty(error.MachineCode));
        Assert.Contains(Reason, error.Message);
    }

    [Theory]
    [MemberData(nameof(UnansweredRequests))]
    public async Task NoAnswer_ThrowsATransportFailure(string transport, string request, string cause)
    {
        var stillWaiting = new TaskCompletionSource();
        await using var server = new FeatureScenarioServer
        {
            AnswerInstead = async context =>
            {
                if (cause == "timeout")
                {
                    await stillWaiting.Task.WaitAsync(TimeSpan.FromSeconds(20));
                }

                context.Abort();
            },
        };
        if (cause != "refused connection")
        {
            await server.StartAsync();
        }

        var timeout = cause == "timeout" ? TimeSpan.FromMilliseconds(300) : TimeSpan.FromSeconds(30);
        var error = await Assert.ThrowsAsync<HonuaTransportException>(() => SendAsync(server, transport, request, timeout));
        stillWaiting.SetResult();

        Assert.Equal(HonuaFailureKind.Unavailable, error.FailureKind);
        Assert.True(error.Retryable);
        Assert.Null(error.HttpStatus);
        Assert.NotNull(error.InnerException);
    }

    [Theory]
    [InlineData("gRPC", "query")]
    [InlineData("GeoServices REST", "query")]
    [InlineData("OGC API Features", "list collections")]
    [InlineData("HTTP", "map area")]
    [InlineData("HTTP", "scene package")]
    public async Task CancellationByTheApp_IsNotAFailure(string transport, string request)
    {
        using var app = new CancellationTokenSource();
        await using var server = new FeatureScenarioServer
        {
            AnswerInstead = async context =>
            {
                await app.CancelAsync();
                await Task.Delay(TimeSpan.FromSeconds(1));
            },
        };
        await server.StartAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => SendAsync(server, transport, request, TimeSpan.FromSeconds(30), app.Token));
    }

    [Theory]
    [InlineData("GeoServices REST", "query")]
    [InlineData("OGC API Features", "list collections")]
    [InlineData("HTTP", "map area")]
    [InlineData("HTTP", "scene package")]
    public async Task ConnectionLostDuringTheRefusal_ThrowsATransportFailure(string transport, string request)
    {
        await using var server = new FeatureScenarioServer
        {
            AnswerInstead = async context =>
            {
                context.Response.StatusCode = StatusCodes.Status500InternalServerError;
                context.Response.ContentLength = 100;
                await context.Response.WriteAsync("{");
                await context.Response.Body.FlushAsync();
                context.Abort();
            },
        };
        await server.StartAsync();

        await Assert.ThrowsAsync<HonuaTransportException>(() => SendAsync(server, transport, request, TimeSpan.FromSeconds(30)));
    }

    [Fact]
    public async Task ClientDisposedDuringASceneRequest_IsNotATimeout()
    {
        var arrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var server = new FeatureScenarioServer
        {
            AnswerInstead = async context =>
            {
                arrived.SetResult();
                await Task.Delay(TimeSpan.FromSeconds(1));
            },
        };
        await server.StartAsync();
        var client = CreateClient(server, "HTTP", TimeSpan.FromSeconds(30));

        var pending = client.Scenes.ListScenesAsync(new HonuaSceneListRequest());
        await arrived.Task;
        client.Dispose();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
    }

    [Fact]
    public async Task RefusedItemOfAnOgcEdit_IsAResult()
    {
        await using var server = new FeatureScenarioServer
        {
            AnswerInstead = context => context.Request.Path.Value!.EndsWith("/8", StringComparison.Ordinal)
                ? RefuseAsync(context, "403")
                : context.Response.CompleteAsync(),
        };
        await server.StartAsync();
        using var client = CreateClient(server, "OGC API Features", TimeSpan.FromSeconds(30));

        var response = await client.ApplyEditsAsync(new FeatureEditRequest { Source = Collection, DeleteIds = ["7", "8"], RollbackOnFailure = false });

        Assert.Equal([true, false], response.DeleteResults.Select(result => result.Succeeded));
        Assert.Equal(403, response.DeleteResults[1].Error!.Code);
        Assert.Contains(Reason, response.DeleteResults[1].Error!.Message);
    }

    private static TheoryData<string, string, string> CombineWith(IEnumerable<string> failures, params string[] otherDownloads)
    {
        var data = new TheoryData<string, string, string>();
        foreach (var failure in failures)
        {
            foreach (var (name, request) in Requests)
            {
                if (request.Transport == "OGC")
                {
                    data.Add("OGC API Features", name, failure);
                    continue;
                }

                data.Add("gRPC", name, failure);
                data.Add("GeoServices REST", name, failure);
            }

            data.Add("GeoServices REST", "download an attachment", failure);
            foreach (var download in (string[])["map area", "scene package", .. otherDownloads])
            {
                data.Add("HTTP", download, failure);
            }
        }

        return data;
    }

    private async Task SendAsync(
        FeatureScenarioServer server, string transport, string request, TimeSpan timeout, CancellationToken ct = default)
    {
        using var http = new HttpClient { Timeout = timeout };
        using var client = CreateClient(server, transport, timeout);
        await (request switch
        {
            "map area" => DownloadMapAreaAsync(http, server.RestUri, ct),
            "scene package" => DownloadScenePackageAsync(http, server.RestUri, ct),
            "list scenes" => client.Scenes.ListScenesAsync(new HonuaSceneListRequest(), ct),
            "download an attachment" => client.DownloadAttachmentAsync(
                new FeatureAttachmentDownloadRequest { Source = Layer, ObjectId = 7, AttachmentId = 1 }, ct),
            _ => Requests[request].Send(client, ct),
        });
    }

    private async Task DownloadMapAreaAsync(HttpClient http, Uri server, CancellationToken ct)
    {
        await using var store = CreateStore();
        await new MapAreaDownloader(http, store).DownloadAsync(
            new MapAreaDownloadRequest
            {
                AreaId = "area",
                Name = "Area",
                BoundingBox = new BoundingBox(-158.3, 21.2, -157.6, 21.6),
                OutputDirectory = _directory,
                MinZoom = 10,
                MaxZoom = 14,
                Layers = [new MapLayerDownloadSource { LayerKey = "layer", SourceUrl = new Uri(server, "layer").ToString(), Required = true }],
            },
            ct);
    }

    private async Task DownloadScenePackageAsync(HttpClient http, Uri server, CancellationToken ct)
    {
        await using var store = CreateStore();
        await new ScenePackageDownloader(http, store).DownloadAsync(CreateScenePackageRequest(server, "{}"u8.ToArray()), ct);
    }

    private ScenePackageDownloadRequest CreateScenePackageRequest(Uri server, byte[] content)
    {
        var now = DateTimeOffset.UtcNow;
        return new ScenePackageDownloadRequest
        {
            AssetBaseUri = server,
            OutputDirectory = _directory,
            Manifest = new HonuaScenePackageManifest
            {
                SchemaVersion = HonuaScenePackageManifest.CurrentSchemaVersion,
                PackageId = "scene-package",
                SceneId = "scene",
                DisplayName = "Scene",
                EditionGate = HonuaScenePackageEditionGates.Pro,
                ServerRevision = "1",
                CreatedAtUtc = now.AddHours(-1),
                StaleAfterUtc = now.AddDays(1),
                OfflineUseExpiresAtUtc = now.AddDays(1),
                AuthExpiresAtUtc = now.AddHours(1),
                Extent = new HonuaSceneBounds { MinLongitude = -158, MinLatitude = 21, MaxLongitude = -157, MaxLatitude = 22 },
                Lod = new HonuaScenePackageLod { MinZoom = 12, MaxZoom = 17, MaxGeometricErrorMeters = 4 },
                ByteBudget = new HonuaScenePackageByteBudget { MaxPackageBytes = 1024, DeclaredBytes = 2 * content.Length },
                Attribution = ["Honua"],
                Assets =
                [
                    CreateAsset("scene-metadata", HonuaScenePackageAssetTypes.SceneMetadata, content),
                    CreateAsset("tileset", HonuaScenePackageAssetTypes.ThreeDimensionalTileset, content),
                ],
            },
        };
    }

    private static HonuaScenePackageAsset CreateAsset(string key, string type, byte[] content)
        => new()
        {
            Key = key,
            Type = type,
            Role = "metadata",
            Path = key + ".json",
            ContentType = "application/json",
            Bytes = content.Length,
            Sha256 = Convert.ToHexStringLower(SHA256.HashData(content)),
            Required = true,
        };

    private GeoPackageSyncStore CreateStore()
        => new(new GeoPackageSyncStoreOptions { DatabasePath = Path.Combine(_directory, "store.gpkg"), AllowUnencryptedStore = true });

    private static async Task ReadEveryPageAsync(HonuaMobileClient client, CancellationToken ct)
    {
        await foreach (var _ in client.QueryPagesAsync(new FeatureQueryRequest { Source = Layer }, ct))
        {
        }
    }

    private static FeatureAttachmentAddRequest CreatePhoto()
        => new() { Source = Layer, ObjectId = 7, Name = "photo.jpg", ContentType = "image/jpeg", Content = new MemoryStream([1, 2, 3]) };

    private static HonuaMobileClient CreateClient(FeatureScenarioServer server, string transport, TimeSpan timeout)
        => new(new HonuaMobileClientOptions
        {
            BaseUri = server.RestUri,
            GrpcEndpoint = server.GrpcUri,
            PreferGrpcForFeatureQueries = transport == "gRPC",
            PreferGrpcForFeatureEdits = transport == "gRPC",
            AllowRestFallbackOnGrpcFailure = false,
            AllowInsecureTransportForDevelopment = true,
            Timeout = timeout,
        });

    private static async Task RefuseAsync(HttpContext context, string status)
    {
        var response = context.Response;
        if (status == "429")
        {
            response.Headers.RetryAfter = "7";
        }

        if (HttpProtocol.IsHttp2(context.Request.Protocol))
        {
            response.ContentType = "application/grpc";
            response.Headers["grpc-status"] = Refusals[status].GrpcStatus.ToString();
            response.Headers["grpc-message"] = Uri.EscapeDataString(Reason);
            return;
        }

        response.StatusCode = int.Parse(status);
        if (!context.Request.Path.StartsWithSegments("/rest"))
        {
            await response.WriteAsJsonAsync(new { status = response.StatusCode, title = "Refused", detail = Reason }, options: null, "application/problem+json");
            return;
        }

        await response.WriteAsJsonAsync(new { error = new { code = response.StatusCode, message = Reason } });
    }
}
