using Honua.Mobile.Offline.GeoPackage;
using Microsoft.Data.Sqlite;

namespace Honua.Mobile.Offline.Tests;

/// <summary>
/// An edit can name its feature by a text, such as a global ID. The cached row that shows the edit then stays visible
/// after it has expired.
/// </summary>
[Collection(nameof(MeasuresMemory))]
public sealed class QueuedEditNameTests : IAsyncDisposable
{
    private const string LayerKey = "sites";
    private readonly string _databasePath = Path.Combine(Path.GetTempPath(), $"honua-edit-names-{Guid.NewGuid():N}.gpkg");
    private readonly AdjustableClock _clock = new();
    private GeoPackageSyncStore _store;

    public QueuedEditNameTests() => _store = OpenStore();

    public async ValueTask DisposeAsync()
    {
        await _store.DisposeAsync();
        File.Delete(_databasePath);
    }

    [Theory]
    [InlineData("""{"id":"site-1","attributes":{"objectid":1}}""", "site-1")]
    [InlineData("""{"id":"site-1","attributes":{"objectid":1}}""", "SITE-1")]
    [InlineData("""{"id":"site\u002d1","attributes":{"objectid":1}}""", "site-1")]
    [InlineData("""{"id":"{A1B2}","attributes":{"objectid":1}}""", "a1b2")]
    [InlineData("""{"ID":"site-1","attributes":{"objectid":1}}""", "site-1")]
    [InlineData("""{"id":"\u00c5re 1","attributes":{"objectid":1}}""", "\u00e5re 1")]
    [InlineData("""{"globalId":"{a1b2}","attributes":{"objectid":1}}""", "{A1B2}")]
    [InlineData("""{"attributes":{"objectid":1,"GlobalID":"{A1B2}"}}""", "a1b2")]
    [InlineData("""{"type":"Feature","id":1,"properties":{"objectid":1,"globalid":"a1b2"}}""", "A1B2")]
    public async Task ExpiredRow_StaysWhileAnEditNamesItByText(string featureJson, string name)
    {
        await _store.InitializeAsync();
        await _store.UpsertFeatureAsync(LayerKey, featureJson);
        await _store.UpsertFeatureAsync(LayerKey, CreateFeature(2, "site-2"));
        await QueueEditAsync(name);

        Expire();

        Assert.Equal([featureJson], await _store.GetFeaturesAsync(LayerKey));
        Assert.Equal(1, await _store.EvictExpiredFeaturesAsync());
        Assert.Equal([featureJson], await _store.GetFeaturesAsync(LayerKey));
    }

    [Fact]
    public async Task RowThatGotAnotherName_IsNoLongerTheOneOfTheEdit()
    {
        await _store.InitializeAsync();
        await _store.UpsertFeatureAsync(LayerKey, CreateFeature(1, "site-1"));
        await _store.UpsertFeatureAsync(LayerKey, CreateFeature(1, "site-2"));
        await _store.UpsertFeatureAsync(LayerKey, CreateFeature(3, "site-1"));
        await _store.DeleteFeatureAsync(LayerKey, 3);
        await _store.UpsertFeatureAsync(LayerKey, CreateFeature(3, "site-3"));
        await QueueEditAsync("site-1");

        Expire();

        Assert.Empty(await _store.GetFeaturesAsync(LayerKey));
    }

    [Fact]
    public async Task RowFromAnEarlierVersionOfTheApp_StaysToo()
    {
        await _store.InitializeAsync();
        await _store.UpsertFeatureAsync(LayerKey, CreateFeature(1, "site-1"));
        await _store.DisposeAsync();
        await using (var connection = new SqliteConnection($"Data Source={_databasePath};Pooling=False"))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = """
                DROP TRIGGER honua_features_forget_names;
                DROP TABLE honua_feature_names;
                DROP INDEX idx_honua_features_unread_names;
                ALTER TABLE honua_features DROP COLUMN has_read_names;
                """;
            await command.ExecuteNonQueryAsync();
        }

        _store = OpenStore();
        await _store.InitializeAsync();
        await QueueEditAsync("site-1");
        Expire();

        Assert.Equal([CreateFeature(1, "site-1")], await _store.GetFeaturesAsync(LayerKey));
    }

    [Fact]
    public async Task RowFromAnEarlierVersionOfTheApp_IsBackfilledOnInitialize()
    {
        await _store.InitializeAsync();
        await _store.UpsertFeatureAsync(LayerKey, CreateFeature(1, "site-1"));
        await _store.DisposeAsync();
        await using (var connection = new SqliteConnection($"Data Source={_databasePath};Pooling=False"))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = """
                DROP TRIGGER honua_features_forget_names;
                DROP TABLE honua_feature_names;
                DROP INDEX idx_honua_features_unread_names;
                ALTER TABLE honua_features DROP COLUMN has_read_names;
                """;
            await command.ExecuteNonQueryAsync();
        }

        _store = OpenStore();
        await _store.InitializeAsync();

        await using var check = new SqliteConnection($"Data Source={_databasePath};Pooling=False");
        await check.OpenAsync();
        await using var unreadCmd = check.CreateCommand();
        unreadCmd.CommandText = "SELECT COUNT(*) FROM honua_features WHERE has_read_names IS NULL;";
        Assert.Equal(0L, (long)(await unreadCmd.ExecuteScalarAsync() ?? -1L));

        await using var namesCmd = check.CreateCommand();
        namesCmd.CommandText = "SELECT name FROM honua_feature_names WHERE layer_key = $layer_key AND object_id = 1;";
        namesCmd.Parameters.AddWithValue("$layer_key", LayerKey);
        var names = new List<string>();
        await using var reader = await namesCmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            names.Add(reader.GetString(0));
        }

        Assert.Contains("SITE-1", names);
    }

    [Fact]
    public async Task ReadingOnePage_DoesNotReadTheWholeLayer()
    {
        const int layerSize = 5_000;
        const long memoryForOnePage = 2_000_000;
        await _store.InitializeAsync();
        var description = new string('x', 1_000);
        await _store.UpsertFeaturesAsync(
            LayerKey, [.. Enumerable.Range(1, layerSize).Select(objectId => CreateFeature(objectId, $"site-{objectId}", description))]);
        await QueueEditAsync("site-7");
        await _store.GetFeaturesPageAsync(LayerKey, 10);

        var before = GC.GetTotalAllocatedBytes(precise: true);
        var page = await _store.GetFeaturesPageAsync(LayerKey, 10);
        var allocated = GC.GetTotalAllocatedBytes(precise: true) - before;

        Assert.Equal(10, page.Count);
        Assert.InRange(allocated, 0, memoryForOnePage);
    }

    private GeoPackageSyncStore OpenStore()
        => new(new GeoPackageSyncStoreOptions
        {
            DatabasePath = _databasePath,
            AllowUnencryptedStore = true,
            DefaultFeatureCacheTtl = TimeSpan.FromHours(1),
            TimeProvider = _clock,
        });

    private void Expire() => _clock.Advance(TimeSpan.FromHours(2));

    private Task QueueEditAsync(string name)
        => _store.EnqueueAsync(new OfflineEditOperation
        {
            OperationId = "edit",
            LayerKey = LayerKey,
            TargetCollection = LayerKey,
            OperationType = OfflineOperationType.Update,
            PayloadJson = $$$$"""{"feature":{"id":"{{{{name}}}}","attributes":{"note":"mine"}}}""",
        });

    private static string CreateFeature(int objectId, string id, string note = "")
        => $$$"""{"id":"{{{id}}}","attributes":{"objectid":{{{objectId}}},"note":"{{{note}}}"}}""";
}

/// <summary>Runs alone, because it counts the memory that the whole process allocates.</summary>
[CollectionDefinition(nameof(MeasuresMemory), DisableParallelization = true)]
public sealed class MeasuresMemory;
