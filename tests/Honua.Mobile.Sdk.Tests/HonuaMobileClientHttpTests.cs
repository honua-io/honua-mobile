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
    public async Task QueryFeaturesAsync_Success_ReturnsEsriJson()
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
        using var result = await client.QueryFeaturesAsync(new QueryFeaturesRequest
        {
            ServiceId = "assets",
            LayerId = 0,
        });

        var features = result.RootElement.GetProperty("features");
        Assert.Equal(JsonValueKind.Array, features.ValueKind);
        Assert.Equal(1, features.GetArrayLength());
        Assert.Equal("Pump Station", features[0].GetProperty("attributes").GetProperty("name").GetString());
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
        using var result = await client.ApplyEditsAsync(new ApplyEditsRequest
        {
            ServiceId = "default",
            LayerId = 0,
            AddsJson = """[{"attributes":{"name":"Test"}}]""",
        });

        var addResults = result.RootElement.GetProperty("addResults");
        Assert.Equal(1, addResults.GetArrayLength());
        Assert.True(addResults[0].GetProperty("success").GetBoolean());
        Assert.Equal(42, addResults[0].GetProperty("objectId").GetInt32());
    }

    [Fact]
    public async Task ApplyEditsAsync_WithIdempotencyKey_SendsHeader()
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

        var client = CreateClient(handler);
        using var result = await client.ApplyEditsAsync(
            new ApplyEditsRequest
            {
                ServiceId = "default",
                LayerId = 0,
                AddsJson = """[{"attributes":{"name":"Test"}}]""",
            },
            idempotencyKey: "field-change-42");

        Assert.Equal("field-change-42", capturedKey);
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
        using var result = await client.ApplyEditsAsync(new ApplyEditsRequest
        {
            ServiceId = "default",
            LayerId = 0,
            AddsJson = """[{"attributes":{"name":"Test"}}]""",
        });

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

        using var queryResult = await client.QueryFeaturesAsync(new QueryFeaturesRequest
        {
            ServiceId = "Utilities/Assets",
            LayerId = 2,
        });

        using var editResult = await client.ApplyEditsAsync(new ApplyEditsRequest
        {
            ServiceId = "Utilities/Assets",
            LayerId = 2,
            AddsJson = """[{"attributes":{"name":"Test"}}]""",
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

        Assert.Contains("/rest/services/Utilities/Assets/FeatureServer/2/query", capturedPaths);
        Assert.Equal(
            2,
            capturedPaths.Count(path => path == "/rest/services/Utilities/Assets/FeatureServer/2/applyEdits"));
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
        using var result = await client.ApplyEditsAsync(new ApplyEditsRequest
        {
            ServiceId = "default",
            LayerId = 0,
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
            Deletes = [7],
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
        Assert.True(result.RootElement.GetProperty("addResults")[0].GetProperty("success").GetBoolean());
    }

    [Fact]
    public async Task ApplyEditsAsync_WithNonDefaultResponseFormat_ForwardsFormat()
    {
        string? capturedBody = null;
        var handler = new StubHttpMessageHandler(async (request, ct) =>
        {
            capturedBody = request.Content is null
                ? null
                : await request.Content.ReadAsStringAsync(ct).ConfigureAwait(false);

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"addResults":[{"objectId":42,"success":true}]}""", Encoding.UTF8, "application/json"),
            };
        });

        var client = CreateClient(handler);
        using var result = await client.ApplyEditsAsync(new ApplyEditsRequest
        {
            ServiceId = "default",
            LayerId = 0,
            AddsJson = """[{"attributes":{"name":"Test"}}]""",
            ResponseFormat = "pjson",
        });

        Assert.NotNull(capturedBody);
        var form = ParseForm(capturedBody);
        Assert.Equal("pjson", form["f"]);
        Assert.Equal(42, result.RootElement.GetProperty("addResults")[0].GetProperty("objectId").GetInt32());
    }

    [Fact]
    public async Task QueryFeaturesAsync_WithSdkQueryFlags_SerializesFeatureServerParams()
    {
        Uri? capturedUri = null;
        var handler = new StubHttpMessageHandler((request, _) =>
        {
            capturedUri = request.RequestUri;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"count":3}""", Encoding.UTF8, "application/json"),
            });
        });

        var client = CreateClient(handler);
        using var result = await client.QueryFeaturesAsync(new QueryFeaturesRequest
        {
            ServiceId = "assets",
            LayerId = 0,
            ReturnCountOnly = true,
            ReturnIdsOnly = true,
            ReturnExtentOnly = true,
            ReturnDistinct = true,
        });

        Assert.NotNull(capturedUri);
        var pathAndQuery = capturedUri.PathAndQuery;
        Assert.Contains("returnCountOnly=true", pathAndQuery);
        Assert.Contains("returnIdsOnly=true", pathAndQuery);
        Assert.Contains("returnExtentOnly=true", pathAndQuery);
        Assert.Contains("returnDistinctValues=true", pathAndQuery);
        Assert.Equal(3, result.RootElement.GetProperty("count").GetInt32());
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

        await Assert.ThrowsAsync<NotSupportedException>(() => client.QueryFeaturesAsync(new QueryFeaturesRequest
        {
            ServiceId = "assets",
            LayerId = 0,
            ReturnExtentOnly = true,
        }));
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
    public async Task QueryFeaturesAsync_ExtentOnly_UsesRestWithExplicitFallback()
    {
        Uri? capturedUri = null;
        var handler = new StubHttpMessageHandler((request, _) =>
        {
            capturedUri = request.RequestUri;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    """{"extent":{"xmin":-1,"ymin":-2,"xmax":3,"ymax":4,"spatialReference":{"wkid":4326}}}""",
                    Encoding.UTF8,
                    "application/json"),
            });
        });

        var client = CreateClient(handler, new HonuaMobileClientOptions
        {
            BaseUri = new Uri("https://api.honua.test"),
            PreferGrpcForFeatureQueries = true,
            AllowRestFallbackOnGrpcFailure = true,
        });

        using var result = await client.QueryFeaturesAsync(new QueryFeaturesRequest
        {
            ServiceId = "assets",
            LayerId = 0,
            ReturnExtentOnly = true,
        });

        Assert.NotNull(capturedUri);
        Assert.Contains("/FeatureServer/0/query", capturedUri.PathAndQuery);
        Assert.Contains("returnExtentOnly=true", capturedUri.PathAndQuery);
        Assert.True(result.RootElement.TryGetProperty("extent", out _));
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
    public async Task PatchOgcItemAsync_UsesSdkPatchAndMergePatchContentType()
    {
        string? capturedBody = null;
        string? capturedMediaType = null;
        Uri? capturedUri = null;
        var handler = new StubHttpMessageHandler(async (request, ct) =>
        {
            capturedUri = request.RequestUri;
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
        using var result = await client.PatchOgcItemAsync(new OgcPatchItemRequest
        {
            CollectionId = "buildings",
            FeatureId = "building-1",
            Patch = JsonSerializer.SerializeToElement(new
            {
                properties = new { name = "HQ" },
            }),
        });

        Assert.NotNull(capturedUri);
        Assert.Contains("/ogc/features/collections/buildings/items/building-1", capturedUri.PathAndQuery);
        Assert.Equal("application/merge-patch+json", capturedMediaType);
        Assert.NotNull(capturedBody);
        Assert.Contains("\"name\":\"HQ\"", capturedBody);
        Assert.Equal("building-1", result.RootElement.GetProperty("id").GetString());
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
        var ex = await Assert.ThrowsAsync<HonuaMobileApiException>(() => client.QueryFeaturesAsync(new QueryFeaturesRequest
        {
            ServiceId = "assets",
            LayerId = 0,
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
    public async Task QueryFeaturesAsync_WithApiKey_SendsApiKeyHeader()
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

        using var result = await client.QueryFeaturesAsync(new QueryFeaturesRequest
        {
            ServiceId = "assets",
            LayerId = 0,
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

        using var result = await client.ApplyEditsAsync(new ApplyEditsRequest
        {
            ServiceId = "default",
            LayerId = 0,
            AddsJson = """[{"attributes":{"name":"Test"}}]""",
        });

        Assert.NotNull(capturedAuthHeader);
        Assert.Equal("Bearer jwt-token-123", capturedAuthHeader);
    }

    [Fact]
    public async Task QueryFeaturesAsync_WithAccessTokenProvider_SendsBearerToken()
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

        using var result = await client.QueryFeaturesAsync(new QueryFeaturesRequest
        {
            ServiceId = "assets",
            LayerId = 0,
        });

        Assert.Equal("Bearer dynamic-token-456", capturedAuthHeader);
    }

    [Fact]
    public async Task QueryFeaturesAsync_WithApiKeyAndBearerToken_SendsBothHeaders()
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

        using var result = await client.QueryFeaturesAsync(new QueryFeaturesRequest
        {
            ServiceId = "assets",
            LayerId = 0,
        });

        Assert.Equal("api-key-789", capturedApiKey);
        Assert.Equal("Bearer bearer-token-xyz", capturedAuthHeader);
    }

    private static HonuaMobileClient CreateClient(HttpMessageHandler handler, HonuaMobileClientOptions? options = null)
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
            },
            options);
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

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => _handler(request, cancellationToken);
    }
}
