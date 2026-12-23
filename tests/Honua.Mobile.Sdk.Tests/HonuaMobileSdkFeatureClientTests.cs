using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Honua.Mobile.Sdk.Features;
using Honua.Sdk.Abstractions;
using Honua.Sdk.Abstractions.Features;
using Honua.Sdk.GeoServices.FeatureServer.Exceptions;

namespace Honua.Mobile.Sdk.Tests;

public sealed class HonuaMobileSdkFeatureClientTests
{
    [Fact]
    public async Task ApplyEditsAsync_FeatureServerRejectsMixedPatchBeforeSendingOtherEdits()
    {
        var adapter = CreateAdapter(new StubHttpMessageHandler((_, _) => throw new InvalidOperationException("Unexpected request")));
        Assert.True(adapter.EditCapabilities.SupportsPatches);
        await Assert.ThrowsAsync<NotSupportedException>(() => adapter.ApplyEditsAsync(new FeatureEditRequest
        {
            Source = new FeatureSource { ServiceId = "assets", LayerId = 0 },
            DeleteObjectIds = [7],
            Patches = [new FeatureEditPatch { Id = "42", Patch = JsonSerializer.SerializeToElement(new { }) }],
        }));
    }

    [Fact]
    public async Task QueryAsync_FeatureServerRequest_UsesSdkFeatureContract()
    {
        Uri? capturedUri = null;
        var handler = new StubHttpMessageHandler((request, _) =>
        {
            capturedUri = request.RequestUri;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    """
                    {
                      "objectIdFieldName": "objectid",
                      "count": 1,
                      "features": [
                        {
                          "attributes": { "objectid": 1, "name": "Pump Station" },
                          "geometry": { "x": -157.8, "y": 21.3 }
                        }
                      ]
                    }
                    """,
                    Encoding.UTF8,
                    "application/json"),
            });
        });

        var adapter = CreateAdapter(handler);

        var result = await adapter.QueryAsync(new FeatureQueryRequest
        {
            Source = new FeatureSource { ServiceId = "assets", LayerId = 0 },
            Filter = "status = 'open'",
            Ids = [1, 2],
            Fields = ["objectid", "name"],
            IncludeGeometry = false,
            Offset = 10,
            Limit = 20,
            OrderBy = "name ASC",
        });

        Assert.NotNull(capturedUri);
        var pathAndQuery = capturedUri.PathAndQuery;
        Assert.Contains("/rest/services/assets/FeatureServer/0/query", pathAndQuery);
        Assert.Contains("where=status%20%3D%20%27open%27", pathAndQuery);
        Assert.Contains("objectIds=1%2C2", pathAndQuery);
        Assert.Contains("outFields=objectid%2Cname", pathAndQuery);
        Assert.Contains("returnGeometry=false", pathAndQuery);
        Assert.Contains("resultOffset=10", pathAndQuery);
        Assert.Contains("resultRecordCount=20", pathAndQuery);

        Assert.Equal("geoservices-featureserver", result.ProviderName);
        Assert.Equal(1, result.NumberMatched);
        Assert.Equal(1, result.NumberReturned);
        Assert.Equal("objectid", result.ObjectIdFieldName);
        Assert.Equal("Pump Station", result.Features[0].Attributes["name"].GetString());
    }

    [Fact]
    public async Task ApplyEditsAsync_FeatureServerRequest_UsesSdkFeatureEditContract()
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

        var adapter = CreateAdapter(handler);
        var result = await adapter.ApplyEditsAsync(new FeatureEditRequest
        {
            Source = new FeatureSource { ServiceId = "assets", LayerId = 0 },
            Adds =
            [
                new FeatureEditFeature
                {
                    Attributes = new Dictionary<string, JsonElement>
                    {
                        ["name"] = JsonSerializer.SerializeToElement("Pump Station")
                    },
                    Geometry = JsonSerializer.SerializeToElement(new { x = -157.8, y = 21.3 }),
                }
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
        Assert.Contains("\"name\":\"Pump Station\"", form["adds"]);
        Assert.Contains("\"geometry\"", form["adds"]);

        Assert.Equal("geoservices-featureserver", result.ProviderName);
        Assert.True(result.Succeeded);
        Assert.Equal(42, result.AddResults[0].ObjectId);
        Assert.Equal(7, result.DeleteResults[0].ObjectId);
    }

    [Fact]
    public async Task ApplyEditsAsync_FeatureServerRequest_SendsGeoServicesGeometry()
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
                      "addResults": [{ "objectId": 99, "success": true }]
                    }
                    """,
                    Encoding.UTF8,
                    "application/json"),
            };
        });

        var adapter = CreateAdapter(handler);
        var result = await adapter.ApplyEditsAsync(new FeatureEditRequest
        {
            Source = new FeatureSource { ServiceId = "assets", LayerId = 0 },
            Adds =
            [
                new FeatureEditFeature
                {
                    Attributes = new Dictionary<string, JsonElement>
                    {
                        ["name"] = JsonSerializer.SerializeToElement("Live Image Edit")
                    },
                    Geometry = JsonSerializer.SerializeToElement(new
                    {
                        type = "Point",
                        coordinates = new[] { -157.8, 21.3 },
                    }),
                }
            ],
        });

        Assert.NotNull(capturedBody);
        var form = ParseForm(capturedBody);
        Assert.Contains("\"x\":-157.8", form["adds"]);
        Assert.Contains("\"y\":21.3", form["adds"]);
        Assert.DoesNotContain("\"type\":\"Point\"", form["adds"]);
        Assert.Equal("geoservices-featureserver", result.ProviderName);
        Assert.True(result.Succeeded);
        Assert.Equal(99, result.AddResults[0].ObjectId);
        Assert.Empty(result.UpdateResults);
        Assert.Empty(result.DeleteResults);
    }

    [Fact]
    public async Task ApplyEditsAsync_OgcRequest_DeletesObjectIdsThroughSdkFeatureContract()
    {
        var capturedPaths = new List<string>();
        var handler = new StubHttpMessageHandler((request, _) =>
        {
            capturedPaths.Add(request.RequestUri!.PathAndQuery);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{}", Encoding.UTF8, "application/json"),
            });
        });

        var adapter = CreateAdapter(handler);
        var result = await adapter.ApplyEditsAsync(new FeatureEditRequest
        {
            Source = new FeatureSource { CollectionId = "buildings" },
            DeleteObjectIds = [42],
        });

        Assert.Contains(capturedPaths, path => path.Contains("/ogc/features/collections/buildings/items/42", StringComparison.Ordinal));
        Assert.True(result.Succeeded);
        Assert.Equal("42", result.DeleteResults[0].Id);
    }

    [Fact]
    public async Task AttachmentOperationsAsync_FeatureServerRequest_UsesSdkAttachmentContract()
    {
        var handler = new StubHttpMessageHandler(async (request, _) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (request.Method == HttpMethod.Get &&
                path == "/rest/services/assets/FeatureServer/0/42/attachments")
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        """
                        {
                          "attachmentInfos": [
                            {
                              "id": 7,
                              "parentObjectId": 42,
                              "name": "photo.txt",
                              "contentType": "text/plain",
                              "size": 5,
                              "keywords": "field"
                            }
                          ]
                        }
                        """,
                        Encoding.UTF8,
                        "application/json"),
                };
            }

            if (request.Method == HttpMethod.Get &&
                path == "/rest/services/assets/FeatureServer/0/42/attachments/7")
            {
                var response = new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(Encoding.UTF8.GetBytes("photo")),
                };
                response.Content.Headers.ContentType = new MediaTypeHeaderValue("text/plain");
                response.Content.Headers.ContentDisposition = new ContentDispositionHeaderValue("attachment")
                {
                    FileName = "\"photo.txt\"",
                };
                return response;
            }

            if (request.Method == HttpMethod.Post &&
                path == "/rest/services/assets/FeatureServer/0/42/addAttachment")
            {
                var body = await request.Content!.ReadAsStringAsync().ConfigureAwait(false);
                Assert.Contains("name=attachment", body);
                Assert.Contains("filename=photo.txt", body);
                Assert.Contains("field", body);
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        """{ "addAttachmentResult": { "objectId": 8, "success": true } }""",
                        Encoding.UTF8,
                        "application/json"),
                };
            }

            if (request.Method == HttpMethod.Post &&
                path == "/rest/services/assets/FeatureServer/0/42/updateAttachment")
            {
                var body = await request.Content!.ReadAsStringAsync().ConfigureAwait(false);
                Assert.Contains("name=attachmentId", body);
                Assert.Contains("7", body);
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        """{ "updateAttachmentResult": { "objectId": 7, "success": true } }""",
                        Encoding.UTF8,
                        "application/json"),
                };
            }

            if (request.Method == HttpMethod.Post &&
                path == "/rest/services/assets/FeatureServer/0/42/deleteAttachments")
            {
                var body = await request.Content!.ReadAsStringAsync().ConfigureAwait(false);
                Assert.Contains("attachmentIds=7", body);
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        """{ "deleteAttachmentResults": [{ "objectId": 7, "success": true }] }""",
                        Encoding.UTF8,
                        "application/json"),
                };
            }

            throw new InvalidOperationException($"Unexpected request: {request.Method} {request.RequestUri}");
        });

        var adapter = CreateAdapter(handler);
        var attachments = (IHonuaFeatureAttachmentClient)adapter;
        var source = new FeatureSource { ServiceId = "assets", LayerId = 0 };

        Assert.True(attachments.AttachmentCapabilities.SupportsList);
        Assert.True(attachments.AttachmentCapabilities.SupportsDownload);
        Assert.True(attachments.AttachmentCapabilities.SupportsAdd);
        Assert.True(attachments.AttachmentCapabilities.SupportsUpdate);
        Assert.True(attachments.AttachmentCapabilities.SupportsDelete);

        var listed = await attachments.ListAttachmentsAsync(new FeatureAttachmentListRequest
        {
            Source = source,
            ObjectId = 42,
        });
        var info = Assert.Single(listed);
        Assert.Equal(7, info.AttachmentId);
        Assert.Equal("photo.txt", info.Name);

        var downloaded = await attachments.DownloadAttachmentAsync(new FeatureAttachmentDownloadRequest
        {
            Source = source,
            ObjectId = 42,
            AttachmentId = 7,
        });
        using var reader = new StreamReader(downloaded.Content, Encoding.UTF8);
        Assert.Equal("photo", await reader.ReadToEndAsync());
        Assert.Equal("photo.txt", downloaded.Info.Name);

        using var addContent = new MemoryStream(Encoding.UTF8.GetBytes("photo"));
        var addResult = await attachments.AddAttachmentAsync(new FeatureAttachmentAddRequest
        {
            Source = source,
            ObjectId = 42,
            Name = "photo.txt",
            ContentType = "text/plain",
            Content = addContent,
            Keywords = "field",
        });
        Assert.True(addResult.Succeeded);
        Assert.Equal(8, addResult.AttachmentId);
        Assert.True(addContent.CanRead);

        using var updateContent = new MemoryStream(Encoding.UTF8.GetBytes("updated"));
        var updateResult = await attachments.UpdateAttachmentAsync(new FeatureAttachmentUpdateRequest
        {
            Source = source,
            ObjectId = 42,
            AttachmentId = 7,
            Name = "photo.txt",
            ContentType = "text/plain",
            Content = updateContent,
        });
        Assert.True(updateResult.Succeeded);
        Assert.Equal(7, updateResult.AttachmentId);
        Assert.True(updateContent.CanRead);

        var deleteResult = await attachments.DeleteAttachmentAsync(new FeatureAttachmentDeleteRequest
        {
            Source = source,
            ObjectId = 42,
            AttachmentId = 7,
        });
        Assert.True(deleteResult.Succeeded);
        Assert.Equal(7, deleteResult.AttachmentId);
    }

    [Theory]
    [InlineData("")]
    [InlineData("/tenant/mobile")]
    public async Task ListAttachmentsAsync_OnFeatureNotFound_QueriesLayerOnceWithSameCredentials(string basePath)
    {
        const string layerPath = "/rest/services/Utilities/Assets/FeatureServer/0";
        var requestedPaths = new List<string>();
        var featurePath = basePath + layerPath + "/42/attachments";
        var handler = new StubHttpMessageHandler((request, _) =>
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal("Bearer attachment-session", request.Headers.Authorization?.ToString());
            requestedPaths.Add(request.RequestUri!.AbsolutePath);
            if (request.RequestUri.AbsolutePath == featurePath)
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            }

            Assert.Equal(layerPath + "/queryAttachments", request.RequestUri.AbsolutePath);
            var query = ParseForm(request.RequestUri.Query.TrimStart('?'));
            Assert.Equal("json", query["f"]);
            Assert.Equal("42", query["objectIds"]);
            Assert.Equal("true", query["returnUrl"]);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    """
                    {
                      "attachmentGroups": [{
                        "parentObjectId": 42,
                        "attachmentInfos": [{
                          "id": 7, "name": "photo.txt", "contentType": "text/plain",
                          "size": 5, "keywords": "field", "url": "https://api.honua.test/photos/7"
                        }]
                      }]
                    }
                    """, Encoding.UTF8, "application/json"),
            });
        });

        using var http = new HttpClient(handler) { MaxResponseContentBufferSize = 64 };
        using var mobile = new HonuaMobileClient(http, new HonuaMobileClientOptions
        {
            BaseUri = new Uri("https://api.honua.test" + basePath),
            BearerToken = "attachment-session",
            PreferGrpcForFeatureQueries = false,
        }, authTokenProvider: null);
        IHonuaFeatureAttachmentClient attachments = new HonuaMobileSdkFeatureClient(mobile);
        var listed = await attachments.ListAttachmentsAsync(AttachmentListRequest());

        Assert.Equal([featurePath, layerPath + "/queryAttachments"], requestedPaths);
        var attachment = Assert.Single(listed);
        Assert.Equal(42, attachment.ParentObjectId);
        Assert.Equal(7, attachment.AttachmentId);
        Assert.Equal("photo.txt", attachment.Name);
        Assert.Equal("text/plain", attachment.ContentType);
        Assert.Equal(5, attachment.Size);
        Assert.Equal("field", attachment.Keywords);
        Assert.Equal(new Uri("https://api.honua.test/photos/7"), attachment.Url);
    }

    [Theory]
    [InlineData(false, HttpStatusCode.Forbidden)]
    [InlineData(true, HttpStatusCode.Forbidden)]
    [InlineData(true, HttpStatusCode.NotFound)]
    public async Task ListAttachmentsAsync_ReportsHttpFailureWithoutAnotherFallback(
        bool featureNotFound, HttpStatusCode terminalStatus)
    {
        const string layerPath = "/rest/services/Utilities/Assets/FeatureServer/0";
        var responseBody = JsonSerializer.Serialize(new { error = new { code = (int)terminalStatus, message = "Attachment unavailable" } });
        var requestedPaths = new List<string>();
        var handler = new StubHttpMessageHandler((request, _) =>
        {
            requestedPaths.Add(request.RequestUri!.AbsolutePath);
            if (requestedPaths.Count == 1 && featureNotFound)
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            }

            return Task.FromResult(new HttpResponseMessage(terminalStatus)
            {
                Content = new StringContent(responseBody, Encoding.UTF8, "application/json"),
            });
        });

        IHonuaFeatureAttachmentClient attachments = CreateAdapter(handler);
        var error = await Assert.ThrowsAsync<HonuaFeatureServerException>(() =>
            attachments.ListAttachmentsAsync(AttachmentListRequest()));

        var expectedPaths = new List<string> { layerPath + "/42/attachments" };
        if (featureNotFound)
        {
            expectedPaths.Add(layerPath + "/queryAttachments");
        }

        Assert.Equal(expectedPaths, requestedPaths);
        Assert.Equal(terminalStatus, error.StatusCode);
        Assert.Equal(responseBody, error.ResponseBody);
    }

    [Fact]
    public async Task ListAttachmentsAsync_AbortedRequestSkipsFallback()
    {
        using var caller = new CancellationTokenSource();
        var requests = 0;
        var handler = new StubHttpMessageHandler((_, _) =>
        {
            requests++;
            throw new OperationCanceledException("Request aborted by the transport.");
        });

        IHonuaFeatureAttachmentClient attachments = CreateAdapter(handler);
        await Assert.ThrowsAsync<HonuaTransportException>(() =>
            attachments.ListAttachmentsAsync(AttachmentListRequest(), caller.Token));
        Assert.False(caller.IsCancellationRequested);
        Assert.Equal(1, requests);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task ListAttachmentsAsync_PropagatesCancellationAtEitherRequest(int cancelOnRequest)
    {
        using var source = new CancellationTokenSource();
        var requests = 0;
        var handler = new StubHttpMessageHandler((_, ct) =>
        {
            if (++requests == cancelOnRequest)
            {
                source.Cancel();
                Assert.True(ct.IsCancellationRequested);
                ct.ThrowIfCancellationRequested();
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        });

        IHonuaFeatureAttachmentClient attachments = CreateAdapter(handler);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            attachments.ListAttachmentsAsync(AttachmentListRequest(), source.Token));
        Assert.Equal(cancelOnRequest, requests);
    }

    [Theory]
    [InlineData(false, HttpStatusCode.OK)]
    [InlineData(false, HttpStatusCode.NotFound)]
    [InlineData(true, HttpStatusCode.OK)]
    [InlineData(true, HttpStatusCode.Forbidden)]
    public async Task ListAttachmentsAsync_StalledResponseBodyHonorsRequestTimeout(
        bool useFallback, HttpStatusCode stalledStatus)
    {
        var body = new System.IO.Pipelines.Pipe();
        var requests = 0;
        var handler = new StubHttpMessageHandler((_, _) =>
        {
            requests++;
            if (useFallback && requests == 1)
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            }

            return Task.FromResult(new HttpResponseMessage(stalledStatus)
            {
                Content = new StreamContent(body.Reader.AsStream()),
            });
        });
        using var mobile = new HonuaMobileClient(handler, new HonuaMobileClientOptions
        {
            BaseUri = new Uri("https://api.honua.test"),
            PreferGrpcForFeatureQueries = false,
            Timeout = TimeSpan.FromMilliseconds(250),
        });

        try
        {
            await Assert.ThrowsAsync<HonuaTransportException>(() =>
                mobile.ListAttachmentsAsync(AttachmentListRequest()).WaitAsync(TimeSpan.FromSeconds(3)));
            Assert.Equal(useFallback ? 2 : 1, requests);
        }
        finally
        {
            await body.Writer.CompleteAsync();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ListAttachmentsAsync_DisposeCancelsBodyAfterHeaders(bool useFallback)
    {
        var body = new System.IO.Pipelines.Pipe();
        var requests = 0;
        var handler = new StubHttpMessageHandler((_, _) =>
        {
            requests++;
            if (useFallback && requests == 1)
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StreamContent(body.Reader.AsStream()),
            });
        });
        using var mobile = new HonuaMobileClient(handler, new HonuaMobileClientOptions
        {
            BaseUri = new Uri("https://api.honua.test"),
            PreferGrpcForFeatureQueries = false,
            Timeout = Timeout.InfiniteTimeSpan,
        });

        try
        {
            var pending = mobile.ListAttachmentsAsync(AttachmentListRequest());
            Assert.Equal(useFallback ? 2 : 1, requests);
            Assert.False(pending.IsCompleted);
            mobile.Dispose();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.WaitAsync(TimeSpan.FromSeconds(3)));
        }
        finally
        {
            await body.Writer.CompleteAsync();
        }
    }

    private static FeatureAttachmentListRequest AttachmentListRequest() => new()
    {
        Source = new FeatureSource { ServiceId = "Utilities/Assets", LayerId = 0 },
        ObjectId = 42,
    };

    [Fact]
    public async Task WithoutGrpc_SendsKeyedEditsOverRestAndRefusesNativeReplicaDownloads()
    {
        string? receivedKey = null;
        var handler = new StubHttpMessageHandler((request, _) =>
        {
            receivedKey = Assert.Single(request.Headers.GetValues("Idempotency-Key"));
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"deleteResults":[{"objectId":7,"success":true}]}""", Encoding.UTF8, "application/json"),
            });
        });
        var adapter = CreateAdapter(handler);

        var idempotentClient = Assert.IsAssignableFrom<IHonuaIdempotentFeatureEditClient>(adapter);
        var response = await idempotentClient.ApplyIdempotentEditsAsync(
            new FeatureEditRequest
            {
                Source = new FeatureSource { ServiceId = "assets", LayerId = 0 },
                DeleteObjectIds = [7],
            },
            "offline-op-1");

        Assert.True(response.Succeeded);
        Assert.Equal("offline-op-1", receivedKey);
        await Assert.ThrowsAsync<NotSupportedException>(() => adapter.DownloadReplicaPageAsync(
            new Honua.Sdk.Grpc.Models.DownloadReplicaPageRequest
            {
                ServiceId = "assets",
                LayerId = 0,
            }));
    }

    [Theory]
    [InlineData(null, "http://www.opengis.net/def/crs/OGC/1.3/CRS84", false)]
    [InlineData(null, "urn:ogc:def:crs:OGC:1.3:CRS84", false)]
    [InlineData("OGC:CRS84", "http://www.opengis.net/def/crs/OGC/1.3/CRS84", false)]
    [InlineData("EPSG:3857", "http://www.opengis.net/def/crs/EPSG/0/3857", false)]
    [InlineData("http://www.opengis.net/def/crs/EPSG/0/2193", "urn:ogc:def:crs:EPSG::2193", false)]
    [InlineData("EPSG:4326", "http://www.opengis.net/def/crs/EPSG/0/4326", true)]
    [InlineData(null, "http://www.opengis.net/def/crs/EPSG/0/4326", true)]
    [InlineData("EPSG:3857", "http://www.opengis.net/def/crs/EPSG/0/2193", true)]
    public async Task OgcGeometry_StatesTheCoordinateSystemOnlyWhenItIsNotTheRequestedOne(string? requestedCrs, string statedCrs, bool isStated)
    {
        var adapter = CreateAdapter(new StubHttpMessageHandler((_, _) =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    """{"type":"FeatureCollection","features":[{"type":"Feature","id":1,"geometry":{"type":"Point","coordinates":[1,2]},"properties":{}}]}""",
                    Encoding.UTF8,
                    "application/geo+json"),
            };
            response.Headers.Add("Content-Crs", $"<{statedCrs}>");
            return Task.FromResult(response);
        }));

        var result = await adapter.QueryAsync(new FeatureQueryRequest
        {
            Source = new FeatureSource { CollectionId = "parks" },
            OutputCrs = requestedCrs,
        });

        var geometry = Assert.Single(result.Features).Geometry!.Value;
        Assert.Equal(isStated ? statedCrs : null, geometry.TryGetProperty("crs", out var crs) ? crs.GetString() : null);
    }

    private static HonuaMobileSdkFeatureClient CreateAdapter(
        HttpMessageHandler handler, string? bearerToken = null, string basePath = "")
    {
        var options = new HonuaMobileClientOptions
        {
            BaseUri = new Uri("https://api.honua.test" + basePath),
            BearerToken = bearerToken,
            PreferGrpcForFeatureQueries = false,
            PreferGrpcForFeatureEdits = false,
        };
        var client = new HonuaMobileClient(
            handler,
            options);

        return new HonuaMobileSdkFeatureClient(client);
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
