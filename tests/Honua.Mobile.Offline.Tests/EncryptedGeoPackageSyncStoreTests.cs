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
            manifest).SyncAsync();
        var secondAdapter = new GeoPackageSdkOfflineStoreAdapter(CreateStore("persisted-key"));
        var secondRun = await new SdkOfflineSyncRunner(
            new SdkOfflineSyncEngine(featureClient, featureClient, secondAdapter, secondAdapter, secondAdapter, null, secondAdapter),
            manifest).SyncAsync();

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
        await Assert.ThrowsAsync<SqliteException>(() => CreateStore(incorrectKey).InitializeAsync());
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

    private GeoPackageSyncStore CreateStore(string? key) => new(new GeoPackageSyncStoreOptions
    {
        DatabasePath = _path,
        EncryptionKey = key,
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
