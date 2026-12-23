// Copyright (c) Honua, Inc. and contributors.
// Licensed under the Apache License, Version 2.0. See the LICENSE file in the repository root.

using System.Runtime.CompilerServices;
using System.Text;
using Honua.Mobile.Offline.GeoPackage;
using Honua.Mobile.Offline.Sync;
using Honua.Sdk.Abstractions.Features;
using Honua.Sdk.Offline.Abstractions;
using Microsoft.Data.Sqlite;
using SdkOfflineSyncEngine = Honua.Sdk.Offline.OfflineSyncEngine;

namespace Honua.Mobile.Offline.Tests;

public sealed class EncryptedGeoPackageSyncStoreTests : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"honua-encrypted-{Guid.NewGuid():N}.gpkg");

    [Fact]
    public async Task EncryptedQueue_SurvivesReopen_WithoutPlaintextPayload()
    {
        const string payload = "sensitive-field-observation-do-not-store-in-plaintext";
        var store = CreateStore("test-only-encryption-key");
        await store.InitializeAsync();
        await store.EnqueueAsync(new OfflineEditOperation
        {
            OperationId = "encrypted-op",
            LayerKey = "assets",
            TargetCollection = "assets",
            OperationType = OfflineOperationType.Add,
            PayloadJson = $"{{\"note\":\"{payload}\"}}",
        });

        var reopened = CreateStore("test-only-encryption-key");
        await reopened.InitializeAsync();
        var operation = Assert.Single(await reopened.GetPendingAsync(10));
        Assert.Equal("encrypted-op", operation.OperationId);
        Assert.Contains(payload, operation.PayloadJson, StringComparison.Ordinal);
        var bytes = await File.ReadAllBytesAsync(_path);
        Assert.False(bytes.AsSpan().StartsWith("SQLite format 3"u8));
        Assert.DoesNotContain(payload, Encoding.UTF8.GetString(bytes), StringComparison.Ordinal);
    }

    [Fact]
    public async Task EncryptedQueue_SyncAfterReopen_DoesNotUploadAgain()
    {
        var manifest = new OfflinePackageManifest
        {
            PackageId = "encrypted-pkg",
            DisplayName = "Encrypted Test",
            Version = "1",
            Sources =
            [
                new OfflineSourceDescriptor
                {
                    SourceId = "assets",
                    Source = new SourceDescriptor
                    {
                        Id = "assets",
                        Protocol = FeatureProtocolIds.GeoServicesFeatureService,
                        Locator = new SourceLocator { ServiceId = "assets", LayerId = 0 },
                    },
                },
            ],
        };

        var store = CreateStore("persisted-key");
        await store.InitializeAsync();
        var adapter = new GeoPackageSdkOfflineStoreAdapter(store);
        await adapter.EnqueueAsync(new OfflineChangeJournalEntry
        {
            OperationId = "upload-once",
            PackageId = manifest.PackageId,
            SourceId = "assets",
            Source = new FeatureSource { ServiceId = "assets", LayerId = 0 },
            OperationKind = OfflineEditOperationKind.Add,
            Feature = new FeatureEditFeature { Id = "upload-once" },
        });

        var featureClient = new RecordingSdkFeatureClient();
        var firstAdapter = new GeoPackageSdkOfflineStoreAdapter(CreateStore("persisted-key"));
        var firstRun = await new SdkOfflineSyncRunner(
            new SdkOfflineSyncEngine(featureClient, featureClient, firstAdapter, firstAdapter, firstAdapter, null, firstAdapter),
            manifest,
            firstAdapter).SyncAsync();
        var secondAdapter = new GeoPackageSdkOfflineStoreAdapter(CreateStore("persisted-key"));
        var secondRun = await new SdkOfflineSyncRunner(
            new SdkOfflineSyncEngine(featureClient, featureClient, secondAdapter, secondAdapter, secondAdapter, null, secondAdapter),
            manifest,
            secondAdapter).SyncAsync();

        Assert.Equal(1, firstRun.Succeeded);
        Assert.Equal(0, firstRun.Failed);
        Assert.Equal(0, secondRun.Loaded);
        Assert.Equal(1, featureClient.EditCallCount);
    }

    [Fact]
    public async Task EncryptedStore_RetainsUploadAcknowledgementAcrossReopen()
    {
        var store = CreateStore("acknowledgement-key");
        await store.InitializeAsync();
        await store.EnqueueAsync(new OfflineEditOperation
        {
            OperationId = "encrypted-ack",
            LayerKey = "assets",
            TargetCollection = "assets",
            OperationType = OfflineOperationType.Add,
            PayloadJson = "{}",
        });

        await store.MarkUploadedAsync("encrypted-ack", ["server-7"]);

        var reopened = CreateStore("acknowledgement-key");
        await reopened.InitializeAsync();
        Assert.Equal(0, await reopened.CountPendingAsync());
        Assert.Equal(["server-7"], (await reopened.GetUploadAcknowledgementAsync("encrypted-ack"))!.ServerFeatureIds);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("incorrect-key")]
    public async Task EncryptedQueue_RejectsMissingOrWrongKey_WithoutDamagingData(string? incorrectKey)
    {
        var store = CreateStore("correct-key");
        await store.InitializeAsync();
        await store.EnqueueAsync(new OfflineEditOperation
        {
            OperationId = "preserved-op",
            LayerKey = "assets",
            TargetCollection = "assets",
            OperationType = OfflineOperationType.Add,
            PayloadJson = "{\"note\":\"preserve pending data\"}",
        });
        await Assert.ThrowsAsync<OfflineStoreKeyException>(() => CreateStore(incorrectKey).InitializeAsync());
        var recovered = CreateStore("correct-key");
        await recovered.InitializeAsync();
        Assert.Equal("preserved-op", Assert.Single(await recovered.GetPendingAsync(10)).OperationId);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void EmptyKey_IsRejectedBeforeCreatingDatabase(string key)
    {
        Assert.Throws<ArgumentException>(() => CreateStore(key));
        Assert.False(File.Exists(_path));
    }

    [Fact]
    public async Task EncryptedStore_ReusesPooledConnectionAcrossSequentialOperations()
    {
        await using var store = CreateStore("reuse-key");
        await store.InitializeAsync();

        for (var i = 0; i < 25; i++)
        {
            await store.SetSyncCursorAsync($"cursor-{i}", $"value-{i}");
            var value = await store.GetSyncCursorAsync($"cursor-{i}");
            Assert.Equal($"value-{i}", value);
        }

        Assert.Equal(1, store.ConnectionFactory.CreatedConnectionCount);
        Assert.Equal(1, store.ConnectionFactory.PooledConnectionCount);
    }

    [Fact]
    public async Task PlaintextStore_ReusesPooledConnectionAcrossSequentialOperations()
    {
        await using var store = CreateStore(null);
        await store.InitializeAsync();

        for (var i = 0; i < 25; i++)
        {
            await store.SetSyncCursorAsync($"cursor-{i}", $"value-{i}");
            Assert.Equal($"value-{i}", await store.GetSyncCursorAsync($"cursor-{i}"));
        }

        Assert.Equal(1, store.ConnectionFactory.CreatedConnectionCount);
        Assert.Equal(1, store.ConnectionFactory.PooledConnectionCount);
    }

    [Fact]
    public async Task EncryptedStore_SupportsConcurrentAccessAndDisposesCleanlyBeforeReopen()
    {
        await using (var store = CreateStore("concurrent-key"))
        {
            await store.InitializeAsync();

            var tasks = Enumerable.Range(0, 16).Select(async index =>
            {
                await store.EnqueueAsync(new OfflineEditOperation
                {
                    OperationId = $"concurrent-op-{index}",
                    LayerKey = $"layer-{index % 4}",
                    TargetCollection = "assets",
                    OperationType = OfflineOperationType.Add,
                    PayloadJson = $"{{\"index\":{index}}}",
                });
                _ = await store.CountPendingAsync();
            });

            await Task.WhenAll(tasks);

            Assert.Equal(16, await store.CountPendingAsync());
            Assert.InRange(store.ConnectionFactory.PooledConnectionCount, 1, 8);
        }

        await using var disposedStore = CreateStore("concurrent-key");
        await disposedStore.InitializeAsync();
        await disposedStore.DisposeAsync();

        Assert.Equal(0, disposedStore.ConnectionFactory.PooledConnectionCount);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => disposedStore.CountPendingAsync());

        await using var reopened = CreateStore("concurrent-key");
        Assert.Equal(16, await reopened.CountPendingAsync());
    }

    [Fact]
    public async Task EncryptedStore_OpensExistingPassphraseEncryptedDatabase_AndReusesConnection()
    {
        const string key = "legacy-passphrase-key";
        var rawConnectionString = new SqliteConnectionStringBuilder
        {
            DataSource = _path,
            Password = key,
            Pooling = false,
        }.ToString();

        await using (var rawConnection = new SqliteConnection(rawConnectionString))
        {
            await rawConnection.OpenAsync();
            await using var cmd = rawConnection.CreateCommand();
            cmd.CommandText = "CREATE TABLE legacy_marker (id INTEGER PRIMARY KEY); INSERT INTO legacy_marker VALUES (1);";
            await cmd.ExecuteNonQueryAsync();
        }

        await using var store = CreateStore(key);
        await store.InitializeAsync();
        await store.SetSyncCursorAsync("migrated", "ok");
        Assert.Equal("ok", await store.GetSyncCursorAsync("migrated"));
        Assert.Equal(1, store.ConnectionFactory.CreatedConnectionCount);
    }

    [Fact]
    public async Task LeaseConnection_InvalidatedOrUncommittedTransaction_IsNotReturnedToPool()
    {
        await using var factory = new OfflineSqliteConnectionFactory(new GeoPackageSyncStoreOptions
        {
            DatabasePath = _path,
            EncryptionKey = "lease-safety-key",
        });

        await using (var lease = await factory.LeaseConnectionAsync())
        {
            await OfflineSqliteConnectionFactory.ExecuteTransactionCommandAsync(lease.Connection, "BEGIN IMMEDIATE;", CancellationToken.None);
            // Intentionally omit COMMIT/ROLLBACK to simulate an abandoned transaction.
        }

        Assert.Equal(0, factory.PooledConnectionCount);

        await using (var lease = await factory.LeaseConnectionAsync())
        {
            lease.Invalidate();
        }

        Assert.Equal(0, factory.PooledConnectionCount);

        await using (var healthyLease = await factory.LeaseConnectionAsync())
        {
            await using var cmd = healthyLease.Connection.CreateCommand();
            cmd.CommandText = "SELECT 1;";
            Assert.Equal(1L, await cmd.ExecuteScalarAsync());
        }

        Assert.Equal(1, factory.PooledConnectionCount);
        Assert.Equal(3, factory.CreatedConnectionCount);
    }

    [Fact]
    public async Task SyncQueue_Initialize_CreatesLayerKeyIndex()
    {
        await using var store = CreateStore("index-check-key");
        await store.InitializeAsync();

        await using var lease = await store.ConnectionFactory.LeaseConnectionAsync();
        await using var command = lease.Connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'index' AND name = 'idx_honua_sync_queue_layer_key';";
        Assert.Equal(1L, await command.ExecuteScalarAsync());
    }

    private GeoPackageSyncStore CreateStore(string? key) => new(new GeoPackageSyncStoreOptions
    {
        DatabasePath = _path,
        EncryptionKey = key,
        AllowUnencryptedStore = key is null,
    });

    private sealed class RecordingSdkFeatureClient : IHonuaFeatureQueryClient, IHonuaFeatureEditClient
    {
        public string ProviderName => "stub";

        public FeatureEditCapabilities EditCapabilities => new() { SupportsAdds = true, SupportsUpdates = true, SupportsDeletes = true };

        public int EditCallCount { get; private set; }

        public Task<FeatureQueryResult> QueryAsync(FeatureQueryRequest request, CancellationToken cancellationToken = default)
            => Task.FromResult(new FeatureQueryResult { Features = [] });

        public async IAsyncEnumerable<FeatureQueryResult> QueryPagesAsync(
            FeatureQueryRequest request,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            yield return new FeatureQueryResult { Features = [] };
            await Task.CompletedTask;
        }

        public Task<FeatureEditResponse> ApplyEditsAsync(FeatureEditRequest request, CancellationToken cancellationToken = default)
        {
            EditCallCount++;
            return Task.FromResult(new FeatureEditResponse
            {
                ProviderName = "stub",
                AddResults = [new FeatureEditResult { Succeeded = true, ObjectId = 1 }],
            });
        }
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        foreach (var suffix in new[] { "", "-wal", "-shm" })
        {
            File.Delete(_path + suffix);
        }
    }
}
