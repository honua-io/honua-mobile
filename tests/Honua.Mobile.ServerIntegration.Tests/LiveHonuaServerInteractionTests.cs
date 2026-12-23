using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Honua.Mobile.Maui;
using Honua.Mobile.Maui.Diagnostics;
using Honua.Mobile.Offline.GeoPackage;
using Honua.Mobile.Offline.MapAreas;
using Honua.Mobile.Offline.ScenePackages;
using Honua.Mobile.Offline.Sync;
using Honua.Mobile.Sdk;
using Honua.Mobile.Sdk.Auth;
using Honua.Sdk.Abstractions.Features;
using Honua.Sdk.Abstractions.Scenes;
using Honua.Sdk.OgcFeatures.Models;
using Honua.Sdk.Offline.Abstractions;
using Microsoft.Extensions.DependencyInjection;
using SdkFeatureClient = Honua.Mobile.Sdk.Features.HonuaMobileSdkFeatureClient;
using BoundingBox = Honua.Sdk.Geometry.GeographicBoundingBox;
using SdkOfflineSyncEngine = Honua.Sdk.Offline.OfflineSyncEngine;
using SdkOfflineSyncEngineOptions = Honua.Sdk.Offline.OfflineSyncEngineOptions;
using Grpc.Core;
using Honua.Sdk.Grpc;
using DownloadReplicaPageRequest = Honua.Sdk.Grpc.Models.DownloadReplicaPageRequest;
using Microsoft.Data.Sqlite;

namespace Honua.Mobile.ServerIntegration.Tests;

public sealed class LiveHonuaServerInteractionTests : IClassFixture<LiveHonuaServerFixture>, IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 5, 6, 12, 0, 0, TimeSpan.Zero);
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private readonly LiveHonuaServerFixture _server;
    private readonly string _rootDirectory;

    public LiveHonuaServerInteractionTests(LiveHonuaServerFixture server)
    {
        _server = server;
        _rootDirectory = Path.Combine(Path.GetTempPath(), $"honua-live-server-integration-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_rootDirectory);
    }

    [SkippableFact]
    public async Task LiveImage_DisconnectedAcceptance_UsesAndCleansRunOwnedFeatures()
    {
        RequireSeededInspectionLayer();
        using var client = CreateMobileClient(preferGrpc: false);
        var anchors = new FeatureQueryRequest
        {
            Source = FeatureSource(),
            Ids = [6891001, 6891002, 6891003],
            Fields = ["objectid", "globalid", "status", "notes"],
            IncludeGeometry = false,
        };
        var before = await client.QueryAsync(anchors);
        Assert.Equal(3, before.Features.Count);

        async Task RunAsync(string attempt)
        {
            var directory = Path.Combine(_rootDirectory, attempt);
            await DisconnectedFieldWorkflowAcceptanceTests.RunCloudHarnessAsync(new()
            {
                BaseUri = _server.BaseUri,
                ServiceId = _server.Options.ServiceId,
                LayerIds = [_server.Options.LayerId],
                PackageId = "live-disconnected-acceptance",
                RunId = "same-label",
                DatabasePath = Path.Combine(directory, "acceptance.gpkg"),
                ArtifactDirectory = directory,
                ApiKey = _server.Options.ApiKey,
            });
        }

        await Task.WhenAll(RunAsync("first"), RunAsync("second"));
        var after = await client.QueryAsync(anchors);
        Assert.Equal(JsonSerializer.Serialize(before.Features.OrderBy(f => f.Attributes["objectid"].GetInt64())),
            JsonSerializer.Serialize(after.Features.OrderBy(f => f.Attributes["objectid"].GetInt64())));
    }

    [SkippableFact]
    public async Task LiveImage_DisconnectedAcceptance_CleansPartialSetupWithMissingNotes()
    {
        RequireSeededInspectionLayer();
        using var client = CreateMobileClient(preferGrpc: false);
        var config = DisconnectedFieldWorkflowAcceptanceTests.AcceptanceHarnessConfiguration.Loopback(_server.BaseUri, _rootDirectory) with
        {
            ServiceId = _server.Options.ServiceId,
            LayerIds = [_server.Options.LayerId],
        };
        var fixture = new DisconnectedFieldWorkflowAcceptanceTests.CloudFixtureRows(client, config);
        var first = fixture.Rows.Feature("update", "open", fixture.Rows.Prefix);
        var attributes = first.Attributes.ToDictionary();
        attributes.Remove("notes");
        var add = await client.ApplyEditsAsync(new FeatureEditRequest
        {
            Source = FeatureSource(),
            Adds = [first with { Attributes = attributes }],
            ForceWrite = true,
        });
        Assert.True(add.Succeeded);

        await fixture.CleanupAsync();

        var readback = await client.QueryAsync(new FeatureQueryRequest
        {
            Source = FeatureSource(),
            Ids = [Assert.Single(add.AddResults).ObjectId!.Value],
            Fields = ["objectid"],
            IncludeGeometry = false,
        });
        Assert.Empty(readback.Features);
    }

    private void RequireSeededInspectionLayer()
    {
        var options = _server.Options;
        const string reason = "This regression requires the inspections layer in the vendored mobile-offline-demo-v1 Testcontainers fixture.";
        Skip.IfNot(options.Enabled && options.BaseUri is null && options.FixtureSqlPath is not null &&
            options.ServiceId == "mobile_offline_demo" && options.LayerId == 68910, reason);
        using var seed = File.OpenRead(options.FixtureSqlPath!);
        using var vendoredSeed = File.OpenRead(Path.Combine(AppContext.BaseDirectory, "seed", "mobile-offline-demo-v1.sql"));
        Skip.IfNot(SHA256.HashData(seed).SequenceEqual(SHA256.HashData(vendoredSeed)), reason);
    }

    [SkippableFact]
    public async Task LiveImage_HealthEndpoint_RespondsReady()
    {
        Skip.IfNot(_server.Enabled, "HONUA_MOBILE_LIVE_SERVER_TESTS not set or fixture sql missing");

        using var http = CreateHttpClient();
        using var response = await http.GetAsync(_server.Uri(_server.Options.ReadyPath));

        Assert.True(response.IsSuccessStatusCode, $"Expected ready endpoint to succeed, got {(int)response.StatusCode}.");
    }

    [SkippableFact]
    public async Task LiveImage_NativeReplica_ReopensGeoPackageAndAppliesTombstone()
    {
        Skip.IfNot(_server.Enabled, "HONUA_MOBILE_LIVE_SERVER_TESTS not set or fixture sql missing");

        using var writer = CreateMobileClient(preferGrpc: true, allowRestFallbackOnGrpcFailure: false);
        try
        {
            await new SdkFeatureClient(writer).DownloadReplicaPageAsync(new DownloadReplicaPageRequest
            {
                ServiceId = _server.Options.ServiceId,
                LayerId = _server.Options.LayerId,
                PageSize = 1,
            });
        }
        catch (HonuaGrpcException ex) when (ex.StatusCode == StatusCode.Unimplemented)
        {
            Skip.If(true, "Target honua-server image does not implement DownloadReplicaPage yet (awaiting nightly image build including honua-server#9876).");
        }

        const string packageId = "native-replica";
        const string sourceId = "inspections";
        const string layerKey = $"sdk-package:{packageId}:{sourceId}";
        var storeOptions = new GeoPackageSyncStoreOptions { DatabasePath = Path.Combine(_rootDirectory, "replica.gpkg") };
        var manifest = new OfflinePackageManifest
        {
            PackageId = packageId,
            Sources =
            [
                new OfflineSourceDescriptor
                {
                    SourceId = sourceId,
                    PageSize = 2,
                    Source = new SourceDescriptor
                    {
                        Id = sourceId,
                        Protocol = FeatureProtocolIds.Grpc,
                        Locator = new SourceLocator { ServiceId = _server.Options.ServiceId, LayerId = _server.Options.LayerId },
                    },
                },
            ],
        };

        async Task<Dictionary<long, JsonElement>> SyncAndReadAsync()
        {
            await using var provider = new ServiceCollection()
                .AddHonuaMobileSdk(CreateClientOptions(preferGrpc: true, allowRestFallbackOnGrpcFailure: false))
                .AddHonuaNativeGeoPackageOfflineSync(storeOptions, manifest, "test-account")
                .BuildServiceProvider();
            var result = await provider.GetRequiredService<Honua.Mobile.Offline.Sync.IOfflineSyncRunner>().SyncAsync();
            Assert.True(result.Failed == 0, string.Join(Environment.NewLine, result.Failures.Select(f => f.Reason)));
            var rows = await provider.GetRequiredService<IGeoPackageSyncStore>().GetFeaturesAsync(layerKey);
            return rows.Select(row => JsonSerializer.Deserialize<JsonElement>(row))
                .ToDictionary(row => row.GetProperty("objectId").GetInt64());
        }

        var baseline = await SyncAndReadAsync();
        Assert.NotEmpty(baseline);
        var objectId = await AddFeatureServerFeatureAsync(writer, "native-replica");
        try
        {
            var updated = await SyncAndReadAsync();
            var added = updated[objectId];
            Assert.Equal("Live Image native-replica", added.GetProperty("attributes").GetProperty("site_name").GetString());
            Assert.True(added.TryGetProperty("geometry", out _));
        }
        finally
        {
            await DeleteFeatureServerFeatureAsync(writer, objectId);
        }

        var deleted = await SyncAndReadAsync();
        Assert.DoesNotContain(objectId, deleted.Keys);
        Assert.All(baseline.Keys, id => Assert.Contains(id, deleted.Keys));

        // A delta cannot remove a cache-only row. Its disappearance proves the baseline was replaced.
        const long cacheOnlyId = long.MaxValue;
        var store = new GeoPackageSyncStore(storeOptions);
        await store.UpsertFeatureAsync(layerKey, JsonSerializer.Serialize(new { objectId = cacheOnlyId }, JsonOptions));

        var invalidCheckpoint = await InvalidateReplicaCheckpointAsync(storeOptions.DatabasePath, layerKey);
        var exception = await Assert.ThrowsAsync<HonuaGrpcException>(() => new SdkFeatureClient(writer)
            .DownloadReplicaPageAsync(new DownloadReplicaPageRequest
            {
                ServiceId = _server.Options.ServiceId,
                LayerId = _server.Options.LayerId,
                Checkpoint = invalidCheckpoint,
            }));
        Assert.Equal(StatusCode.FailedPrecondition, exception.StatusCode);

        var refreshed = await SyncAndReadAsync();
        Assert.DoesNotContain(cacheOnlyId, refreshed.Keys);
        Assert.Equal(deleted.Keys.Order().ToArray(), refreshed.Keys.Order().ToArray());
    }

    private static async Task<string> InvalidateReplicaCheckpointAsync(string databasePath, string layerKey)
    {
        await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = databasePath }.ToString());
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT json_extract(cursor_value, '$.Checkpoint') FROM honua_sync_state
            WHERE cursor_key = (SELECT cursor_key FROM honua_native_replica_layers WHERE layer_key = $layer);
            """;
        command.Parameters.AddWithValue("$layer", layerKey);
        var checkpoint = Assert.IsType<string>(await command.ExecuteScalarAsync());
        Assert.NotEmpty(checkpoint);
        var invalidCheckpoint = (checkpoint[0] == 'A' ? "B" : "A") + checkpoint[1..];
        command.CommandText = """
            UPDATE honua_sync_state SET cursor_value = json_set(cursor_value, '$.Checkpoint', $checkpoint)
            WHERE cursor_key = (SELECT cursor_key FROM honua_native_replica_layers WHERE layer_key = $layer);
            """;
        command.Parameters.AddWithValue("$checkpoint", invalidCheckpoint);
        Assert.Equal(1, await command.ExecuteNonQueryAsync());
        return invalidCheckpoint;
    }

    [SkippableFact]
    public async Task LiveImage_FeatureServerRestAndSdkFeatureContracts_RoundTrip()
    {
        Skip.IfNot(_server.Enabled, "HONUA_MOBILE_LIVE_SERVER_TESTS not set or fixture sql missing");

        using var client = CreateMobileClient(preferGrpc: false);

        // Conformance: the FeatureServer REST query response must conform to the
        // canonical geospatial.v1.QueryFeaturesResponse contract (shared fixture
        // feature_query_response.json). A #1238-class JSONB-projection regression
        // returns HTTP 400 here; the runner attributes that to the named contract
        // and marks it known-tracked-xfail rather than surfacing a bare 400.
        await ConformanceContractRunner.RunAsync(
            FeatureContractConformance.FeatureQueryContract,
            async () =>
            {
                var sdkQuery = await client.QueryAsync(new FeatureQueryRequest
                {
                    Source = FeatureSource(),
                    Limit = 1,
                });
                AssertFeatureQueryContract(ToFeatureServerJson(sdkQuery), requireFeature: true);

                FeatureQueryResult? sdkPage = null;
                await foreach (var page in client.QueryPagesAsync(new FeatureQueryRequest
                {
                    Source = FeatureSource(),
                    Limit = 1,
                }))
                {
                    sdkPage = page;
                    break;
                }

                if (sdkPage is null)
                {
                    throw new ContractDriftException(
                        FeatureContractConformance.FeatureQueryContract,
                        "SDK QueryPagesAsync yielded no page for the seeded layer.");
                }

                AssertFeatureQueryContract(ToFeatureServerJson(sdkPage), requireFeature: true);
            });

        long? restObjectId = null;
        long? sdkObjectId = null;
        try
        {
            restObjectId = await AddFeatureServerFeatureAsync(client, "rest");
            var update = await client.ApplyEditsAsync(new FeatureEditRequest
            {
                Source = FeatureSource(),
                Updates =
                [
                    new FeatureEditFeature
                    {
                        ObjectId = restObjectId.Value,
                        Attributes = CreateFeatureAttributes("rest-update", restObjectId.Value),
                        Geometry = JsonSerializer.SerializeToElement(CreateFeatureServerGeometry(), JsonOptions),
                    },
                ],
                ForceWrite = true,
            });
            Assert.True(update.Succeeded, FormatFeatureEditDiagnostic(update, "FeatureServer SDK ApplyEdits.Updates"));

            var sdkEdit = await client.ApplyEditsAsync(new FeatureEditRequest
            {
                Source = FeatureSource(),
                Adds =
                [
                    new FeatureEditFeature
                    {
                        Attributes = CreateSdkAttributes("sdk-add"),
                        Geometry = JsonSerializer.SerializeToElement(CreateGeoJsonPoint(), JsonOptions),
                    },
                ],
            });
            Assert.True(sdkEdit.Succeeded, FormatFeatureEditDiagnostic(sdkEdit, "FeatureServer SDK ApplyEdits.Adds"));
            sdkObjectId = Assert.Single(sdkEdit.AddResults).ObjectId;
            Assert.True(sdkObjectId > 0);
        }
        finally
        {
            if (restObjectId is not null)
            {
                await DeleteFeatureServerFeatureAsync(client, restObjectId.Value);
            }

            if (sdkObjectId is not null)
            {
                await DeleteFeatureServerFeatureAsync(client, sdkObjectId.Value);
            }
        }
    }

    [SkippableFact]
    public async Task LiveImage_MobileSdkFeatureClientAdapter_QuerySmoke()
    {
        Skip.IfNot(_server.Enabled, "HONUA_MOBILE_LIVE_SERVER_TESTS not set or fixture sql missing");

        using var client = CreateMobileClient(preferGrpc: false);
        IHonuaFeatureQueryClient featureClient = new SdkFeatureClient(client);

        Assert.Equal("honua-mobile", featureClient.ProviderName);

        // Conformance: the SDK feature-client adapter response must conform to the
        // canonical FeatureService.QueryFeatures contract. A #1238-class regression
        // returns HTTP 400 here; attributed + known-tracked-xfail by the runner.
        await ConformanceContractRunner.RunAsync(
            FeatureContractConformance.FeatureQueryContract,
            async () =>
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                var result = await featureClient.QueryAsync(new FeatureQueryRequest
                {
                    Source = FeatureSource(),
                    Limit = 1,
                }, timeout.Token);

                AssertFeatureQueryContract(ToFeatureServerJson(result), requireFeature: true);
            });
    }

    [SkippableFact]
    public async Task LiveImage_GrpcFeatureQueryAndEdit_RoundTrip()
    {
        Skip.IfNot(_server.Enabled, "HONUA_MOBILE_LIVE_SERVER_TESTS not set or fixture sql missing");

        using var http = new HttpClient();
        using var client = new HonuaMobileClient(
            http,
            new HonuaMobileClientOptions
            {
                BaseUri = _server.BaseUri,
                GrpcEndpoint = _server.Options.GrpcEndpoint ?? _server.BaseUri,
                ApiKey = _server.Options.ApiKey,
                BearerToken = _server.Options.BearerToken,
                AllowInsecureTransportForDevelopment = _server.BaseUri.Scheme == Uri.UriSchemeHttp,
            });

        // Conformance: the gRPC query response (mapped to FeatureServer JSON) must
        // conform to the canonical geospatial.v1.QueryFeaturesResponse contract.
        await ConformanceContractRunner.RunAsync(
            FeatureContractConformance.FeatureQueryContract,
            async () =>
            {
                var query = await client.QueryAsync(new FeatureQueryRequest
                {
                    Source = FeatureSource(),
                    Limit = 1,
                });
                AssertFeatureQueryContract(ToFeatureServerJson(query), requireFeature: false);
            });

        long? objectId = null;
        try
        {
            var add = await client.ApplyEditsAsync(new FeatureEditRequest
            {
                Source = FeatureSource(),
                Adds = [CreateFeatureServerFeature("grpc-add")],
                ForceWrite = true,
            });
            Assert.True(add.Succeeded, FormatFeatureEditDiagnostic(add, "gRPC ApplyEdits.Adds"));
            objectId = Assert.Single(add.AddResults).ObjectId;
            Assert.True(objectId > 0);
        }
        finally
        {
            if (objectId is not null)
            {
                using var restClient = CreateMobileClient(preferGrpc: false);
                await DeleteFeatureServerFeatureAsync(restClient, objectId.Value);
            }
        }
    }

    [SkippableFact]
    public async Task LiveImage_GrpcFeatureQueryStream_RoundTrip()
    {
        Skip.IfNot(_server.Enabled, "HONUA_MOBILE_LIVE_SERVER_TESTS not set or fixture sql missing");

        // Distinct from LiveImage_GrpcFeatureQueryAndEdit_RoundTrip (unary RPC + edit):
        // this exercises the server-streaming RPC path (QueryPagesAsync ->
        // HonuaGrpcClient.QueryPagesAsync) end-to-end against the live image,
        // with REST fallback disabled so any pure-streaming bug surfaces here rather
        // than being silently masked by the unary REST path.
        using var client = CreateMobileClient(preferGrpc: true, allowRestFallbackOnGrpcFailure: false);

        await ConformanceContractRunner.RunAsync(
            FeatureContractConformance.FeatureQueryContract,
            async () =>
            {
                FeatureQueryResult? page = null;
                await foreach (var streamed in client.QueryPagesAsync(new FeatureQueryRequest
                {
                    Source = FeatureSource(),
                    Filter = "1=1",
                    Fields = ["*"],
                    IncludeGeometry = true,
                    Limit = 1,
                }))
                {
                    page = streamed;
                    break;
                }

                if (page is null)
                {
                    throw new ContractDriftException(
                        FeatureContractConformance.FeatureQueryContract,
                        "gRPC server-streaming query yielded no page for the seeded layer.");
                }

                AssertFeatureQueryContract(ToFeatureServerJson(page), requireFeature: false);
            });
    }

    [SkippableTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LiveImage_RepeatedKey_SavesOneFeature(bool preferGrpc)
    {
        Skip.IfNot(_server.Enabled, "HONUA_MOBILE_LIVE_SERVER_TESTS not set or fixture sql missing");

        using var client = CreateMobileClient(preferGrpc);
        var add = new FeatureEditRequest { Source = FeatureSource(), Adds = [CreateFeatureServerFeature("repeated-key")] };
        var key = $"mobile-live-{Guid.NewGuid():N}";
        var savedObjectIds = new HashSet<long>();
        try
        {
            foreach (var response in new[] { await client.ApplyEditsAsync(add, key), await client.ApplyEditsAsync(add, key) })
            {
                Assert.True(response.Succeeded, FormatFeatureEditDiagnostic(response, "keyed ApplyEdits.Adds"));
                savedObjectIds.Add(Assert.Single(response.AddResults).ObjectId!.Value);
            }

            Assert.Single(savedObjectIds);
        }
        finally
        {
            using var restClient = CreateMobileClient(preferGrpc: false);
            foreach (var objectId in savedObjectIds)
            {
                await DeleteFeatureServerFeatureAsync(restClient, objectId);
            }
        }
    }

    [SkippableFact]
    public async Task LiveImage_OgcFeaturesCrud_RoundTrip()
    {
        Skip.IfNot(_server.Enabled, "HONUA_MOBILE_LIVE_SERVER_TESTS not set or fixture sql missing");

        using var client = CreateMobileClient(preferGrpc: false);
        var ogcSource = new FeatureSource { CollectionId = _server.Options.OgcCollectionId };

        // Conformance: the OGC Features read paths must conform to the canonical
        // FeatureService query contract mapped onto GeoJSON (FeatureCollection of
        // GeoJSON Features). A #1238-class regression returns HTTP 500 here; the
        // runner attributes it to the OGC contract and marks it known-tracked-xfail.
        await ConformanceContractRunner.RunAsync(
            FeatureContractConformance.OgcItemsContract,
            async () =>
            {
                using var collections = await client.GetOgcCollectionsAsync();
                if (collections.RootElement.ValueKind != JsonValueKind.Object)
                {
                    throw new ContractDriftException(
                        FeatureContractConformance.OgcItemsContract,
                        $"GET collections root must be a JSON object, got {collections.RootElement.ValueKind}.");
                }

                using var items = await client.GetOgcItemsAsync(new OgcItemsRequest
                {
                    CollectionId = _server.Options.OgcCollectionId,
                    Limit = 1,
                });
                AssertOgcItemsContract(items.RootElement, requireFeature: true);

                var sdkQuery = await client.QueryAsync(new FeatureQueryRequest
                {
                    Source = ogcSource,
                    Limit = 1,
                });
                AssertOgcItemsContract(ToOgcFeatureCollectionJson(sdkQuery), requireFeature: true);

                FeatureQueryResult? sdkPage = null;
                await foreach (var page in client.QueryPagesAsync(new FeatureQueryRequest
                {
                    Source = ogcSource,
                    Limit = 1,
                }))
                {
                    sdkPage = page;
                    break;
                }

                if (sdkPage is null)
                {
                    throw new ContractDriftException(
                        FeatureContractConformance.OgcItemsContract,
                        "SDK QueryPagesAsync (OGC source) yielded no page for the seeded collection.");
                }

                AssertOgcItemsContract(ToOgcFeatureCollectionJson(sdkPage), requireFeature: true);
            });

        var featureId = $"mobile-live-ogc-{Guid.NewGuid():N}";
        var sdkFeatureId = $"mobile-live-ogc-sdk-{Guid.NewGuid():N}";
        string? createdId = null;
        string? sdkCreatedId = null;
        try
        {
            using var created = await client.CreateOgcItemAsync(new OgcCreateItemRequest
            {
                CollectionId = _server.Options.OgcCollectionId,
                Feature = CreateOgcFeature(featureId, "ogc-create"),
            });
            createdId = ReadId(created.RootElement) ?? featureId;

            using var replaced = await client.ReplaceOgcItemAsync(new OgcReplaceItemRequest
            {
                CollectionId = _server.Options.OgcCollectionId,
                FeatureId = createdId,
                Feature = CreateOgcFeature(createdId, "ogc-replace"),
            });
            Assert.Equal(JsonValueKind.Object, replaced.RootElement.ValueKind);

            var patchedNote = $"patched {Guid.NewGuid():N}";
            using var patched = await client.PatchOgcItemAsync(new OgcPatchItemRequest
            {
                CollectionId = _server.Options.OgcCollectionId,
                FeatureId = createdId,
                Patch = JsonSerializer.SerializeToElement(new
                {
                    properties = new { notes = patchedNote },
                }, JsonOptions),
            });
            Assert.Equal(JsonValueKind.Object, patched.RootElement.ValueKind);
            using var readbackClient = CreateHttpClient();
            var itemPath = $"/ogc/features/collections/{Uri.EscapeDataString(_server.Options.OgcCollectionId)}/items/{Uri.EscapeDataString(createdId)}";
            using var stored = JsonDocument.Parse(await readbackClient.GetStringAsync(itemPath));
            Assert.Equal(patchedNote, stored.RootElement.GetProperty("properties").GetProperty("notes").GetString());

            var sdkEdit = await client.ApplyEditsAsync(new FeatureEditRequest
            {
                Source = ogcSource,
                Adds =
                [
                    new FeatureEditFeature
                    {
                        Id = sdkFeatureId,
                        Attributes = CreateSdkAttributes("ogc-sdk-add"),
                        Geometry = JsonSerializer.SerializeToElement(CreateGeoJsonPoint(), JsonOptions),
                    },
                ],
            });
            Assert.True(sdkEdit.Succeeded, FormatFeatureEditDiagnostic(sdkEdit, "OGC SDK ApplyEdits.Adds"));
            sdkCreatedId = Assert.Single(sdkEdit.AddResults).Id ?? sdkFeatureId;
        }
        finally
        {
            if (!string.IsNullOrWhiteSpace(sdkCreatedId))
            {
                var delete = await client.ApplyEditsAsync(new FeatureEditRequest
                {
                    Source = ogcSource,
                    DeleteIds = [sdkCreatedId],
                });
                Assert.True(delete.Succeeded, delete.Error?.Message);
            }

            if (!string.IsNullOrWhiteSpace(createdId))
            {
                using var deleted = await client.DeleteOgcItemAsync(new OgcDeleteItemRequest
                {
                    CollectionId = _server.Options.OgcCollectionId,
                    FeatureId = createdId,
                });
                Assert.Equal(JsonValueKind.Object, deleted.RootElement.ValueKind);
            }
        }
    }

    [SkippableFact]
    public async Task LiveImage_FeatureAttachments_RoundTrip()
    {
        Skip.IfNot(_server.Enabled, "HONUA_MOBILE_LIVE_SERVER_TESTS not set or fixture sql missing");

        using var client = CreateMobileClient(preferGrpc: false);
        var source = FeatureSource();
        long? objectId = null;

        try
        {
            objectId = await AddFeatureServerFeatureAsync(client, "attachment-parent");

            using var addStream = new MemoryStream(Encoding.UTF8.GetBytes("live attachment"));
            var add = await client.AddAttachmentAsync(new FeatureAttachmentAddRequest
            {
                Source = source,
                ObjectId = objectId.Value,
                Name = "live-attachment.txt",
                ContentType = "text/plain",
                Content = addStream,
                Keywords = "live-image",
            });
            Assert.True(add.Succeeded, add.Error?.Message);
            var attachmentId = add.AttachmentId.GetValueOrDefault();
            Assert.True(attachmentId > 0);

            var listed = await client.ListAttachmentsAsync(new FeatureAttachmentListRequest
            {
                Source = source,
                ObjectId = objectId.Value,
            });
            Assert.Contains(listed, attachment => attachment.AttachmentId == attachmentId);

            using var compatibilityHandler = new MissingFeatureAttachmentListHandler(objectId.Value);
            using var http = new HttpClient(compatibilityHandler);
            using var compatibilityClient = new HonuaMobileClient(http, CreateClientOptions(false, true));
            var fallback = await compatibilityClient.ListAttachmentsAsync(new FeatureAttachmentListRequest
            {
                Source = source,
                ObjectId = objectId.Value,
            });
            Assert.Equal(1, compatibilityHandler.MissingResponses);
            var fromLayer = Assert.Single(fallback, attachment => attachment.AttachmentId == attachmentId);
            Assert.Equal(objectId.Value, fromLayer.ParentObjectId);
            Assert.Equal("live-attachment.txt", fromLayer.Name);

            var downloaded = await client.DownloadAttachmentAsync(new FeatureAttachmentDownloadRequest
            {
                Source = source,
                ObjectId = objectId.Value,
                AttachmentId = attachmentId,
            });
            using (downloaded.Content)
            using (var reader = new StreamReader(downloaded.Content, Encoding.UTF8))
            {
                Assert.Contains("live attachment", await reader.ReadToEndAsync());
            }

            using var updateStream = new MemoryStream(Encoding.UTF8.GetBytes("updated live attachment"));
            var update = await client.UpdateAttachmentAsync(new FeatureAttachmentUpdateRequest
            {
                Source = source,
                ObjectId = objectId.Value,
                AttachmentId = attachmentId,
                Name = "live-attachment-updated.txt",
                ContentType = "text/plain",
                Content = updateStream,
            });
            Assert.True(update.Succeeded, update.Error?.Message);

            var delete = await client.DeleteAttachmentAsync(new FeatureAttachmentDeleteRequest
            {
                Source = source,
                ObjectId = objectId.Value,
                AttachmentId = attachmentId,
            });
            Assert.True(delete.Succeeded, delete.Error?.Message);
        }
        catch (HonuaMobileApiException ex)
        {
            throw new Xunit.Sdk.XunitException($"Attachment request failed: {ex.Message}; response: {ex.ResponseBody}");
        }
        finally
        {
            if (objectId is not null)
            {
                await DeleteFeatureServerFeatureAsync(client, objectId.Value);
            }
        }
    }

    [SkippableFact]
    public async Task LiveImage_PersistedOgcMergePatch_ReplaysLegacyQueueAfterReopening()
    {
        Skip.IfNot(_server.Enabled, "HONUA_MOBILE_LIVE_SERVER_TESTS not set or fixture sql missing");
        using var client = CreateMobileClient(preferGrpc: false);
        var collection = _server.Options.OgcCollectionId;
        var id = await CreateOgcFeatureAsync(client, "persisted-patch");
        try
        {
            const string packageId = "offline-patch";
            var note = $"replayed-{Guid.NewGuid():N}";
            var options = new GeoPackageSyncStoreOptions { DatabasePath = Path.Combine(_rootDirectory, "offline-patch.gpkg") };
            var store = new GeoPackageSyncStore(options);
            await store.InitializeAsync();
            await store.EnqueueAsync(new OfflineEditOperation
            {
                LayerKey = $"sdk-package:{packageId}:{collection}",
                TargetCollection = collection,
                OperationType = OfflineOperationType.Update,
                PayloadJson = JsonSerializer.Serialize(new
                {
                    protocol = "ogcfeatures",
                    collectionId = collection,
                    featureId = id,
                    patch = new { properties = new { notes = note } },
                }, JsonOptions),
            });

            var reopened = new GeoPackageSdkOfflineStoreAdapter(new GeoPackageSyncStore(options));
            var features = new SdkFeatureClient(client);
            var engine = new SdkOfflineSyncEngine(features, features, reopened, reopened, reopened, new SdkOfflineSyncEngineOptions(), reopened);
            var result = await engine.PushAsync(packageId);
            Assert.True(result.Succeeded == 1, string.Join(Environment.NewLine, result.Failures.Select(f => f.Reason)));
            Assert.Empty(await reopened.GetPendingAsync(packageId, 10));

            using var http = CreateHttpClient();
            var path = $"/ogc/features/collections/{Uri.EscapeDataString(collection)}/items/{Uri.EscapeDataString(id)}";
            using var stored = JsonDocument.Parse(await http.GetStringAsync(path));
            Assert.Equal(note, stored.RootElement.GetProperty("properties").GetProperty("notes").GetString());
            Assert.Equal("Point", stored.RootElement.GetProperty("geometry").GetProperty("type").GetString());
        }
        finally
        {
            using var deleted = await client.DeleteOgcItemAsync(new OgcDeleteItemRequest { CollectionId = collection, FeatureId = id });
        }
    }

    [SkippableFact]
    public async Task LiveImage_SdkOfflineSyncAndBackgroundQueue_RoundTrip()
    {
        Skip.IfNot(_server.Enabled, "HONUA_MOBILE_LIVE_SERVER_TESTS not set or fixture sql missing");

        using var client = CreateMobileClient(preferGrpc: false);
        var featureObjectId = await AddFeatureServerFeatureAsync(client, "offline-delete");
        var ogcId = await CreateOgcFeatureAsync(client, "offline-delete");

        var manifest = new OfflinePackageManifest
        {
            PackageId = "live-offline-pkg",
            DisplayName = "Live Offline Package",
            Version = "1",
            Sources =
            [
                new OfflineSourceDescriptor
                {
                    SourceId = $"{_server.Options.ServiceId}/{_server.Options.LayerId}",
                    Source = new SourceDescriptor
                    {
                        Id = "live-featureserver",
                        Protocol = FeatureProtocolIds.GeoServicesFeatureService,
                        Locator = new SourceLocator
                        {
                            ServiceId = _server.Options.ServiceId,
                            LayerId = _server.Options.LayerId,
                        },
                    },
                },
                new OfflineSourceDescriptor
                {
                    SourceId = _server.Options.OgcCollectionId,
                    Source = new SourceDescriptor
                    {
                        Id = "live-ogc",
                        Protocol = FeatureProtocolIds.OgcFeatures,
                        Locator = new SourceLocator { CollectionId = _server.Options.OgcCollectionId },
                    },
                },
            ],
        };

        var store = CreateStore();
        await store.InitializeAsync();
        var adapter = new GeoPackageSdkOfflineStoreAdapter(store);
        await adapter.EnqueueAsync(new OfflineChangeJournalEntry
        {
            OperationId = $"fs-del-{Guid.NewGuid():N}",
            PackageId = manifest.PackageId,
            SourceId = $"{_server.Options.ServiceId}/{_server.Options.LayerId}",
            Source = FeatureSource(),
            OperationKind = OfflineEditOperationKind.Delete,
            DeleteObjectIds = [featureObjectId],
        });
        await adapter.EnqueueAsync(new OfflineChangeJournalEntry
        {
            OperationId = $"ogc-del-{Guid.NewGuid():N}",
            PackageId = manifest.PackageId,
            SourceId = _server.Options.OgcCollectionId,
            Source = new FeatureSource { CollectionId = _server.Options.OgcCollectionId },
            OperationKind = OfflineEditOperationKind.Delete,
            DeleteIds = [ogcId],
        });

        var featureClient = new SdkFeatureClient(client);
        var engine = new SdkOfflineSyncEngine(
            featureClient,
            featureClient,
            adapter,
            adapter,
            adapter,
            new SdkOfflineSyncEngineOptions(),
            adapter);
        var runner = new SdkOfflineSyncRunner(engine, manifest, adapter);
        await using var orchestrator = new BackgroundSyncOrchestrator(
            runner,
            new AlwaysOnlineConnectivity(),
            new BackgroundSyncOrchestratorOptions { RunImmediately = false });

        var result = await orchestrator.RunOnceIfOnlineAsync();

        Assert.NotNull(result);
        Assert.Equal(2, result.Loaded);
        Assert.Equal(2, result.Succeeded);
        Assert.Equal(0, await store.CountPendingAsync());
    }

    [SkippableFact]
    public async Task LiveImage_MapAndScenePackageDownloaders_FetchServerAssets()
    {
        Skip.IfNot(_server.Enabled, "HONUA_MOBILE_LIVE_SERVER_TESTS not set or fixture sql missing");

        Assert.NotNull(_server.Options.SceneAssetBaseUri);

        var store = CreateStore();
        using var http = CreateHttpClient();
        var mapDownloader = new MapAreaDownloader(http, store);
        var map = await mapDownloader.DownloadAsync(new MapAreaDownloadRequest
        {
            AreaId = "live-image-downtown",
            Name = "Live Image Downtown",
            BoundingBox = new BoundingBox(-158.1250, 21.2600, -157.7000, 21.5200),
            MinZoom = 1,
            MaxZoom = 1,
            OutputDirectory = Path.Combine(_rootDirectory, "maps"),
            Layers =
            [
                new MapLayerDownloadSource
                {
                    LayerKey = _server.Options.LayerId.ToString(CultureInfo.InvariantCulture),
                    SourceUrl = _server.Uri($"/tiles/{_server.Options.LayerId}/1/0/0.mvt").ToString(),
                    ContentType = "application/vnd.mapbox-vector-tile",
                    Required = true,
                },
            ],
        });
        Assert.Equal(1, map.DownloadedLayerCount);
        Assert.True(File.Exists(map.GeoPackagePath));

        var manifest = await CreateLiveSceneManifestAsync(http, _server.Options.SceneAssetBaseUri!);
        var sceneDownloader = new ScenePackageDownloader(http, store);
        var scene = await sceneDownloader.DownloadAsync(new ScenePackageDownloadRequest
        {
            Manifest = manifest,
            AssetBaseUri = _server.Options.SceneAssetBaseUri!,
            OutputDirectory = Path.Combine(_rootDirectory, "scenes"),
            UtcNow = Now,
        });

        Assert.Equal(manifest.Assets.Count, scene.DownloadedAssetCount);
        Assert.Single(await store.ListMapAreasAsync());
        Assert.Single(await store.ListScenePackagesAsync());
    }

    [SkippableFact]
    public async Task LiveImage_Scenes_RoundTrip()
    {
        Skip.IfNot(_server.Enabled, "HONUA_MOBILE_LIVE_SERVER_TESTS not set or fixture sql missing");

        using var client = CreateMobileClient(preferGrpc: false);
        var scenes = await client.Scenes.ListScenesAsync(new HonuaSceneListRequest
        {
            Capabilities = [HonuaSceneCapabilities.ThreeDimensionalTiles],
        });
        Assert.Contains(scenes, scene => scene.Id == _server.Options.SceneId);

        var sceneMetadata = await client.Scenes.GetSceneAsync(_server.Options.SceneId);
        Assert.Equal(_server.Options.SceneId, sceneMetadata.Id);

        var resolved = await client.Scenes.ResolveSceneAsync(_server.Options.SceneId);
        Assert.Equal(_server.Options.SceneId, resolved.SceneId);


    }

    [SkippableFact]
    public async Task LiveImage_AuthRefreshAndExceptionUploads_RoundTrip()
    {
        Skip.IfNot(_server.Enabled, "HONUA_MOBILE_LIVE_SERVER_TESTS not set or fixture sql missing");

        using var authHttp = CreateHttpClient();

        var store = new InMemoryAuthTokenStore();
        await store.WriteAsync(new HonuaAuthToken(
            HonuaAuthScheme.Bearer,
            "expired-access-token",
            "refresh-token",
            DateTimeOffset.UtcNow.AddMinutes(-10)));
        var provider = new RefreshingAuthTokenProvider(
            store,
            authHttp,
            new RefreshingAuthTokenProviderOptions
            {
                RefreshEndpoint = _server.Uri(_server.Options.OAuthRefreshPath),
                RefreshSkew = TimeSpan.FromMinutes(2),
                AllowDevelopmentLoopbackHttp = _server.BaseUri.Scheme == Uri.UriSchemeHttp,
            });

        var token = await provider.GetTokenAsync();
        Assert.NotNull(token);
        Assert.Equal(HonuaAuthScheme.Bearer, token.Scheme);

        await UploadSdkExceptionReportAsync();
        await UploadMauiExceptionReportAsync();
    }

    public void Dispose()
    {
        if (Directory.Exists(_rootDirectory))
        {
            Directory.Delete(_rootDirectory, recursive: true);
        }
    }

    // --- Compatibility-Train conformance helpers ------------------------------
    //
    // Assert a live FeatureServer/OGC response against the shared, pinned
    // geospatial-grpc conformance fixtures (see ConformanceFixtures /
    // FeatureContractConformance). When the fixtures bundle has not been fetched
    // (HONUA_MOBILE_CONFORMANCE_FIXTURES_DIR unset) the structural contract checks
    // still run; the canonical fixture is consulted only to confirm it loads and
    // names the contract, so a developer without the bundle is not blocked.

    private static void AssertFeatureQueryContract(JsonElement live, bool requireFeature)
    {
        var canonical = ConformanceFixtures.Instance.Available
            ? ConformanceFixtures.Instance.FeatureQueryResponse
            : default;
        FeatureContractConformance.AssertFeatureQueryResponse(live, canonical, requireFeature);
    }

    private static void AssertOgcItemsContract(JsonElement live, bool requireFeature)
        => FeatureContractConformance.AssertOgcItemsResponse(live, requireFeature);

    // Project the provider-neutral SDK FeatureQueryResult into the canonical
    // FeatureServer JSON envelope (objectIdFieldName + features[].attributes/geometry)
    // so it can be validated against the same QueryFeaturesResponse contract as the
    // raw REST/gRPC responses.
    private static JsonElement ToFeatureServerJson(FeatureQueryResult result)
    {
        var features = result.Features.Select(feature =>
        {
            var obj = new Dictionary<string, object?>
            {
                ["attributes"] = feature.Attributes.ToDictionary(kvp => kvp.Key, kvp => (object?)kvp.Value),
            };
            if (feature.Geometry is { } geometry)
            {
                obj["geometry"] = geometry;
            }

            return obj;
        }).ToArray();

        var envelope = new Dictionary<string, object?>
        {
            ["objectIdFieldName"] = result.ObjectIdFieldName ?? "OBJECTID",
            ["features"] = features,
        };

        return JsonSerializer.SerializeToElement(envelope, JsonOptions);
    }

    // Project the provider-neutral SDK FeatureQueryResult into a GeoJSON
    // FeatureCollection so the OGC read path can be validated against the OGC items
    // contract.
    private static JsonElement ToOgcFeatureCollectionJson(FeatureQueryResult result)
    {
        var features = result.Features.Select(feature =>
        {
            var obj = new Dictionary<string, object?>
            {
                ["type"] = "Feature",
                ["properties"] = feature.Attributes.ToDictionary(kvp => kvp.Key, kvp => (object?)kvp.Value),
            };
            if (feature.Id is not null)
            {
                obj["id"] = feature.Id;
            }

            if (feature.Geometry is { } geometry)
            {
                obj["geometry"] = geometry;
            }

            return obj;
        }).ToArray();

        var envelope = new Dictionary<string, object?>
        {
            ["type"] = "FeatureCollection",
            ["features"] = features,
        };

        return JsonSerializer.SerializeToElement(envelope, JsonOptions);
    }

    private HttpClient CreateHttpClient()
    {
        var http = new HttpClient();
        ConfigureHttpClient(http);
        return http;
    }

    private void ConfigureHttpClient(HttpClient http)
    {
        http.BaseAddress = _server.BaseUri;
        http.Timeout = TimeSpan.FromSeconds(30);
        if (!string.IsNullOrWhiteSpace(_server.Options.BearerToken))
        {
            http.DefaultRequestHeaders.Authorization =
                new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", _server.Options.BearerToken);
        }
        else if (!string.IsNullOrWhiteSpace(_server.Options.ApiKey))
        {
            http.DefaultRequestHeaders.TryAddWithoutValidation("X-API-Key", _server.Options.ApiKey);
        }
    }

    private HttpClient CreateUnauthenticatedHttpClient()
    {
        return new HttpClient { BaseAddress = _server.BaseUri, Timeout = TimeSpan.FromSeconds(30) };
    }

    private HonuaMobileClient CreateMobileClient(
        bool preferGrpc,
        bool allowRestFallbackOnGrpcFailure = true,
        bool supportsDurableGrpcEditReceipts = false)
    {
        return new HonuaMobileClient(new HttpClient(),
            CreateClientOptions(preferGrpc, allowRestFallbackOnGrpcFailure, supportsDurableGrpcEditReceipts));
    }

    private HonuaMobileClientOptions CreateClientOptions(bool preferGrpc, bool allowRestFallbackOnGrpcFailure,
        bool supportsDurableGrpcEditReceipts = false)
        => new()
        {
            BaseUri = _server.BaseUri,
            GrpcEndpoint = _server.Options.GrpcEndpoint ?? _server.BaseUri,
            ApiKey = _server.Options.ApiKey,
            BearerToken = _server.Options.BearerToken,
            AllowInsecureTransportForDevelopment = _server.BaseUri.Scheme == Uri.UriSchemeHttp,
            PreferGrpcForFeatureQueries = preferGrpc,
            PreferGrpcForFeatureEdits = preferGrpc,
            AllowRestFallbackOnGrpcFailure = allowRestFallbackOnGrpcFailure,
            SupportsDurableGrpcEditReceipts = supportsDurableGrpcEditReceipts,
        };

    private sealed class MissingFeatureAttachmentListHandler(long objectId) : DelegatingHandler(new HttpClientHandler())
    {
        public int MissingResponses { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Method == HttpMethod.Get && request.RequestUri!.AbsolutePath.EndsWith(
                $"/{objectId.ToString(CultureInfo.InvariantCulture)}/attachments", StringComparison.Ordinal))
            {
                MissingResponses++;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            }

            return base.SendAsync(request, cancellationToken);
        }
    }

    private GeoPackageSyncStore CreateStore()
        => new(new GeoPackageSyncStoreOptions
        {
            DatabasePath = Path.Combine(_rootDirectory, $"sync-store-{Guid.NewGuid():N}.gpkg"),
        });

    private FeatureSource FeatureSource()
        => new()
        {
            ServiceId = _server.Options.ServiceId,
            LayerId = _server.Options.LayerId,
        };

    private async Task<long> AddFeatureServerFeatureAsync(HonuaMobileClient client, string suffix)
    {
        var result = await client.ApplyEditsAsync(new FeatureEditRequest
        {
            Source = FeatureSource(),
            Adds = [CreateFeatureServerFeature(suffix)],
            ForceWrite = true,
        });

        Assert.True(result.Succeeded, FormatFeatureEditDiagnostic(result, "AddFeatureServerFeatureAsync"));
        var objectId = Assert.Single(result.AddResults).ObjectId;
        Assert.True(objectId > 0);
        return objectId.Value;
    }

    private async Task DeleteFeatureServerFeatureAsync(HonuaMobileClient client, long objectId)
    {
        var result = await client.ApplyEditsAsync(new FeatureEditRequest
        {
            Source = FeatureSource(),
            DeleteObjectIds = [objectId],
            ForceWrite = true,
        });
        Assert.True(result.Succeeded, FormatFeatureEditDiagnostic(result, "DeleteFeatureServerFeatureAsync"));
    }

    private FeatureEditFeature CreateFeatureServerFeature(string suffix)
    {
        return new FeatureEditFeature
        {
            Attributes = CreateFeatureAttributes(suffix),
            Geometry = JsonSerializer.SerializeToElement(CreateFeatureServerGeometry(), JsonOptions),
        };
    }

    private static Dictionary<string, JsonElement> CreateSdkAttributes(string suffix)
        => CreateFeatureAttributes(suffix);

    private static Dictionary<string, JsonElement> CreateFeatureAttributes(string suffix, long? objectId = null)
    {
        var attributes = new Dictionary<string, JsonElement>
        {
            ["globalid"] = JsonSerializer.SerializeToElement($"mobile-live-{suffix}-{Guid.NewGuid():N}", JsonOptions),
            ["site_name"] = JsonSerializer.SerializeToElement($"Live Image {suffix}", JsonOptions),
            ["status"] = JsonSerializer.SerializeToElement("open", JsonOptions),
            ["priority"] = JsonSerializer.SerializeToElement("normal", JsonOptions),
            ["assigned_to"] = JsonSerializer.SerializeToElement("mobile-live", JsonOptions),
            ["inspection_date"] = JsonSerializer.SerializeToElement("2026-05-06T12:00:00Z", JsonOptions),
            ["sync_version"] = JsonSerializer.SerializeToElement(1, JsonOptions),
            ["offline_action"] = JsonSerializer.SerializeToElement("live-image-test", JsonOptions),
            ["notes"] = JsonSerializer.SerializeToElement($"Created by honua-mobile live image test {suffix}", JsonOptions),
        };

        if (objectId is not null)
        {
            attributes["objectid"] = JsonSerializer.SerializeToElement(objectId.Value, JsonOptions);
        }

        return attributes;
    }

    private static object CreateFeatureServerGeometry()
        => new
        {
            x = -158.0100,
            y = 21.3100,
            spatialReference = new { wkid = 4326 },
        };

    private static object CreateGeoJsonPoint()
        => new
        {
            type = "Point",
            coordinates = new[] { -158.0100, 21.3100 },
        };

    private static long AssertEditSucceeded(JsonDocument document, string resultProperty)
    {
        Assert.True(document.RootElement.TryGetProperty(resultProperty, out var results),
            $"Missing {resultProperty}: {document.RootElement.GetRawText()}");
        Assert.True(results.GetArrayLength() > 0, document.RootElement.GetRawText());
        var result = results[0];
        Assert.True(result.GetProperty("success").GetBoolean(), document.RootElement.GetRawText());

        if (result.TryGetProperty("objectId", out var objectId) && objectId.TryGetInt64(out var id))
        {
            return id;
        }

        if (result.TryGetProperty("objectid", out var objectIdLower) && objectIdLower.TryGetInt64(out var lowerId))
        {
            return lowerId;
        }

        return 0;
    }

    // Captures provider name, top-level error, and per-feature results so live-server
    // failures surface enough context to diagnose contract drift on the next CI run.
    private static string FormatFeatureEditDiagnostic(FeatureEditResponse response, string context)
    {
        static string FormatResults(IReadOnlyList<FeatureEditResult> results)
            => results.Count == 0
                ? "(none)"
                : string.Join(",", results.Select(r =>
                    $"{{id={r.Id ?? "<null>"},oid={r.ObjectId?.ToString(CultureInfo.InvariantCulture) ?? "<null>"},success={r.Succeeded},error={r.Error?.Code?.ToString(CultureInfo.InvariantCulture) ?? "<null>"}/{r.Error?.Message ?? "<null>"}}}"));

        var validation = response.ValidationResults.Count == 0
            ? "(none)"
            : string.Join(",", response.ValidationResults.Select(v => $"{{severity={v.Severity},blocks={v.BlocksApply},rule={v.RuleId ?? "<null>"},message={v.Message}}}"));

        return $"{context} failed. provider={response.ProviderName}; "
            + $"error={response.Error?.Code?.ToString(CultureInfo.InvariantCulture) ?? "<null>"}/{response.Error?.Message ?? "<null>"}; "
            + $"adds={FormatResults(response.AddResults)}; "
            + $"updates={FormatResults(response.UpdateResults)}; "
            + $"deletes={FormatResults(response.DeleteResults)}; "
            + $"validation={validation}";
    }

    private JsonElement CreateOgcFeature(string id, string suffix)
    {
        return JsonSerializer.SerializeToElement(new OgcFeature
        {
            Id = JsonSerializer.SerializeToElement(id, JsonOptions),
            Properties = CreateFeatureAttributes(suffix),
            Geometry = JsonSerializer.SerializeToElement(CreateGeoJsonPoint(), JsonOptions),
        }, JsonOptions);
    }

    private async Task<string> CreateOgcFeatureAsync(HonuaMobileClient client, string suffix)
    {
        var id = $"mobile-live-ogc-{Guid.NewGuid():N}";
        using var created = await client.CreateOgcItemAsync(new OgcCreateItemRequest
        {
            CollectionId = _server.Options.OgcCollectionId,
            Feature = CreateOgcFeature(id, suffix),
        });

        return ReadId(created.RootElement) ?? id;
    }

    private static string? ReadId(JsonElement element)
    {
        if (!element.TryGetProperty("id", out var id))
        {
            return null;
        }

        return id.ValueKind switch
        {
            JsonValueKind.String => id.GetString(),
            JsonValueKind.Number => id.GetRawText(),
            _ => null,
        };
    }

    private OfflineEditOperation CreateFeatureServerDeleteOperation(long objectId)
    {
        return new OfflineEditOperation
        {
            OperationId = $"live-fs-delete-{Guid.NewGuid():N}",
            LayerKey = $"{_server.Options.ServiceId}/{_server.Options.LayerId}",
            TargetCollection = _server.Options.ServiceId,
            OperationType = OfflineOperationType.Delete,
            PayloadJson = JsonSerializer.Serialize(new OfflineOperationPayload
            {
                Protocol = "FeatureServer",
                ServiceId = _server.Options.ServiceId,
                LayerId = _server.Options.LayerId,
                DeleteObjectIds = [objectId],
            }, JsonOptions),
        };
    }

    private OfflineEditOperation CreateOgcDeleteOperation(string featureId)
    {
        return new OfflineEditOperation
        {
            OperationId = $"live-ogc-delete-{Guid.NewGuid():N}",
            LayerKey = _server.Options.OgcCollectionId,
            TargetCollection = _server.Options.OgcCollectionId,
            OperationType = OfflineOperationType.Delete,
            PayloadJson = JsonSerializer.Serialize(new OfflineOperationPayload
            {
                Protocol = "ogc",
                CollectionId = _server.Options.OgcCollectionId,
                FeatureId = featureId,
            }, JsonOptions),
        };
    }

    private async Task<HonuaScenePackageManifest> CreateLiveSceneManifestAsync(HttpClient http, Uri assetBaseUri)
    {
        var metadata = await ReadAssetAsync(http, new Uri(assetBaseUri, "metadata/scene.json"));
        var tileset = await ReadAssetAsync(http, new Uri(assetBaseUri, "tileset.json"));
        var declaredBytes = metadata.Length + tileset.Length;

        return new HonuaScenePackageManifest
        {
            SchemaVersion = HonuaScenePackageManifest.CurrentSchemaVersion,
            PackageId = "live-image-scene-package",
            SceneId = _server.Options.SceneId,
            DisplayName = "Live Image Scene Package",
            EditionGate = HonuaScenePackageEditionGates.Pro,
            ServerRevision = "live-image",
            CreatedAtUtc = Now.AddHours(-1),
            StaleAfterUtc = Now.AddDays(1),
            OfflineUseExpiresAtUtc = Now.AddDays(1),
            AuthExpiresAtUtc = Now.AddHours(1),
            Extent = new HonuaSceneBounds
            {
                MinLongitude = -158.1250,
                MinLatitude = 21.2600,
                MaxLongitude = -157.7000,
                MaxLatitude = 21.5200,
            },
            Lod = new HonuaScenePackageLod
            {
                MinZoom = 12,
                MaxZoom = 17,
                MaxGeometricErrorMeters = 4,
            },
            ByteBudget = new HonuaScenePackageByteBudget
            {
                MaxPackageBytes = declaredBytes + 1024,
                DeclaredBytes = declaredBytes,
            },
            Attribution = ["Honua"],
            Assets =
            [
                CreateAsset("scene-metadata", HonuaScenePackageAssetTypes.SceneMetadata, "metadata/scene.json", metadata),
                CreateAsset("tileset", HonuaScenePackageAssetTypes.ThreeDimensionalTileset, "tileset.json", tileset),
            ],
        };
    }

    private static async Task<byte[]> ReadAssetAsync(HttpClient http, Uri uri)
    {
        using var response = await http.GetAsync(uri);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadAsByteArrayAsync();
    }

    private static HonuaScenePackageAsset CreateAsset(string key, string type, string path, byte[] payload)
        => new()
        {
            Key = key,
            Type = type,
            Role = "metadata",
            Path = path,
            ContentType = path.EndsWith(".json", StringComparison.OrdinalIgnoreCase)
                ? "application/json"
                : "application/octet-stream",
            Bytes = payload.Length,
            Sha256 = HonuaIntegrationServer.Sha256Hex(payload),
            Required = true,
        };

    private async Task UploadSdkExceptionReportAsync()
    {
        var options = new MobileExceptionReportingOptions
        {
            Mode = MobileExceptionReportingMode.ServerUpload,
            QueueDirectory = Path.Combine(_rootDirectory, "app-exceptions"),
            UploadEndpoint = _server.Uri(_server.Options.ExceptionUploadPath),
            UploadInitialBackoff = TimeSpan.Zero,
            UploadMaxBackoff = TimeSpan.Zero,
        };
        var queue = new FileMobileExceptionReportQueue(options);
        var reporter = new LocalMobileExceptionReporter(queue, options);
        using var http = CreateHttpClient();
        var uploader = new HttpMobileExceptionReportUploader(
            http,
            options);
        var worker = new MobileExceptionReportUploadWorker(queue, uploader, options);

        await reporter.ReportAsync(
            new InvalidOperationException("live app exception token=secret"),
            new MobileExceptionReportContext
            {
                Source = "live-image-app",
                Properties = new Dictionary<string, object?> { ["apiKey"] = "secret" },
            });
        await worker.FlushPendingAsync();
        await AssertQueueDrainedAsync(queue);
    }

    private async Task UploadMauiExceptionReportAsync()
    {
        var options = new MobileExceptionReportingOptions
        {
            Mode = MobileExceptionReportingMode.ServerUpload,
            QueueDirectory = Path.Combine(_rootDirectory, "maui-exceptions"),
            UploadEndpoint = _server.Uri(_server.Options.ExceptionUploadPath),
            UploadInitialBackoff = TimeSpan.Zero,
            UploadMaxBackoff = TimeSpan.Zero,
        };
        var queue = new FileMobileExceptionReportQueue(options);
        var reporter = new LocalMobileExceptionReporter(queue, options);
        var uploader = new HttpMobileExceptionReportUploader(CreateHttpClient(), options);
        var worker = new MobileExceptionReportUploadWorker(queue, uploader, options);

        await reporter.ReportAsync(
            new InvalidOperationException("live maui exception token=secret"),
            new MobileExceptionReportContext { Source = "live-image-maui" });
        await worker.FlushPendingAsync();

        await AssertQueueDrainedAsync(queue);
    }

    private static async Task AssertQueueDrainedAsync(IMobileExceptionReportQueue queue)
    {
        var pending = new List<QueuedMobileExceptionReport>();
        await foreach (var report in queue.ReadPendingAsync())
        {
            pending.Add(report);
        }

        Assert.Empty(pending);
    }

    private sealed class AlwaysOnlineConnectivity : IConnectivityStateProvider
    {
        public bool IsOnline => true;

        public event EventHandler? ConnectivityChanged
        {
            add { }
            remove { }
        }
    }
}
