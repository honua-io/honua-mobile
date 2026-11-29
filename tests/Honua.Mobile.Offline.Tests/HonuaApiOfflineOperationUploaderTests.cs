using System.Net;
using System.Text;
using Honua.Mobile.Offline.GeoPackage;
using Honua.Mobile.Offline.Sync;
using Honua.Mobile.Sdk;

namespace Honua.Mobile.Offline.Tests;

public sealed class HonuaApiOfflineOperationUploaderTests
{
    [Theory]
    [InlineData("""{"type":"Feature","id":""}""")]
    [InlineData("""{"type":"Feature","id":"   "}""")]
    public async Task UploadAsync_OgcCreateWithBlankId_ReturnsNoServerIds(string responseBody)
    {
        var uploader = CreateUploader((_, _) => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(responseBody, Encoding.UTF8, "application/json"),
        });

        var result = await uploader.UploadAsync(new OfflineEditOperation
        {
            LayerKey = "buildings",
            TargetCollection = "buildings",
            OperationType = OfflineOperationType.Add,
            PayloadJson = """
            {
              "protocol": "ogcfeatures",
              "collectionId": "buildings",
              "feature": { "type": "Feature", "properties": {}, "geometry": { "type": "Point", "coordinates": [0, 0] } }
            }
            """,
        }, forceWrite: false);

        Assert.Equal(UploadOutcome.Success, result.Outcome);
        Assert.Empty(result.ServerFeatureIds);
    }

    [Fact]
    public async Task UploadAsync_FeatureServerAdd_ReturnsSuccess()
    {
        string? postedBody = null;
        var uploader = CreateUploader((request, _) =>
        {
            postedBody = request.Content is null ? null : request.Content.ReadAsStringAsync().GetAwaiter().GetResult();
            var body = "{\"addResults\":[{\"success\":true,\"objectId\":1}],\"updateResults\":[],\"deleteResults\":[]}";
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json"),
            };
        });

        var result = await uploader.UploadAsync(new OfflineEditOperation
        {
            LayerKey = "assets",
            TargetCollection = "assets",
            OperationType = OfflineOperationType.Add,
            PayloadJson = """
            {
              "protocol": "FeatureServer",
              "serviceId": "default",
              "layerId": 0,
              "feature": { "attributes": { "asset_id": "A-1" } }
            }
            """,
        }, forceWrite: false);

        Assert.True(result.Outcome == UploadOutcome.Success, result.Message);
        Assert.Equal(["1"], result.ServerFeatureIds);
        Assert.Contains("adds=", postedBody, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task UploadAsync_FeatureServerConflict_ReturnsConflict()
    {
        var uploader = CreateUploader((request, _) =>
        {
            if (request.Method == HttpMethod.Get &&
                request.RequestUri!.PathAndQuery.Contains("/rest/services/default/FeatureServer/0", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"objectIdField":"objectid"}""", Encoding.UTF8, "application/json"),
                };
            }

            var body = "{\"addResults\":[],\"updateResults\":[{\"success\":false,\"error\":{\"code\":409,\"message\":\"conflict\"}}],\"deleteResults\":[]}";
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json"),
            };
        });

        var result = await uploader.UploadAsync(new OfflineEditOperation
        {
            LayerKey = "assets",
            TargetCollection = "assets",
            OperationType = OfflineOperationType.Update,
            PayloadJson = """
            {
              "protocol": "FeatureServer",
              "serviceId": "default",
              "layerId": 0,
              "feature": { "attributes": { "objectid": 1, "asset_id": "A-1" } }
            }
            """,
        }, forceWrite: false);

        Assert.True(result.Outcome == UploadOutcome.Conflict, result.Message);
    }

    [Fact]
    public async Task UploadAsync_FeatureServerEmptyApplyEditsEnvelope_ReturnsFatalFailure()
    {
        var uploader = CreateUploader((_, _) => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("{}", Encoding.UTF8, "application/json"),
        });

        var result = await uploader.UploadAsync(new OfflineEditOperation
        {
            LayerKey = "assets",
            TargetCollection = "assets",
            OperationType = OfflineOperationType.Add,
            PayloadJson = """
            {
              "protocol": "FeatureServer",
              "serviceId": "default",
              "layerId": 0,
              "feature": { "attributes": { "asset_id": "A-1" } }
            }
            """,
        }, forceWrite: false);

        Assert.Equal(UploadOutcome.FatalFailure, result.Outcome);
        Assert.Contains("malformed", result.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task UploadAsync_FeatureServerFailureWithoutError_ReturnsFatalFailure()
    {
        var uploader = CreateUploader((_, _) => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""{"addResults":[{}],"updateResults":[],"deleteResults":[]}""", Encoding.UTF8, "application/json"),
        });

        var result = await uploader.UploadAsync(new OfflineEditOperation
        {
            LayerKey = "assets",
            TargetCollection = "assets",
            OperationType = OfflineOperationType.Add,
            PayloadJson = """
            {
              "protocol": "FeatureServer",
              "serviceId": "default",
              "layerId": 0,
              "feature": { "attributes": { "asset_id": "A-1" } }
            }
            """,
        }, forceWrite: false);

        Assert.Equal(UploadOutcome.FatalFailure, result.Outcome);
        Assert.Contains("reported failure", result.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task UploadAsync_Http503_ReturnsRetryableFailure()
    {
        var uploader = CreateUploader((_, _) => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
        {
            Content = new StringContent("{\"error\":\"unavailable\"}", Encoding.UTF8, "application/json"),
        });

        var result = await uploader.UploadAsync(new OfflineEditOperation
        {
            LayerKey = "assets",
            TargetCollection = "assets",
            OperationType = OfflineOperationType.Delete,
            PayloadJson = """
            {
              "protocol": "FeatureServer",
              "serviceId": "default",
              "layerId": 0,
              "deleteObjectIds": [1]
            }
            """,
        }, forceWrite: false);

        Assert.Equal(UploadOutcome.RetryableFailure, result.Outcome);
    }

    [Theory]
    [InlineData("42", "42")]
    [InlineData("\"record-42\"", "record-42")]
    public async Task UploadAsync_OgcAdd_RetainsNumericOrStringServerId(string jsonId, string expectedId)
    {
        var uploader = CreateUploader((_, _) => new HttpResponseMessage(HttpStatusCode.Created)
        {
            Content = new StringContent("{\"type\":\"Feature\",\"id\":" + jsonId + "}", Encoding.UTF8, "application/geo+json"),
        });

        var result = await uploader.UploadAsync(new OfflineEditOperation
        {
            LayerKey = "assets",
            TargetCollection = "assets",
            OperationType = OfflineOperationType.Add,
            PayloadJson = """{"protocol":"ogcfeatures","collectionId":"assets","feature":{"type":"Feature","properties":{}}}""",
        }, forceWrite: false);

        Assert.Equal(UploadOutcome.Success, result.Outcome);
        Assert.Equal([expectedId], result.ServerFeatureIds);
    }

    [Fact]
    public async Task UploadAsync_OgcAdd_PostsGeoJsonItemWithIdempotencyKey()
    {
        string? capturedPath = null;
        string? capturedMediaType = null;
        string? capturedBody = null;
        string? capturedIdempotencyKey = null;
        var uploader = CreateUploader((request, _) =>
        {
            capturedPath = request.RequestUri!.PathAndQuery;
            capturedMediaType = request.Content?.Headers.ContentType?.MediaType;
            capturedBody = request.Content is null ? null : request.Content.ReadAsStringAsync().GetAwaiter().GetResult();
            capturedIdempotencyKey = request.Headers.TryGetValues("Idempotency-Key", out var values)
                ? values.FirstOrDefault()
                : null;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"type":"Feature","id":"building-1"}""", Encoding.UTF8, "application/json"),
            };
        });

        var operation = new OfflineEditOperation
        {
            LayerKey = "buildings",
            TargetCollection = "buildings",
            OperationType = OfflineOperationType.Add,
            PayloadJson = """
            {
              "protocol": "ogcfeatures",
              "collectionId": "buildings",
              "feature": {
                "type": "Feature",
                "properties": { "name": "HQ" },
                "geometry": { "type": "Point", "coordinates": [-157.8, 21.3] }
              }
            }
            """,
        };

        var result = await uploader.UploadAsync(operation, forceWrite: false);

        Assert.Equal(UploadOutcome.Success, result.Outcome);
        Assert.Equal(["building-1"], result.ServerFeatureIds);
        Assert.Contains("/ogc/features/collections/buildings/items", capturedPath);
        Assert.Equal("application/geo+json", capturedMediaType);
        // The stored GeoJSON feature is forwarded verbatim (no lossy normalization), so assert the
        // attribute is present rather than a specific compact serialization.
        Assert.Contains("\"name\"", capturedBody);
        Assert.Contains("\"HQ\"", capturedBody);
        // An OGC create is a non-idempotent POST, so it must carry the stable per-operation
        // Idempotency-Key for at-most-once retries (parity with the FeatureServer path).
        Assert.False(string.IsNullOrWhiteSpace(capturedIdempotencyKey));
        Assert.Contains(operation.OperationId, capturedIdempotencyKey!, StringComparison.Ordinal);
    }

    [Fact]
    public async Task UploadAsync_OgcPatch_KeepsCompatibilityPatchPath()
    {
        HttpMethod? capturedMethod = null;
        string? capturedPath = null;
        string? capturedMediaType = null;
        var uploader = CreateUploader((request, _) =>
        {
            capturedMethod = request.Method;
            capturedPath = request.RequestUri!.PathAndQuery;
            capturedMediaType = request.Content?.Headers.ContentType?.MediaType;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"type":"Feature","id":"building-1"}""", Encoding.UTF8, "application/json"),
            };
        });

        var result = await uploader.UploadAsync(new OfflineEditOperation
        {
            LayerKey = "buildings",
            TargetCollection = "buildings",
            OperationType = OfflineOperationType.Update,
            PayloadJson = """
            {
              "protocol": "ogcfeatures",
              "collectionId": "buildings",
              "featureId": "building-1",
              "patch": { "properties": { "name": "HQ" } }
            }
            """,
        }, forceWrite: false);

        Assert.Equal(UploadOutcome.Success, result.Outcome);
        Assert.Equal(HttpMethod.Patch, capturedMethod);
        Assert.Contains("/ogc/features/collections/buildings/items/building-1", capturedPath);
        Assert.Equal("application/merge-patch+json", capturedMediaType);
    }

    [Fact]
    public async Task UploadAsync_MalformedDeletePayload_ReturnsFatalFailure()
    {
        var requestCount = 0;
        var uploader = CreateUploader((_, _) =>
        {
            requestCount++;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{}", Encoding.UTF8, "application/json"),
            };
        });

        var result = await uploader.UploadAsync(new OfflineEditOperation
        {
            LayerKey = "assets",
            TargetCollection = "assets",
            OperationType = OfflineOperationType.Delete,
            PayloadJson = """
            {
              "protocol": "FeatureServer",
              "serviceId": "default",
              "layerId": 0
            }
            """,
        }, forceWrite: false);

        Assert.Equal(UploadOutcome.FatalFailure, result.Outcome);
        Assert.Contains("Delete operation requires", result.Message, StringComparison.Ordinal);
        Assert.Equal(0, requestCount);
    }

    [Fact]
    public async Task UploadAsync_MalformedDeleteCsv_ReturnsFatalFailure()
    {
        var requestCount = 0;
        var uploader = CreateUploader((_, _) =>
        {
            requestCount++;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{}", Encoding.UTF8, "application/json"),
            };
        });

        var result = await uploader.UploadAsync(new OfflineEditOperation
        {
            LayerKey = "assets",
            TargetCollection = "assets",
            OperationType = OfflineOperationType.Delete,
            PayloadJson = """
            {
              "protocol": "FeatureServer",
              "serviceId": "default",
              "layerId": 0,
              "deletesCsv": "1,not-an-id"
            }
            """,
        }, forceWrite: false);

        Assert.Equal(UploadOutcome.FatalFailure, result.Outcome);
        Assert.Contains("invalid object id", result.Message, StringComparison.Ordinal);
        Assert.Equal(0, requestCount);
    }

    [Fact]
    public async Task UploadAsync_WhenCanceled_ThrowsOperationCanceledException()
    {
        var uploader = CreateUploader((_, _) => throw new TaskCanceledException("request canceled"));
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => uploader.UploadAsync(new OfflineEditOperation
        {
            LayerKey = "assets",
            TargetCollection = "assets",
            OperationType = OfflineOperationType.Add,
            PayloadJson = """
            {
              "protocol": "FeatureServer",
              "serviceId": "default",
              "layerId": 0,
              "feature": { "attributes": { "asset_id": "A-1" } }
            }
            """,
        }, forceWrite: false, cts.Token));
    }

    [Fact]
    public async Task UploadAsync_FeatureServerPerFeatureUpdateConflictCode_ReturnsConflict()
    {
        // Honua Server returns HTTP 200 with a per-feature error carrying the stable update-update
        // conflict code (1004); it must be routed through conflict resolution, not dropped as fatal.
        var uploader = CreateUploader((request, _) =>
        {
            if (request.Method == HttpMethod.Get)
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"objectIdField":"objectid"}""", Encoding.UTF8, "application/json"),
                };
            }

            var body = "{\"addResults\":[],\"updateResults\":[{\"success\":false,\"error\":{\"code\":1004,\"description\":\"version mismatch\"}}],\"deleteResults\":[]}";
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json"),
            };
        });

        var result = await uploader.UploadAsync(new OfflineEditOperation
        {
            LayerKey = "assets",
            TargetCollection = "assets",
            OperationType = OfflineOperationType.Update,
            PayloadJson = """
            {
              "protocol": "FeatureServer",
              "serviceId": "default",
              "layerId": 0,
              "feature": { "attributes": { "objectid": 1, "asset_id": "A-1" } }
            }
            """,
        }, forceWrite: false);

        Assert.Equal(UploadOutcome.Conflict, result.Outcome);
    }

    [Fact]
    public async Task UploadAsync_FeatureServer_SendsStableIdempotencyKeyAcrossRetries()
    {
        var capturedKeys = new List<string?>();
        var uploader = CreateUploader((request, _) =>
        {
            capturedKeys.Add(request.Headers.TryGetValues("Idempotency-Key", out var values)
                ? values.FirstOrDefault()
                : null);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    "{\"addResults\":[{\"success\":true,\"objectId\":1}],\"updateResults\":[],\"deleteResults\":[]}",
                    Encoding.UTF8,
                    "application/json"),
            };
        });

        var operation = new OfflineEditOperation
        {
            LayerKey = "assets",
            TargetCollection = "assets",
            OperationType = OfflineOperationType.Add,
            PayloadJson = """
            {
              "protocol": "FeatureServer",
              "serviceId": "default",
              "layerId": 0,
              "feature": { "attributes": { "asset_id": "A-1" } }
            }
            """,
        };

        // Simulate the same queued operation being uploaded twice (e.g. a lost ack on the first try).
        await uploader.UploadAsync(operation, forceWrite: false);
        await uploader.UploadAsync(operation, forceWrite: false);

        Assert.Equal(2, capturedKeys.Count);
        Assert.All(capturedKeys, key => Assert.False(string.IsNullOrWhiteSpace(key)));
        Assert.Equal(capturedKeys[0], capturedKeys[1]);
        Assert.Contains(operation.OperationId, capturedKeys[0]!, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(true, 25, OfflineOperationType.Add, false, "replay window")]
    [InlineData(false, 0, OfflineOperationType.Add, false, "Durable Geo gRPC receipts")]
    [InlineData(true, 0, OfflineOperationType.Delete, false, "ordinary adds only")]
    [InlineData(true, 0, OfflineOperationType.Update, false, "ordinary adds only")]
    [InlineData(true, 0, OfflineOperationType.Add, true, "ordinary adds only")]
    public async Task GeoGrpcUnsafeReplayStopsWithoutRest(
        bool capable,
        int attemptHoursAgo,
        OfflineOperationType operationType,
        bool force,
        string reason)
    {
        var uploader = CreateUploader((_, _) => throw new InvalidOperationException("Unexpected REST request."), capable);
        var operation = new OfflineEditOperation
        {
            LayerKey = "assets",
            TargetCollection = "assets",
            OperationType = operationType,
            FirstGeoGrpcAttemptAtUtc = DateTimeOffset.UtcNow.AddHours(-attemptHoursAgo),
            PayloadJson = """{"protocol":"geogrpc","serviceId":"assets","layerId":0,"feature":{"attributes":{"name":"a"}}}""",
        };

        var result = await uploader.UploadAsync(operation, force);

        Assert.Equal(UploadOutcome.FatalFailure, result.Outcome);
        Assert.Contains(reason, result.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(18, true, UploadOutcome.Success)]
    [InlineData(17, true, UploadOutcome.FatalFailure)]
    [InlineData(18, false, UploadOutcome.FatalFailure)]
    public void GeoGrpcReceiptRequiresEachAddToBeAcknowledged(
        long secondObjectId,
        bool secondSucceeded,
        UploadOutcome outcome)
    {
        var receipt = new Honua.Sdk.Grpc.Models.ApplyEditsResponse
        {
            AddResults =
            [
                new() { ObjectId = 17, Success = true },
                new() { ObjectId = secondObjectId, Success = secondSucceeded },
            ],
        };

        var result = HonuaApiOfflineOperationUploader.ReadGeoGrpcAddReceipt(receipt, 2);

        Assert.Equal(outcome, result.Outcome);
        if (outcome == UploadOutcome.Success)
        {
            Assert.Equal(["17", "18"], result.ServerFeatureIds);
        }
        else
        {
            Assert.Contains("Review the server", result.Message, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task GeoGrpcOldCaptureUsesNativeKeyAndSamePayloadOnRetry()
    {
        List<Honua.Sdk.Grpc.Models.ApplyEditsRequest> requests = [];
        var uploader = CreateUploader(
            (_, _) => throw new InvalidOperationException("Unexpected REST request."),
            durableGrpcReceipts: true,
            (request, _) =>
            {
                requests.Add(request);
                if (requests.Count == 1)
                {
                    throw new Honua.Sdk.Grpc.HonuaGrpcException(Grpc.Core.StatusCode.Unavailable, "Receipt not received.");
                }

                return Task.FromResult(new Honua.Sdk.Grpc.Models.ApplyEditsResponse
                {
                    AddResults = [new() { ObjectId = 17, Success = true }],
                });
            });
        var operation = new OfflineEditOperation
        {
            LayerKey = "assets",
            TargetCollection = "assets",
            OperationType = OfflineOperationType.Add,
            CreatedAtUtc = DateTimeOffset.UtcNow.AddDays(-7),
            FirstGeoGrpcAttemptAtUtc = DateTimeOffset.UtcNow,
            PayloadJson = """{"protocol":"geogrpc","serviceId":"assets","layerId":0,"feature":{"attributes":{"name":"a","quantity":3},"geometry":{"x":1,"y":2}}}""",
        };

        Assert.Equal(UploadOutcome.RetryableFailure, (await uploader.UploadAsync(operation, forceWrite: false)).Outcome);
        Assert.Equal(UploadOutcome.Success, (await uploader.UploadAsync(operation, forceWrite: false)).Outcome);

        Assert.Equal(2, requests.Count);
        Assert.All(requests, request =>
        {
            Assert.Contains(operation.OperationId, request.IdempotencyKey, StringComparison.Ordinal);
            Assert.Equal("assets", request.ServiceId);
            Assert.True(request.RollbackOnFailure);
            var feature = Assert.Single(Assert.IsAssignableFrom<IEnumerable<Honua.Sdk.Grpc.Models.Feature>>(request.Adds));
            Assert.Equal(3L, feature.Attributes["quantity"]);
            Assert.NotNull(feature.Geometry);
        });
        Assert.Equal(requests[0].IdempotencyKey, requests[1].IdempotencyKey);
    }

    private static HonuaApiOfflineOperationUploader CreateUploader(
        Func<HttpRequestMessage, CancellationToken, HttpResponseMessage> responder,
        bool durableGrpcReceipts = false,
        Func<Honua.Sdk.Grpc.Models.ApplyEditsRequest, CancellationToken, Task<Honua.Sdk.Grpc.Models.ApplyEditsResponse>>? applyGeoGrpcEdits = null)
    {
        var client = new HonuaMobileClient(
            new HttpClient(new StubHttpMessageHandler((request, ct) => Task.FromResult(responder(request, ct))))
            {
                BaseAddress = new Uri("https://api.honua.test"),
            },
            new HonuaMobileClientOptions
            {
                BaseUri = new Uri("https://api.honua.test"),
                PreferGrpcForFeatureEdits = false,
                SupportsDurableGrpcEditReceipts = durableGrpcReceipts,
            });

        return applyGeoGrpcEdits is null
            ? new HonuaApiOfflineOperationUploader(client)
            : new HonuaApiOfflineOperationUploader(client, applyGeoGrpcEdits);
    }

    private sealed class StubHttpMessageHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> _handler;

        public StubHttpMessageHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler)
        {
            _handler = handler;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => _handler(request, cancellationToken);
    }
}
