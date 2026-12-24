using System.Diagnostics;
using System.Globalization;
using System.Net.Http.Json;
using System.Text.Json;

namespace Honua.Mobile.ServerIntegration.Tests;

/// <summary>The tests that share one server run one after the other, because some of them stop it.</summary>
[CollectionDefinition(Name)]
public sealed class LiveConformanceCollection : ICollectionFixture<LiveConformanceServer>
{
    public const string Name = "Live conformance server";
}

/// <summary>
/// The server, data and fault proxy that the SDK conformance action of the server repository started. The answer key
/// and the queries here do not use the SDK, so that a fault in the SDK cannot hide itself.
/// </summary>
public sealed class LiveConformanceServer : IAsyncLifetime
{
    public const string ServiceId = "sdk_conformance";
    public const int PointsLayerId = 72001;
    public const int EdgeLayerId = 72003;
    public const int ProjectedLayerId = 72004;
    public const int ReplicaLayerId = 72007;

    private const string EnvironmentVariable = "HONUA_SDK_CONFORMANCE_ENVIRONMENT";
    private const int RowsPerRequest = 2000;

    private readonly JsonElement? _environment;
    private readonly JsonElement? _expected;
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(30) };
    private string? _stoppedContainer;

    public LiveConformanceServer()
    {
        if (System.Environment.GetEnvironmentVariable(EnvironmentVariable) is { Length: > 0 } path)
        {
            _environment = ReadJson(path);
            _expected = ReadJson(Text("expectedPath"));
            _http.DefaultRequestHeaders.Add("X-API-Key", ApiKey);
        }
    }

    public Uri RestUri => Address("serverUrl");

    public Uri GrpcUri => Address("grpcUrl");

    /// <summary>The way to the server on which a test can disturb requests, for REST and for gRPC.</summary>
    public Uri ProxyUri => Address("proxyUrl");

    public string ApiKey => Text("apiKey");

    public JsonElement ExpectedLayer(string name) => _expected!.Value.GetProperty("layers").GetProperty(name);

    public void SkipUnlessStarted()
        => Skip.If(_environment is null, $"{EnvironmentVariable} does not name the environment file of the SDK conformance action.");

    /// <summary>
    /// A layer for a device that keeps it with the given setup. Links between OGC API Features pages lead to the proxy,
    /// so a client that follows them has to start there.
    /// </summary>
    internal DeviceLayer Layer(int layerId, OfflineSetup setup, bool throughProxy = false)
        => throughProxy || setup == OfflineSetup.SdkOverOgc
            ? CreateLayer(layerId, ProxyUri, ProxyUri)
            : CreateLayer(layerId, RestUri, GrpcUri);

    /// <summary>Puts the seeded rows back, clears the proxy and starts the server when a failed test left it stopped.</summary>
    public async Task ResetAsync()
    {
        await StartIfStoppedAsync();
        await ChangeDataAsync("reset");
        foreach (var resource in new[] { "faults", "log" })
        {
            using var response = await _http.DeleteAsync(new Uri(Address("proxyControlUrl"), resource));
            response.EnsureSuccessStatusCode();
        }
    }

    /// <summary>Changes, adds and deletes rows of the replica layer, as another user does.</summary>
    public Task EditByAnotherUserAsync() => ChangeDataAsync("server-edit");

    public async Task DisturbAsync(object fault)
    {
        using var response = await _http.PostAsJsonAsync(new Uri(Address("proxyControlUrl"), "faults"), fault);
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
    }

    public async Task<IReadOnlyList<JsonElement>> ReadProxyLogAsync()
        => (await _http.GetFromJsonAsync<JsonElement>(new Uri(Address("proxyControlUrl"), "log"))).EnumerateArray().ToArray();

    public async Task StopAsync()
    {
        var container = await RunAsync("docker", "ps", "--quiet", "--filter", $"publish={RestUri.Port}");
        Assert.NotEmpty(container);
        await RunAsync("docker", "stop", "--time", "5", container);
        _stoppedContainer = container;
    }

    public async Task StartAsync()
    {
        await RunAsync("docker", "start", _stoppedContainer!);
        _stoppedContainer = null;
        for (var attempt = 0; attempt < 120; attempt++)
        {
            try
            {
                using var response = await _http.GetAsync(new Uri(RestUri, "healthz/ready"));
                if (response.IsSuccessStatusCode)
                {
                    return;
                }
            }
            catch (HttpRequestException)
            {
            }

            await Task.Delay(TimeSpan.FromMilliseconds(500));
        }

        throw new InvalidOperationException("The server did not become ready again.");
    }

    public async Task<int> CountAsync(int layerId)
        => (await QueryAsync(layerId, "returnCountOnly=true")).GetProperty("count").GetInt32();

    /// <summary>Reads every row of a layer, in its own coordinate system or in the given one.</summary>
    public async Task<IReadOnlyList<JsonElement>> ReadRowsAsync(int layerId, int? outputWkid = null)
    {
        var coordinateSystem = outputWkid is null ? string.Empty : $"&outSR={outputWkid}";
        var rows = new List<JsonElement>();
        JsonElement page;
        do
        {
            page = await QueryAsync(
                layerId,
                $"outFields=*&orderByFields=objectid&resultRecordCount={RowsPerRequest}&resultOffset={rows.Count}{coordinateSystem}");
            rows.AddRange(page.GetProperty("features").EnumerateArray());
        }
        while (page.TryGetProperty("exceededTransferLimit", out var hasMore) && hasMore.GetBoolean());

        Assert.Equal(await CountAsync(layerId), rows.Count);
        return rows;
    }

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        await StartIfStoppedAsync();
        _http.Dispose();
    }

    private Task StartIfStoppedAsync() => _stoppedContainer is null ? Task.CompletedTask : StartAsync();

    private static JsonElement ReadJson(string path) => JsonSerializer.Deserialize<JsonElement>(File.ReadAllText(path));

    private static async Task<string> RunAsync(string command, params string[] arguments)
    {
        using var process = Process.Start(new ProcessStartInfo(command, arguments)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        })!;
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        return process.ExitCode == 0
            ? (await output).Trim()
            : throw new InvalidOperationException($"{command} {arguments[0]} failed: {await error}");
    }

    private async Task<JsonElement> QueryAsync(int layerId, string parameters)
        => await _http.GetFromJsonAsync<JsonElement>(
            new Uri(RestUri, $"rest/services/{ServiceId}/FeatureServer/{layerId}/query?where=1%3D1&f=json&{parameters}"));

    private DeviceLayer CreateLayer(int layerId, Uri restUri, Uri grpcUri)
        => new(restUri, grpcUri, ServiceId, layerId, layerId.ToString(CultureInfo.InvariantCulture), ApiKey);

    private Task ChangeDataAsync(string change) => RunAsync(Text("dataCommand"), change);

    private Uri Address(string name) => new(Text(name).TrimEnd('/') + "/");

    private string Text(string name) => _environment!.Value.GetProperty(name).GetString()!;
}
