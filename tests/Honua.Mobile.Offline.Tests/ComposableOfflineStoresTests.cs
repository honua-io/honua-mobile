// Copyright (c) Honua, Inc. and contributors.
// Licensed under the Apache License, Version 2.0. See the LICENSE file in the repository root.

using Honua.Mobile.Offline.GeoPackage;
using Honua.Sdk.Abstractions.Features;
using Honua.Sdk.Geometry;
using Xunit;

namespace Honua.Mobile.Offline.Tests;

public sealed class ComposableOfflineStoresTests
{
    [Fact]
    public async Task OfflineDocumentOutboxStore_StandaloneLifecycle_SupportsCasAndEncryptedReopen()
    {
        var dbPath = CreateTempDbPath("doc-outbox");
        try
        {
            var options = new GeoPackageSyncStoreOptions
            {
                DatabasePath = dbPath,
                EncryptionKey = "composable-store-test-key-v1",
            };

            var store = new OfflineDocumentOutboxStore(options);
            await store.InitializeAsync();

            var draft = new OfflineDocument("rec-1", """{"status":"draft"}""");
            Assert.True(await store.CompareExchangeDocumentAsync("records", draft, expectedJson: null));
            Assert.False(await store.CompareExchangeDocumentAsync("records", draft, expectedJson: null));

            var queuedDoc = new OfflineDocument("rec-1", """{"status":"queued"}""");
            Assert.True(await store.EnqueueOperationAsync(
                "records",
                "op-1",
                queuedDoc,
                """{"action":"create"}""",
                expectedDocumentJson: draft.Json));

            var claim = await store.ClaimOperationAsync("records", "rec-1", TimeSpan.FromMinutes(5));
            Assert.NotNull(claim);
            Assert.Equal("op-1", claim.OperationId);

            // Second concurrent claim must be rejected while lease is held.
            Assert.Null(await store.ClaimOperationAsync("records", "rec-1", TimeSpan.FromMinutes(5)));

            var syncedDoc = new OfflineDocument("rec-1", """{"status":"synced"}""");
            Assert.True(await store.CompleteOperationAsync(
                "records",
                claim,
                syncedDoc,
                expectedDocumentJson: queuedDoc.Json,
                OfflineOperationDisposition.Succeeded));

            // Reopen via composite GeoPackageSyncStore facade with the same SQLCipher key.
            var facade = new GeoPackageSyncStore(options);
            var loaded = await facade.LoadDocumentAsync("records", "rec-1");
            Assert.NotNull(loaded);
            Assert.Equal(syncedDoc.Json, loaded.Json);
        }
        finally
        {
            DeleteDbArtifacts(dbPath);
        }
    }

    [Fact]
    public async Task NativeReplicaFeatureStore_StandaloneSpatialIndexAndCrsCheck_InteropsWithFacade()
    {
        var dbPath = CreateTempDbPath("feature-store");
        try
        {
            var factory = new OfflineSqliteConnectionFactory(new GeoPackageSyncStoreOptions
            {
                DatabasePath = dbPath,
                AllowUnencryptedStore = true,
            });
            var featureStore = new NativeReplicaFeatureStore(factory);
            await featureStore.InitializeAsync();

            await featureStore.UpsertFeaturesAsync(
                "hydrants",
                [
                    """{"attributes":{"OBJECTID":1,"name":"North"},"geometry":{"x":-122.33,"y":47.62,"spatialReference":{"wkid":4326}}}""",
                    """{"attributes":{"OBJECTID":2,"name":"South"},"geometry":{"x":-122.30,"y":47.55,"spatialReference":{"wkid":4326}}}""",
                ]);

            var metadata = await featureStore.GetFeatureLayerMetadataAsync("hydrants");
            Assert.NotNull(metadata);
            Assert.Equal("EPSG:4326", metadata.CrsIdentifier);

            var northOnly = await featureStore.GetFeaturesAsync(
                "hydrants",
                new GeographicBoundingBox(-122.35, 47.60, -122.31, 47.65));
            Assert.Single(northOnly);
            Assert.Contains("\"North\"", northOnly[0], StringComparison.Ordinal);

            // Mismatched CRS query must throw GeoPackageStorageException.
            await Assert.ThrowsAsync<GeoPackageStorageException>(() =>
                featureStore.GetFeaturesAsync(
                    "hydrants",
                    new FeatureBoundingBox
                    {
                        MinX = -13620000,
                        MinY = 6040000,
                        MaxX = -13610000,
                        MaxY = 6050000,
                        Crs = "EPSG:3857",
                    }));

            // Verify facade reads the exact same features.
            var facade = new GeoPackageSyncStore(factory.Options);
            var all = await facade.GetFeaturesAsync("hydrants");
            Assert.Equal(2, all.Count);
        }
        finally
        {
            DeleteDbArtifacts(dbPath);
        }
    }

    [Fact]
    public async Task OfflineCatalogAndSyncQueueStores_ShareFactoryCleanly()
    {
        var dbPath = CreateTempDbPath("catalog-queue");
        try
        {
            var factory = new OfflineSqliteConnectionFactory(new GeoPackageSyncStoreOptions
            {
                DatabasePath = dbPath,
                AllowUnencryptedStore = true,
            });
            var catalog = new OfflineCatalogStore(factory);
            var queue = new OfflineSyncQueueStore(factory);
            await catalog.InitializeAsync();
            await queue.InitializeAsync();

            await catalog.SetSyncCursorAsync("layer:1", "cursor-v2");
            Assert.Equal("cursor-v2", await catalog.GetSyncCursorAsync("layer:1"));

            await catalog.UpsertMapAreaAsync(new MapAreaPackage
            {
                AreaId = "area-1",
                Name = "Downtown",
                BoundingBox = new GeographicBoundingBox(-122.4, 47.5, -122.2, 47.7),
                MinZoom = 10,
                MaxZoom = 16,
                GeoPackagePath = dbPath,
                UpdatedAtUtc = DateTimeOffset.UtcNow,
            });

            var areas = await catalog.ListMapAreasAsync();
            Assert.Single(areas);
            Assert.Equal("Downtown", areas[0].Name);

            await queue.EnqueueAsync(new OfflineEditOperation
            {
                OperationId = "edit-1",
                LayerKey = "hydrants",
                TargetCollection = "hydrants",
                OperationType = OfflineOperationType.Add,
                PayloadJson = """{"attributes":{"OBJECTID":-1}}""",
                Priority = 1,
            });

            Assert.Equal(1, await queue.CountPendingAsync());
            var claimed = await queue.GetPendingAsync(5);
            Assert.Single(claimed);

            await queue.MarkUploadedAsync("edit-1", ["42"]);
            var ack = await queue.GetUploadAcknowledgementAsync("edit-1");
            Assert.NotNull(ack);
            Assert.Equal(["42"], ack.ServerFeatureIds);
            Assert.Equal(0, await queue.CountPendingAsync());
        }
        finally
        {
            DeleteDbArtifacts(dbPath);
        }
    }

    private static string CreateTempDbPath(string prefix)
        => Path.Combine(Path.GetTempPath(), $"honua-mobile-{prefix}-{Guid.NewGuid():N}.gpkg");

    private static void DeleteDbArtifacts(string dbPath)
    {
        foreach (var path in new[] { dbPath, $"{dbPath}-wal", $"{dbPath}-shm" })
        {
            if (File.Exists(path))
            {
                try
                {
                    File.Delete(path);
                }
                catch
                {
                    // Best-effort cleanup of temp test file.
                }
            }
        }
    }
}
