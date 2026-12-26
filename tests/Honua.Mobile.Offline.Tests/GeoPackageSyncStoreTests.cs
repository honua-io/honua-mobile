using System.Globalization;
using Grpc.Core;
using Honua.Mobile.Offline.GeoPackage;
using Honua.Mobile.Offline.Sync;
using Honua.Sdk.Abstractions.Features;
using Honua.Sdk.Grpc;
using Microsoft.Data.Sqlite;

using BoundingBox = Honua.Sdk.Geometry.GeographicBoundingBox;

namespace Honua.Mobile.Offline.Tests;

public sealed class GeoPackageSyncStoreTests : IDisposable
{
    private readonly string _databasePath;

    public GeoPackageSyncStoreTests()
    {
        _databasePath = Path.Combine(Path.GetTempPath(), $"honua-mobile-{Guid.NewGuid():N}.gpkg");
    }

    [Fact]
    public async Task NativeReplicaDownload_IndexesByWireIdAndPreservesIndependentAttributesAfterRestart()
    {
        const string layer = "assets";
        const string globalId = "e8c4a8d3-b387-40a2-a826-03b741308f95";
        var source = new Honua.Sdk.Offline.Abstractions.OfflineSourceDescriptor
        {
            SourceId = layer,
            Source = new SourceDescriptor { Id = layer, Protocol = FeatureProtocolIds.Grpc, Locator = new SourceLocator { ServiceId = "demo", LayerId = 1 } },
            OutFields = ["OBJECTID"],
        };
        var page = NativeSdkOfflineSyncRunner.ToCachePage(source, new Honua.Sdk.Grpc.Models.DownloadReplicaPageResponse
        {
            Checkpoint = "baseline",
            Upserts = [new Honua.Sdk.Grpc.Models.Feature
            {
                Id = 42,
                GlobalId = globalId,
                Attributes = new Dictionary<string, object?> { ["OBJECTID"] = "survey-42", ["ignored"] = true },
            }],
        });
        await NativeReplicaDownload.RunAsync(CreateStore(), "account", "demo", 1, layer, (_, _, _) => Task.FromResult(page), default);

        var reopened = CreateStore();
        using var json = System.Text.Json.JsonDocument.Parse(Assert.Single(await reopened.GetFeaturesAsync(layer)));
        Assert.Equal(globalId, json.RootElement.GetProperty("globalId").GetString());
        var attribute = Assert.Single(json.RootElement.GetProperty("attributes").EnumerateObject());
        Assert.Equal("OBJECTID", attribute.Name);
        Assert.Equal("survey-42", attribute.Value.GetString());
        await NativeReplicaDownload.RunAsync(reopened, "account", "demo", 1, layer, (checkpoint, token, _) =>
        {
            Assert.Equal("baseline", checkpoint);
            Assert.Null(token);
            return Task.FromResult(new NativeReplicaCachePage([], [42], null, "delta"));
        }, default);
        Assert.Empty(await reopened.GetFeaturesAsync(layer));
    }

    [Fact]
    public async Task NativeReplicaBaseline_StagesAcrossRestartAndReplacesCacheOnTerminalPage()
    {
        const string scope = "native-replica:v1:source";
        const string layer = "assets";
        const string old = """{"attributes":{"OBJECTID":1}}""";
        const string first = """{"attributes":{"OBJECTID":2}}""";
        const string second = """{"attributes":{"OBJECTID":3}}""";
        var store = CreateStore();
        await store.InitializeAsync();
        await store.UpsertFeatureAsync(layer, old);
        await store.UpsertFeatureAsync("another-service", old);

        var cursor = await store.GetNativeReplicaCursorAsync(scope, default);
        var continuation = new NativeReplicaCursor(null, "page-2");
        await store.CommitNativeReplicaPageAsync(scope, layer, cursor, continuation, [first], [], default);

        var reopened = CreateStore();
        Assert.Equal([old], await reopened.GetFeaturesAsync(layer));
        Assert.Equal(continuation, await reopened.GetNativeReplicaCursorAsync(scope, default));
        var checkpoint = new NativeReplicaCursor("checkpoint-1", null);
        await reopened.CommitNativeReplicaPageAsync(scope, layer, continuation, checkpoint, [second], [], default);
        var actual = await reopened.GetFeaturesAsync(layer);
        Assert.Equal(2, actual.Count);
        Assert.Contains(first, actual);
        Assert.Contains(second, actual);
        Assert.Equal([old], await reopened.GetFeaturesAsync("another-service"));
        Assert.Equal(checkpoint, await reopened.GetNativeReplicaCursorAsync(scope, default));

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            reopened.CommitNativeReplicaPageAsync(scope, layer, continuation, checkpoint, [old], [], default));
    }

    [Fact]
    public async Task NativeReplicaDownload_ResumeUsesOnlyContinuationAndSeparatesSource()
    {
        var store = CreateStore();
        const string first = """{"attributes":{"OBJECTID":1}}""";
        const string second = """{"attributes":{"OBJECTID":2}}""";
        await Assert.ThrowsAsync<IOException>(() =>
            NativeReplicaDownload.RunAsync(store, "https://example.test", "service", 1, "assets",
                (checkpoint, token, _) =>
                {
                    Assert.Null(checkpoint);
                    if (token is null)
                    {
                        return Task.FromResult(new NativeReplicaCachePage([first], [], "resume", null));
                    }

                    Assert.Equal("resume", token);
                    throw new IOException("simulated lost connection");
                }, default));

        var reopened = CreateStore();
        await NativeReplicaDownload.RunAsync(reopened, "https://example.test", "service", 1, "assets",
            (checkpoint, token, _) =>
            {
                Assert.Null(checkpoint);
                Assert.Equal("resume", token);
                return Task.FromResult(new NativeReplicaCachePage([second], [], null, "complete"));
            }, default);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            NativeReplicaDownload.RunAsync(reopened, "https://example.test", "other-service", 1, "assets",
                (checkpoint, token, _) =>
                {
                    Assert.Null(checkpoint);
                    Assert.Null(token);
                    return Task.FromResult(new NativeReplicaCachePage([], [], null, "other"));
                }, default));
        Assert.Equal(2, (await reopened.GetFeaturesAsync("assets")).Count);
    }

    [Fact]
    public async Task NativeReplicaDownload_ExpiredPageReplacesStagingOnlyOnceAndResumesAfterRestart()
    {
        const string stale = """{"attributes":{"OBJECTID":1}}""";
        const string fresh = """{"attributes":{"OBJECTID":2}}""";
        const string visible = """{"attributes":{"OBJECTID":3}}""";
        var store = CreateStore();
        await store.InitializeAsync();
        await store.UpsertFeatureAsync("assets", visible);
        Task Run(Func<string?, string?, CancellationToken, Task<NativeReplicaCachePage>> read) =>
            NativeReplicaDownload.RunAsync(CreateStore(), "account", "demo", 1, "assets", read, default);

        await Assert.ThrowsAsync<IOException>(() => Run((_, token, _) => token is null
            ? Task.FromResult(new NativeReplicaCachePage([stale], [], "expired", null))
            : throw new IOException("connection lost")));
        var requests = new List<string?>();
        await Assert.ThrowsAsync<HonuaGrpcException>(() => Run((checkpoint, token, _) =>
        {
            Assert.Null(checkpoint);
            requests.Add(token);
            return token is null
                ? Task.FromResult(new NativeReplicaCachePage([fresh], [], "replacement", null))
                : throw new HonuaGrpcException(StatusCode.InvalidArgument, "expired continuation");
        }));
        Assert.Equal(["expired", null, "replacement"], requests);
        Assert.Equal([visible], await store.GetFeaturesAsync("assets"));

        await Run((checkpoint, token, _) =>
        {
            Assert.Null(checkpoint);
            Assert.Equal("replacement", token);
            return Task.FromResult(new NativeReplicaCachePage([], [], null, "complete"));
        });
        Assert.Equal([fresh], await store.GetFeaturesAsync("assets"));
    }

    [Fact]
    public async Task NativeReplicaDownload_ExpiredCheckpointKeepsQueueAndEditedRowWhenNewBaselineSucceeds()
    {
        const string old = """{"attributes":{"OBJECTID":1}}""";
        const string fresh = """{"attributes":{"OBJECTID":2}}""";
        var store = CreateStore();
        Task Run(Func<string?, string?, CancellationToken, Task<NativeReplicaCachePage>> read) =>
            NativeReplicaDownload.RunAsync(CreateStore(), "account", "demo", 1, "assets", read, default);

        await Run((_, _, _) => Task.FromResult(new NativeReplicaCachePage([old], [], null, "old-checkpoint")));
        var operation = new OfflineEditOperation
        {
            LayerKey = "assets",
            TargetCollection = "assets",
            OperationType = OfflineOperationType.Update,
            PayloadJson = old,
        };
        await store.EnqueueAsync(operation);
        await Assert.ThrowsAsync<HonuaGrpcException>(() => Run((checkpoint, _, _) =>
        {
            Assert.Equal("old-checkpoint", checkpoint);
            throw new HonuaGrpcException(StatusCode.Unauthenticated, "sign in");
        }));
        var requests = new List<string?>();
        await Run((checkpoint, token, _) =>
        {
            requests.Add(checkpoint ?? token);
            if (checkpoint is not null)
            {
                throw new HonuaGrpcException(StatusCode.FailedPrecondition, "expired checkpoint");
            }
            return Task.FromResult(token is null
                ? new NativeReplicaCachePage([fresh], [], "second", null)
                : new NativeReplicaCachePage([], [], null, "new-checkpoint"));
        });
        Assert.Equal(["old-checkpoint", null, "second"], requests);
        Assert.Equal([old, fresh], await store.GetFeaturesAsync("assets"));
        Assert.Equal(operation.OperationId, Assert.Single(await store.ClaimEditsAsync(10)).OperationId);
        await store.MarkSucceededAsync(operation.OperationId);
        await Run((checkpoint, token, _) =>
        {
            Assert.Null(checkpoint);
            Assert.Null(token);
            return Task.FromResult(new NativeReplicaCachePage([fresh], [], null, "next-checkpoint"));
        });
        Assert.Equal([fresh], await store.GetFeaturesAsync("assets"));
    }

    [Fact]
    public async Task NativeReplicaDelta_PreservesQueueAndRollsBackPageOnCursorFailure()
    {
        const string scope = "native-replica:v1:source";
        const string layer = "assets";
        const string old = """{"attributes":{"OBJECTID":1}}""";
        const string replacement = """{"attributes":{"OBJECTID":2}}""";
        var store = CreateStore();
        await store.InitializeAsync();
        var checkpoint = new NativeReplicaCursor("checkpoint-1", null);
        var next = new NativeReplicaCursor("checkpoint-2", null);
        await store.CommitNativeReplicaPageAsync(scope, layer, new NativeReplicaCursor(null, null),
            checkpoint, [old], [], default);
        var operation = new OfflineEditOperation
        {
            LayerKey = layer,
            TargetCollection = layer,
            OperationType = OfflineOperationType.Update,
            PayloadJson = old,
        };
        await store.EnqueueAsync(operation);
        await store.CommitNativeReplicaPageAsync(
            scope, layer, checkpoint, new NativeReplicaCursor("checkpoint-1b", null), [], [1], default);
        checkpoint = new NativeReplicaCursor("checkpoint-1b", null);
        Assert.Equal([old], await store.GetFeaturesAsync(layer));
        Assert.Equal(operation.OperationId, Assert.Single(await store.ClaimEditsAsync(10)).OperationId);
        await store.MarkSucceededAsync(operation.OperationId);
        await store.CommitNativeReplicaPageAsync(scope, layer, new NativeReplicaCursor(null, null), checkpoint, [old], [], default);

        await ExecuteNonQueryAsync("""
            CREATE TRIGGER reject_replica_checkpoint BEFORE UPDATE ON honua_sync_state
            BEGIN SELECT RAISE(ABORT, 'simulated checkpoint failure'); END;
            """);
        await Assert.ThrowsAsync<SqliteException>(() =>
            store.CommitNativeReplicaPageAsync(scope, layer, checkpoint, next, [replacement], [1], default));
        var reopened = CreateStore();
        Assert.Equal([old], await reopened.GetFeaturesAsync(layer));
        Assert.Equal(checkpoint, await reopened.GetNativeReplicaCursorAsync(scope, default));
        await ExecuteNonQueryAsync("DROP TRIGGER reject_replica_checkpoint;");
        await reopened.CommitNativeReplicaPageAsync(scope, layer, checkpoint, next, [replacement], [1], default);
        Assert.Equal([replacement], await reopened.GetFeaturesAsync(layer));
        Assert.Equal(next, await reopened.GetNativeReplicaCursorAsync(scope, default));
    }

    [Fact]
    public async Task MarkUploadedAsync_ReopenRetainsIdsAndRejectsOperationReuse()
    {
        var store = CreateStore();
        await store.InitializeAsync();
        var operation = new OfflineEditOperation
        {
            OperationId = "uploaded-42",
            LayerKey = "assets",
            TargetCollection = "remote-assets",
            OperationType = OfflineOperationType.Add,
            PayloadJson = "{}",
        };
        await store.EnqueueAsync(operation);
        await store.MarkUploadedAsync(operation.OperationId, ["42", "id/with-\"quote"]);

        var reopened = CreateStore();
        await reopened.InitializeAsync();
        Assert.Equal(0, await reopened.CountPendingAsync());
        var acknowledgement = Assert.IsType<OfflineUploadAcknowledgement>(
            await reopened.GetUploadAcknowledgementAsync(operation.OperationId));
        Assert.Equal("assets", acknowledgement.LayerKey);
        Assert.Equal("remote-assets", acknowledgement.TargetCollection);
        Assert.Equal(["42", "id/with-\"quote"], acknowledgement.ServerFeatureIds);
        Assert.NotEqual(default, acknowledgement.UploadedAtUtc);
        await reopened.MarkUploadedAsync(operation.OperationId, ["different-id"]);
        Assert.Equal(acknowledgement.ServerFeatureIds,
            (await reopened.GetUploadAcknowledgementAsync(operation.OperationId))!.ServerFeatureIds);
        await Assert.ThrowsAsync<InvalidOperationException>(() => reopened.EnqueueAsync(operation));
    }

    [Fact]
    public async Task MarkUploadedAsync_ResultWriteFailurePreservesQueue()
    {
        var store = CreateStore();
        await store.InitializeAsync();
        await store.EnqueueAsync(new OfflineEditOperation
        {
            OperationId = "retry-42",
            LayerKey = "assets",
            TargetCollection = "assets",
            OperationType = OfflineOperationType.Add,
            PayloadJson = "{}",
        });
        await ExecuteNonQueryAsync("""
            CREATE TRIGGER reject_ack BEFORE INSERT ON honua_upload_acknowledgements
            BEGIN SELECT RAISE(ABORT, 'simulated acknowledgement failure'); END;
            """);

        await Assert.ThrowsAsync<SqliteException>(() => store.MarkUploadedAsync("retry-42", ["42"]));

        var reopened = CreateStore();
        Assert.Equal("retry-42", Assert.Single(await reopened.ClaimEditsAsync(10)).OperationId);
        Assert.Null(await reopened.GetUploadAcknowledgementAsync("retry-42"));
    }

    [Fact]
    public async Task UpsertFeatureAndEnqueueAsync_ReopenPreservesFeatureAndUpload()
    {
        var store = CreateStore();
        await store.InitializeAsync();
        const string feature = """{"attributes":{"OBJECTID":42,"name":"saved offline"}}""";
        var operation = new OfflineEditOperation
        {
            OperationId = "record-42",
            LayerKey = "assets",
            TargetCollection = "assets",
            OperationType = OfflineOperationType.Add,
            PayloadJson = feature,
        };

        await store.UpsertFeatureAndEnqueueAsync(operation, feature);

        var reopened = CreateStore();
        Assert.Equal(feature, Assert.Single(await reopened.GetFeaturesAsync("assets")));
        var pending = Assert.Single(await reopened.ClaimEditsAsync(10));
        Assert.Equal(operation.OperationId, pending.OperationId);
        Assert.Equal(feature, pending.PayloadJson);
    }

    [Fact]
    public async Task DiscardEditAsync_WithoutAConnectionShowsTheDownloadedFeatureAgain()
    {
        const string downloaded = """{"attributes":{"OBJECTID":42,"name":"server"}}""";
        const string edited = """{"attributes":{"OBJECTID":42,"name":"mine"}}""";
        var store = CreateStore();
        await store.InitializeAsync();
        await store.SaveDownloadedFeaturesAsync("assets", "download-1", [downloaded]);
        foreach (var operationId in new[] { "first", "second" })
        {
            await store.UpsertFeatureAndEnqueueAsync(
                new OfflineEditOperation
                {
                    OperationId = operationId,
                    LayerKey = "assets",
                    TargetCollection = "assets",
                    OperationType = OfflineOperationType.Update,
                    PayloadJson = edited,
                },
                edited);
        }

        Assert.All(await store.ListEditsAsync(), edit => Assert.Equal((edited, downloaded), (edit.LocalFeatureJson, edit.ServerFeatureJson)));
        await store.DiscardEditAsync("first");
        Assert.Equal([edited], await store.GetFeaturesAsync("assets"));
        await store.DiscardEditAsync("second");

        Assert.Equal([downloaded], await store.GetFeaturesAsync("assets"));
    }

    [Fact]
    public async Task DiscardEditAsync_ForAStateThatHasPassedKeepsTheEdit()
    {
        var store = CreateStore();
        await store.InitializeAsync();
        await store.EnqueueAsync(CreateUpdate("edit", """{"objectId":1}"""));
        await store.MarkConflictAsync("edit", "changed on the server", errorCode: 409);
        await store.RetryEditAsync("edit");

        Assert.False(await store.DiscardEditAsync("edit", OfflineEditState.Conflicted));

        Assert.Equal(OfflineEditState.Pending, Assert.Single(await store.ListEditsAsync()).State);
    }

    [Fact]
    public async Task CompleteDownloadAsync_RemembersTheMissingFeatureOfAnEditThatNamesItByText()
    {
        const string feature = """{"id":"parcel-a","attributes":{"OBJECTID":42}}""";
        var store = CreateStore();
        await store.InitializeAsync();
        await store.UpsertFeatureAsync("assets", feature);
        await store.EnqueueAsync(CreateUpdate("edit", """{"featureId":"parcel-a"}"""));
        await store.EnqueueAsync(CreateUpdate("other", """{"featureId":"parcel-b"}"""));

        await store.CompleteDownloadAsync("assets", "download-1", FindNothing);
        await store.MarkSucceededAsync("other");

        var edit = Assert.Single(await store.ListEditsAsync());
        Assert.True(edit.IsDeletedOnServer);
        Assert.Equal(feature, edit.LocalFeatureJson);
    }

    [Fact]
    public async Task CompleteDownloadAsync_KeepsAnEditedRowWithoutTheTextThatItsEditNames()
    {
        const string edited = """{"attributes":{"OBJECTID":42,"name":"mine"}}""";
        var store = CreateStore();
        await store.InitializeAsync();
        await store.SaveDownloadedFeaturesAsync("assets", "download-1", ["""{"id":"parcel-a","attributes":{"OBJECTID":42}}"""]);
        await store.UpsertFeatureAndEnqueueAsync(CreateUpdate("edit", """{"featureId":"parcel-a"}"""), edited);

        await store.CompleteDownloadAsync("assets", "download-2", FindNothing);
        await store.CompleteDownloadAsync("assets", "download-3", FindNothing);

        Assert.Equal([edited], await store.GetFeaturesAsync("assets"));
        var edit = Assert.Single(await store.ListEditsAsync());
        Assert.True(edit.IsDeletedOnServer);
        Assert.Null(edit.ServerFeatureJson);
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("{}")]
    public async Task DiscardEditAsync_OfAnAddFindsALaterEditWithDamagedKeys(string damagedKeys)
    {
        var store = CreateStore();
        await store.InitializeAsync();
        await store.UpsertFeatureAndEnqueueAsync(
            new OfflineEditOperation
            {
                OperationId = "add",
                LayerKey = "assets",
                TargetCollection = "assets",
                OperationType = OfflineOperationType.Add,
                PayloadJson = """{"objectId":-1}""",
            },
            """{"attributes":{"OBJECTID":-1}}""");
        await store.EnqueueAsync(CreateUpdate("later", """{"featureId":"-1"}"""));
        await ExecuteNonQueryAsync($"UPDATE honua_sync_queue SET feature_keys_json = '{damagedKeys}' WHERE operation_id = 'later';");

        await Assert.ThrowsAsync<InvalidOperationException>(() => store.DiscardEditAsync("add"));

        Assert.Equal(2, (await store.ListEditsAsync()).Count);
    }

    [Fact]
    public async Task DiscardEditAsync_KeepsTheRowOfAnotherEditThatNamesTheFeatureByText()
    {
        const string edited = """{"attributes":{"OBJECTID":42,"name":"mine"}}""";
        var store = CreateStore();
        await store.InitializeAsync();
        await store.SaveDownloadedFeaturesAsync("assets", "download-1", ["""{"id":"parcel-a","attributes":{"OBJECTID":42}}"""]);
        await store.UpsertFeatureAndEnqueueAsync(CreateUpdate("by-number", """{"featureId":"42"}"""), edited);
        await store.EnqueueAsync(CreateUpdate("by-text", """{"featureId":"parcel-a"}"""));

        await store.DiscardEditAsync("by-number");

        Assert.Equal([edited], await store.GetFeaturesAsync("assets"));
    }

    [Fact]
    public async Task NativeReplicaBaseline_KeepsTheCoordinateSystemOfTheServerWithAnEditedRow()
    {
        const string edited = """{"attributes":{"OBJECTID":1,"name":"mine"}}""";
        const string fresh = """{"attributes":{"OBJECTID":2},"geometry":{"x":100,"y":200,"spatialReference":{"wkid":3857}}}""";
        var store = CreateStore();
        await store.InitializeAsync();
        await store.UpsertFeatureAndEnqueueAsync(CreateUpdate("edit", """{"featureId":"1"}"""), edited);

        await NativeReplicaDownload.RunAsync(
            CreateStore(), "account", "demo", 1, "assets",
            (_, _, _) => Task.FromResult(new NativeReplicaCachePage([fresh], [], null, "checkpoint")), default);

        Assert.Equal(3857, (await store.GetFeatureLayerMetadataAsync("assets"))!.SrsId);
        Assert.Equal([edited, fresh], await store.GetFeaturesAsync("assets"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NativeReplicaDownload_RemovesAServerDeleteAfterTheUploadOfAnEditThatNamesNoFeature(bool isBaseline)
    {
        const string deleted = """{"attributes":{"OBJECTID":7}}""";
        const string remaining = """{"attributes":{"OBJECTID":8}}""";
        var store = CreateStore();
        Task Run(Func<string?, NativeReplicaCachePage> read) => NativeReplicaDownload.RunAsync(
            CreateStore(), "account", "demo", 1, "assets", (checkpoint, _, _) => Task.FromResult(read(checkpoint)), default);
        await Run(_ => new NativeReplicaCachePage([deleted, remaining], [], null, "first"));
        await ExecuteNonQueryAsync("UPDATE honua_features SET download_id = NULL;");
        await store.EnqueueAsync(CreateUpdate("unnamed", "{}"));
        await store.EnqueueAsync(CreateUpdate("named", """{"featureId":"8"}"""));
        await Run(checkpoint => (isBaseline, checkpoint) switch
        {
            (false, _) => new NativeReplicaCachePage([], [7], null, "second"),
            (true, null) => new NativeReplicaCachePage([remaining], [], null, "second"),
            _ => throw new HonuaGrpcException(StatusCode.FailedPrecondition, "expired checkpoint"),
        });
        Assert.Equal([deleted, remaining], await store.GetFeaturesAsync("assets"));

        await store.MarkUploadedAsync("named", ["8"]);
        await store.MarkUploadedAsync("unnamed", ["9"]);
        await Run(checkpoint => checkpoint is null
            ? new NativeReplicaCachePage([remaining], [], null, "third")
            : new NativeReplicaCachePage([], [], null, "third"));

        Assert.Equal([remaining], await store.GetFeaturesAsync("assets"));
    }

    [Fact]
    public async Task InitializeAsync_OpensAStoreThatWasWrittenWithoutTheDownloadColumns()
    {
        const string cached = """{"attributes":{"OBJECTID":1}}""";
        const string downloaded = """{"id":"90002","attributes":{"OBJECTID":2}}""";
        var earlier = CreateStore();
        await earlier.InitializeAsync();
        await earlier.UpsertFeatureAsync("assets", cached);
        await using (var connection = new SqliteConnection($"Data Source={_databasePath};Pooling=False"))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = """
                DROP INDEX idx_honua_features_server_id;
                ALTER TABLE honua_features DROP COLUMN server_id;
                ALTER TABLE honua_features DROP COLUMN download_id;
                DROP TABLE honua_server_features;
                """;
            await command.ExecuteNonQueryAsync();
        }

        var store = CreateStore();
        await store.InitializeAsync();
        Assert.Equal([cached], await store.GetFeaturesAsync("assets"));

        await store.SaveDownloadedFeaturesAsync("assets", "download", [downloaded]);
        await store.CompleteDownloadAsync("assets", "download", FindNothing);

        Assert.Equal([downloaded], await store.GetFeaturesAsync("assets"));
    }

    [Fact]
    public async Task ReleaseClaimAsync_KeepsTheOutcomeOfAnEditThatIsInConflict()
    {
        var store = CreateStore();
        await store.InitializeAsync();
        await store.EnqueueAsync(CreateUpdate("edit", """{"objectId":1}"""));
        await store.MarkConflictAsync("edit", "changed on the server", errorCode: 409);

        await store.ReleaseClaimAsync("edit", TimeSpan.Zero);

        Assert.Equal(OfflineEditState.Conflicted, Assert.Single(await store.ListEditsAsync()).State);
    }

    [Fact]
    public async Task CompleteDownloadAsync_RemovesOnlyTheMissingFeaturesThatTheServerDoesNotFind()
    {
        const string found = """{"id":"parcel-a","attributes":{"OBJECTID":1}}""";
        const string brought = """{"attributes":{"OBJECTID":3}}""";
        var store = CreateStore();
        await store.InitializeAsync();
        await store.SaveDownloadedFeaturesAsync("assets", "first", [found, """{"attributes":{"OBJECTID":2}}""", brought]);
        await store.SaveDownloadedFeaturesAsync("assets", "second", [brought]);
        IReadOnlyList<CachedFeatureKey> asked = [];

        await store.CompleteDownloadAsync("assets", "second", (features, _) =>
        {
            asked = features;
            return Task.FromResult<IReadOnlyList<string>>([found]);
        });

        Assert.Equal([new(1, "parcel-a"), new(2, null)], asked.OrderBy(feature => feature.ObjectId));
        Assert.Equal([found, brought], await store.GetFeaturesAsync("assets"));
    }

    [Fact]
    public async Task CompleteDownloadAsync_DoesNotReportAFeatureAsDeletedThatTheDownloadBroughtBeforeItsEdit()
    {
        var store = CreateStore();
        await store.InitializeAsync();
        await store.SaveDownloadedFeaturesAsync("assets", "download", ["""{"attributes":{"OBJECTID":42}}"""]);
        await store.EnqueueAsync(CreateUpdate("edit", """{"featureId":"42"}"""));

        await store.CompleteDownloadAsync("assets", "download", FindNothing);

        Assert.False(Assert.Single(await store.ListEditsAsync()).IsDeletedOnServer);
    }

    [Theory]
    [InlineData("""{"attributes":{"OBJECTID":7,"name":"theirs"}}""", true)]
    [InlineData(null, true)]
    [InlineData("""{"attributes":{"OBJECTID":7,"name":"first"}}""", false)]
    public async Task NativeReplicaDownload_ShowsAServerChangeThatArrivedBeforeTheEditWasConfirmed(string? onServer, bool startsAgain)
    {
        const string first = """{"attributes":{"OBJECTID":7,"name":"first"}}""";
        const string mine = """{"attributes":{"OBJECTID":7,"name":"mine"}}""";
        var store = CreateStore();
        IReadOnlyList<string> serverFeatures = onServer is null ? [] : [onServer];
        Task Run(Func<string?, NativeReplicaCachePage> read) => NativeReplicaDownload.RunAsync(
            CreateStore(), "account", "demo", 1, "assets", (checkpoint, _, _) => Task.FromResult(read(checkpoint)), default);
        await Run(_ => new NativeReplicaCachePage([first], [], null, "before"));
        await store.UpsertFeatureAndEnqueueAsync(CreateUpdate("edit", """{"featureId":"7"}"""), mine);
        await Run(_ => new NativeReplicaCachePage(serverFeatures, onServer is null ? [7] : [], null, "after"));
        Assert.Equal([mine], await store.GetFeaturesAsync("assets"));

        await store.MarkUploadedAsync("edit", ["7"]);
        Assert.Equal([mine], await store.GetFeaturesAsync("assets"));
        await Run(checkpoint =>
        {
            Assert.Equal(startsAgain ? null : "after", checkpoint);
            return new NativeReplicaCachePage(startsAgain ? serverFeatures : [], [], null, "last");
        });

        Assert.Equal(startsAgain ? serverFeatures : [mine], await store.GetFeaturesAsync("assets"));
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task Download_KeepsTheRowOfAnEditWhosePayloadHasNoKnownIdentifier(bool isAtomic, bool isReplica)
    {
        const string mine = """{"attributes":{"OBJECTID":42,"name":"mine"}}""";
        const string theirs = """{"attributes":{"OBJECTID":42,"name":"theirs"}}""";
        const string other = """{"attributes":{"OBJECTID":43,"name":"theirs"}}""";
        var store = CreateStore();
        await store.InitializeAsync();
        var edit = CreateUpdate("edit", """{"attributes":{"asset_key":42}}""");
        if (isAtomic)
        {
            await store.UpsertFeatureAndEnqueueAsync(edit, mine);
        }
        else
        {
            await store.UpsertFeatureAsync("assets", mine);
            await store.EnqueueAsync(edit);
        }

        Task DownloadAsync() => isReplica
            ? NativeReplicaDownload.RunAsync(
                CreateStore(), "account", "demo", 1, "assets",
                (_, _, _) => Task.FromResult(new NativeReplicaCachePage([theirs, other], [], null, "checkpoint")), default)
            : store.SaveDownloadedFeaturesAsync("assets", Guid.NewGuid().ToString("N"), [theirs, other]);
        await DownloadAsync();

        Assert.Equal([mine, other], await store.GetFeaturesAsync("assets"));

        await store.MarkUploadedAsync("edit", ["42"]);
        await DownloadAsync();

        Assert.Equal([theirs, other], await store.GetFeaturesAsync("assets"));
    }

    private static OfflineEditOperation CreateUpdate(string operationId, string payloadJson)
        => new()
        {
            OperationId = operationId,
            LayerKey = "assets",
            TargetCollection = "assets",
            OperationType = OfflineOperationType.Update,
            PayloadJson = payloadJson,
        };

    [Fact]
    public async Task UpsertFeatureAndEnqueueAsync_QueueFailureRollsBackFeatureAndSpatialIndex()
    {
        var store = CreateStore();
        await store.InitializeAsync();
        const string original = """{"attributes":{"OBJECTID":42},"geometry":{"x":1,"y":2}}""";
        const string edited = """{"attributes":{"OBJECTID":42},"geometry":{"x":10,"y":20}}""";
        await store.UpsertFeatureAsync("assets", original);
        await ExecuteNonQueryAsync("""
            CREATE TRIGGER reject_queue_insert BEFORE INSERT ON honua_sync_queue
            BEGIN SELECT RAISE(ABORT, 'simulated queue write failure'); END;
            """);

        await Assert.ThrowsAsync<GeoPackageStorageException>(() => store.UpsertFeatureAndEnqueueAsync(
            new OfflineEditOperation
            {
                OperationId = "record-42",
                LayerKey = "assets",
                TargetCollection = "assets",
                OperationType = OfflineOperationType.Update,
                PayloadJson = edited,
            }, edited));

        var reopened = CreateStore();
        Assert.Equal(original, Assert.Single(await reopened.GetFeaturesAsync("assets")));
        Assert.Single(await reopened.GetFeaturesAsync("assets", new BoundingBox(0, 0, 3, 3)));
        Assert.Empty(await reopened.GetFeaturesAsync("assets", new BoundingBox(9, 19, 11, 21)));
        Assert.Equal(0, await reopened.CountPendingAsync());
    }

    [Fact]
    public async Task MarkUploadedAsync_IgnoresBlankServerIds()
    {
        var store = CreateStore();
        await store.InitializeAsync();
        await store.EnqueueAsync(CreateQueuedOperation("blank-ids"));

        await store.MarkUploadedAsync("blank-ids", ["", "  ", "7"]);

        Assert.Equal(0, await store.CountPendingAsync());
        Assert.Equal(["7"], (await store.GetUploadAcknowledgementAsync("blank-ids"))!.ServerFeatureIds);
    }

    [Fact]
    public async Task MarkUploadedAsync_UnknownOperationThrowsInsteadOfDroppingIds()
    {
        var store = CreateStore();
        await store.InitializeAsync();

        await Assert.ThrowsAsync<InvalidOperationException>(() => store.MarkUploadedAsync("never-queued", ["42"]));
        Assert.Null(await store.GetUploadAcknowledgementAsync("never-queued"));
    }

    [Fact]
    public async Task GetUploadAcknowledgementAsync_BeforeAcknowledgementTableExistsReturnsNull()
    {
        var store = CreateStore();
        Assert.Null(await store.GetUploadAcknowledgementAsync("not-initialized"));

        await store.InitializeAsync();
        await ExecuteNonQueryAsync("DROP TABLE honua_upload_acknowledgements;");
        Assert.Null(await CreateStore().GetUploadAcknowledgementAsync("pre-upgrade-database"));
    }

    [Fact]
    public async Task UpsertFeatureAndEnqueueAsync_AcknowledgedOperationIdRollsBackFeatureAndSpatialIndex()
    {
        var store = CreateStore();
        await store.InitializeAsync();
        const string original = """{"attributes":{"OBJECTID":42},"geometry":{"x":1,"y":2}}""";
        const string edited = """{"attributes":{"OBJECTID":42},"geometry":{"x":10,"y":20}}""";
        await store.UpsertFeatureAsync("assets", original);
        await store.EnqueueAsync(CreateQueuedOperation("acknowledged-42"));
        await store.MarkUploadedAsync("acknowledged-42", ["42"]);

        var reused = new OfflineEditOperation
        {
            OperationId = "acknowledged-42",
            LayerKey = "assets",
            TargetCollection = "assets",
            OperationType = OfflineOperationType.Update,
            PayloadJson = edited,
        };
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.UpsertFeatureAndEnqueueAsync(reused, edited));

        var reopened = CreateStore();
        Assert.Equal(original, Assert.Single(await reopened.GetFeaturesAsync("assets")));
        Assert.Single(await reopened.GetFeaturesAsync("assets", new BoundingBox(0, 0, 3, 3)));
        Assert.Empty(await reopened.GetFeaturesAsync("assets", new BoundingBox(9, 19, 11, 21)));
        Assert.Equal(0, await reopened.CountPendingAsync());
    }

    private static OfflineEditOperation CreateQueuedOperation(string operationId) => new()
    {
        OperationId = operationId,
        LayerKey = "assets",
        TargetCollection = "assets",
        OperationType = OfflineOperationType.Update,
        PayloadJson = "{}",
    };

    [Fact]
    public async Task ClaimEditsAsync_UsesPriorityOrdering()
    {
        var store = CreateStore();
        await store.InitializeAsync();

        await store.EnqueueAsync(new OfflineEditOperation
        {
            OperationId = "op-2",
            LayerKey = "assets",
            TargetCollection = "assets",
            OperationType = OfflineOperationType.Update,
            PayloadJson = "{}",
            Priority = 20,
            CreatedAtUtc = DateTimeOffset.UtcNow,
        });

        await store.EnqueueAsync(new OfflineEditOperation
        {
            OperationId = "op-1",
            LayerKey = "assets",
            TargetCollection = "assets",
            OperationType = OfflineOperationType.Add,
            PayloadJson = "{}",
            Priority = 5,
            CreatedAtUtc = DateTimeOffset.UtcNow.AddMinutes(-1),
        });

        var pending = await store.ClaimEditsAsync(10);

        Assert.Equal(2, pending.Count);
        Assert.Equal("op-1", pending[0].OperationId);
        Assert.Equal("op-2", pending[1].OperationId);
    }

    [Fact]
    public async Task ClaimEditsAsync_ClaimsRowsToPreventDuplicateProcessing()
    {
        var store = CreateStore();
        await store.InitializeAsync();

        await store.EnqueueAsync(new OfflineEditOperation
        {
            OperationId = "op-1",
            LayerKey = "assets",
            TargetCollection = "assets",
            OperationType = OfflineOperationType.Update,
            PayloadJson = "{}",
            Priority = 5,
            CreatedAtUtc = DateTimeOffset.UtcNow,
        });

        var firstClaim = store.ClaimEditsAsync(1);
        var secondClaim = store.ClaimEditsAsync(1);
        await Task.WhenAll(firstClaim, secondClaim);
        var firstClaimResult = await firstClaim;
        var secondClaimResult = await secondClaim;

        Assert.Equal(1, firstClaimResult.Count + secondClaimResult.Count);
    }

    [Fact]
    public async Task ClaimEditsAsync_ReclaimsStaleInProgressOperations()
    {
        var store = new GeoPackageSyncStore(new GeoPackageSyncStoreOptions
        {
            DatabasePath = _databasePath,
            AllowUnencryptedStore = true,
            InProgressLeaseTimeout = TimeSpan.FromMinutes(5),
        });
        await store.InitializeAsync();

        await store.EnqueueAsync(new OfflineEditOperation
        {
            OperationId = "stale-op",
            LayerKey = "assets",
            TargetCollection = "assets",
            OperationType = OfflineOperationType.Update,
            PayloadJson = "{}",
            Priority = 1,
            CreatedAtUtc = DateTimeOffset.UtcNow,
        });

        var firstClaim = await store.ClaimEditsAsync(1);
        Assert.Single(firstClaim);
        Assert.Equal("stale-op", firstClaim[0].OperationId);

        var immediateClaim = await store.ClaimEditsAsync(1);
        Assert.Empty(immediateClaim);

        await SetClaimedAtUtcAsync("stale-op", DateTimeOffset.UtcNow.AddMinutes(-10));

        var reclaimed = await store.ClaimEditsAsync(1);
        Assert.Single(reclaimed);
        Assert.Equal("stale-op", reclaimed[0].OperationId);
    }

    [Fact]
    public async Task ClaimEditsAsync_WithLayerKeyPrefix_ClaimsOnlyMatchingLayerKeys()
    {
        var store = CreateStore();
        await store.InitializeAsync();

        await store.EnqueueAsync(new OfflineEditOperation
        {
            OperationId = "area-1-op",
            LayerKey = "sdk-package:area-1:parks",
            TargetCollection = "parks",
            OperationType = OfflineOperationType.Update,
            PayloadJson = "{}",
            Priority = 1,
            CreatedAtUtc = DateTimeOffset.UtcNow,
        });

        await store.EnqueueAsync(new OfflineEditOperation
        {
            OperationId = "area-2-op",
            LayerKey = "sdk-package:area-2:parks",
            TargetCollection = "parks",
            OperationType = OfflineOperationType.Update,
            PayloadJson = "{}",
            Priority = 1,
            CreatedAtUtc = DateTimeOffset.UtcNow,
        });

        var area1Pending = await store.ClaimEditsAsync(10, "sdk-package:area-1:");
        var area2Pending = await store.ClaimEditsAsync(10, "sdk-package:area-2:");

        Assert.Collection(area1Pending, operation => Assert.Equal("area-1-op", operation.OperationId));
        Assert.Collection(area2Pending, operation => Assert.Equal("area-2-op", operation.OperationId));
    }

    [Fact]
    public async Task PendingOperations_PersistAcrossStoreRestart()
    {
        var firstStore = CreateStore();
        await firstStore.InitializeAsync();

        await firstStore.EnqueueAsync(new OfflineEditOperation
        {
            OperationId = "restart-op",
            LayerKey = "assets",
            TargetCollection = "assets",
            OperationType = OfflineOperationType.Update,
            PayloadJson = "{}",
            Priority = 1,
            CreatedAtUtc = DateTimeOffset.UtcNow,
        });

        var restartedStore = CreateStore();
        await restartedStore.InitializeAsync();
        var pending = await restartedStore.ClaimEditsAsync(10);

        Assert.Single(pending);
        Assert.Equal("restart-op", pending[0].OperationId);
        Assert.Equal(OfflineOperationType.Update, pending[0].OperationType);
    }

    [Fact]
    public async Task MapAreas_CanBeUpsertedAndListed()
    {
        var store = CreateStore();
        await store.InitializeAsync();

        await store.UpsertMapAreaAsync(new MapAreaPackage
        {
            AreaId = "district-1",
            Name = "District 1",
            BoundingBox = new BoundingBox(-158.0, 21.2, -157.7, 21.5),
            MinZoom = 10,
            MaxZoom = 16,
            GeoPackagePath = "/data/district-1.gpkg",
        });

        var mapAreas = await store.ListMapAreasAsync();

        Assert.Single(mapAreas);
        Assert.Equal("district-1", mapAreas[0].AreaId);
        Assert.Equal(10, mapAreas[0].MinZoom);
    }

    [Fact]
    public async Task UpsertFeatureAsync_WithPointGeometry_CreatesRTreeIndexAndSupportsBboxQuery()
    {
        var store = CreateStore();
        await store.InitializeAsync();

        await store.UpsertFeatureAsync(
            "parks",
            """{"attributes":{"OBJECTID":1,"name":"Inside"},"geometry":{"x":-157.8,"y":21.3}}""");
        await store.UpsertFeatureAsync(
            "parks",
            """{"attributes":{"OBJECTID":2,"name":"Outside"},"geometry":{"x":-158.2,"y":21.9}}""");

        var hits = await store.GetFeaturesAsync("parks", new BoundingBox(-157.9, 21.2, -157.7, 21.4));
        var indexedRows = await CountRowsAsync("rtree_honua_features");

        Assert.Single(hits);
        Assert.Contains("Inside", hits[0], StringComparison.Ordinal);
        Assert.Equal(2, indexedRows);
    }

    [Fact]
    public async Task UpsertFeatureAsync_WithThreeDimensionalGeoJsonBbox_IndexesXyExtent()
    {
        var store = CreateStore();
        await store.InitializeAsync();

        await store.UpsertFeatureAsync(
            "routes",
            """
            {
              "type": "Feature",
              "properties": { "FID": 1, "name": "Ridgeline" },
              "bbox": [10, 20, 5, 30, 40, 9],
              "geometry": {
                "type": "LineString",
                "coordinates": [[10, 20, 5], [30, 40, 9]]
              }
            }
            """);

        var hits = await store.GetFeaturesAsync("routes", new BoundingBox(29, 39, 31, 41));
        var misses = await store.GetFeaturesAsync("routes", new BoundingBox(4, 4, 6, 6));

        Assert.Single(hits);
        Assert.Contains("Ridgeline", hits[0], StringComparison.Ordinal);
        Assert.Empty(misses);
    }

    [Fact]
    public async Task UpsertFeatureAsync_WithGeoJsonLineStringGeometry_CreatesRTreeIndexAndSupportsBboxQuery()
    {
        var store = CreateStore();
        await store.InitializeAsync();

        await store.UpsertFeatureAsync(
            "routes",
            """
            {
              "type": "Feature",
              "properties": { "OBJECTID": 3, "name": "Route" },
              "geometry": {
                "type": "LineString",
                "coordinates": [[-157.86, 21.29], [-157.81, 21.34]]
              }
            }
            """);

        var hits = await store.GetFeaturesAsync("routes", new BoundingBox(-157.9, 21.2, -157.8, 21.4));
        var misses = await store.GetFeaturesAsync("routes", new BoundingBox(-158.3, 21.7, -158.1, 21.9));

        Assert.Single(hits);
        Assert.Contains("Route", hits[0], StringComparison.Ordinal);
        Assert.Empty(misses);
    }

    [Fact]
    public async Task UpsertFeatureAsync_WithGeoJsonPolygonGeometry_CreatesRTreeIndexAndSupportsBboxQuery()
    {
        var store = CreateStore();
        await store.InitializeAsync();

        await store.UpsertFeatureAsync(
            "parcels",
            """
            {
              "type": "Feature",
              "properties": { "OBJECTID": 4, "name": "Parcel" },
              "geometry": {
                "type": "Polygon",
                "coordinates": [[
                  [-157.90, 21.30],
                  [-157.82, 21.30],
                  [-157.82, 21.36],
                  [-157.90, 21.36],
                  [-157.90, 21.30]
                ]]
              }
            }
            """);

        var hits = await store.GetFeaturesAsync("parcels", new BoundingBox(-157.88, 21.31, -157.84, 21.34));
        var misses = await store.GetFeaturesAsync("parcels", new BoundingBox(-158.3, 21.7, -158.1, 21.9));

        Assert.Single(hits);
        Assert.Contains("Parcel", hits[0], StringComparison.Ordinal);
        Assert.Empty(misses);
    }

    [Fact]
    public async Task UpsertFeatureAsync_DefaultsFeatureLayerCrsMetadataToEpsg4326()
    {
        var store = CreateStore();
        await store.InitializeAsync();

        await store.UpsertFeatureAsync(
            "parks",
            """{"attributes":{"OBJECTID":1},"geometry":{"x":-157.8,"y":21.3}}""");

        var metadata = await store.GetFeatureLayerMetadataAsync("parks");

        Assert.NotNull(metadata);
        Assert.Equal("EPSG:4326", metadata!.CrsIdentifier);
        Assert.Equal(4326, metadata.SrsId);
    }

    [Fact]
    public async Task UpsertFeatureAsync_PreservesFeatureServerSpatialReferenceMetadata()
    {
        var store = CreateStore();
        await store.InitializeAsync();

        await store.UpsertFeatureAsync(
            "meters",
            """{"attributes":{"OBJECTID":1},"geometry":{"x":-17566607.5,"y":2425287.9,"spatialReference":{"wkid":102100,"latestWkid":3857}}}""");

        var metadata = await store.GetFeatureLayerMetadataAsync("meters");
        var hits = await store.GetFeaturesAsync(
            "meters",
            new FeatureBoundingBox
            {
                MinX = -17566608,
                MinY = 2425287,
                MaxX = -17566607,
                MaxY = 2425289,
                Crs = "EPSG:3857",
            });
        var srsName = await ReadStringScalarAsync("SELECT srs_name FROM gpkg_spatial_ref_sys WHERE srs_id = 3857;");

        Assert.NotNull(metadata);
        Assert.Equal("EPSG:3857", metadata!.CrsIdentifier);
        Assert.Equal(3857, metadata.SrsId);
        Assert.Single(hits);
        Assert.Equal("WGS 84 / Pseudo-Mercator", srsName);
    }

    [Fact]
    public async Task UpsertFeaturesAsync_BatchHoistsLayerMetadataAndPreservesExplicitSpatialReference()
    {
        var store = CreateStore();
        await store.InitializeAsync();

        await store.UpsertFeaturesAsync(
            "batch-meters",
            [
                """{"attributes":{"OBJECTID":1,"name":"DefaultFirst"},"geometry":{"x":-17566607.5,"y":2425287.9}}""",
                """{"attributes":{"OBJECTID":2,"name":"ExplicitSecond"},"geometry":{"x":-17566607.2,"y":2425288.1,"spatialReference":{"wkid":102100,"latestWkid":3857}}}""",
                """{"attributes":{"OBJECTID":3,"name":"ExplicitThird"},"geometry":{"x":-17566607.1,"y":2425288.2,"spatialReference":{"wkid":102100,"latestWkid":3857}}}""",
            ]);

        var metadata = await store.GetFeatureLayerMetadataAsync("batch-meters");
        var features = await store.GetFeaturesAsync("batch-meters");

        Assert.NotNull(metadata);
        Assert.Equal("EPSG:3857", metadata!.CrsIdentifier);
        Assert.Equal(3857, metadata.SrsId);
        Assert.Equal(3, features.Count);
    }

    [Fact]
    public async Task GetFeaturesAsync_WithLegacyMissingLayerMetadata_BackfillsCrsFromCachedFeatures()
    {
        var store = CreateStore();
        await store.InitializeAsync();
        await store.UpsertFeatureAsync(
            "meters",
            """{"attributes":{"OBJECTID":1,"name":"Inside"},"geometry":{"x":-17566607.5,"y":2425287.9,"spatialReference":{"wkid":102100,"latestWkid":3857}}}""");
        await ExecuteNonQueryAsync("DELETE FROM honua_feature_layers WHERE layer_key = 'meters';");

        var hits = await store.GetFeaturesAsync(
            "meters",
            new FeatureBoundingBox
            {
                MinX = -17566608,
                MinY = 2425287,
                MaxX = -17566607,
                MaxY = 2425289,
                Crs = "EPSG:3857",
            });
        var metadata = await store.GetFeatureLayerMetadataAsync("meters");

        Assert.Single(hits);
        Assert.Contains("Inside", hits[0], StringComparison.Ordinal);
        Assert.NotNull(metadata);
        Assert.Equal("EPSG:3857", metadata!.CrsIdentifier);
        Assert.Equal(3857, metadata.SrsId);
    }

    [Fact]
    public async Task GetFeaturesAsync_WithSdkBoundingBox_RejectsCrsMismatch()
    {
        var store = CreateStore();
        await store.InitializeAsync();
        await store.UpsertFeatureAsync(
            "parks",
            """{"attributes":{"OBJECTID":1},"geometry":{"x":-157.8,"y":21.3}}""");

        var exception = await Assert.ThrowsAsync<GeoPackageStorageException>(() =>
            store.GetFeaturesAsync(
                "parks",
                new FeatureBoundingBox
                {
                    MinX = -17566608,
                    MinY = 2425287,
                    MaxX = -17566607,
                    MaxY = 2425289,
                    Crs = "EPSG:3857",
                }));

        Assert.Equal("crs-mismatch", exception.Problem?.Code);
    }

    [Fact]
    public async Task UpsertFeatureAsync_InvalidFeatureJson_MapsStorageProblem()
    {
        var store = CreateStore();
        await store.InitializeAsync();

        var exception = await Assert.ThrowsAsync<GeoPackageStorageException>(() =>
            store.UpsertFeatureAsync("parks", """{"geometry":{"x":-157.8,"y":21.3}}"""));

        Assert.Equal("invalid-feature-json", exception.Problem?.Code);
        Assert.StartsWith("https://honua.io/problems/mobile/storage/", exception.Problem?.Type, StringComparison.Ordinal);
    }

    [Fact]
    public async Task EvictExpiredFeaturesAsync_RemovesExpiredLayerCacheEntries()
    {
        var timeProvider = new MutableTimeProvider(DateTimeOffset.Parse("2026-05-01T00:00:00Z", CultureInfo.InvariantCulture));
        var store = new GeoPackageSyncStore(new GeoPackageSyncStoreOptions
        {
            DatabasePath = _databasePath,
            AllowUnencryptedStore = true,
            TimeProvider = timeProvider,
            LayerFeatureCacheTtls = new Dictionary<string, TimeSpan>
            {
                ["parks"] = TimeSpan.FromMinutes(5),
            },
        });
        await store.InitializeAsync();

        await store.UpsertFeatureAsync(
            "parks",
            """{"attributes":{"OBJECTID":1},"geometry":{"x":-157.8,"y":21.3}}""");
        Assert.Single(await store.GetFeaturesAsync("parks"));

        timeProvider.Advance(TimeSpan.FromMinutes(6));
        var evicted = await store.EvictExpiredFeaturesAsync();

        Assert.Equal(1, evicted);
        Assert.Empty(await store.GetFeaturesAsync("parks"));
        Assert.Equal(0, await CountRowsAsync("rtree_honua_features"));
    }

    [Fact]
    public async Task InitializeAsync_HandlesDatabasePathsWithConnectionStringCharacters()
    {
        var databasePath = Path.Combine(Path.GetTempPath(), $"honua-mobile-{Guid.NewGuid():N};Mode=Memory.gpkg");

        try
        {
            var store = new GeoPackageSyncStore(new GeoPackageSyncStoreOptions
            {
                DatabasePath = databasePath,
                AllowUnencryptedStore = true,
            });

            await store.InitializeAsync();
            await store.SetSyncCursorAsync("replica", "cursor-1");

            var cursor = await store.GetSyncCursorAsync("replica");

            Assert.Equal("cursor-1", cursor);
            Assert.True(File.Exists(databasePath));
        }
        finally
        {
            if (File.Exists(databasePath))
            {
                File.Delete(databasePath);
            }
        }
    }

    [Fact]
    public async Task UpsertFeatures_WritesValidOgcGeoPackageFeatureTablesAndBinaryGeometryHeaders()
    {
        var store = CreateStore();
        await store.InitializeAsync();

        await store.UpsertFeaturesAsync(
            "parks",
            [
                """
                {
                  "type": "Feature",
                  "properties": { "OBJECTID": 10, "name": "Ala Moana", "active": true, "acres": 119.5 },
                  "geometry": { "type": "Point", "coordinates": [-157.85, 21.29] }
                }
                """,
                """
                {
                  "type": "Feature",
                  "properties": { "OBJECTID": 20, "name": "Kapiolani", "active": false, "acres": 300.0 },
                  "geometry": { "type": "Point", "coordinates": [-157.82, 21.26, 14.5] }
                }
                """,
            ]);

        var metadata = await store.GetFeatureLayerMetadataAsync("parks");
        Assert.NotNull(metadata);
        Assert.Equal("features_parks", metadata!.FeatureTableName);
        Assert.Equal(4326, metadata.SrsId);

        await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = _databasePath,
        }.ToString());
        await connection.OpenAsync();

        // 1. Verify SQLite GeoPackage magic application_id ('GPKG' = 0x47504B47 = 1196444487) and version.
        await using (var pragmaCmd = connection.CreateCommand())
        {
            pragmaCmd.CommandText = "PRAGMA application_id;";
            Assert.Equal(0x47504B47L, (long)(await pragmaCmd.ExecuteScalarAsync() ?? 0L));
            pragmaCmd.CommandText = "PRAGMA user_version;";
            Assert.Equal(10300L, (long)(await pragmaCmd.ExecuteScalarAsync() ?? 0L));
        }

        // 2. Verify gpkg_contents registers the layer with data_type = 'features' and exact bounds.
        await using (var contentsCmd = connection.CreateCommand())
        {
            contentsCmd.CommandText = @"
SELECT data_type, identifier, srs_id, min_x, min_y, max_x, max_y
FROM gpkg_contents
WHERE table_name = 'features_parks';
";
            await using var reader = await contentsCmd.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());
            Assert.Equal("features", reader.GetString(0));
            Assert.Equal("parks", reader.GetString(1));
            Assert.Equal(4326, reader.GetInt32(2));
            Assert.Equal(-157.85, reader.GetDouble(3), precision: 6);
            Assert.Equal(21.26, reader.GetDouble(4), precision: 6);
            Assert.Equal(-157.82, reader.GetDouble(5), precision: 6);
            Assert.Equal(21.29, reader.GetDouble(6), precision: 6);
        }

        // 3. Verify gpkg_geometry_columns registers 'geom' with 'POINT' and SRS 4326.
        await using (var geomColCmd = connection.CreateCommand())
        {
            geomColCmd.CommandText = @"
SELECT column_name, geometry_type_name, srs_id, z, m
FROM gpkg_geometry_columns
WHERE table_name = 'features_parks';
";
            await using var reader = await geomColCmd.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());
            Assert.Equal("geom", reader.GetString(0));
            Assert.Equal("POINT", reader.GetString(1));
            Assert.Equal(4326, reader.GetInt32(2));
            Assert.Equal(2, reader.GetInt32(3));
            Assert.Equal(2, reader.GetInt32(4));
        }

        // 4. Verify OGC feature table rows, Standard GeoPackageBinary header bytes, WKB geometry, and typed attributes.
        await using (var rowCmd = connection.CreateCommand())
        {
            rowCmd.CommandText = @"
SELECT fid, geom, name, active, acres
FROM features_parks
ORDER BY fid ASC;
";
            await using var reader = await rowCmd.ExecuteReaderAsync();

            Assert.True(await reader.ReadAsync());
            Assert.Equal(10L, reader.GetInt64(0));
            var blob10 = (byte[])reader.GetValue(1);
            Assert.Equal((byte)'G', blob10[0]);
            Assert.Equal((byte)'P', blob10[1]);
            Assert.Equal((byte)0x00, blob10[2]);
            // Standard binary (bit 5 = 0), non-empty (bit 4 = 0), XY envelope code 1 (bits 3..1 = 001), little-endian (bit 0 = 1) => 0x03.
            Assert.Equal((byte)0x03, blob10[3]);
            Assert.True(GeoPackageBinaryGeometry.TryDecode(blob10, out var header10, out var geom10));
            Assert.True(header10.IsStandardBinary);
            Assert.False(header10.IsEmpty);
            Assert.Equal(1, header10.EnvelopeIndicator);
            Assert.Equal(4326, header10.SrsId);
            Assert.Equal([-157.85, -157.85, 21.29, 21.29], header10.Envelope);
            var point10 = Assert.IsType<NetTopologySuite.Geometries.Point>(geom10);
            Assert.Equal(-157.85, point10.X, precision: 6);
            Assert.Equal(21.29, point10.Y, precision: 6);
            Assert.Equal("Ala Moana", reader.GetString(2));
            Assert.Equal(1L, reader.GetInt64(3));
            Assert.Equal(119.5, reader.GetDouble(4), precision: 6);

            Assert.True(await reader.ReadAsync());
            Assert.Equal(20L, reader.GetInt64(0));
            var blob20 = (byte[])reader.GetValue(1);
            // 3D XYZ envelope code 2 (bits 3..1 = 010), little-endian (bit 0 = 1) => 0x05.
            Assert.Equal((byte)0x05, blob20[3]);
            Assert.True(GeoPackageBinaryGeometry.TryDecode(blob20, out var header20, out var geom20));
            Assert.Equal(2, header20.EnvelopeIndicator);
            Assert.Equal([-157.82, -157.82, 21.26, 21.26, 14.5, 14.5], header20.Envelope);
            var point20 = Assert.IsType<NetTopologySuite.Geometries.Point>(geom20);
            Assert.Equal(14.5, point20.Z, precision: 6);
            Assert.Equal("Kapiolani", reader.GetString(2));
            Assert.Equal(0L, reader.GetInt64(3));
            Assert.Equal(300.0, reader.GetDouble(4), precision: 6);
        }

        // 5. Verify DeleteFeatureAsync removes the row from the OGC feature table and updates gpkg_contents bounds.
        await store.DeleteFeatureAsync("parks", 10);
        Assert.Equal(1L, await CountRowsAsync("features_parks"));
        await using (var boundsAfterDeleteCmd = connection.CreateCommand())
        {
            boundsAfterDeleteCmd.CommandText = "SELECT min_x, max_x FROM gpkg_contents WHERE table_name = 'features_parks';";
            await using var reader = await boundsAfterDeleteCmd.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());
            Assert.Equal(-157.82, reader.GetDouble(0), precision: 6);
            Assert.Equal(-157.82, reader.GetDouble(1), precision: 6);
        }
    }

    [Fact]
    public async Task NativeReplicaSync_MaintainsOgcGeoPackageFeatureTableAcrossBaselineAndDelta()
    {
        const string scope = "native-replica:v1:ogc-check";
        const string layer = "mobile_offline_demo/FeatureServer/68910";
        var tableName = NativeReplicaFeatureStore.GetOgcFeatureTableName(layer);

        var store = CreateStore();
        await store.InitializeAsync();

        var initialCursor = await store.GetNativeReplicaCursorAsync(scope, default);
        var baselineCursor = new NativeReplicaCursor("cp-1", null);
        await store.CommitNativeReplicaPageAsync(
            scope,
            layer,
            initialCursor,
            baselineCursor,
            [
                """{"objectId":1,"attributes":{"site_name":"North Pump"},"geometry":{"x":-157.86,"y":21.31,"spatialReference":{"wkid":4326}}}""",
                """{"objectId":2,"attributes":{"site_name":"South Valve"},"geometry":{"x":-157.84,"y":21.28,"spatialReference":{"wkid":4326}}}""",
            ],
            [],
            default);

        Assert.Equal(2L, await CountRowsAsync($"\"{tableName}\""));
        Assert.Equal("features", await ReadStringScalarAsync($"SELECT data_type FROM gpkg_contents WHERE table_name = '{tableName}';"));
        Assert.Equal(layer, await ReadStringScalarAsync($"SELECT identifier FROM gpkg_contents WHERE table_name = '{tableName}';"));

        var deltaCursor = new NativeReplicaCursor("cp-2", null);
        await store.CommitNativeReplicaPageAsync(
            scope,
            layer,
            baselineCursor,
            deltaCursor,
            [
                """{"objectId":2,"attributes":{"site_name":"South Valve Updated"},"geometry":{"x":-157.83,"y":21.27,"spatialReference":{"wkid":4326}}}""",
            ],
            [1],
            default);

        Assert.Equal(1L, await CountRowsAsync($"\"{tableName}\""));
        Assert.Equal(
            "South Valve Updated",
            await ReadStringScalarAsync($"SELECT site_name FROM \"{tableName}\" WHERE fid = 2;"));
    }

    [Fact]
    public async Task UpsertFeatures_HandlesMixedGeometriesAbsentAttributesCollisionsAndDegenerateShapes()
    {
        var store = CreateStore();
        await store.InitializeAsync();

        // 1. Mixed geometries: Point -> Polygon -> Point must retain generic 'GEOMETRY', never narrow back to 'POINT'.
        await store.UpsertFeatureAsync(
            "mixed",
            """
            {
              "type": "Feature",
              "properties": { "OBJECTID": 1, "name": "Alpha", "notes": "stale-note", "a-b": 10, "a_b": 20 },
              "geometry": { "type": "Point", "coordinates": [-157.85, 21.30] }
            }
            """);
        await store.UpsertFeatureAsync(
            "mixed",
            """
            {
              "type": "Feature",
              "properties": { "OBJECTID": 2, "name": "Zone" },
              "geometry": {
                "type": "Polygon",
                "coordinates": [[[-157.86, 21.29], [-157.84, 21.29], [-157.84, 21.31], [-157.86, 21.31], [-157.86, 21.29]]]
              }
            }
            """);
        await store.UpsertFeatureAsync(
            "mixed",
            """
            {
              "type": "Feature",
              "properties": { "OBJECTID": 3, "a_b": 22, "a-b": 11 },
              "geometry": { "type": "Point", "coordinates": [-157.83, 21.28] }
            }
            """);

        Assert.Equal(
            "GEOMETRY",
            await ReadStringScalarAsync("SELECT geometry_type_name FROM gpkg_geometry_columns WHERE table_name = 'features_mixed';"));

        // 2. Replace feature 1 without 'notes': omitted attribute column must be cleared to NULL.
        await store.UpsertFeatureAsync(
            "mixed",
            """
            {
              "type": "Feature",
              "properties": { "OBJECTID": 1, "name": "Alpha Replaced" },
              "geometry": { "type": "Point", "coordinates": [-157.85, 21.30] }
            }
            """);

        await using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = _databasePath,
        }.ToString()))
        {
            await connection.OpenAsync();
            await using var cmd = connection.CreateCommand();
            cmd.CommandText = @"
SELECT fid, name, notes, ""a_b"", ""attr_a_b""
FROM features_mixed
ORDER BY fid ASC;
";
            await using var reader = await cmd.ExecuteReaderAsync();

            Assert.True(await reader.ReadAsync());
            Assert.Equal(1L, reader.GetInt64(0));
            Assert.Equal("Alpha Replaced", reader.GetString(1));
            Assert.True(reader.IsDBNull(2));
            Assert.True(reader.IsDBNull(3));
            Assert.True(reader.IsDBNull(4));

            Assert.True(await reader.ReadAsync());
            Assert.Equal(2L, reader.GetInt64(0));

            Assert.True(await reader.ReadAsync());
            Assert.Equal(3L, reader.GetInt64(0));
            // Exact match 'a_b' maps deterministically to 'a_b' (22) and 'a-b' maps to 'attr_a_b' (11).
            Assert.Equal(22L, reader.GetInt64(3));
            Assert.Equal(11L, reader.GetInt64(4));
        }

        // 3. Degenerate geometry (2-point ring) must store NULL geom without failing upsert or InitializeAsync backfill.
        await store.UpsertFeatureAsync(
            "mixed",
            """
            {
              "type": "Feature",
              "properties": { "OBJECTID": 4, "name": "BrokenRing" },
              "geometry": { "type": "Polygon", "coordinates": [[[0, 0], [1, 1]]] }
            }
            """);

        await ExecuteNonQueryAsync(@"
DELETE FROM gpkg_geometry_columns WHERE table_name = 'features_mixed';
DELETE FROM gpkg_contents WHERE table_name = 'features_mixed';
");
        await store.InitializeAsync();

        Assert.Equal(4L, await CountRowsAsync("features_mixed"));
        Assert.Equal("BrokenRing", await ReadStringScalarAsync("SELECT name FROM features_mixed WHERE fid = 4;"));
    }

    [Fact]
    public async Task UpsertFeature_WithLayerKeyMatchingMetadataTable_UsesUniqueContentsIdentifier()
    {
        var store = CreateStore();
        await store.InitializeAsync();

        await store.UpsertFeatureAsync(
            "honua_features",
            """{"attributes":{"OBJECTID":1,"label":"safe"},"geometry":{"x":-157.8,"y":21.3}}""");

        var tableName = NativeReplicaFeatureStore.GetOgcFeatureTableName("honua_features");
        Assert.Equal(
            tableName,
            await ReadStringScalarAsync($"SELECT identifier FROM gpkg_contents WHERE table_name = '{tableName}';"));
    }

    [Fact]
    public async Task UpsertFeature_WidensAttributeColumnTypeAcrossSeparateWritesAndReprojectsMixedExplicitCrs()
    {
        var store = CreateStore();
        await store.InitializeAsync();

        // Separate writes where numeric attribute 'score' starts as INTEGER and later receives REAL.
        await store.UpsertFeatureAsync(
            "metrics",
            """{"attributes":{"OBJECTID":1,"score":1},"geometry":{"x":-157.85,"y":21.30}}""");
        await store.UpsertFeatureAsync(
            "metrics",
            """{"attributes":{"OBJECTID":2,"score":1.5},"geometry":{"x":-157.84,"y":21.31}}""");

        await using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = _databasePath,
        }.ToString()))
        {
            await connection.OpenAsync();
            await using var infoCmd = connection.CreateCommand();
            infoCmd.CommandText = "PRAGMA table_info('features_metrics');";
            string? scoreDeclType = null;
            await using (var reader = await infoCmd.ExecuteReaderAsync())
            {
                while (await reader.ReadAsync())
                {
                    if (string.Equals(reader.GetString(1), "score", StringComparison.OrdinalIgnoreCase))
                    {
                        scoreDeclType = reader.GetString(2);
                    }
                }
            }

            Assert.Equal("REAL", scoreDeclType);

            await using var rowCmd = connection.CreateCommand();
            rowCmd.CommandText = "SELECT score FROM features_metrics ORDER BY fid ASC;";
            await using var rowReader = await rowCmd.ExecuteReaderAsync();
            Assert.True(await rowReader.ReadAsync());
            Assert.Equal(1.0, rowReader.GetDouble(0), precision: 6);
            Assert.True(await rowReader.ReadAsync());
            Assert.Equal(1.5, rowReader.GetDouble(0), precision: 6);
        }

        // Mixed explicit CRSs in one batch (EPSG:4326 followed by EPSG:3857) must reproject to layer CRS 3857.
        await store.UpsertFeaturesAsync(
            "reprojected",
            [
                """{"attributes":{"OBJECTID":1},"geometry":{"x":-157.85,"y":21.30,"spatialReference":{"wkid":4326}}}""",
                """{"attributes":{"OBJECTID":2},"geometry":{"x":-17566607.0,"y":2425288.0,"spatialReference":{"wkid":3857}}}""",
            ]);

        await using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = _databasePath,
        }.ToString()))
        {
            await connection.OpenAsync();
            await using var geomCmd = connection.CreateCommand();
            geomCmd.CommandText = "SELECT geom FROM features_reprojected WHERE fid = 1;";
            var blob = (byte[]?)await geomCmd.ExecuteScalarAsync();
            Assert.NotNull(blob);
            Assert.True(GeoPackageBinaryGeometry.TryDecode(blob!, out var header, out var geometry));
            Assert.Equal(3857, header.SrsId);
            var point = Assert.IsType<NetTopologySuite.Geometries.Point>(geometry);
            Assert.InRange(point.X, -17_575_000, -17_570_000);
            Assert.InRange(point.Y, 2_425_000, 2_430_000);
        }
    }

    [Fact]
    public async Task UpsertFeature_KeepsCustomWktDefinitionAcrossSeparateWrites()
    {
        const string wkt = "GEOGCS[\"Custom Datum Lon/Lat\",DATUM[\"Custom\",SPHEROID[\"GRS 1980\",6378137,298.257222101]],PRIMEM[\"Greenwich\",0],UNIT[\"Degree\",0.0174532925199433]]";
        var store = CreateStore();
        await store.InitializeAsync();

        await store.UpsertFeatureAsync(
            "custom-wkt",
            """{"attributes":{"OBJECTID":1},"geometry":{"x":-157.85,"y":21.30,"spatialReference":{"wkt":"GEOGCS[\"Custom Datum Lon/Lat\",DATUM[\"Custom\",SPHEROID[\"GRS 1980\",6378137,298.257222101]],PRIMEM[\"Greenwich\",0],UNIT[\"Degree\",0.0174532925199433]]"}}}""");
        await store.UpsertFeatureAsync(
            "custom-wkt",
            """{"attributes":{"OBJECTID":2},"geometry":{"x":-157.84,"y":21.31,"spatialReference":{"wkt":"GEOGCS[\"Custom Datum Lon/Lat\",DATUM[\"Custom\",SPHEROID[\"GRS 1980\",6378137,298.257222101]],PRIMEM[\"Greenwich\",0],UNIT[\"Degree\",0.0174532925199433]]"}}}""");

        var metadata = await store.GetFeatureLayerMetadataAsync("custom-wkt");
        Assert.NotNull(metadata);
        var srsId = metadata!.SrsId;
        Assert.InRange(srsId, 1_000_000_000, 1_999_999_999);
        Assert.Equal("NONE", await ReadStringScalarAsync($"SELECT organization FROM gpkg_spatial_ref_sys WHERE srs_id = {srsId};"));
        Assert.Equal(wkt, await ReadStringScalarAsync($"SELECT definition FROM gpkg_spatial_ref_sys WHERE srs_id = {srsId};"));
        Assert.Equal(2, (await store.GetFeaturesAsync("custom-wkt")).Count);
    }

    public void Dispose()
    {
        if (File.Exists(_databasePath))
        {
            File.Delete(_databasePath);
        }
    }

    private static Task<IReadOnlyList<string>> FindNothing(IReadOnlyList<CachedFeatureKey> features, CancellationToken ct)
        => Task.FromResult<IReadOnlyList<string>>([]);

    private GeoPackageSyncStore CreateStore()
    {
        return new GeoPackageSyncStore(new GeoPackageSyncStoreOptions
        {
            DatabasePath = _databasePath,
            AllowUnencryptedStore = true,
        });
    }

    private async Task SetClaimedAtUtcAsync(string operationId, DateTimeOffset claimedAtUtc)
    {
        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = _databasePath,
        };

        await using var connection = new SqliteConnection(builder.ToString());
        await connection.OpenAsync();

        await using var command = connection.CreateCommand();
        command.CommandText = @"
UPDATE honua_sync_queue
SET claimed_at_utc = $claimed_at_utc
WHERE operation_id = $operation_id;
";
        command.Parameters.AddWithValue("$claimed_at_utc", claimedAtUtc.ToString("O", CultureInfo.InvariantCulture));
        command.Parameters.AddWithValue("$operation_id", operationId);

        await command.ExecuteNonQueryAsync();
    }

    private async Task<long> CountRowsAsync(string tableName)
    {
        await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = _databasePath,
        }.ToString());
        await connection.OpenAsync();

        await using var command = connection.CreateCommand();
        command.CommandText = $"SELECT COUNT(*) FROM {tableName};";
        return (long)(await command.ExecuteScalarAsync() ?? 0L);
    }

    private async Task<string?> ReadStringScalarAsync(string sql)
    {
        await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = _databasePath,
        }.ToString());
        await connection.OpenAsync();

        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        return await command.ExecuteScalarAsync() as string;
    }

    private async Task ExecuteNonQueryAsync(string sql)
    {
        await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = _databasePath,
        }.ToString());
        await connection.OpenAsync();

        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync();
    }

    [Fact]
    public async Task DeleteFeaturesAsync_MoreThan500Features_DeletesInChunksAcrossTablesAndRtree()
    {
        await using var store = new GeoPackageSyncStore(new GeoPackageSyncStoreOptions { DatabasePath = _databasePath, AllowUnencryptedStore = true });
        await store.InitializeAsync();

        var features = new List<string>(650);
        for (var i = 1; i <= 650; i++)
        {
            var lon = -158.0 + (i * 0.001);
            var lat = 21.3 + (i * 0.001);
            features.Add($"{{\"attributes\":{{\"OBJECTID\":{i},\"name\":\"item-{i}\"}},\"geometry\":{{\"x\":{lon.ToString(CultureInfo.InvariantCulture)},\"y\":{lat.ToString(CultureInfo.InvariantCulture)}}}}}");
        }

        await store.UpsertFeaturesAsync("chunk_layer", features);

        var toDelete = Enumerable.Range(1, 600).Select(static i => (long)i).ToArray();
        await store.DeleteFeaturesAsync("chunk_layer", toDelete);

        var remaining = await store.GetFeaturesAsync("chunk_layer");
        Assert.Equal(50, remaining.Count);
        Assert.Contains("\"OBJECTID\":601", remaining[0], StringComparison.Ordinal);
        Assert.Contains("\"OBJECTID\":650", remaining[^1], StringComparison.Ordinal);

        var bboxMatches = await store.GetFeaturesAsync("chunk_layer", new BoundingBox(-159.0, 20.0, -150.0, 30.0));
        Assert.Equal(50, bboxMatches.Count);

        await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = _databasePath }.ToString());
        await connection.OpenAsync();
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = $"SELECT COUNT(*) FROM \"{NativeReplicaFeatureStore.GetOgcFeatureTableName("chunk_layer")}\";";
        Assert.Equal(50L, (long)(await cmd.ExecuteScalarAsync() ?? 0L));
    }

    [Fact]
    public async Task StreamFeaturesAsync_AndGetFeaturesPageAsync_StreamAndPageNonExpiredFeaturesInOrder()
    {
        var time = new MutableTimeProvider(new DateTimeOffset(2026, 5, 1, 0, 0, 0, TimeSpan.Zero));
        await using var store = new GeoPackageSyncStore(new GeoPackageSyncStoreOptions
        {
            DatabasePath = _databasePath,
            AllowUnencryptedStore = true,
            DefaultFeatureCacheTtl = TimeSpan.FromMinutes(10),
            TimeProvider = time,
        });
        await store.InitializeAsync();

        await store.UpsertFeatureAsync("paged_layer", """{"attributes":{"OBJECTID":1,"name":"expired"},"geometry":{"x":-157.8,"y":21.3}}""");
        time.Advance(TimeSpan.FromMinutes(11));

        var fresh = Enumerable.Range(2, 7)
            .Select(i => $"{{\"attributes\":{{\"OBJECTID\":{i},\"name\":\"f-{i}\"}},\"geometry\":{{\"x\":-157.8,\"y\":21.3}}}}")
            .ToArray();
        await store.UpsertFeaturesAsync("paged_layer", fresh);

        var streamed = new List<string>();
        await foreach (var item in store.StreamFeaturesAsync("paged_layer"))
        {
            streamed.Add(item);
        }

        Assert.Equal(7, streamed.Count);
        Assert.Contains("\"OBJECTID\":2", streamed[0], StringComparison.Ordinal);
        Assert.Contains("\"OBJECTID\":8", streamed[^1], StringComparison.Ordinal);

        var page1 = await store.GetFeaturesPageAsync("paged_layer", limit: 3, offset: 0);
        var page2 = await store.GetFeaturesPageAsync("paged_layer", limit: 3, offset: 3);
        var page3 = await store.GetFeaturesPageAsync("paged_layer", limit: 3, offset: 6);
        var page4 = await store.GetFeaturesPageAsync("paged_layer", limit: 3, offset: 10);

        Assert.Equal(3, page1.Count);
        Assert.Equal(3, page2.Count);
        Assert.Single(page3);
        Assert.Empty(page4);
        Assert.Equal(streamed, [.. page1, .. page2, .. page3]);

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => store.GetFeaturesPageAsync("paged_layer", limit: 0));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => store.GetFeaturesPageAsync("paged_layer", limit: 5, offset: -1));
    }

    [Fact]
    public async Task EvictExpiredFeaturesAsync_MoreThan500ExpiredFeatures_EvictsInChunks()
    {
        var time = new MutableTimeProvider(new DateTimeOffset(2026, 5, 1, 0, 0, 0, TimeSpan.Zero));
        await using var store = new GeoPackageSyncStore(new GeoPackageSyncStoreOptions
        {
            DatabasePath = _databasePath,
            AllowUnencryptedStore = true,
            DefaultFeatureCacheTtl = TimeSpan.FromMinutes(5),
            TimeProvider = time,
        });
        await store.InitializeAsync();

        var expiredBatch = Enumerable.Range(1, 550)
            .Select(i => $"{{\"attributes\":{{\"OBJECTID\":{i},\"status\":\"old\"}},\"geometry\":{{\"x\":-157.8,\"y\":21.3}}}}")
            .ToArray();
        await store.UpsertFeaturesAsync("evict_layer", expiredBatch);

        time.Advance(TimeSpan.FromMinutes(6));

        var liveBatch = Enumerable.Range(551, 5)
            .Select(i => $"{{\"attributes\":{{\"OBJECTID\":{i},\"status\":\"live\"}},\"geometry\":{{\"x\":-157.8,\"y\":21.3}}}}")
            .ToArray();
        await store.UpsertFeaturesAsync("evict_layer", liveBatch);

        var evicted = await store.EvictExpiredFeaturesAsync();
        Assert.Equal(550, evicted);

        var remaining = await store.GetFeaturesAsync("evict_layer");
        Assert.Equal(5, remaining.Count);

        await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = _databasePath }.ToString());
        await connection.OpenAsync();
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = $"SELECT COUNT(*) FROM \"{NativeReplicaFeatureStore.GetOgcFeatureTableName("evict_layer")}\";";
        Assert.Equal(5L, (long)(await cmd.ExecuteScalarAsync() ?? 0L));
    }

    [Fact]
    public async Task UpsertFeatureAsync_WithNullGeometry_AcceptsFeature()
    {
        var store = CreateStore();
        await store.InitializeAsync();

        await store.UpsertFeaturesAsync(
            "null_geom_layer",
            [
                """{"attributes":{"OBJECTID":1,"name":"geo-services-null"},"geometry":null}""",
                """{"type":"Feature","id":"null-2","properties":{"OBJECTID":2,"name":"geojson-null"},"geometry":null}""",
                """{"attributes":{"OBJECTID":3,"name":"with-sr"},"geometry":null,"spatialReference":{"wkid":4326}}""",
                """{"attributes":{"OBJECTID":4,"name":"with-point"},"geometry":{"x":-157.8,"y":21.3}}""",
            ]);

        var stored = await store.GetFeaturesAsync("null_geom_layer");

        Assert.Equal(4, stored.Count);
        Assert.Contains(stored, row => row.Contains("geo-services-null", StringComparison.Ordinal));
        Assert.Contains(stored, row => row.Contains("geojson-null", StringComparison.Ordinal));
        Assert.Contains(stored, row => row.Contains("with-sr", StringComparison.Ordinal));
        Assert.Contains(stored, row => row.Contains("with-point", StringComparison.Ordinal));

        var bboxHits = await store.GetFeaturesAsync("null_geom_layer", new BoundingBox(-158.0, 21.0, -157.0, 22.0));
        Assert.Single(bboxHits);
        Assert.Contains("with-point", bboxHits[0], StringComparison.Ordinal);
    }

    private sealed class MutableTimeProvider : TimeProvider
    {
        private DateTimeOffset _now;

        public MutableTimeProvider(DateTimeOffset now)
        {
            _now = now;
        }

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan duration)
        {
            _now = _now.Add(duration);
        }
    }
}
