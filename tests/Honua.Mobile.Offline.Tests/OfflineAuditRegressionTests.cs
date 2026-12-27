using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Honua.Mobile.Offline.GeoPackage;
using Honua.Mobile.Offline.ScenePackages;
using Honua.Mobile.Offline.Sync;
using Honua.Sdk.Abstractions.Scenes;
using Microsoft.Data.Sqlite;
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

        // Extended GeoPackageBinary flag (bit 5) and reserved bits 6-7 (OGC GeoPackage 1.3 §2.1.3).
        foreach (var flagMask in new byte[] { 0x20, 0x40, 0x80 })
        {
            var badFlag = (byte[])validPoint.Clone();
            badFlag[3] |= flagMask;
            Assert.False(GeoPackageBinaryGeometry.TryDecode(badFlag, out _, out _));
        }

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

    [Fact]
    public async Task MigratePlaintextPackageToEncryptedAsync_PreservesGeoPackageHeaderPragmasAndWalData()
    {
        const int gpkgApplicationId = 1196444487; // 'GPKG'
        const int gpkgUserVersion = 10300;
        const string key = "strong-test-encryption-key-2026";
        var dbPath = Path.Combine(_rootDirectory, "migrate-header.gpkg");

        await using (var conn = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = dbPath,
            Pooling = false,
        }.ToString()))
        {
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = $"""
                PRAGMA journal_mode=WAL;
                PRAGMA application_id={gpkgApplicationId};
                PRAGMA user_version={gpkgUserVersion};
                CREATE TABLE items(id INTEGER PRIMARY KEY, label TEXT NOT NULL);
                INSERT INTO items(id, label) VALUES (1, 'from-wal');
                """;
            await cmd.ExecuteNonQueryAsync();
        }

        await OfflineSqliteConnectionFactory.MigratePlaintextPackageToEncryptedAsync(dbPath, key, CancellationToken.None);

        Assert.False(OfflineSqliteConnectionFactory.IsPlaintextSqliteFile(dbPath));
        await using var encrypted = OfflineSqliteConnectionFactory.CreatePackageConnection(dbPath, key, readOnly: true);
        await encrypted.OpenAsync();

        await using var appIdCmd = encrypted.CreateCommand();
        appIdCmd.CommandText = "PRAGMA application_id;";
        Assert.Equal(gpkgApplicationId, Convert.ToInt32(await appIdCmd.ExecuteScalarAsync()));

        await using var verCmd = encrypted.CreateCommand();
        verCmd.CommandText = "PRAGMA user_version;";
        Assert.Equal(gpkgUserVersion, Convert.ToInt32(await verCmd.ExecuteScalarAsync()));

        await using var selectCmd = encrypted.CreateCommand();
        selectCmd.CommandText = "SELECT label FROM items WHERE id = 1;";
        Assert.Equal("from-wal", Convert.ToString(await selectCmd.ExecuteScalarAsync()));
    }

    [Fact]
    public async Task MigratePlaintextPackageToEncryptedAsync_ActiveReaderHoldingWalSnapshot_ThrowsAndPreservesWalData()
    {
        const string key = "strong-test-encryption-key-2026";
        var dbPath = Path.Combine(_rootDirectory, "migrate-active-reader.gpkg");

        await using (var setup = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = dbPath,
            Pooling = false,
        }.ToString()))
        {
            await setup.OpenAsync();
            await using var cmd = setup.CreateCommand();
            cmd.CommandText = """
                PRAGMA journal_mode=WAL;
                PRAGMA wal_autocheckpoint=0;
                CREATE TABLE notes(id INTEGER PRIMARY KEY, body TEXT NOT NULL);
                INSERT INTO notes(id, body) VALUES (1, 'initial');
                """;
            await cmd.ExecuteNonQueryAsync();
        }

        // Hold an open read transaction snapshot so WAL checkpoint cannot truncate.
        await using var readerConn = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = dbPath,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false,
        }.ToString());
        await readerConn.OpenAsync();
        await using (var beginRead = readerConn.CreateCommand())
        {
            beginRead.CommandText = "BEGIN DEFERRED; SELECT COUNT(*) FROM notes;";
            _ = await beginRead.ExecuteScalarAsync();
        }

        // Write a new uncheckpointed WAL row while the reader holds its snapshot.
        await using (var writerConn = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = dbPath,
            Pooling = false,
        }.ToString()))
        {
            await writerConn.OpenAsync();
            await using var writeCmd = writerConn.CreateCommand();
            writeCmd.CommandText = """
                PRAGMA wal_autocheckpoint=0;
                INSERT INTO notes(id, body) VALUES (2, 'uncheckpointed-wal-row');
                """;
            await writeCmd.ExecuteNonQueryAsync();
        }

        await Assert.ThrowsAsync<IOException>(() =>
            OfflineSqliteConnectionFactory.MigratePlaintextPackageToEncryptedAsync(dbPath, key, CancellationToken.None));

        // Plaintext DB and uncheckpointed WAL row must both survive intact.
        Assert.True(OfflineSqliteConnectionFactory.IsPlaintextSqliteFile(dbPath));
        await using (var endRead = readerConn.CreateCommand())
        {
            endRead.CommandText = "COMMIT;";
            await endRead.ExecuteNonQueryAsync();
        }

        await using var verifyConn = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = dbPath,
            Pooling = false,
        }.ToString());
        await verifyConn.OpenAsync();
        await using var verifyCmd = verifyConn.CreateCommand();
        verifyCmd.CommandText = "SELECT body FROM notes WHERE id = 2;";
        Assert.Equal("uncheckpointed-wal-row", Convert.ToString(await verifyCmd.ExecuteScalarAsync()));
    }

    [Fact]
    public async Task ScenePackageDownloader_CompletePartialFile_ValidatesWithoutSendingRange416AndRecoversCorruptPartial()
    {
        var payload = Encoding.UTF8.GetBytes("scene-mesh-payload-1234567890");
        var outputDir = Path.Combine(_rootDirectory, "resume-complete");
        var manifest = CreateSingleAssetManifest("pkg_resume_full", "mesh", "tiles/mesh.bin", payload, maxPackageBytes: 1024);

        var stagingDir = Path.Combine(outputDir, "pkg_resume_full.partial", "tiles");
        Directory.CreateDirectory(stagingDir);
        var partialPath = Path.Combine(stagingDir, "mesh.bin.partial");
        await File.WriteAllBytesAsync(partialPath, payload);

        var httpCalls = 0;
        var store1 = CreateGeoPackageStore("scene-resume-full-valid.gpkg");
        using var httpClient1 = new HttpClient(new StubHttpMessageHandler((_, _) =>
        {
            httpCalls++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.RequestedRangeNotSatisfiable));
        }));
        var downloader1 = new ScenePackageDownloader(httpClient1, store1);

        var result1 = await downloader1.DownloadAsync(new ScenePackageDownloadRequest
        {
            Manifest = manifest,
            AssetBaseUri = new Uri("https://cdn.honua.test/pkg_resume_full/"),
            OutputDirectory = outputDir,
            CleanupPartialPackageOnFailure = false,
            UtcNow = Now,
        });

        Assert.Equal(0, httpCalls);
        Assert.Equal(1, result1.DownloadedAssetCount);
        Assert.Equal(payload, await File.ReadAllBytesAsync(Path.Combine(result1.PackageDirectory, "tiles", "mesh.bin")));

        // Now test a corrupt .partial file of exact expected length: must delete .partial and redownload without Range.
        var outputDir2 = Path.Combine(_rootDirectory, "resume-corrupt");
        var stagingDir2 = Path.Combine(outputDir2, "pkg_resume_full.partial", "tiles");
        Directory.CreateDirectory(stagingDir2);
        var corruptBytes = new byte[payload.Length];
        Array.Fill(corruptBytes, (byte)'X');
        await File.WriteAllBytesAsync(Path.Combine(stagingDir2, "mesh.bin.partial"), corruptBytes);

        var rangeHeaderObserved = false;
        var calls2 = 0;
        var store2 = CreateGeoPackageStore("scene-resume-full-corrupt.gpkg");
        using var httpClient2 = new HttpClient(new StubHttpMessageHandler((req, _) =>
        {
            calls2++;
            if (req.Headers.Range is not null)
            {
                rangeHeaderObserved = true;
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(payload) });
        }));
        var downloader2 = new ScenePackageDownloader(httpClient2, store2);

        var result2 = await downloader2.DownloadAsync(new ScenePackageDownloadRequest
        {
            Manifest = manifest,
            AssetBaseUri = new Uri("https://cdn.honua.test/pkg_resume_full/"),
            OutputDirectory = outputDir2,
            CleanupPartialPackageOnFailure = false,
            UtcNow = Now,
        });

        Assert.Equal(1, calls2);
        Assert.False(rangeHeaderObserved);
        Assert.Equal(payload, await File.ReadAllBytesAsync(Path.Combine(result2.PackageDirectory, "tiles", "mesh.bin")));
    }

    [Fact]
    public async Task ScenePackageDownloader_GuardsLongOverflowAndDuplicateOrTrailingDotAssetPaths()
    {
        // Overflow guard: storedPackageBytes + expectedBytes would wrap negative in unchecked long math.
        var partialPath = Path.Combine(_rootDirectory, "overflow.partial");
        using var content = new ByteArrayContent(new byte[4]);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            ScenePackageDownloader.CopyAssetAsync(
                content,
                partialPath,
                assetKey: "big",
                resumeBytes: 0,
                expectedBytes: long.MaxValue,
                maxPackageBytes: 100,
                downloadedPackageBytes: 0,
                storedPackageBytes: 98,
                progress: null,
                completedAssetCount: 0,
                totalAssetCount: 1,
                declaredBytes: long.MaxValue,
                ct: CancellationToken.None));

        // Duplicate / case-colliding asset paths must be rejected.
        var payload = Encoding.UTF8.GetBytes("data");
        var collidingManifest = new HonuaScenePackageManifest
        {
            SchemaVersion = HonuaScenePackageManifest.CurrentSchemaVersion,
            PackageId = "pkg_collide",
            SceneId = "scene-1",
            DisplayName = "Colliding Path Test",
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
            ByteBudget = new HonuaScenePackageByteBudget { MaxPackageBytes = 1024, DeclaredBytes = payload.Length * 2 },
            Attribution = ["Honua"],
            Assets =
            [
                CreateAsset("a1", "tiles/Tile.bin", payload),
                CreateAsset("a2", "tiles/tile.bin", payload),
            ],
        };

        var store = CreateGeoPackageStore("scene-collide.gpkg");
        using var httpClient = new HttpClient(new StubHttpMessageHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(payload) })));
        var downloader = new ScenePackageDownloader(httpClient, store);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            downloader.DownloadAsync(new ScenePackageDownloadRequest
            {
                Manifest = collidingManifest,
                AssetBaseUri = new Uri("https://cdn.honua.test/pkg_collide/"),
                OutputDirectory = Path.Combine(_rootDirectory, "collide-packages"),
                UtcNow = Now,
            }));

        // Trailing dot and trailing space segments must be rejected.
        foreach (var badTrailingPath in new[] { "manifest.json.", "manifest.json ", "tiles/a./b.bin", "tiles/c:d.bin" })
        {
            var trailingManifest = CreateSingleAssetManifest("pkg_trailing", "bad", badTrailingPath, payload, maxPackageBytes: 1024);
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                downloader.DownloadAsync(new ScenePackageDownloadRequest
                {
                    Manifest = trailingManifest,
                    AssetBaseUri = new Uri("https://cdn.honua.test/pkg_trailing/"),
                    OutputDirectory = Path.Combine(_rootDirectory, "trailing-packages"),
                    UtcNow = Now,
                }));
        }
    }

    [Fact]
    public async Task OfflineSyncQueueStore_DoubleUlpRoundingNearDateTimeOffsetMax_NeverOverflows()
    {
        // Empirically proven timestamp where (DateTimeOffset.MaxValue - now).TotalMilliseconds rounds UP in IEEE 754 double.
        var baseNow = new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);
        var clock = new MutableTimeProvider(baseNow.AddTicks(1037));
        var store = new GeoPackageSyncStore(new GeoPackageSyncStoreOptions
        {
            DatabasePath = Path.Combine(_rootDirectory, "ulp-overflow.gpkg"),
            AllowUnencryptedStore = true,
            TimeProvider = clock,
        });
        await store.InitializeAsync();
        await store.EnqueueAsync(new OfflineEditOperation
        {
            OperationId = "ulp-1",
            LayerKey = "hydrants",
            TargetCollection = "water/0",
            OperationType = OfflineOperationType.Update,
            PayloadJson = """{"updates":[]}""",
        });

        for (var offset = 1000; offset < 1200; offset++)
        {
            clock.SetUtcNow(baseNow.AddTicks(offset));
            var maxDelay = DateTimeOffset.MaxValue - clock.GetUtcNow();
            await store.MarkRetryAsync("ulp-1", "ulp-check", DateTimeOffset.MaxValue);
            await store.ReleaseClaimAsync("ulp-1", maxDelay);
        }

        // Also exercise ReleaseClaimAsync on an actively claimed operation near DateTimeOffset.MaxValue.
        await store.EnqueueAsync(new OfflineEditOperation
        {
            OperationId = "ulp-claim",
            LayerKey = "hydrants",
            TargetCollection = "water/0",
            OperationType = OfflineOperationType.Update,
            PayloadJson = """{"updates":[]}""",
        });
        clock.SetUtcNow(baseNow.AddTicks(1037));
        var claimed = await store.ClaimEditsAsync(1);
        var op = Assert.Single(claimed);
        await store.ReleaseClaimAsync(op.OperationId, DateTimeOffset.MaxValue - clock.GetUtcNow());

        Assert.Equal(2, await store.CountPendingAsync());
    }

    [Fact]
    public async Task BackgroundPrefetchScheduler_ThrowingCancelCallback_StillAwaitsRunningWorkItems()
    {
        await using var scheduler = new BackgroundPrefetchScheduler();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finishWork = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var workCompleted = false;

        var workItem = new DelegatePrefetchWorkItem("throwing-cb", async ct =>
        {
            using var _ = ct.Register(() => throw new InvalidOperationException("callback boom"));
            started.TrySetResult();
            await finishWork.Task;
            workCompleted = true;
        });

        var scheduled = scheduler.ScheduleAsync(workItem);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var cancelTask = scheduler.CancelForLifecycleEventAsync(PrefetchLifecycleEvent.Suspend);
        await Task.Delay(50);
        Assert.False(cancelTask.IsCompleted);

        finishWork.TrySetResult();
        await cancelTask.WaitAsync(TimeSpan.FromSeconds(5));
        await scheduled.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(workCompleted);
    }

    private static HonuaScenePackageManifest CreateSingleAssetManifest(
        string packageId,
        string key,
        string path,
        byte[] payload,
        long maxPackageBytes)
        => new()
        {
            SchemaVersion = HonuaScenePackageManifest.CurrentSchemaVersion,
            PackageId = packageId,
            SceneId = "scene-1",
            DisplayName = "Test Scene",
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
            ByteBudget = new HonuaScenePackageByteBudget { MaxPackageBytes = maxPackageBytes, DeclaredBytes = payload.Length },
            Attribution = ["Honua"],
            Assets = [CreateAsset(key, path, payload)],
        };

    private sealed class MutableTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        private DateTimeOffset _utcNow = utcNow;

        public void SetUtcNow(DateTimeOffset utcNow) => _utcNow = utcNow;

        public override DateTimeOffset GetUtcNow() => _utcNow;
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
