using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Grpc.Core;
using Honua.Mobile.Offline.GeoPackage;
using Honua.Mobile.Offline.Sync;
using Honua.Mobile.Sdk.Auth;
using Honua.Sdk.Abstractions.Features;
using Honua.Sdk.Offline.Abstractions;

namespace Honua.Mobile.ServerIntegration.Tests;

/// <summary>
/// An app that works offline against a real server. Every test ends with the same question: does the device show the
/// rows that the server has, with each edit saved once?
/// </summary>
[Collection(LiveConformanceCollection.Name)]
[Trait("Category", "Live")]
public sealed class LiveOfflineSyncTests(LiveConformanceServer server)
{
    private const int DownloadPageSize = 500;
    private const int CyclesDuringTheOutage = 60;
    private const long FirstRowId = 727_000_001;
    private const long RowThatAnotherUserAlsoChanges = FirstRowId;
    private const long RowThatOnlyAnotherUserChanges = FirstRowId + 1;
    private const long RowThatAnotherUserDeletes = FirstRowId + 10;
    private const long RowThatTheDeviceChanges = FirstRowId + 100;
    private const long RowThatTheDeviceDeletes = FirstRowId + 200;
    private const string OtherUsersStatus = "server-edited";
    private const string EditPath = "(?i)/applyEdits$|/items";

    private static readonly TimeSpan CycleInterval = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan BackgroundSyncTimeout = TimeSpan.FromSeconds(30);

    private static readonly Dictionary<string, string> GrpcConflict = new()
    {
        ["content-type"] = "application/grpc",
        ["grpc-status"] = StatusCode.AlreadyExists.ToString("D"),
        ["grpc-message"] = "a newer version exists",
    };

    /// <summary>The server remembers the idempotency keys of earlier tests, and a key comes from the ID of its edit.</summary>
    private readonly string _editPrefix = Guid.NewGuid().ToString("N");

    [SkippableTheory]
    [InlineData(OfflineSetup.SdkOverGrpc)]
    [InlineData(OfflineSetup.SdkOverRest)]
    [InlineData(OfflineSetup.SdkOverOgc)]
    [InlineData(OfflineSetup.NativeReplica)]
    public async Task WorkDuringAnOutage_ReachesTheServerWhenItIsBack(OfflineSetup setup)
    {
        await using var device = await DownloadAsync(setup);
        await ChangeStatusAsync(device, "change", RowThatTheDeviceChanges, "changed");
        await ChangeStatusAsync(device, "deleted-by-another-user", RowThatAnotherUserDeletes, "mine");
        await ChangeStatusAsync(device, "changed-by-another-user", RowThatAnotherUserAlsoChanges, "mine");
        await device.DeleteAsync(EditId("delete"), RowThatTheDeviceDeletes);
        await AddRowAsync(device, "add", -1, "added offline");
        await server.EditByAnotherUserAsync();
        await server.StopAsync();
        for (var cycle = 0; cycle < CyclesDuringTheOutage; cycle++)
        {
            await device.RunScheduledCycleAsync(CycleInterval);
        }

        Assert.Equal(5, await device.Store.CountPendingAsync());
        device.Clock.Advance(TimeSpan.FromHours(1));
        device.Connectivity.IsOnline = false;
        device.StartApp();
        await server.StartAsync();
        await ReturnToTheNetworkAsync(device);

        var refused = Assert.Single(await device.Store.ListEditsAsync());
        Assert.Equal(EditId("deleted-by-another-user"), refused.OperationId);
        Assert.Equal("mine", (await ReadLocalRowsAsync(device))[RowThatAnotherUserDeletes].Status);
        Assert.True(await device.Store.RetryEditAsync(refused.OperationId));
        Assert.Equal(refused.OperationId, Assert.Single((await device.SyncAsync()).Failures).OperationId);
        Assert.True(await device.Store.DiscardEditAsync(refused.OperationId));
        Assert.Empty((await device.SyncAsync()).Failures);

        var rows = await AssertDeviceMatchesServerAsync(device);
        Assert.Equal("changed", rows[RowThatTheDeviceChanges].Status);
        Assert.Equal("mine", rows[RowThatAnotherUserAlsoChanges].Status);
        Assert.Equal(OtherUsersStatus, rows[RowThatOnlyAnotherUserChanges].Status);
        Assert.DoesNotContain(RowThatAnotherUserDeletes, rows.Keys);
        Assert.DoesNotContain(RowThatTheDeviceDeletes, rows.Keys);
        Assert.Single(rows.Values, row => row.Name == "added offline");
    }

    [SkippableTheory]
    [InlineData(OfflineSetup.SdkOverGrpc)]
    [InlineData(OfflineSetup.SdkOverRest)]
    [InlineData(OfflineSetup.SdkOverOgc)]
    [InlineData(OfflineSetup.NativeReplica)]
    public async Task ExpiredSignIn_KeepsEveryEditUntilTheNextSignIn(OfflineSetup setup)
    {
        server.SkipUnlessStarted();
        var signIn = new ApiKeySignIn(server.ApiKey);
        await using var device = await DownloadAsync(setup, signIn);
        await ChangeStatusAsync(device, "first", RowThatTheDeviceChanges, "first");
        await ChangeStatusAsync(device, "second", RowThatTheDeviceChanges + 1, "second");

        // One attempt for each setup. The server refuses a client address for a while after ten failed sign-ins, so
        // tests/planted-bugs/catalog.json, which would repeat this test, does not name it.
        signIn.Key = "expired";
        await device.RunScheduledCycleAsync(CycleInterval);

        Assert.Equal(2, await device.Store.CountPendingAsync());
        signIn.Key = server.ApiKey;
        Assert.Empty((await device.SyncAsync()).Failures);

        var rows = await AssertDeviceMatchesServerAsync(device);
        Assert.Equal("first", rows[RowThatTheDeviceChanges].Status);
        Assert.Equal("second", rows[RowThatTheDeviceChanges + 1].Status);
    }

    [SkippableTheory]
    [InlineData(OfflineSetup.SdkOverGrpc)]
    [InlineData(OfflineSetup.SdkOverRest)]
    [InlineData(OfflineSetup.SdkOverOgc)]
    [InlineData(OfflineSetup.NativeReplica)]
    public async Task ALongQueue_ArrivesInOneSync(OfflineSetup setup)
    {
        const int adds = 20;
        const int updates = 80;
        const int deletes = 20;
        await using var device = await DownloadAsync(setup);
        for (var number = 0; number < adds; number++)
        {
            await AddRowAsync(device, $"add-{number}", -1 - number, $"added {number}");
        }

        for (var number = 0; number < updates; number++)
        {
            await ChangeStatusAsync(device, $"update-{number}", RowThatTheDeviceChanges + number, $"changed {number}");
        }

        for (var number = 0; number < deletes; number++)
        {
            await device.DeleteAsync(EditId($"delete-{number}"), RowThatTheDeviceDeletes + number);
        }

        var result = await device.SyncAsync();

        Assert.Empty(result.Failures);
        Assert.Equal(adds + updates + deletes, result.Succeeded);
        var rows = await AssertDeviceMatchesServerAsync(device);
        Assert.Equal(server.ExpectedLayer("replica").GetProperty("count").GetInt32() + adds - deletes, rows.Count);
        Assert.Equal(
            Enumerable.Range(0, adds).Select(number => $"added {number}").Order(),
            rows.Values.Where(row => row.Status == "new").Select(row => row.Name).Order());
        Assert.All(
            Enumerable.Range(0, updates),
            number => Assert.Equal($"changed {number}", rows[RowThatTheDeviceChanges + number].Status));
        Assert.All(Enumerable.Range(0, deletes), number => Assert.DoesNotContain(RowThatTheDeviceDeletes + number, rows.Keys));
    }

    [SkippableTheory]
    [InlineData(OfflineSetup.SdkOverGrpc)]
    [InlineData(OfflineSetup.SdkOverRest)]
    [InlineData(OfflineSetup.NativeReplica)]
    public async Task AddWithALostAnswer_IsSentAgainWithItsKeyAndSavedOnce(OfflineSetup setup)
    {
        await using var device = await DownloadAsync(setup, throughProxy: true);
        await AddRowAsync(device, "add", -1, "added once");
        await server.DisturbAsync(new { kind = "drop-response", match = new { path = EditPath } });

        await device.RunScheduledCycleAsync(CycleInterval);
        Assert.Equal(1, await device.Store.CountPendingAsync());
        Assert.Empty((await device.SyncAsync()).Failures);

        var keys = (await ReadSentEditsAsync())
            .Select(entry => entry.GetProperty("headerSha256").GetProperty("idempotency-key").GetString())
            .ToArray();
        Assert.Equal(2, keys.Length);
        Assert.Single(keys.Distinct());
        Assert.Single((await AssertDeviceMatchesServerAsync(device)).Values, row => row.Name == "added once");
    }

    [SkippableFact]
    public async Task OgcAddWithALostAnswer_IsSavedOnceAndReported()
    {
        await using var device = await DownloadAsync(OfflineSetup.SdkOverOgc);
        await AddRowAsync(device, "add", -1, "added once");
        await server.DisturbAsync(new { kind = "drop-response", match = new { method = "POST", path = EditPath } });

        await device.RunScheduledCycleAsync(CycleInterval);
        await device.RunScheduledCycleAsync(CycleInterval);

        var reported = Assert.Single(await device.Store.ListEditsAsync());
        Assert.Equal(EditId("add"), reported.OperationId);
        Assert.Single(await ReadSentEditsAsync());
        Assert.Single((await ReadServerRowsAsync()).Values, row => row.Name == "added once");
    }

    [SkippableTheory]
    [InlineData(OfflineSetup.SdkOverGrpc)]
    [InlineData(OfflineSetup.SdkOverRest)]
    [InlineData(OfflineSetup.SdkOverOgc)]
    [InlineData(OfflineSetup.NativeReplica)]
    public async Task EditsToOneRow_ArriveInTheirOrder(OfflineSetup setup)
    {
        await using var device = await DownloadAsync(setup, throughProxy: true);
        await ChangeStatusAsync(device, "older", RowThatTheDeviceChanges, "older");
        await ChangeStatusAsync(device, "newer", RowThatTheDeviceChanges, "newer");
        await server.DisturbAsync(new { kind = "refuse", match = new { path = EditPath, body = "older" } });

        for (var cycle = 0; cycle < 3; cycle++)
        {
            await device.RunScheduledCycleAsync(CycleInterval);
            Assert.Equal(cycle == 0 ? 2 : 0, await device.Store.CountPendingAsync());
            Assert.Equal("newer", (await ReadLocalRowsAsync(device))[RowThatTheDeviceChanges].Status);
        }

        Assert.Equal("newer", (await AssertDeviceMatchesServerAsync(device))[RowThatTheDeviceChanges].Status);
    }

    [SkippableTheory]
    [InlineData(OfflineSetup.SdkOverGrpc)]
    [InlineData(OfflineSetup.SdkOverRest)]
    [InlineData(OfflineSetup.SdkOverOgc)]
    [InlineData(OfflineSetup.NativeReplica)]
    public async Task AConflict_SurvivesTheDownloadAndCanBeSentAgain(OfflineSetup setup)
    {
        var isGrpc = setup is OfflineSetup.SdkOverGrpc or OfflineSetup.NativeReplica;
        await using var device = await DownloadAsync(setup, throughProxy: true);
        await ChangeStatusAsync(device, "change", RowThatTheDeviceChanges, "mine");
        await server.DisturbAsync(new
        {
            kind = "respond",
            status = isGrpc ? 200 : 409,
            headers = isGrpc ? GrpcConflict : [],
            match = new { path = EditPath, body = "mine" },
        });

        await device.RunScheduledCycleAsync(CycleInterval);

        var conflict = Assert.Single(await device.Store.ListEditsAsync());
        Assert.Equal((EditId("change"), OfflineEditState.Conflicted), (conflict.OperationId, conflict.State));
        Assert.NotEqual("mine", (await ReadServerRowsAsync())[RowThatTheDeviceChanges].Status);
        Assert.Equal("mine", (await ReadLocalRowsAsync(device))[RowThatTheDeviceChanges].Status);
        Assert.True(await device.Store.RetryEditAsync(EditId("change")));
        Assert.Empty((await device.SyncAsync()).Failures);
        Assert.Equal("mine", (await AssertDeviceMatchesServerAsync(device))[RowThatTheDeviceChanges].Status);
    }

    private async Task<IReadOnlyList<JsonElement>> ReadSentEditsAsync()
        => (await server.ReadProxyLogAsync())
            .Where(entry => entry.GetProperty("event").GetString() == "request"
                && entry.GetProperty("method").GetString() == "POST"
                && Regex.IsMatch(entry.GetProperty("path").GetString()!, EditPath))
            .ToArray();

    private string EditId(string name) => $"{_editPrefix}-{name}";

    /// <summary>A device that has downloaded the seeded layer.</summary>
    private async Task<OfflineEditDevice> DownloadAsync(
        OfflineSetup setup, IAuthTokenProvider? signIn = null, bool throughProxy = false)
    {
        server.SkipUnlessStarted();
        await server.ResetAsync();
        var device = new OfflineEditDevice(
            server.Layer(LiveConformanceServer.ReplicaLayerId, setup, throughProxy), setup, tokenProvider: signIn, pageSize: DownloadPageSize);
        Assert.Empty((await device.SyncAsync()).Failures);
        Assert.Equal(server.ExpectedLayer("replica").GetProperty("count").GetInt32(), (await ReadLocalRowsAsync(device)).Count);
        return device;
    }

    /// <summary>
    /// Runs the background sync that starts when the network returns. A gRPC channel that failed to connect waits
    /// before it tries again, so the network returns once more after a run that could not reach the server. By then the
    /// edit that the run had to put back is due.
    /// </summary>
    private static async Task ReturnToTheNetworkAsync(OfflineEditDevice device)
    {
        using var timeout = new CancellationTokenSource(BackgroundSyncTimeout);
        await RunSyncOnReturnAsync(device, timeout.Token);
        while (await device.Store.CountPendingAsync() > 0)
        {
            device.Connectivity.IsOnline = false;
            device.Clock.Advance(TimeSpan.FromHours(1));
            await Task.Delay(TimeSpan.FromMilliseconds(200), timeout.Token);
            await RunSyncOnReturnAsync(device, timeout.Token);
        }

        await device.BackgroundSync.StopAsync();
    }

    private static async Task RunSyncOnReturnAsync(OfflineEditDevice device, CancellationToken ct)
    {
        var completed = new TaskCompletionSource<SyncCompletedEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);
        void Complete(object? sender, SyncCompletedEventArgs args) => completed.TrySetResult(args);
        device.BackgroundSync.SyncCompleted += Complete;
        device.Connectivity.IsOnline = true;
        var run = await completed.Task.WaitAsync(ct);
        device.BackgroundSync.SyncCompleted -= Complete;
        Assert.Null(run.Error);
    }

    private async Task<IReadOnlyDictionary<long, ReplicaRow>> AssertDeviceMatchesServerAsync(OfflineEditDevice device)
    {
        Assert.Empty(await device.Store.ListEditsAsync());
        var onServer = await ReadServerRowsAsync();
        Assert.Equal(onServer.Values, (await ReadLocalRowsAsync(device)).Values);
        return onServer;
    }

    private static async Task<SortedDictionary<long, ReplicaRow>> ReadLocalRowsAsync(OfflineEditDevice device)
        => new((await device.ReadCachedFeaturesAsync()).Select(ReadRow).ToDictionary(row => row.ObjectId));

    private async Task<SortedDictionary<long, ReplicaRow>> ReadServerRowsAsync()
        => new((await server.ReadRowsAsync(LiveConformanceServer.ReplicaLayerId)).Select(ReadRow).ToDictionary(row => row.ObjectId));

    private async Task ChangeStatusAsync(OfflineEditDevice device, string name, long objectId, string status)
    {
        var cached = (await device.ReadCachedFeaturesAsync()).Single(feature => ReadRow(feature).ObjectId == objectId);
        var attributes = cached.GetProperty("attributes").EnumerateObject().ToDictionary(field => field.Name, field => field.Value);
        attributes["objectid"] = JsonSerializer.SerializeToElement(objectId);
        attributes["status"] = JsonSerializer.SerializeToElement(status);
        await SaveAsync(device, name, OfflineEditOperationKind.Update, objectId, attributes, cached.GetProperty("geometry"));
    }

    private async Task AddRowAsync(OfflineEditDevice device, string name, long localObjectId, string rowName)
    {
        var attributes = new Dictionary<string, JsonElement>
        {
            ["objectid"] = JsonSerializer.SerializeToElement(localObjectId),
            ["globalid"] = JsonSerializer.SerializeToElement(Guid.NewGuid()),
            ["name"] = JsonSerializer.SerializeToElement(rowName),
            ["status"] = JsonSerializer.SerializeToElement("new"),
            ["amount"] = JsonSerializer.SerializeToElement(1),
        };
        var geometry = (await device.ReadCachedFeaturesAsync())[0].GetProperty("geometry");
        await SaveAsync(device, name, OfflineEditOperationKind.Add, localObjectId, attributes, geometry);
    }

    private async Task SaveAsync(
        OfflineEditDevice device,
        string name,
        OfflineEditOperationKind kind,
        long objectId,
        IReadOnlyDictionary<string, JsonElement> attributes,
        JsonElement geometry)
    {
        var feature = new FeatureEditFeature
        {
            Id = objectId.ToString(CultureInfo.InvariantCulture),
            ObjectId = objectId,
            Attributes = attributes,
            Geometry = geometry,
        };
        await device.ShowAsync(feature);
        await device.QueueAsync(device.CreateEntry(EditId(name), kind) with { Feature = feature });
    }

    /// <summary>The values of a row, in the format of GeoServices REST or with a GeoJSON geometry.</summary>
    private static ReplicaRow ReadRow(JsonElement feature)
    {
        var attributes = feature.GetProperty("attributes");
        var geometry = feature.GetProperty("geometry");
        var (x, y) = geometry.TryGetProperty("coordinates", out var coordinates)
            ? (coordinates[0], coordinates[1])
            : (geometry.GetProperty("x"), geometry.GetProperty("y"));
        return new ReplicaRow(
            (attributes.TryGetProperty("objectid", out var objectId) ? objectId : feature.GetProperty("objectId")).GetInt64(),
            attributes.GetProperty("globalid").GetGuid(),
            attributes.GetProperty("name").GetString()!,
            attributes.GetProperty("status").GetString()!,
            attributes.GetProperty("amount").GetInt32(),
            Math.Round(x.GetDouble(), 6),
            Math.Round(y.GetDouble(), 6));
    }

    private sealed record ReplicaRow(long ObjectId, Guid GlobalId, string Name, string Status, int Amount, double X, double Y);

    /// <summary>Signs every request in with a key that can stop working.</summary>
    private sealed class ApiKeySignIn(string key) : IAuthTokenProvider
    {
        public string Key { get; set; } = key;

        public ValueTask<HonuaAuthToken?> GetTokenAsync(CancellationToken ct = default)
            => ValueTask.FromResult<HonuaAuthToken?>(new HonuaAuthToken(HonuaAuthScheme.ApiKey, Key));

        public ValueTask<HonuaAuthToken?> RefreshTokenAsync(CancellationToken ct = default) => GetTokenAsync(ct);

        public ValueTask StoreTokenAsync(HonuaAuthToken token, CancellationToken ct = default) => ValueTask.CompletedTask;

        public ValueTask ClearTokenAsync(CancellationToken ct = default) => ValueTask.CompletedTask;
    }
}
