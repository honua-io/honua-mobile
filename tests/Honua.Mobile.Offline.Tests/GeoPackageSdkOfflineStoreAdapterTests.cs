using System.Text.Json;
using Honua.Mobile.Offline.GeoPackage;
using Honua.Sdk.Abstractions.Features;
using Honua.Sdk.Offline.Abstractions;
using SdkOfflineSyncEngine = Honua.Sdk.Offline.OfflineSyncEngine;

namespace Honua.Mobile.Offline.Tests;

public sealed class GeoPackageSdkOfflineStoreAdapterTests : IDisposable
{
    private readonly string _databasePath;

    public GeoPackageSdkOfflineStoreAdapterTests()
    {
        _databasePath = Path.Combine(Path.GetTempPath(), $"honua-sdk-offline-{Guid.NewGuid():N}.gpkg");
    }

    [Theory]
    [InlineData("""{"properties":{"notes":null}}""", null, 42L)]
    [InlineData("null", "007", 42L)]
    [InlineData("null", "parcel-a", null)]
    public async Task ChangeJournal_RestoresMergePatchAndIdentityAfterReopening(string json, string? id, long? objectId)
    {
        using var document = JsonDocument.Parse(json);
        var adapter = new GeoPackageSdkOfflineStoreAdapter(CreateStore());
        await adapter.EnqueueAsync(new OfflineChangeJournalEntry
        {
            OperationId = "patch-1",
            PackageId = "area-1",
            SourceId = "parks",
            Source = new FeatureSource { CollectionId = "parks" },
            OperationKind = OfflineEditOperationKind.Patch,
            Patch = new FeatureEditPatch { Id = id, ObjectId = objectId, Patch = document.RootElement },
            BaseSyncToken = "server-token",
            Metadata = new Dictionary<string, string> { ["formId"] = "inspection" },
        });

        var reopened = new GeoPackageSdkOfflineStoreAdapter(CreateStore());
        var entry = Assert.Single(await reopened.GetPendingAsync("area-1", 10));
        Assert.Equal(OfflineEditOperationKind.Patch, entry.OperationKind);
        Assert.Equal("patch-1", entry.OperationId);
        Assert.Equal("parks", entry.Source.CollectionId);
        Assert.Equal("server-token", entry.BaseSyncToken);
        Assert.Equal("inspection", entry.Metadata["formId"]);
        Assert.Equal(id, entry.Patch!.Id);
        Assert.Equal(objectId, entry.Patch.ObjectId);
        Assert.Equal(json, entry.Patch.Patch.GetRawText());
        Assert.Null(entry.Feature);
        Assert.Empty(entry.DeleteIds);
    }

    [Theory]
    [InlineData("""{"protocol":"ogc","collectionId":"parks","featureId":"parcel-a","PATCH":null}""", true)]
    [InlineData("""{"protocol":"ogc","collectionId":"parks","featureId":"parcel-a"}""", false)]
    public async Task ChangeJournal_RestoresExplicitNullPatchOnlyWhenDocumentIsPresent(string payload, bool hasDocument)
    {
        var store = CreateStore();
        await store.InitializeAsync();
        await store.EnqueueAsync(new OfflineEditOperation
        {
            LayerKey = "sdk-package:area-1:parks",
            TargetCollection = "parks",
            OperationType = OfflineOperationType.Patch,
            PayloadJson = payload,
        });

        var reopened = new GeoPackageSdkOfflineStoreAdapter(CreateStore());
        if (hasDocument)
        {
            var entry = Assert.Single(await reopened.GetPendingAsync("area-1", 10));
            Assert.Equal(JsonValueKind.Null, entry.Patch!.Patch.ValueKind);
        }
        else
        {
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => reopened.GetPendingAsync("area-1", 10));
            Assert.Contains("requires a document", error.Message);
        }
    }

    [Fact]
    public async Task ChangeJournal_RestoresFeatureServerUpdateWithUnrelatedPatchProperty()
    {
        var store = CreateStore();
        await store.InitializeAsync();
        await store.EnqueueAsync(new OfflineEditOperation
        {
            LayerKey = "sdk-package:area-1:parks",
            TargetCollection = "parks",
            OperationType = OfflineOperationType.Update,
            PayloadJson = """{"serviceId":"parks","layerId":1,"patch":{"unused":true},"feature":{"attributes":{"objectid":42,"name":"updated"}}}""",
        });

        var reopened = new GeoPackageSdkOfflineStoreAdapter(CreateStore());
        var entry = Assert.Single(await reopened.GetPendingAsync("area-1", 10));
        Assert.Equal(OfflineEditOperationKind.Update, entry.OperationKind);
        Assert.Null(entry.Patch);
        Assert.Equal("updated", entry.Feature!.Attributes["name"].GetString());
    }

    [Fact]
    public async Task SaveFeaturesAsync_PersistsSdkFeatureRecordsInGeoPackageStore()
    {
        var store = CreateStore();
        var adapter = new GeoPackageSdkOfflineStoreAdapter(store);

        await adapter.SaveFeaturesAsync(new OfflineFeaturePage
        {
            PackageId = "area-1",
            SourceId = "parks",
            Source = CreateSourceDescriptor(),
            Result = new FeatureQueryResult
            {
                ProviderName = "fake",
                ObjectIdFieldName = "objectid",
                Features =
                [
                    new FeatureRecord
                    {
                        Id = "42",
                        Attributes = new Dictionary<string, JsonElement>
                        {
                            ["name"] = JsonSerializer.SerializeToElement("Ala Moana"),
                        },
                    },
                ],
                NumberReturned = 1,
            },
        });

        var features = await store.GetFeaturesAsync("sdk-package:area-1:parks");
        var unpartitionedFeatures = await store.GetFeaturesAsync("parks");

        var featureJson = Assert.Single(features);
        using var document = JsonDocument.Parse(featureJson);
        Assert.Equal(42, document.RootElement.GetProperty("attributes").GetProperty("objectid").GetInt64());
        Assert.Equal("Ala Moana", document.RootElement.GetProperty("attributes").GetProperty("name").GetString());
        Assert.Empty(unpartitionedFeatures);
    }

    [Theory]
    [InlineData("asset_key")]
    [InlineData("ASSET_KEY")]
    public async Task SaveFeaturesAsync_DeletesByDeclaredObjectIdAndPreservesOtherAttributes(string declaredKey)
    {
        var store = CreateStore();
        var adapter = new GeoPackageSdkOfflineStoreAdapter(store);
        await adapter.SaveFeaturesAsync(new OfflineFeaturePage
        {
            PackageId = "area-1",
            SourceId = "parks",
            Source = CreateSourceDescriptor(),
            Result = new FeatureQueryResult
            {
                ProviderName = "fake",
                ObjectIdFieldName = declaredKey,
                Features = [new FeatureRecord
                {
                    Id = "opaque-provider-id",
                    Attributes = new Dictionary<string, JsonElement>
                    {
                        ["asset_key"] = JsonSerializer.SerializeToElement(42),
                        ["OBJECTID"] = JsonSerializer.SerializeToElement("survey-42"),
                    },
                }],
            },
        });

        using var json = JsonDocument.Parse(Assert.Single(await store.GetFeaturesAsync("sdk-package:area-1:parks")));
        Assert.Equal("survey-42", json.RootElement.GetProperty("attributes").GetProperty("OBJECTID").GetString());
        await adapter.DeleteFeaturesAsync("area-1", "parks", [], [42]);
        Assert.Empty(await store.GetFeaturesAsync("sdk-package:area-1:parks"));
    }

    [Fact]
    public async Task SaveFeaturesAsync_PartitionsSameSourceIdByPackage()
    {
        var store = CreateStore();
        var adapter = new GeoPackageSdkOfflineStoreAdapter(store);

        await adapter.SaveFeaturesAsync(CreateFeaturePage("area-1", "parks", "42", "Ala Moana"));
        await adapter.SaveFeaturesAsync(CreateFeaturePage("area-2", "parks", "42", "Kapiolani"));

        var area1Features = await store.GetFeaturesAsync("sdk-package:area-1:parks");
        var area2Features = await store.GetFeaturesAsync("sdk-package:area-2:parks");

        using var area1Document = JsonDocument.Parse(Assert.Single(area1Features));
        using var area2Document = JsonDocument.Parse(Assert.Single(area2Features));
        Assert.Equal("Ala Moana", area1Document.RootElement.GetProperty("attributes").GetProperty("name").GetString());
        Assert.Equal("Kapiolani", area2Document.RootElement.GetProperty("attributes").GetProperty("name").GetString());
    }

    [Fact]
    public async Task SaveFeaturesAsync_WritesTheWholePageInOneBatch()
    {
        var store = new FeatureWriteRecordingStore();
        var adapter = new GeoPackageSdkOfflineStoreAdapter(store);
        await adapter.SaveFeaturesAsync(new OfflineFeaturePage
        {
            PackageId = "area-1",
            SourceId = "parks",
            Source = CreateSourceDescriptor(),
            Result = new FeatureQueryResult
            {
                ProviderName = "fake",
                ObjectIdFieldName = "objectid",
                Features =
                [
                    CreateNamedFeature("41", "Ala Moana"),
                    CreateNamedFeature("42", "Kapiolani"),
                ],
                NumberReturned = 2,
            },
        });

        var batch = Assert.Single(store.FeatureBatches);
        Assert.Equal("sdk-package:area-1:parks", batch.LayerKey);
        Assert.Equal(2, batch.FeatureJsons.Count);
        Assert.Equal(0, store.SingleFeatureWrites);
    }

    [Fact]
    public async Task SaveFeaturesAsync_PreservesSdkSourceSpatialReferenceMetadata()
    {
        var store = CreateStore();
        var adapter = new GeoPackageSdkOfflineStoreAdapter(store);

        await adapter.SaveFeaturesAsync(new OfflineFeaturePage
        {
            PackageId = "area-1",
            SourceId = "meters",
            Source = new SourceDescriptor
            {
                Id = "meters",
                Protocol = FeatureProtocolIds.GeoServicesFeatureService,
                Locator = new SourceLocator { ServiceId = "assets", LayerId = 0 },
                Schema = new SourceSchema { SpatialReference = "EPSG:3857" },
            },
            Result = new FeatureQueryResult
            {
                ProviderName = "fake",
                ObjectIdFieldName = "objectid",
                Features =
                [
                    new FeatureRecord
                    {
                        Id = "42",
                        Attributes = new Dictionary<string, JsonElement>
                        {
                            ["name"] = JsonSerializer.SerializeToElement("Metered"),
                        },
                        Geometry = JsonSerializer.SerializeToElement(new { x = -17566607.5, y = 2425287.9 }),
                    },
                ],
                NumberReturned = 1,
            },
        });

        var metadata = await store.GetFeatureLayerMetadataAsync("sdk-package:area-1:meters");

        Assert.NotNull(metadata);
        Assert.Equal("EPSG:3857", metadata!.CrsIdentifier);
        Assert.Equal(3857, metadata.SrsId);
    }

    [Fact]
    public async Task ChangeJournal_RoundTripsSdkEntriesThroughMobileQueue()
    {
        var store = CreateStore();
        var adapter = new GeoPackageSdkOfflineStoreAdapter(store);

        await adapter.EnqueueAsync(new OfflineChangeJournalEntry
        {
            OperationId = "op-1",
            PackageId = "area-1",
            SourceId = "parks",
            Source = new FeatureSource { CollectionId = "parks" },
            OperationKind = OfflineEditOperationKind.Update,
            Feature = new FeatureEditFeature
            {
                Id = "park-1",
                Attributes = new Dictionary<string, JsonElement>
                {
                    ["name"] = JsonSerializer.SerializeToElement("Updated"),
                },
            },
            BaseSyncToken = "server-token",
            Metadata = new Dictionary<string, string> { ["formId"] = "inspection" },
        });

        var pending = await adapter.GetPendingAsync("area-1", 10);

        var entry = Assert.Single(pending);
        Assert.Equal("op-1", entry.OperationId);
        Assert.Equal("area-1", entry.PackageId);
        Assert.Equal("parks", entry.SourceId);
        Assert.Equal("parks", entry.Source.CollectionId);
        Assert.Equal(OfflineEditOperationKind.Update, entry.OperationKind);
        Assert.Equal("park-1", entry.Feature?.Id);
        Assert.Equal("server-token", entry.BaseSyncToken);
        Assert.Equal("inspection", entry.Metadata["formId"]);

        await adapter.MarkRetryAsync(new OfflineRetryCheckpoint
        {
            OperationId = "op-1",
            PackageId = "area-1",
            SourceId = "parks",
            AttemptCount = 1,
            Reason = "network unavailable",
        });

        Assert.Equal(1, await store.CountPendingAsync());
    }

    [Fact]
    public async Task ChangeJournal_KeepsLegacyEditsPendingWhenNativeSyncStarts()
    {
        var legacy = new GeoPackageSdkOfflineStoreAdapter(CreateStore());
        await legacy.EnqueueAsync(CreateJournalEntry("area-1", "parks", "op-1"));

        var native = new GeoPackageSdkOfflineStoreAdapter(CreateStore(), "account-a");
        await Assert.ThrowsAsync<InvalidOperationException>(() => native.GetPendingAsync("area-1", 10));

        var pending = await legacy.GetPendingAsync("area-1", 10);
        Assert.Equal("op-1", Assert.Single(pending).OperationId);
    }

    [Fact]
    public async Task ChangeJournal_ReplaysNativeEditsOnlyWithinTheirOriginalScope()
    {
        var native = new GeoPackageSdkOfflineStoreAdapter(CreateStore(), "account-a");
        await native.EnqueueAsync(CreateJournalEntry("area-1", "parks", "op-1",
            new FeatureSource { ServiceId = "parks", LayerId = 2 }));

        var otherScope = new GeoPackageSdkOfflineStoreAdapter(CreateStore(), "account-b");
        await Assert.ThrowsAsync<InvalidOperationException>(() => otherScope.GetPendingAsync("area-1", 10));
        var legacy = new GeoPackageSdkOfflineStoreAdapter(CreateStore());
        await Assert.ThrowsAsync<InvalidOperationException>(() => legacy.GetPendingAsync("area-1", 10));

        var reopened = new GeoPackageSdkOfflineStoreAdapter(CreateStore(), "account-a");
        var entry = Assert.Single(await reopened.GetPendingAsync("area-1", 10));
        Assert.Equal("op-1", entry.OperationId);
        Assert.Equal("parks", entry.Source.ServiceId);
        Assert.Equal(2, entry.Source.LayerId);
    }

    [Fact]
    public async Task ChangeJournal_DurablyRecordsProviderIdsWhenAnUploadSucceeds()
    {
        var adapter = new GeoPackageSdkOfflineStoreAdapter(CreateStore());
        await adapter.EnqueueAsync(CreateJournalEntry("area-1", "parks", "op-1"));

        await adapter.MarkUploadedAsync("op-1", new FeatureEditResponse
        {
            UpdateResults =
            [
                new FeatureEditResult { Succeeded = true, Id = "provider-41", ObjectId = 41 },
                new FeatureEditResult { Succeeded = true, ObjectId = 42 },
            ],
        });

        var reopenedStore = CreateStore();
        var acknowledgement = await reopenedStore.GetUploadAcknowledgementAsync("op-1");
        Assert.NotNull(acknowledgement);
        Assert.Equal(["provider-41", "42"], acknowledgement.ServerFeatureIds);
        Assert.Equal(0, await reopenedStore.CountPendingAsync());
    }

    [Fact]
    public async Task OfflineSyncEngine_PersistsProviderIdentifierThroughTheChangeJournal()
    {
        var adapter = new GeoPackageSdkOfflineStoreAdapter(CreateStore());
        await adapter.EnqueueAsync(CreateJournalEntry("area-1", "parks", "op-1"));
        var client = new RecordingFeatureClient(new FeatureEditResponse
        {
            UpdateResults = [new FeatureEditResult { Succeeded = true, Id = "provider-42", ObjectId = 42 }],
        });
        var engine = new SdkOfflineSyncEngine(client, client, adapter, adapter, adapter);

        var sync = await engine.PushAsync("area-1");

        Assert.Equal(1, sync.Succeeded);
        var reopenedStore = CreateStore();
        var acknowledgement = await reopenedStore.GetUploadAcknowledgementAsync("op-1");
        var sdkSupportsUploadReceipts = typeof(IOfflineChangeJournal).GetMethod(nameof(adapter.MarkUploadedAsync)) is not null;
        var requireUploadReceipt = Environment.GetEnvironmentVariable("HONUA_MOBILE_REQUIRE_SDK_UPLOAD_RECEIPTS") == "1";
        if (sdkSupportsUploadReceipts || requireUploadReceipt)
        {
            Assert.NotNull(acknowledgement);
            Assert.Equal(["provider-42"], acknowledgement.ServerFeatureIds);
        }
        else
        {
            Assert.Null(acknowledgement);
        }
        Assert.Equal(0, await reopenedStore.CountPendingAsync());
    }

    [Fact]
    public async Task ChangeJournal_LeavesTheOperationQueuedWhenTheProviderRejectsIt()
    {
        var store = CreateStore();
        var adapter = new GeoPackageSdkOfflineStoreAdapter(store);
        await adapter.EnqueueAsync(CreateJournalEntry("area-1", "parks", "op-1"));

        await Assert.ThrowsAsync<ArgumentException>(() => adapter.MarkUploadedAsync("op-1", new FeatureEditResponse
        {
            UpdateResults = [new FeatureEditResult { Succeeded = false }],
        }));

        Assert.Equal(1, await store.CountPendingAsync());
        Assert.Null(await store.GetUploadAcknowledgementAsync("op-1"));
    }

    [Fact]
    public async Task ChangeJournal_OnlyClaimsEntriesForRequestedPackage()
    {
        var store = CreateStore();
        var adapter = new GeoPackageSdkOfflineStoreAdapter(store);

        await adapter.EnqueueAsync(CreateJournalEntry("area-1", "parks", "op-1"));
        await adapter.EnqueueAsync(CreateJournalEntry("area-2", "parks", "op-2"));

        var area1Pending = await adapter.GetPendingAsync("area-1", 10);
        var area2Pending = await adapter.GetPendingAsync("area-2", 10);

        Assert.Collection(
            area1Pending,
            entry => Assert.Equal("op-1", entry.OperationId));
        Assert.Collection(
            area2Pending,
            entry => Assert.Equal("op-2", entry.OperationId));
    }

    [Fact]
    public async Task CheckpointsAndState_RoundTripThroughSyncCursors()
    {
        var adapter = new GeoPackageSdkOfflineStoreAdapter(CreateStore());

        await adapter.SaveCheckpointAsync(new OfflineSyncCheckpoint
        {
            PackageId = "area-1",
            SourceId = "parks",
            SyncToken = "server-token",
            PulledFeatureCount = 12,
        });

        await adapter.SaveStateAsync(new OfflineSyncState
        {
            PackageId = "area-1",
            SourceId = "parks",
            Phase = OfflineSyncPhase.Completed,
            LastSyncToken = "server-token",
            PendingChangeCount = 3,
        });

        var checkpoint = await adapter.GetCheckpointAsync("area-1", "parks");
        var state = await adapter.GetStateAsync("area-1", "parks");

        Assert.NotNull(checkpoint);
        Assert.Equal("server-token", checkpoint!.SyncToken);
        Assert.Equal(12, checkpoint.PulledFeatureCount);
        Assert.NotNull(state);
        Assert.Equal(OfflineSyncPhase.Completed, state!.Phase);
        Assert.Equal(3, state.PendingChangeCount);
    }

    public void Dispose()
    {
        if (File.Exists(_databasePath))
        {
            File.Delete(_databasePath);
        }
    }

    private GeoPackageSyncStore CreateStore()
        => new(new GeoPackageSyncStoreOptions { DatabasePath = _databasePath, AllowUnencryptedStore = true });

    private static OfflineFeaturePage CreateFeaturePage(string packageId, string sourceId, string featureId, string name)
        => new()
        {
            PackageId = packageId,
            SourceId = sourceId,
            Source = CreateSourceDescriptor(),
            Result = new FeatureQueryResult
            {
                ProviderName = "fake",
                ObjectIdFieldName = "objectid",
                Features = [CreateNamedFeature(featureId, name)],
                NumberReturned = 1,
            },
        };

    private static FeatureRecord CreateNamedFeature(string featureId, string name)
        => new()
        {
            Id = featureId,
            Attributes = new Dictionary<string, JsonElement>
            {
                ["name"] = JsonSerializer.SerializeToElement(name),
            },
        };

    private static OfflineChangeJournalEntry CreateJournalEntry(string packageId, string sourceId, string operationId, FeatureSource? source = null)
        => new()
        {
            OperationId = operationId,
            PackageId = packageId,
            SourceId = sourceId,
            Source = source ?? new FeatureSource { CollectionId = sourceId },
            OperationKind = OfflineEditOperationKind.Update,
            Feature = new FeatureEditFeature
            {
                Id = $"{operationId}-feature",
                Attributes = new Dictionary<string, JsonElement>
                {
                    ["name"] = JsonSerializer.SerializeToElement(operationId),
                },
            },
        };

    private sealed class RecordingFeatureClient(FeatureEditResponse response)
        : IHonuaFeatureQueryClient, IHonuaFeatureEditClient
    {
        public string ProviderName => "receipt-test";

        public FeatureEditCapabilities EditCapabilities { get; } = new();

        public Task<FeatureEditResponse> ApplyEditsAsync(FeatureEditRequest request, CancellationToken cancellationToken)
            => Task.FromResult(response);

        public Task<FeatureQueryResult> QueryAsync(FeatureQueryRequest request, CancellationToken cancellationToken)
            => throw new NotSupportedException();

        public IAsyncEnumerable<FeatureQueryResult> QueryPagesAsync(
            FeatureQueryRequest request, CancellationToken cancellationToken)
            => throw new NotSupportedException();
    }

    private static SourceDescriptor CreateSourceDescriptor()
        => new()
        {
            Id = "parks",
            Protocol = FeatureProtocolIds.OgcFeatures,
            Locator = new SourceLocator { CollectionId = "parks" },
        };

    private sealed class FeatureWriteRecordingStore : IGeoPackageSyncStore
    {
        public List<(string LayerKey, IReadOnlyList<string> FeatureJsons)> FeatureBatches { get; } = [];

        public int SingleFeatureWrites { get; private set; }

        public Task InitializeAsync(CancellationToken ct = default) => Task.CompletedTask;

        public Task UpsertFeatureAsync(string layerKey, string featureJson, CancellationToken ct = default)
        {
            SingleFeatureWrites++;
            return Task.CompletedTask;
        }

        public Task UpsertFeaturesAsync(string layerKey, IReadOnlyList<string> featureJsons, CancellationToken ct = default)
        {
            FeatureBatches.Add((layerKey, featureJsons));
            return Task.CompletedTask;
        }

        public Task EnqueueAsync(OfflineEditOperation operation, CancellationToken ct = default) => throw new NotSupportedException();

        public Task<IReadOnlyList<OfflineEditOperation>> GetPendingAsync(int maxCount, CancellationToken ct = default) => throw new NotSupportedException();

        public Task<int> CountPendingAsync(CancellationToken ct = default) => throw new NotSupportedException();

        public Task MarkSucceededAsync(string operationId, CancellationToken ct = default) => throw new NotSupportedException();

        public Task MarkPendingAsync(string operationId, CancellationToken ct = default) => throw new NotSupportedException();

        public Task MarkFailedAsync(string operationId, string failureReason, bool retryable, CancellationToken ct = default) => throw new NotSupportedException();

        public Task SetSyncCursorAsync(string cursorKey, string cursorValue, CancellationToken ct = default) => throw new NotSupportedException();

        public Task<string?> GetSyncCursorAsync(string cursorKey, CancellationToken ct = default) => throw new NotSupportedException();

        public Task UpsertMapAreaAsync(MapAreaPackage mapArea, CancellationToken ct = default) => throw new NotSupportedException();

        public Task<IReadOnlyList<MapAreaPackage>> ListMapAreasAsync(CancellationToken ct = default) => throw new NotSupportedException();

        public Task UpsertScenePackageAsync(ScenePackageRecord scenePackage, CancellationToken ct = default) => throw new NotSupportedException();

        public Task<IReadOnlyList<ScenePackageRecord>> ListScenePackagesAsync(CancellationToken ct = default) => throw new NotSupportedException();

        public Task DeleteScenePackageAsync(string packageId, CancellationToken ct = default) => throw new NotSupportedException();

        public Task DeleteFeatureAsync(string layerKey, long objectId, CancellationToken ct = default) => throw new NotSupportedException();

        public Task<IReadOnlyList<string>> GetFeaturesAsync(string layerKey, CancellationToken ct = default) => throw new NotSupportedException();
    }
}
