using System.Net;
using System.Text;
using System.Text.Json;
using Honua.Mobile.Sdk;
using Honua.Sdk.Abstractions.Features;
using Honua.Sdk.GeoServices.FeatureServer.Models;
using Honua.Sdk.OgcFeatures.Models;

namespace Honua.Mobile.Sdk.Tests;

public sealed class HonuaMobileClientHttpTests
{
    [Fact]
    public void HonuaMobileSdk_ReferencesSdkTransportPackages()
    {
        var references = typeof(HonuaMobileClient).Assembly.GetReferencedAssemblies()
            .Select(reference => reference.Name)
            .ToArray();

        Assert.Contains("Honua.Sdk.GeoServices", references);
        Assert.Contains("Honua.Sdk.Grpc", references);
        Assert.Contains("Honua.Sdk.OgcFeatures", references);
    }

    [Fact]
    public async Task QueryAsync_Success_ReturnsTypedFeatures()
    {
        var responseJson = """
        {
            "objectIdFieldName": "objectid",
            "features": [
                { "attributes": { "objectid": 1, "name": "Pump Station" }, "geometry": { "x": -157.8, "y": 21.3 } }
            ]
        }
        """;

        var handler = new StubHttpMessageHandler((request, _) =>
        {
            Assert.Contains("/rest/services/assets/FeatureServer/0/query", request.RequestUri!.PathAndQuery);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(responseJson, Encoding.UTF8, "application/json"),
            });
        });

        var client = CreateClient(handler);
        var result = await client.QueryAsync(new FeatureQueryRequest
        {
            Source = new FeatureSource { ServiceId = "assets", LayerId = 0 },
        });

        var feature = Assert.Single(result.Features);
        Assert.Equal("Pump Station", feature.Attributes["name"].GetString());
    }

    [Fact]
    public async Task ApplyEditsAsync_Success_ReturnsEditResults()
    {
        var responseJson = """
        {
            "addResults": [{ "objectId": 42, "success": true }],
            "updateResults": [],
            "deleteResults": []
        }
        """;

        var handler = new StubHttpMessageHandler((request, _) =>
        {
            Assert.Contains("/rest/services/default/FeatureServer/0/applyEdits", request.RequestUri!.PathAndQuery);
            Assert.Equal(HttpMethod.Post, request.Method);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(responseJson, Encoding.UTF8, "application/json"),
            });
        });

        var client = CreateClient(handler);
        var result = await client.ApplyEditsAsync(new FeatureEditRequest
        {
            Source = new FeatureSource { ServiceId = "default", LayerId = 0 },
            Adds =
            [
                new FeatureEditFeature
                {
                    Attributes = new Dictionary<string, JsonElement>
                    {
                        ["name"] = JsonSerializer.SerializeToElement("Test"),
                    },
                },
            ],
        });

        var addResult = Assert.Single(result.AddResults);
        Assert.True(addResult.Succeeded);
        Assert.Equal(42, addResult.ObjectId);
    }

    [Fact]
    public async Task ApplyEditsAsync_WithoutIdempotencyKey_OmitsHeader()
    {
        var hadHeader = true;
        var handler = new StubHttpMessageHandler((request, _) =>
        {
            hadHeader = request.Headers.Contains("Idempotency-Key");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    """{"addResults":[{"objectId":42,"success":true}],"updateResults":[],"deleteResults":[]}""",
                    Encoding.UTF8,
                    "application/json"),
            });
        });

        var client = CreateClient(handler);
        var result = await client.ApplyEditsAsync(new FeatureEditRequest
        {
            Source = new FeatureSource { ServiceId = "default", LayerId = 0 },
            Adds =
            [
                new FeatureEditFeature
                {
                    Attributes = new Dictionary<string, JsonElement>
                    {
                        ["name"] = JsonSerializer.SerializeToElement("Test"),
                    },
                },
            ],
        });

        Assert.True(result.Succeeded);
        Assert.False(hadHeader);
    }

    [Fact]
    public async Task ApplyEditsAsync_SdkRequestWithIdempotencyKey_SendsHeaderOverRest()
    {
        string? capturedKey = null;
        var handler = new StubHttpMessageHandler((request, _) =>
        {
            capturedKey = request.Headers.TryGetValues("Idempotency-Key", out var values)
                ? values.FirstOrDefault()
                : null;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    """{"addResults":[{"objectId":42,"success":true}],"updateResults":[],"deleteResults":[]}""",
                    Encoding.UTF8,
                    "application/json"),
            });
        });

        var client = CreateClient(handler, new HonuaMobileClientOptions
        {
            BaseUri = new Uri("https://api.honua.test"),
            PreferGrpcForFeatureEdits = false,
        });

        var result = await client.ApplyEditsAsync(
            new FeatureEditRequest
            {
                Source = new FeatureSource { ServiceId = "default", LayerId = 0 },
                Adds =
                [
                    new FeatureEditFeature
                    {
                        Attributes = new Dictionary<string, JsonElement>
                        {
                            ["name"] = JsonSerializer.SerializeToElement("Test"),
                        },
                    },
                ],
            },
            idempotencyKey: "offline-op:abc123");

        Assert.True(result.Succeeded);
        Assert.Equal("offline-op:abc123", capturedKey);
    }

    [Fact]
    public async Task FeatureServerRestAsync_WithFolderedServiceId_PreservesFolderPath()
    {
        var capturedPaths = new List<string>();
        var handler = new StubHttpMessageHandler((request, _) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            capturedPaths.Add(path);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    path.EndsWith("/query", StringComparison.Ordinal)
                        ? """{"features":[]}"""
                        : """{"addResults":[{"objectId":42,"success":true}],"updateResults":[],"deleteResults":[]}""",
                    Encoding.UTF8,
                    "application/json"),
            });
        });

        var client = CreateClient(handler);

        var queryResult = await client.QueryAsync(new FeatureQueryRequest
        {
            Source = new FeatureSource { ServiceId = "Utilities/Assets", LayerId = 2 },
        });

        var sdkEditResult = await client.ApplyEditsAsync(new FeatureEditRequest
        {
            Source = new FeatureSource { ServiceId = "Utilities/Assets", LayerId = 2 },
            Adds =
            [
                new FeatureEditFeature
                {
                    Attributes = new Dictionary<string, JsonElement>
                    {
                        ["name"] = JsonSerializer.SerializeToElement("Test"),
                    },
                },
            ],
        });

        Assert.Empty(queryResult.Features);
        Assert.Contains("/rest/services/Utilities/Assets/FeatureServer/2/query", capturedPaths);
        Assert.Contains("/rest/services/Utilities/Assets/FeatureServer/2/applyEdits", capturedPaths);
        Assert.True(sdkEditResult.Succeeded);
    }

    [Fact]
    public async Task ApplyEditsAsync_WithSdkFeatureServerModels_SerializesEditForm()
    {
        string? capturedBody = null;
        var handler = new StubHttpMessageHandler(async (request, ct) =>
        {
            capturedBody = request.Content is null
                ? null
                : await request.Content.ReadAsStringAsync(ct).ConfigureAwait(false);

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    """
                    {
                        "addResults": [{ "objectId": 42, "success": true }],
                        "updateResults": [],
                        "deleteResults": [{ "objectId": 7, "success": true }]
                    }
                    """,
                    Encoding.UTF8,
                    "application/json"),
            };
        });

        var client = CreateClient(handler);
        var result = await client.ApplyEditsAsync(new FeatureEditRequest
        {
            Source = new FeatureSource { ServiceId = "default", LayerId = 0 },
            Adds =
            [
                new FeatureEditFeature
                {
                    Attributes = new Dictionary<string, JsonElement>
                    {
                        ["name"] = JsonSerializer.SerializeToElement("Test"),
                    },
                    Geometry = JsonSerializer.SerializeToElement(new { x = -157.8, y = 21.3 }),
                },
            ],
            DeleteObjectIds = [7],
            RollbackOnFailure = true,
            ForceWrite = true,
        });

        Assert.NotNull(capturedBody);
        var form = ParseForm(capturedBody);
        Assert.True(bool.Parse(form["rollbackOnFailure"]));
        Assert.True(bool.Parse(form["forceWrite"]));
        Assert.Equal("7", form["deletes"]);
        Assert.Contains("\"name\":\"Test\"", form["adds"]);
        Assert.Contains("\"geometry\"", form["adds"]);
        Assert.True(Assert.Single(result.AddResults).Succeeded);
    }

    [Fact]
    public async Task FeatureOperations_RequiringCompatibility_DoNotDispatchByDefault()
    {
        var requestPaths = new List<string>();
        var handler = new StubHttpMessageHandler((request, _) =>
        {
            requestPaths.Add(request.RequestUri!.AbsolutePath);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        });
        var client = CreateClient(handler, new HonuaMobileClientOptions
        {
            BaseUri = new Uri("https://api.honua.test"),
        });

        var withoutNativeEndpoint = CreateClient(handler, new HonuaMobileClientOptions
        {
            BaseUri = new Uri("https://api.honua.test"),
            GrpcEndpoint = new Uri("file:///unsupported-grpc-endpoint"),
        });
        await Assert.ThrowsAsync<NotSupportedException>(() => withoutNativeEndpoint.ApplyEditsAsync(
            new FeatureEditRequest
            {
                Source = new FeatureSource { ServiceId = "assets", LayerId = 0 },
            },
            "durable-operation-key"));
        var attachments = new Honua.Mobile.Sdk.Features.HonuaMobileSdkFeatureClient(client);
        Assert.False(attachments.AttachmentCapabilities.SupportsDownload);
        await Assert.ThrowsAsync<NotSupportedException>(() => attachments.DownloadAttachmentAsync(
            new FeatureAttachmentDownloadRequest
            {
                Source = new FeatureSource { ServiceId = "assets", LayerId = 0 },
                ObjectId = 42,
                AttachmentId = 7,
            }));
        Assert.Empty(requestPaths);
    }

    [Fact]
    public async Task GetOgcCollectionsAsync_Success_ReturnsCollections()
    {
        var responseJson = """
        {
            "collections": [
                { "id": "buildings", "title": "Buildings" },
                { "id": "roads", "title": "Roads" }
            ]
        }
        """;

        var handler = new StubHttpMessageHandler((request, _) =>
        {
            Assert.Contains("/ogc/features/collections", request.RequestUri!.PathAndQuery);
            Assert.Equal(HttpMethod.Get, request.Method);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(responseJson, Encoding.UTF8, "application/json"),
            });
        });

        var client = CreateClient(handler);
        using var result = await client.GetOgcCollectionsAsync();

        var collections = result.RootElement.GetProperty("collections");
        Assert.Equal(2, collections.GetArrayLength());
        Assert.Equal("buildings", collections[0].GetProperty("id").GetString());
    }

    [Fact]
    public async Task GetOgcCollectionsAsync_PreservesEnvelopeLinksAndStreamsBoundedErrors()
    {
        var responseJson = """
        {
            "collections": [{ "id": "buildings", "title": "Buildings" }],
            "links": [{ "rel": "self", "href": "https://api.honua.test/ogc/features/collections" }]
        }
        """;

        var handler = new StubHttpMessageHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(responseJson, Encoding.UTF8, "application/json"),
        }));

        using var client = CreateClient(handler, maxResponseContentBufferSize: 8);
        using var result = await client.GetOgcCollectionsAsync();

        var links = result.RootElement.GetProperty("links");
        Assert.Equal(1, links.GetArrayLength());
        Assert.Equal("self", links[0].GetProperty("rel").GetString());

        var oversizedBody = new string('e', HonuaMobileClient.MaxErrorBodyChars + 1024);
        var errorHandler = new StubHttpMessageHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadGateway)
        {
            Content = new StringContent(oversizedBody, Encoding.UTF8, "text/plain"),
        }));

        using var errorClient = CreateClient(errorHandler, maxResponseContentBufferSize: 8);
        var ex = await Assert.ThrowsAsync<HonuaMobileApiException>(() => errorClient.GetOgcCollectionsAsync());

        Assert.Equal(HttpStatusCode.BadGateway, ex.StatusCode);
        Assert.NotNull(ex.ResponseBody);
        Assert.EndsWith(" [truncated]", ex.ResponseBody, StringComparison.Ordinal);
        Assert.Equal(HonuaMobileClient.MaxErrorBodyChars + " [truncated]".Length, ex.ResponseBody!.Length);
    }

    [Fact]
    public async Task GetOgcItemsAsync_Success_ReturnsFeatureCollection()
    {
        var responseJson = """
        {
            "type": "FeatureCollection",
            "features": [
                { "type": "Feature", "id": "1", "properties": { "name": "HQ" }, "geometry": { "type": "Point", "coordinates": [-157.8, 21.3] } }
            ]
        }
        """;

        var handler = new StubHttpMessageHandler((request, _) =>
        {
            Assert.Contains("/ogc/features/collections/buildings/items", request.RequestUri!.PathAndQuery);
            Assert.Equal(HttpMethod.Get, request.Method);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(responseJson, Encoding.UTF8, "application/json"),
            });
        });

        var client = CreateClient(handler);
        using var result = await client.GetOgcItemsAsync(new OgcItemsRequest
        {
            CollectionId = "buildings",
            Limit = 10,
        });

        var features = result.RootElement.GetProperty("features");
        Assert.Equal(1, features.GetArrayLength());
        Assert.Equal("HQ", features[0].GetProperty("properties").GetProperty("name").GetString());
    }

    [Fact]
    public async Task CreateOgcItemAsync_WithSdkOgcFeature_SendsGeoJsonContent()
    {
        string? capturedBody = null;
        string? capturedMediaType = null;
        var handler = new StubHttpMessageHandler(async (request, ct) =>
        {
            capturedMediaType = request.Content?.Headers.ContentType?.MediaType;
            capturedBody = request.Content is null
                ? null
                : await request.Content.ReadAsStringAsync(ct).ConfigureAwait(false);

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"type":"Feature","id":"building-1"}""", Encoding.UTF8, "application/json"),
            };
        });

        var client = CreateClient(handler);
        using var result = await client.CreateOgcItemAsync(new OgcCreateItemRequest
        {
            CollectionId = "buildings",
            Feature = JsonSerializer.SerializeToElement(new OgcFeature
            {
                Id = JsonSerializer.SerializeToElement("building-1"),
                Properties = new Dictionary<string, JsonElement>
                {
                    ["name"] = JsonSerializer.SerializeToElement("HQ"),
                },
                Geometry = JsonSerializer.SerializeToElement(new
                {
                    type = "Point",
                    coordinates = new[] { -157.8, 21.3 },
                }),
            }),
        });

        Assert.Equal("application/geo+json", capturedMediaType);
        Assert.NotNull(capturedBody);
        Assert.Contains("\"type\":\"Feature\"", capturedBody);
        Assert.Contains("\"name\":\"HQ\"", capturedBody);
        Assert.Equal("building-1", result.RootElement.GetProperty("id").GetString());
    }

    [Fact]
    public async Task CreateOgcItemAsync_WithIdempotencyKey_SendsIdempotencyHeader()
    {
        string? capturedKey = null;
        string? capturedPath = null;
        var handler = new StubHttpMessageHandler((request, _) =>
        {
            capturedPath = request.RequestUri!.PathAndQuery;
            capturedKey = request.Headers.TryGetValues("Idempotency-Key", out var values)
                ? values.FirstOrDefault()
                : null;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Created)
            {
                Content = new StringContent("""{"type":"Feature","id":"building-2"}""", Encoding.UTF8, "application/json"),
            });
        });

        using var client = CreateClient(handler);
        using var result = await client.CreateOgcItemAsync(
            new OgcCreateItemRequest
            {
                CollectionId = "buildings",
                Feature = JsonSerializer.SerializeToElement(new OgcFeature
                {
                    Properties = new Dictionary<string, JsonElement>
                    {
                        ["name"] = JsonSerializer.SerializeToElement("Annex"),
                    },
                }),
            },
            idempotencyKey: "ogc-op:123");

        Assert.Equal("/ogc/features/collections/buildings/items", capturedPath);
        Assert.Equal("ogc-op:123", capturedKey);
        Assert.Equal("building-2", result.RootElement.GetProperty("id").GetString());
    }

    [Fact]
    public async Task CreateOgcItemAsync_WithNonCanonicalCasing_FallsBackToRawJsonWithoutDroppingFields()
    {
        string? capturedBody = null;
        string? capturedPath = null;
        var handler = new StubHttpMessageHandler(async (request, ct) =>
        {
            capturedPath = request.RequestUri!.PathAndQuery;
            capturedBody = request.Content is null
                ? null
                : await request.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            return new HttpResponseMessage(HttpStatusCode.Created)
            {
                Content = new StringContent("""{"type":"Feature","id":"building-3"}""", Encoding.UTF8, "application/json"),
            };
        });

        using var client = CreateClient(handler);
        using var payload = JsonDocument.Parse("""{"type":"Feature","Properties":{"name":"Tower"},"Geometry":{"type":"Point","coordinates":[0,0]}}""");
        using var result = await client.CreateOgcItemAsync(new OgcCreateItemRequest
        {
            CollectionId = "buildings",
            Feature = payload.RootElement.Clone(),
        });

        Assert.Equal("/ogc/features/collections/buildings/items", capturedPath);
        Assert.NotNull(capturedBody);
        Assert.Contains("\"Properties\"", capturedBody, StringComparison.Ordinal);
        Assert.Contains("\"Geometry\"", capturedBody, StringComparison.Ordinal);
        Assert.Equal("building-3", result.RootElement.GetProperty("id").GetString());
    }

    [Fact]
    public async Task ReplaceOgcItemAsync_DelegatesThroughSdkClientAndPreservesResponse()
    {
        HttpMethod? capturedMethod = null;
        string? capturedPath = null;
        string? capturedMediaType = null;
        var handler = new StubHttpMessageHandler((request, _) =>
        {
            capturedMethod = request.Method;
            capturedPath = request.RequestUri!.PathAndQuery;
            capturedMediaType = request.Content?.Headers.ContentType?.MediaType;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    """{"type":"Feature","id":"building-1","properties":{"replaced":true}}""",
                    Encoding.UTF8,
                    "application/json"),
            });
        });

        using var client = CreateClient(handler);
        using var result = await client.ReplaceOgcItemAsync(new OgcReplaceItemRequest
        {
            CollectionId = "buildings",
            FeatureId = "building-1",
            Feature = JsonSerializer.SerializeToElement(new OgcFeature
            {
                Id = JsonSerializer.SerializeToElement("building-1"),
                Properties = new Dictionary<string, JsonElement>
                {
                    ["name"] = JsonSerializer.SerializeToElement("HQ Replaced"),
                },
            }),
        });

        Assert.Equal(HttpMethod.Put, capturedMethod);
        Assert.Equal("/ogc/features/collections/buildings/items/building-1?f=json", capturedPath);
        Assert.Equal("application/geo+json", capturedMediaType);
        Assert.True(result.RootElement.GetProperty("properties").GetProperty("replaced").GetBoolean());
    }

    [Fact]
    public async Task GetOgcItemsAsync_ForwardsQueryParametersThroughSdkClientAndPreservesEnvelopeMetadata()
    {
        string? capturedPathAndQuery = null;
        var handler = new StubHttpMessageHandler((request, _) =>
        {
            capturedPathAndQuery = request.RequestUri!.PathAndQuery;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    """{"type":"FeatureCollection","features":[],"numberMatched":12,"numberReturned":0,"timeStamp":"2026-12-06T00:00:00Z"}""",
                    Encoding.UTF8,
                    "application/json"),
            });
        });

        using var client = CreateClient(handler);
        using var result = await client.GetOgcItemsAsync(new OgcItemsRequest
        {
            CollectionId = "buildings",
            Limit = 25,
            Offset = 5,
            PropertyNames = ["name", "status"],
            CqlFilter = "status = 'open'",
        });

        Assert.NotNull(capturedPathAndQuery);
        Assert.StartsWith("/ogc/features/collections/buildings/items?", capturedPathAndQuery, StringComparison.Ordinal);
        Assert.Contains("f=json", capturedPathAndQuery, StringComparison.Ordinal);
        Assert.Contains("limit=25", capturedPathAndQuery, StringComparison.Ordinal);
        Assert.Contains("offset=5", capturedPathAndQuery, StringComparison.Ordinal);
        Assert.Contains("properties=name%2Cstatus", capturedPathAndQuery, StringComparison.Ordinal);
        Assert.Contains("filter=status%20%3D%20%27open%27", capturedPathAndQuery, StringComparison.Ordinal);
        Assert.Equal(12, result.RootElement.GetProperty("numberMatched").GetInt32());
        Assert.Equal("2026-12-06T00:00:00Z", result.RootElement.GetProperty("timeStamp").GetString());
    }

    [Fact]
    public async Task ListAttachmentsAsync_ReusesStreamingClientsAcrossPrimaryAndFallbackCalls()
    {
        var seenPaths = new List<string>();
        var handler = new StubHttpMessageHandler((request, _) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            seenPaths.Add(path);
            if (path.EndsWith("/42/attachments", StringComparison.Ordinal))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound)
                {
                    Content = new StringContent("""{"error":{"code":404,"message":"not found"}}""", Encoding.UTF8, "application/json"),
                });
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    """{"attachmentGroups":[{"parentObjectId":42,"attachmentInfos":[{"id":7,"name":"photo.jpg","contentType":"image/jpeg","size":1024}]}]}""",
                    Encoding.UTF8,
                    "application/json"),
            });
        });

        using var client = CreateClient(handler, new HonuaMobileClientOptions
        {
            BaseUri = new Uri("https://api.honua.test/api/"),
            PreferGrpcForFeatureQueries = false,
        });

        var request = new FeatureAttachmentListRequest
        {
            Source = new FeatureSource { ServiceId = "assets", LayerId = 0 },
            ObjectId = 42,
        };

        var first = await client.ListAttachmentsAsync(request);
        var second = await client.ListAttachmentsAsync(request);

        Assert.Equal(7, Assert.Single(first).AttachmentId);
        Assert.Equal(7, Assert.Single(second).AttachmentId);
        Assert.Equal(4, seenPaths.Count);
        Assert.Equal("/rest/services/assets/FeatureServer/0/queryAttachments", seenPaths[1]);
        Assert.Equal("/rest/services/assets/FeatureServer/0/queryAttachments", seenPaths[3]);
    }

    [Fact]
    public async Task PatchOgcItemAsync_SendsMergePatchAndPreservesRawAcknowledgement()
    {
        const string patch = """{"properties":{"name":"HQ","obsolete":null}}""";
        const string responseBody = """{"id":"building-1","receipt":{"revision":7,"warnings":["normalized"]}}""";
        var handler = new StubHttpMessageHandler(async (request, ct) =>
        {
            Assert.Equal(HttpMethod.Patch, request.Method);
            Assert.Equal("/ogc/features/collections/buildings/items/building-1", request.RequestUri!.PathAndQuery);
            Assert.Equal("application/merge-patch+json", request.Content!.Headers.ContentType?.MediaType);
            using var sent = JsonDocument.Parse(await request.Content.ReadAsStringAsync(ct));
            Assert.True(JsonElement.DeepEquals(JsonSerializer.Deserialize<JsonElement>(patch), sent.RootElement));
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(responseBody, Encoding.UTF8, "application/json"),
            };
        });

        using var client = CreateClient(handler, maxResponseContentBufferSize: 8);
        using var result = await client.PatchOgcItemAsync(new OgcPatchItemRequest
        {
            CollectionId = "buildings",
            FeatureId = "building-1",
            Patch = JsonSerializer.Deserialize<JsonElement>(patch),
        });

        Assert.Equal(1, handler.RequestCount);
        Assert.True(JsonElement.DeepEquals(JsonSerializer.Deserialize<JsonElement>(responseBody), result.RootElement));
    }

    [Theory]
    [InlineData(HttpStatusCode.NoContent)]
    [InlineData(HttpStatusCode.OK)]
    public async Task PatchOgcItemAsync_EmptyAcknowledgementReturnsEmptyObject(HttpStatusCode status)
    {
        var handler = new StubHttpMessageHandler((_, _) => Task.FromResult(new HttpResponseMessage(status)));
        var client = CreateClient(handler);

        using var result = await client.PatchOgcItemAsync(new OgcPatchItemRequest
        {
            CollectionId = "buildings",
            FeatureId = "building-1",
            Patch = JsonSerializer.SerializeToElement(new { }),
        });

        Assert.Equal(1, handler.RequestCount);
        Assert.Equal(JsonValueKind.Object, result.RootElement.ValueKind);
        Assert.Empty(result.RootElement.EnumerateObject());
    }

    [Fact]
    public async Task PatchOgcItemAsync_PreservesConflictStatusAndBody()
    {
        const string responseBody = """{"code":"stale_revision","latestRevision":9}""";
        var handler = new StubHttpMessageHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.Conflict)
        {
            Content = new StringContent(responseBody, Encoding.UTF8, "application/json"),
        }));
        using var client = CreateClient(handler, maxResponseContentBufferSize: 8);

        var error = await Assert.ThrowsAsync<HonuaMobileApiException>(() => client.PatchOgcItemAsync(new OgcPatchItemRequest
        {
            CollectionId = "buildings",
            FeatureId = "building-1",
            Patch = JsonSerializer.SerializeToElement(new { }),
        }));

        Assert.Equal(1, handler.RequestCount);
        Assert.Equal(HttpStatusCode.Conflict, error.StatusCode);
        Assert.Equal(responseBody, error.ResponseBody);
    }

    [Fact]
    public async Task DeleteOgcItemAsync_PreservesServerResponsePayload()
    {
        var handler = new StubHttpMessageHandler((request, _) =>
        {
            Assert.Equal(HttpMethod.Delete, request.Method);
            Assert.Contains("/ogc/features/collections/buildings/items/building-1", request.RequestUri!.PathAndQuery);

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"id":"building-1","deleted":true}""", Encoding.UTF8, "application/json"),
            });
        });

        var client = CreateClient(handler);
        using var result = await client.DeleteOgcItemAsync(new OgcDeleteItemRequest
        {
            CollectionId = "buildings",
            FeatureId = "building-1",
        });

        Assert.Equal("building-1", result.RootElement.GetProperty("id").GetString());
        Assert.True(result.RootElement.GetProperty("deleted").GetBoolean());
    }

    [Fact]
    public async Task SendJsonAsync_NonSuccessStatusCode_ThrowsHonuaMobileApiException()
    {
        var handler = new StubHttpMessageHandler((_, _) =>
        {
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError)
            {
                Content = new StringContent("{\"error\":\"something broke\"}", Encoding.UTF8, "application/json"),
            });
        });

        var client = CreateClient(handler);
        var ex = await Assert.ThrowsAsync<HonuaMobileApiException>(() => client.QueryAsync(new FeatureQueryRequest
        {
            Source = new FeatureSource { ServiceId = "assets", LayerId = 0 },
        }));

        Assert.Equal(HttpStatusCode.InternalServerError, ex.StatusCode);
        Assert.Contains("500", ex.Message);
    }

    [Fact]
    public async Task SendJsonAsync_404_ThrowsHonuaMobileApiException()
    {
        var handler = new StubHttpMessageHandler((_, _) =>
        {
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound)
            {
                Content = new StringContent("{}", Encoding.UTF8, "application/json"),
            });
        });

        var client = CreateClient(handler);
        var ex = await Assert.ThrowsAsync<HonuaMobileApiException>(() => client.GetOgcCollectionsAsync());

        Assert.Equal(HttpStatusCode.NotFound, ex.StatusCode);
    }

    [Fact]
    public async Task SendJsonAsync_OversizedErrorBody_TruncatesAtMaxErrorBodyChars()
    {
        var oversizedBody = new string('x', HonuaMobileClient.MaxErrorBodyChars + 20_000);
        var handler = new StubHttpMessageHandler((_, _) =>
        {
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadGateway)
            {
                Content = new StringContent(oversizedBody, Encoding.UTF8, "text/plain"),
            });
        });

        using var client = CreateClient(handler);
        var ex = await Assert.ThrowsAsync<HonuaMobileApiException>(() => client.GetOgcCollectionsAsync());

        Assert.Equal(HttpStatusCode.BadGateway, ex.StatusCode);
        Assert.NotNull(ex.ResponseBody);
        Assert.EndsWith(" [truncated]", ex.ResponseBody, StringComparison.Ordinal);
        Assert.Equal(HonuaMobileClient.MaxErrorBodyChars + " [truncated]".Length, ex.ResponseBody!.Length);
    }

    [Fact]
    public async Task PatchOgcItemAsync_ReusesSharedClientAcrossSequentialCalls()
    {
        var calls = 0;
        var handler = new StubHttpMessageHandler((_, _) =>
        {
            var rev = Interlocked.Increment(ref calls);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent($$"""{"id":"building-1","revision":{{rev}}}""", Encoding.UTF8, "application/json"),
            });
        });

        using var client = CreateClient(handler, maxResponseContentBufferSize: 8);
        using var first = await client.PatchOgcItemAsync(new OgcPatchItemRequest
        {
            CollectionId = "buildings",
            FeatureId = "building-1",
            Patch = JsonSerializer.SerializeToElement(new { name = "First" }),
        });
        using var second = await client.PatchOgcItemAsync(new OgcPatchItemRequest
        {
            CollectionId = "buildings",
            FeatureId = "building-1",
            Patch = JsonSerializer.SerializeToElement(new { name = "Second" }),
        });

        Assert.Equal(2, handler.RequestCount);
        Assert.Equal(1, first.RootElement.GetProperty("revision").GetInt32());
        Assert.Equal(2, second.RootElement.GetProperty("revision").GetInt32());
    }

    [Fact]
    public async Task QueryAsync_WithApiKey_SendsApiKeyHeader()
    {
        string? capturedApiKey = null;
        var handler = new StubHttpMessageHandler((request, _) =>
        {
            if (request.Headers.TryGetValues("X-API-Key", out var values))
            {
                capturedApiKey = values.First();
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"features\":[]}", Encoding.UTF8, "application/json"),
            });
        });

        var client = CreateClient(handler, new HonuaMobileClientOptions
        {
            BaseUri = new Uri("https://api.honua.test"),
            ApiKey = "my-secret-key",
            PreferGrpcForFeatureQueries = false,
        });

        _ = await client.QueryAsync(new FeatureQueryRequest
        {
            Source = new FeatureSource { ServiceId = "assets", LayerId = 0 },
        });

        Assert.Equal("my-secret-key", capturedApiKey);
    }

    [Fact]
    public async Task ApplyEditsAsync_WithBearerToken_SendsAuthorizationHeader()
    {
        string? capturedAuthHeader = null;
        var handler = new StubHttpMessageHandler((request, _) =>
        {
            capturedAuthHeader = request.Headers.Authorization?.ToString();
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"addResults\":[]}", Encoding.UTF8, "application/json"),
            });
        });

        var client = CreateClient(handler, new HonuaMobileClientOptions
        {
            BaseUri = new Uri("https://api.honua.test"),
            BearerToken = "jwt-token-123",
            PreferGrpcForFeatureQueries = false,
            PreferGrpcForFeatureEdits = false,
        });

        _ = await client.ApplyEditsAsync(new FeatureEditRequest
        {
            Source = new FeatureSource { ServiceId = "default", LayerId = 0 },
            Adds =
            [
                new FeatureEditFeature
                {
                    Attributes = new Dictionary<string, JsonElement>
                    {
                        ["name"] = JsonSerializer.SerializeToElement("Test"),
                    },
                },
            ],
        });

        Assert.NotNull(capturedAuthHeader);
        Assert.Equal("Bearer jwt-token-123", capturedAuthHeader);
    }

    [Fact]
    public async Task QueryAsync_WithAccessTokenProvider_SendsBearerToken()
    {
        string? capturedAuthHeader = null;
        var handler = new StubHttpMessageHandler((request, _) =>
        {
            capturedAuthHeader = request.Headers.Authorization?.ToString();
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"features\":[]}", Encoding.UTF8, "application/json"),
            });
        });

        var client = CreateClient(handler, new HonuaMobileClientOptions
        {
            BaseUri = new Uri("https://api.honua.test"),
            AccessTokenProvider = _ => ValueTask.FromResult<string?>("dynamic-token-456"),
            PreferGrpcForFeatureQueries = false,
        });

        _ = await client.QueryAsync(new FeatureQueryRequest
        {
            Source = new FeatureSource { ServiceId = "assets", LayerId = 0 },
        });

        Assert.Equal("Bearer dynamic-token-456", capturedAuthHeader);
    }

    [Fact]
    public async Task QueryAsync_WithApiKeyAndBearerToken_PrefersBearerAndNeverSendsBothHeaders()
    {
        string? capturedApiKey = null;
        string? capturedAuthHeader = null;
        var handler = new StubHttpMessageHandler((request, _) =>
        {
            if (request.Headers.TryGetValues("X-API-Key", out var values))
            {
                capturedApiKey = values.First();
            }
            capturedAuthHeader = request.Headers.Authorization?.ToString();
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"features\":[]}", Encoding.UTF8, "application/json"),
            });
        });

        var client = CreateClient(handler, new HonuaMobileClientOptions
        {
            BaseUri = new Uri("https://api.honua.test"),
            ApiKey = "api-key-789",
            BearerToken = "bearer-token-xyz",
            PreferGrpcForFeatureQueries = false,
        });

        _ = await client.QueryAsync(new FeatureQueryRequest
        {
            Source = new FeatureSource { ServiceId = "assets", LayerId = 0 },
        });

        Assert.Null(capturedApiKey);
        Assert.Equal("Bearer bearer-token-xyz", capturedAuthHeader);
    }

    [Fact]
    public async Task QueryAsync_WhenFeatureServerFails_PreservesInnerException()
    {
        var handler = new StubHttpMessageHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError)
            {
                Content = new StringContent("""{"error":{"code":500,"message":"boom"}}""", Encoding.UTF8, "application/json"),
            }));

        using var client = CreateClient(handler, new HonuaMobileClientOptions
        {
            BaseUri = new Uri("https://api.honua.test"),
            PreferGrpcForFeatureQueries = false,
        });

        var ex = await Assert.ThrowsAsync<HonuaMobileApiException>(() => client.QueryAsync(new FeatureQueryRequest
        {
            Source = new FeatureSource { ServiceId = "assets", LayerId = 0 },
        }));

        Assert.Equal(HttpStatusCode.InternalServerError, ex.StatusCode);
        Assert.NotNull(ex.InnerException);
    }

    [Fact]
    public async Task SendJsonAsync_AfterDispose_ThrowsObjectDisposedForClientNotCts()
    {
        var handler = new StubHttpMessageHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{}", Encoding.UTF8, "application/json"),
            }));

        var client = CreateClient(handler, new HonuaMobileClientOptions
        {
            BaseUri = new Uri("https://api.honua.test"),
            PreferGrpcForFeatureQueries = false,
        });
        client.Dispose();

        var ex = await Assert.ThrowsAsync<ObjectDisposedException>(
            () => client.SendJsonAsync(HttpMethod.Get, "/collections", null, null, CancellationToken.None));

        Assert.Contains(nameof(HonuaMobileClient), ex.ObjectName, StringComparison.Ordinal);
    }

    private static HonuaMobileClient CreateClient(
        HttpMessageHandler handler, HonuaMobileClientOptions? options = null, long maxResponseContentBufferSize = int.MaxValue)
    {
        options ??= new HonuaMobileClientOptions
        {
            BaseUri = new Uri("https://api.honua.test"),
            PreferGrpcForFeatureQueries = false,
            PreferGrpcForFeatureEdits = false,
        };

        return new HonuaMobileClient(
            new HttpClient(handler)
            {
                BaseAddress = options.BaseUri,
                MaxResponseContentBufferSize = maxResponseContentBufferSize,
            },
            options,
            authTokenProvider: null);
    }

    private static IReadOnlyDictionary<string, string> ParseForm(string body)
        => body
            .Split('&', StringSplitOptions.RemoveEmptyEntries)
            .Select(part => part.Split('=', 2))
            .ToDictionary(
                pair => Uri.UnescapeDataString(pair[0]),
                pair => pair.Length == 2 ? Uri.UnescapeDataString(pair[1]).Replace("+", " ", StringComparison.Ordinal) : string.Empty);

    private sealed class StubHttpMessageHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> _handler;

        public StubHttpMessageHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler)
        {
            _handler = handler;
        }

        public int RequestCount { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            RequestCount++;
            return _handler(request, cancellationToken);
        }
    }
}
