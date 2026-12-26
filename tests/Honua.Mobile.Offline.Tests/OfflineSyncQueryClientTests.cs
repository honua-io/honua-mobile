using System.Text.Json;
using Honua.Mobile.Offline.GeoPackage;
using Honua.Mobile.Offline.Sync;
using Honua.Mobile.Sdk;
using Honua.Mobile.Sdk.Features;
using Honua.Sdk.Abstractions.Features;

namespace Honua.Mobile.Offline.Tests;

public sealed class OfflineSyncQueryClientTests : IAsyncDisposable
{
    private readonly string _databasePath = Path.Combine(Path.GetTempPath(), $"honua-query-client-{Guid.NewGuid():N}.gpkg");

    public ValueTask DisposeAsync()
    {
        if (File.Exists(_databasePath))
        {
            File.Delete(_databasePath);
        }

        return ValueTask.CompletedTask;
    }

    [Theory]
    [InlineData("f-1", "f-2")]
    [InlineData(null, null)]
    public async Task QueryPagesAsync_GrpcServerIgnoringOffset_StopsKeepsFirstPageAndFailsPartial(string? firstId, string? secondId)
    {
        await using var store = new GeoPackageSyncStore(new GeoPackageSyncStoreOptions
        {
            DatabasePath = _databasePath,
            AllowUnencryptedStore = true,
        });
        await store.InitializeAsync();
        var adapter = new GeoPackageSdkOfflineStoreAdapter(store);
        using var mobileClient = new HonuaMobileClient(new HonuaMobileClientOptions
        {
            BaseUri = new Uri("https://example.test"),
            GrpcEndpoint = new Uri("https://example.test"),
            PreferGrpcForFeatureQueries = true,
        });
        var transport = new HonuaMobileSdkFeatureClient(mobileClient);
        var inner = new RepeatingOffsetQueryClient(firstId, secondId);
        var queryClient = new OfflineSyncQueryClient(inner, transport, adapter);
        var request = new FeatureQueryRequest
        {
            Source = new FeatureSource { ServiceId = "svc", LayerId = 0 },
            Limit = 2,
        };

        var received = new List<FeatureQueryResult>();
        await Assert.ThrowsAsync<HttpRequestException>(async () =>
        {
            await foreach (var page in queryClient.QueryPagesAsync(request))
            {
                received.Add(page);
            }
        });

        Assert.Equal(2, inner.CallCount);
        var onlyPage = Assert.Single(received);
        Assert.Equal(2, onlyPage.Features.Count);
    }

    private sealed class RepeatingOffsetQueryClient(string? firstId, string? secondId) : IHonuaFeatureQueryClient
    {
        public int CallCount { get; private set; }

        public string ProviderName => "stub";

        public Task<FeatureQueryResult> QueryAsync(FeatureQueryRequest request, CancellationToken cancellationToken = default)
        {
            CallCount++;
            if (CallCount > 5)
            {
                throw new InvalidOperationException("QueryAsync looped past repeated page.");
            }

            return Task.FromResult(new FeatureQueryResult
            {
                Features =
                [
                    CreateFeature(firstId, 1, "one"),
                    CreateFeature(secondId, 2, "two"),
                ],
                HasMoreResults = true,
                NumberMatched = 4,
            });
        }

        public IAsyncEnumerable<FeatureQueryResult> QueryPagesAsync(
            FeatureQueryRequest request, CancellationToken cancellationToken = default)
            => throw new NotSupportedException("gRPC query path calls QueryAsync page by page.");

        private static FeatureRecord CreateFeature(string? id, long objectId, string note)
            => new()
            {
                Id = id,
                Attributes = new Dictionary<string, JsonElement>
                {
                    ["objectid"] = JsonSerializer.SerializeToElement(objectId),
                    ["note"] = JsonSerializer.SerializeToElement(note),
                },
            };
    }
}
