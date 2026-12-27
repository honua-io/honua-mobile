using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Honua.Mobile.Offline.GeoPackage;
using Honua.Mobile.Offline.ScenePackages;
using Honua.Mobile.Offline.Sync;
using Honua.Sdk.Abstractions.Scenes;
using NetTopologySuite.Geometries;

namespace Honua.Mobile.Offline.Tests;

public sealed class OfflineAuditRegressionTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 4, 28, 12, 0, 0, TimeSpan.Zero);
    private readonly string _rootDirectory;

    public OfflineAuditRegressionTests()
    {
        _rootDirectory = Path.Combine(Path.GetTempPath(), $"honua-offline-audit-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_rootDirectory);
    }

    public void Dispose()
    {
        if (Directory.Exists(_rootDirectory))
        {
            Directory.Delete(_rootDirectory, recursive: true);
        }
    }

    [Fact]
    public async Task OfflineDocumentOutboxStore_ConcurrentWalWrites_DoNotFailWithSqliteBusy()
    {
        var dbPath = Path.Combine(_rootDirectory, "outbox-concurrent.gpkg");
        var options = new GeoPackageSyncStoreOptions
        {
            DatabasePath = dbPath,
            AllowUnencryptedStore = true,
        };

        await using var initStore = new OfflineDocumentOutboxStore(options);
        await initStore.InitializeAsync();

        var tasks = Enumerable.Range(0, 16).Select(async index =>
        {
            await using var store = new OfflineDocumentOutboxStore(options);
            var docId = $"doc-{index}";
            var opId = $"op-{index}";
            var initial = new OfflineDocument(docId, $$$"""{"v":1,"i":{{{index}}}}""");
            Assert.True(await store.EnqueueOperationAsync("inspections", opId, initial, """{"op":"create"}""", expectedDocumentJson: null));

            var claim = await store.ClaimOperationAsync("inspections", docId, TimeSpan.FromMinutes(1));
            Assert.NotNull(claim);

            var updated = new OfflineDocument(docId, $$$"""{"v":2,"i":{{{index}}}}""");
            Assert.True(await store.CompleteOperationAsync(
                "inspections",
                claim!,
                updated,
                initial.Json,
                OfflineOperationDisposition.Succeeded));
        });

        await Task.WhenAll(tasks);

        var loaded = await initStore.LoadDocumentsAsync("inspections");
        Assert.Equal(16, loaded.Count);
    }

    [Fact]
    public async Task NativeReplicaFeatureStore_NullAndNonNumericJsonFields_DoNotThrow()
    {
        var store = CreateGeoPackageStore("null-json.gpkg");
        await store.InitializeAsync();

        // Null latestWkid, null x/y, null OBJECTID falling back to FID, null bbox elements, antimeridian bbox.
        var features = new[]
        {
            """{"attributes":{"OBJECTID":null,"FID":1,"name":"null-oid"},"geometry":{"x":null,"y":null,"spatialReference":{"wkid":3857,"latestWkid":null}}}""",
            """{"attributes":{"OBJECTID":2,"name":"antimeridian"},"bbox":[170.0,-10.0,-170.0,10.0],"geometry":{"type":"Point","coordinates":[175.0,0.0]},"crs":"https://www.opengis.net/def/crs/EPSG/0/4326"}""",
            """{"attributes":{"OBJECTID":3,"name":"null-bbox"},"bbox":[null,0,1,1],"geometry":{"type":"Point","coordinates":[-157.8,21.3]}}""",
            """{"attributes":{"OBJECTID":4,"name":"inverted-envelope"},"geometry":{"xmin":10,"ymin":10,"xmax":5,"ymax":5}}""",
            """{"attributes":{"OBJECTID":5,"name":"non-numeric-point"},"geometry":{"type":"Point","coordinates":["bad",null]}}""",
        };

        foreach (var feature in features)
        {
            await store.UpsertFeatureAsync("hydrants", feature);
        }

        var stored = await store.GetFeaturesAsync("hydrants");
        Assert.Equal(5, stored.Count);
    }

    [Theory]
    [InlineData("http://www.opengis.net/def/crs/EPSG/0/3857", 3857)]
    [InlineData("https://www.opengis.net/def/crs/EPSG/0/3857", 3857)]
    [InlineData("urn:ogc:def:crs:EPSG::3857", 3857)]
    [InlineData("urn:ogc:def:crs:EPSG:6.3:3857", 3857)]
    [InlineData("EPSG:3857", 3857)]
    public async Task NativeReplicaFeatureStore_StringCrsVariants_AreRecognized(string crsValue, int expectedEpsg)
    {
        var store = CreateGeoPackageStore($"crs-{Guid.NewGuid():N}.gpkg");
        await store.InitializeAsync();

        var featureJson = JsonSerializer.Serialize(new
        {
            attributes = new { OBJECTID = 10, name = "projected" },
            crs = crsValue,
            geometry = new { type = "Point", coordinates = new[] { -17566000.0, 2427000.0 } },
        });

        await store.UpsertFeatureAsync("layer-crs", featureJson);

        Assert.True(NativeReplicaFeatureStore.TryExtractEpsgCode(crsValue, out var parsedEpsg));
        Assert.Equal(expectedEpsg, parsedEpsg);
        Assert.Single(await store.GetFeaturesAsync("layer-crs"));
    }

    [Theory]
    [InlineData("EPSG:0")]
    [InlineData("EPSG:-4326")]
    [InlineData("https://www.opengis.net/def/crs/EPSG/0/0")]
    [InlineData("urn:ogc:def:crs:EPSG::0")]
    [InlineData("OGC:CRS84")]
    public void NativeReplicaFeatureStore_InvalidOrNonEpsgCrs_ReturnsFalseFromTryExtractEpsgCode(string crsValue)
    {
        Assert.False(NativeReplicaFeatureStore.TryExtractEpsgCode(crsValue, out _));
    }

    [Fact]
    public void GeoPackageBinaryGeometry_TryDecode_RejectsCorruptWkbUnsupportedVersionAndExtendedFlag()
    {
        var validPoint = GeoPackageBinaryGeometry.Encode(new Point(-157.85, 21.30), 4326);
        Assert.True(GeoPackageBinaryGeometry.TryDecode(validPoint, out var header, out var geometry));
        Assert.Equal(4326, header.SrsId);
        Assert.IsType<Point>(geometry);

        // Corrupt WKB body after valid GP header.
        var corruptWkb = (byte[])validPoint.Clone();
        corruptWkb[header.HeaderByteLength] = 0xFF; // invalid byte order
        corruptWkb[header.HeaderByteLength + 1] = 0xFF;
        Assert.False(GeoPackageBinaryGeometry.TryDecode(corruptWkb, out _, out var corruptGeometry));
        Assert.Null(corruptGeometry);

        // Truncated WKB body.
        var truncatedWkb = validPoint[..(header.HeaderByteLength + 3)];
        Assert.False(GeoPackageBinaryGeometry.TryDecode(truncatedWkb, out _, out var truncatedGeometry));
        Assert.Null(truncatedGeometry);

        // Unsupported version byte.
        var badVersion = (byte[])validPoint.Clone();
        badVersion[2] = 0x01;
        Assert.False(GeoPackageBinaryGeometry.TryDecode(badVersion, out _, out _));

        // Extended GeoPackageBinary flag (bit 5).
        var extendedFlag = (byte[])validPoint.Clone();
        extendedFlag[3] |= 0x20;
        Assert.False(GeoPackageBinaryGeometry.TryDecode(extendedFlag, out _, out _));

        // Deterministic byte-fuzz pass: TryDecode must never throw on arbitrary or mutated blobs.
        var rng = new Random(1337);
        for (var i = 0; i < 250; i++)
        {
            byte[] candidate;
            if (i % 2 == 0)
            {
                candidate = new byte[rng.Next(0, 96)];
                rng.NextBytes(candidate);
                if (candidate.Length >= 4 && i % 4 == 0)
                {
                    candidate[0] = GeoPackageBinaryGeometry.MagicByte0;
                    candidate[1] = GeoPackageBinaryGeometry.MagicByte1;
                    candidate[2] = GeoPackageBinaryGeometry.HeaderVersion;
                }
            }
            else
            {
                var length = rng.Next(1, validPoint.Length + 1);
                candidate = validPoint[..length].ToArray();
                var flipIndex = rng.Next(candidate.Length);
                candidate[flipIndex] ^= (byte)rng.Next(1, 256);
            }

            _ = GeoPackageBinaryGeometry.TryDecode(candidate, out _, out _);
        }
    }

    [Fact]
    public async Task GeoPackageSdkOfflineStoreAdapter_DuplicateJsonKeysAndNullObjectId_DoNotCrash()
    {
        var store = CreateGeoPackageStore("adapter-dups.gpkg");
        await store.InitializeAsync();
        var adapter = new GeoPackageSdkOfflineStoreAdapter(store);

        // Enqueue a raw edit with duplicate JSON attribute keys and null lowercase objectid.
        await store.EnqueueAsync(new OfflineEditOperation
        {
            OperationId = "dup-op-1",
            LayerKey = "sdk-package:pkg-1:hydrants",
            TargetCollection = "water/0",
            OperationType = OfflineOperationType.Update,
            PayloadJson = """
            {
                "serviceId": "water",
                "layerId": 0,
                "feature": {
                    "attributes": {
                        "status": "old",
                        "status": "new",
                        "objectid": null,
                        "OBJECTID": 77
                    }
                }
            }
            """,
        });

        var pending = await adapter.GetPendingAsync("pkg-1", 10);
        var operation = Assert.Single(pending);
        Assert.NotNull(operation.Feature);
        Assert.Equal(77, operation.Feature!.ObjectId);
        Assert.Equal("new", operation.Feature.Attributes["status"].GetString());
    }

    [Fact]
    public async Task BackgroundPrefetchScheduler_CancelCallbackReenteringScheduler_DoesNotDeadlockOrThrow()
    {
        await using var scheduler = new BackgroundPrefetchScheduler();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var callbackObserved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var workItem = new DelegatePrefetchWorkItem("item-1", async ct =>
        {
            using var registration = ct.Register(() =>
            {
                // Accessing RunningCount re-enters _sync; holding _sync across Cancel() would deadlock if run synchronously.
                _ = scheduler.RunningCount;
                callbackObserved.TrySetResult();
            });
            started.TrySetResult();
            await Task.Delay(Timeout.Infinite, ct);
        });

        var scheduled = scheduler.ScheduleAsync(workItem);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));

        await scheduler.CancelForLifecycleEventAsync(PrefetchLifecycleEvent.LowMemory).WaitAsync(TimeSpan.FromSeconds(5));
        await callbackObserved.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await scheduled.WaitAsync(TimeSpan.FromSeconds(5));

        // Concurrent cancel + schedule + dispose should never fail with ObjectDisposedException from CTS rotation races.
        var stressTasks = new List<Task>();
        for (var i = 0; i < 10; i++)
        {
            var id = $"stress-{i}";
            stressTasks.Add(Task.Run(async () =>
            {
                try
                {
                    await scheduler.ScheduleAsync(new DelegatePrefetchWorkItem(id, ct => Task.Delay(5, ct)));
                }
                catch (ObjectDisposedException)
                {
                    // Expected once disposal begins.
                }
            }));
            stressTasks.Add(scheduler.CancelForLifecycleEventAsync(PrefetchLifecycleEvent.Suspend));
        }

        await Task.WhenAll(stressTasks).WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task OfflineSyncQueueStore_ExtremeRetryAfterAndHighRetryCount_DoesNotOverflow()
    {
        var store = CreateGeoPackageStore("retry-overflow.gpkg");
        await store.InitializeAsync();
        await store.EnqueueAsync(new OfflineEditOperation
        {
            OperationId = "retry-1",
            LayerKey = "hydrants",
            TargetCollection = "water/0",
            OperationType = OfflineOperationType.Update,
            PayloadJson = """{"updates":[]}""",
        });

        // Repeatedly mark retry with DateTimeOffset.MaxValue to exercise backoff growth and jitter clamping.
        for (var i = 0; i < 80; i++)
        {
            await store.MarkRetryAsync("retry-1", "server-busy", DateTimeOffset.MaxValue);
        }

        Assert.Equal(1, await store.CountPendingAsync());
    }

    [Fact]
    public async Task ScenePackageDownloader_ResumedDownloadCannotBypassMaxPackageBytes()
    {
        var partialPath = Path.Combine(_rootDirectory, "resume-budget.partial");
        await File.WriteAllBytesAsync(partialPath, new byte[8]);

        // 8 bytes already on disk + 4 bytes streamed = 12 bytes stored (> maxPackageBytes 10),
        // even though wire bytes (4) and expectedBytes (20) individually fit.
        using var content = new ByteArrayContent(new byte[4]);
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            ScenePackageDownloader.CopyAssetAsync(
                content,
                partialPath,
                assetKey: "tileset",
                resumeBytes: 8,
                expectedBytes: 20,
                maxPackageBytes: 10,
                downloadedPackageBytes: 0,
                storedPackageBytes: 0,
                progress: null,
                completedAssetCount: 0,
                totalAssetCount: 1,
                declaredBytes: 20,
                ct: CancellationToken.None));

        Assert.Contains("byte budget", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("manifest.json")]
    [InlineData("MANIFEST.JSON")]
    [InlineData("metadata/scene.json?sig=1")]
    [InlineData("metadata/scene.json#frag")]
    [InlineData("metadata/scene\0.json")]
    public async Task ScenePackageDownloader_RejectsUnsafeOrReservedAssetPaths(string badPath)
    {
        var payload = Encoding.UTF8.GetBytes("data");
        var manifest = new HonuaScenePackageManifest
        {
            SchemaVersion = HonuaScenePackageManifest.CurrentSchemaVersion,
            PackageId = "pkg_bad_path",
            SceneId = "scene-1",
            DisplayName = "Bad Path Test",
            EditionGate = HonuaScenePackageEditionGates.Pro,
            ServerRevision = "rev-1",
            CreatedAtUtc = Now.AddHours(-1),
            StaleAfterUtc = Now.AddDays(30),
            OfflineUseExpiresAtUtc = Now.AddDays(60),
            AuthExpiresAtUtc = Now.AddDays(1),
            Extent = new HonuaSceneBounds
            {
                MinLongitude = -157.872,
                MinLatitude = 21.293,
                MaxLongitude = -157.841,
                MaxLatitude = 21.319,
            },
            Lod = new HonuaScenePackageLod { MinZoom = 12, MaxZoom = 17, MaxGeometricErrorMeters = 4.0 },
            ByteBudget = new HonuaScenePackageByteBudget { MaxPackageBytes = 1024, DeclaredBytes = payload.Length },
            Attribution = ["Honua"],
            Assets = [CreateAsset("bad", badPath, payload)],
        };

        var store = CreateGeoPackageStore($"scene-badpath-{Guid.NewGuid():N}.gpkg");
        using var httpClient = new HttpClient(new StubHttpMessageHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(payload) })));
        var downloader = new ScenePackageDownloader(httpClient, store);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            downloader.DownloadAsync(new ScenePackageDownloadRequest
            {
                Manifest = manifest,
                AssetBaseUri = new Uri("https://cdn.honua.test/pkg_bad_path/"),
                OutputDirectory = Path.Combine(_rootDirectory, "bad-packages"),
                UtcNow = Now,
            }));
    }

    private GeoPackageSyncStore CreateGeoPackageStore(string fileName)
        => new(new GeoPackageSyncStoreOptions
        {
            DatabasePath = Path.Combine(_rootDirectory, fileName),
            AllowUnencryptedStore = true,
        });

    private static HonuaScenePackageAsset CreateAsset(string key, string path, byte[] payload, string? etag = null)
        => new()
        {
            Key = key,
            Type = HonuaScenePackageAssetTypes.SceneMetadata,
            Role = "metadata",
            Path = path,
            ContentType = "application/octet-stream",
            Bytes = payload.Length,
            Sha256 = Convert.ToHexString(SHA256.HashData(payload)).ToLowerInvariant(),
            ETag = etag,
            Required = true,
        };

    private sealed class DelegatePrefetchWorkItem(string itemId, Func<CancellationToken, Task> executeAsync)
        : IBackgroundPrefetchWorkItem
    {
        public string ItemId => itemId;

        public Task ExecuteAsync(CancellationToken ct = default) => executeAsync(ct);
    }
}
