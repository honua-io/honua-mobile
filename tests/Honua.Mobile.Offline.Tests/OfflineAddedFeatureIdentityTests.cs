using System.Globalization;
using System.Text.Json;
using Honua.Mobile.Offline.GeoPackage;
using Microsoft.Data.Sqlite;

namespace Honua.Mobile.Offline.Tests;

public sealed class OfflineAddedFeatureIdentityTests : IAsyncDisposable
{
    private const string LayerKey = "sites";
    private readonly string _databasePath = Path.Combine(Path.GetTempPath(), $"honua-added-feature-{Guid.NewGuid():N}.gpkg");
    private readonly GeoPackageSyncStore _store;

    public OfflineAddedFeatureIdentityTests()
        => _store = new GeoPackageSyncStore(new GeoPackageSyncStoreOptions { DatabasePath = _databasePath, AllowUnencryptedStore = true });

    public async ValueTask DisposeAsync()
    {
        await _store.DisposeAsync();
        File.Delete(_databasePath);
    }

    [Fact]
    public async Task UploadedAdd_MovesTheCachedRowThatWasWrittenWithIt()
    {
        await _store.InitializeAsync();
        await _store.UpsertFeatureAndEnqueueAsync(
            CreateOperation("add", OfflineOperationType.Add, """{"feature":{"attributes":{"note":"new"}}}"""),
            """{"attributes":{"OBJECTID":-1,"note":"new"},"geometry":{"x":1,"y":2}}""");

        await _store.MarkUploadedAsync("add", ["41"]);

        using var cached = JsonDocument.Parse(Assert.Single(await _store.GetFeaturesAsync(LayerKey)));
        Assert.Equal(41, cached.RootElement.GetProperty("attributes").GetProperty("OBJECTID").GetInt64());
        Assert.Equal("new", cached.RootElement.GetProperty("attributes").GetProperty("note").GetString());
        Assert.Single(await _store.GetFeaturesAsync(LayerKey, new Honua.Sdk.Geometry.GeographicBoundingBox(0, 0, 3, 3)));
    }

    [Fact]
    public async Task UploadedAdd_KeepsACachedRowWithoutAnAssignedId()
    {
        await _store.InitializeAsync();
        await _store.UpsertFeatureAndEnqueueAsync(
            CreateOperation("add", OfflineOperationType.Add, """{"feature":{"attributes":{"note":"new"}}}"""), CreateFeature(0, "new"));

        await _store.MarkUploadedAsync("add", ["41"]);

        Assert.Equal([CreateFeature(0, "new")], await _store.GetFeaturesAsync(LayerKey));
    }

    [Fact]
    public async Task UploadedAdd_KeepsADownloadedRowUnlessEditsAreStillQueued()
    {
        await _store.InitializeAsync();
        foreach (var (localId, serverId) in new[] { (-1, 41), (-2, 42) })
        {
            await _store.EnqueueAsync(CreateOperation($"add-{serverId}", OfflineOperationType.Add, CreatePayload(localId, "local")));
            await _store.UpsertFeatureAsync(LayerKey, CreateFeature(localId, "local"));
            await _store.UpsertFeatureAsync(LayerKey, CreateFeature(serverId, "downloaded"));
        }

        await _store.EnqueueAsync(CreateOperation("edit", OfflineOperationType.Update, CreatePayload(-2, "edited")));

        await _store.MarkUploadedAsync("add-41", ["41"]);
        await _store.MarkUploadedAsync("add-42", ["42"]);

        Assert.Equal([CreateFeature(41, "downloaded"), CreateFeature(42, "local")], await _store.GetFeaturesAsync(LayerKey));
    }

    [Fact]
    public async Task UploadedAdd_ChangesOnlyLaterEditsOfTheSameFeature()
    {
        await _store.InitializeAsync();
        await _store.EnqueueAsync(CreateOperation("add", OfflineOperationType.Add, CreatePayload(-1, "first")));
        await _store.EnqueueAsync(CreateOperation("edit", OfflineOperationType.Update, CreatePayload(-1, "edited")));
        await _store.EnqueueAsync(CreateOperation("other", OfflineOperationType.Update, CreatePayload(7, "other")));
        await _store.EnqueueAsync(CreateOperation("other-layer", OfflineOperationType.Update, CreatePayload(-1, "other"), "roads"));
        await _store.EnqueueAsync(CreateOperation("next-add", OfflineOperationType.Add, CreatePayload(-1, "second")));
        await _store.EnqueueAsync(CreateOperation("next-edit", OfflineOperationType.Update, CreatePayload(-1, "edited again")));

        await _store.MarkUploadedAsync("add", ["41"]);
        var first = await _store.ClaimEditsAsync(10);
        await _store.MarkUploadedAsync("next-add", ["42"]);
        var second = await _store.ClaimEditsAsync(10);

        Assert.Equal(
            [("edit", CreatePayload(41, "edited")), ("other", CreatePayload(7, "other")),
             ("other-layer", CreatePayload(-1, "other")), ("next-add", CreatePayload(-1, "second"))],
            first.Select(operation => (operation.OperationId, operation.PayloadJson)));
        Assert.Equal([("next-edit", CreatePayload(42, "edited again"))], second.Select(operation => (operation.OperationId, operation.PayloadJson)));
    }

    [Fact]
    public async Task EditOfAnAddedFeature_WaitsUntilTheAddIsUploaded()
    {
        await _store.InitializeAsync();
        await _store.EnqueueAsync(CreateOperation("add", OfflineOperationType.Add, CreatePayload(-1, "new")));
        await _store.EnqueueAsync(CreateOperation("edit", OfflineOperationType.Update, CreatePayload(-1, "edited")));

        Assert.Equal(["add"], (await _store.ClaimEditsAsync(10)).Select(operation => operation.OperationId));
    }

    [Fact]
    public async Task EditOfAFeatureWhoseAddHasNoId_WaitsUntilTheAddIsUploaded()
    {
        await _store.InitializeAsync();
        await _store.UpsertFeatureAndEnqueueAsync(
            CreateOperation("add", OfflineOperationType.Add, """{"feature":{"attributes":{"note":"new"}}}"""), CreateFeature(-1, "new"));
        await _store.EnqueueAsync(CreateOperation("edit", OfflineOperationType.Update, CreatePayload(-1, "edited")));

        Assert.Equal(["add"], (await _store.ClaimEditsAsync(10)).Select(operation => operation.OperationId));
    }

    [Theory]
    [InlineData("'[]'")]
    [InlineData("NULL")]
    public async Task EditsQueuedBeforeAnUpdateOfTheApp_FollowTheirFeature(string featureKeys)
    {
        await _store.InitializeAsync();
        await _store.EnqueueAsync(CreateOperation("add", OfflineOperationType.Add, CreatePayload(-1, "first")));
        await _store.EnqueueAsync(CreateOperation("edit", OfflineOperationType.Update, CreatePayload(-1, "edited")));
        await _store.EnqueueAsync(CreateOperation("next-add", OfflineOperationType.Add, CreatePayload(-1, "second")));
        await _store.UpsertFeatureAsync(LayerKey, CreateFeature(-1, "edited"));
        await using (var connection = new SqliteConnection($"Data Source={_databasePath};Pooling=False"))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = $"""
                ALTER TABLE honua_sync_queue DROP COLUMN added_object_id;
                UPDATE honua_sync_queue SET feature_keys_json = {featureKeys};
                """;
            await command.ExecuteNonQueryAsync();
        }

        await using var store = new GeoPackageSyncStore(new GeoPackageSyncStoreOptions { DatabasePath = _databasePath, AllowUnencryptedStore = true });
        await store.InitializeAsync();

        Assert.Equal(["add"], (await store.ClaimEditsAsync(10)).Select(operation => operation.OperationId));
        await store.MarkUploadedAsync("add", ["41"]);
        Assert.Equal(
            [("edit", CreatePayload(41, "edited")), ("next-add", CreatePayload(-1, "second"))],
            (await store.ClaimEditsAsync(10)).Select(operation => (operation.OperationId, operation.PayloadJson)));
        Assert.Equal([CreateFeature(41, "edited")], await store.GetFeaturesAsync(LayerKey));
    }

    private static OfflineEditOperation CreateOperation(
        string operationId, OfflineOperationType type, string payloadJson, string layerKey = LayerKey)
        => new()
        {
            OperationId = operationId,
            LayerKey = layerKey,
            TargetCollection = layerKey,
            OperationType = type,
            PayloadJson = payloadJson,
        };

    private static string CreatePayload(long objectId, string note) => $$"""{"feature":{{CreateFeature(objectId, note)}}}""";

    private static string CreateFeature(long objectId, string note)
        => string.Create(CultureInfo.InvariantCulture, $$$"""{"attributes":{"objectid":{{{objectId}}},"note":"{{{note}}}"}}""");
}
