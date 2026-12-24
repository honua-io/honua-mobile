using System.Text.Json;
using Honua.Mobile.Sdk.Features;
using Honua.Mobile.Sdk.Security;
using Honua.Sdk.Abstractions;
using Honua.Sdk.Abstractions.Features;
using Honua.Sdk.Grpc.Models;
using FeatureQueryRequest = Honua.Sdk.Abstractions.Features.FeatureQueryRequest;

namespace Honua.Mobile.Sdk.Tests;

/// <summary>A client with the default options, which uses gRPC, gives its caller the same as a client that uses REST.</summary>
public sealed class HonuaMobileClientGrpcTests
{
    private static readonly FeatureSource Layer = new() { ServiceId = "scenario", LayerId = 1 };

    [Fact]
    public async Task QueryAsync_GivesTheSameFeaturesAsRest()
    {
        await using var server = await StartServerAsync(featureCount: 5);
        var request = new FeatureQueryRequest { Source = Layer, Limit = 2, Offset = 1 };

        var overGrpc = await ReadAsync(server, client => client.QueryAsync(request));
        var overRest = await ReadAsync(server, client => client.QueryAsync(request), overRest: true);

        Assert.Equal(["2", "3"], overGrpc.Features.Select(feature => feature.Id));
        AssertSamePage(overRest, overGrpc);
    }

    [Theory]
    [InlineData(1000, null, new[] { 1000, 1000, 500 })]
    [InlineData(1000, 100, new[] { 100 })]
    [InlineData(1000, 1000, new[] { 1000, 1000, 500 })]
    [InlineData(100, null, new[] { 100 })]
    public async Task QueryPagesAsync_LayerLargerThanAPage_GivesTheSamePagesAsRest(int pageCap, int? pageSize, int[] pageCounts)
    {
        await using var server = await StartServerAsync(featureCount: 2500, pageCap);
        var request = new FeatureQueryRequest { Source = Layer, Limit = pageSize };

        var overGrpc = await ReadAsync(server, client => client.QueryPagesAsync(request).ToListAsync().AsTask());
        var overRest = await ReadAsync(server, client => client.QueryPagesAsync(request).ToListAsync().AsTask(), overRest: true);

        Assert.Equal(2500, overGrpc.SelectMany(page => page.Features).Select(feature => feature.Id).Distinct().Count());
        Assert.Equal(pageCounts.Length > 1 ? pageCounts : Enumerable.Repeat(pageCounts[0], 2500 / pageCounts[0]), overGrpc.Select(page => page.Features.Count));
        Assert.Equal(overRest.Count, overGrpc.Count);
        Assert.All(overRest.Zip(overGrpc), pages => AssertSamePage(pages.First, pages.Second));
    }

    [Fact]
    public async Task QueryPagesAsync_WithAPageSize_CountsTheTimeoutForEachPage()
    {
        await using var server = await StartServerAsync(featureCount: 12, pageCap: 2);
        server.BeforePage = _ => Task.Delay(TimeSpan.FromSeconds(1));
        using var client = CreateClient(server, timeout: TimeSpan.FromSeconds(4));

        var pages = await client.QueryPagesAsync(new FeatureQueryRequest { Source = Layer, Limit = 2 }).ToListAsync();

        Assert.Equal([2, 2, 2, 2, 2, 2], pages.Select(page => page.Features.Count));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task QueryPagesAsync_ServerThatRepeatsAPage_EndsAfterThatPage(bool overRest)
    {
        await using var server = await StartServerAsync(featureCount: 5, pageCap: 2);
        server.IgnoresOffset = true;
        using var client = CreateClient(server, overRest);
        var loaded = new List<string?>();

        await Assert.ThrowsAsync<HonuaIncompletePagesException>(async () =>
        {
            await foreach (var page in client.QueryPagesAsync(new FeatureQueryRequest { Source = Layer, Limit = 2 }).Take(10))
            {
                loaded.AddRange(page.Features.Select(feature => feature.Id));
            }
        });

        Assert.Equal(["1", "2"], loaded);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task QueryPagesAsync_DistinctValuesWithoutIdentifiers_GivesEveryValue(int pageSize)
    {
        await using var server = await StartServerAsync(featureCount: 5, pageCap: 1000);
        using var client = CreateClient(server);

        var pages = await client
            .QueryPagesAsync(new FeatureQueryRequest { Source = Layer, Fields = ["note"], ReturnDistinct = true, Limit = pageSize })
            .ToListAsync();

        var rows = pages.SelectMany(page => page.Features).ToArray();
        Assert.All(rows, row => Assert.Equal("0", row.Id));
        Assert.Equal(5, rows.Select(row => row.Attributes["note"].GetString()).Distinct().Count());
    }

    [Fact]
    public async Task QueryPagesAsync_EmptyLayer_GivesOneEmptyPage()
    {
        await using var server = await StartServerAsync(featureCount: 0);
        var request = new FeatureQueryRequest { Source = Layer, Limit = 100 };

        var overGrpc = await ReadAsync(server, client => client.QueryPagesAsync(request).ToListAsync().AsTask());
        var overRest = await ReadAsync(server, client => client.QueryPagesAsync(request).ToListAsync().AsTask(), overRest: true);

        AssertSamePage(Assert.Single(overRest), Assert.Single(overGrpc));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("key-1")]
    public async Task ApplyEditsAsync_GivesTheSameResultsAsRest(string? key)
    {
        var overGrpc = await EditAsync(overRest: false);
        var overRest = await EditAsync(overRest: true);

        Assert.Equal(overRest.Response, overGrpc.Response);
        Assert.Equal(overRest.Notes, overGrpc.Notes);
        Assert.Equal([key, key], overGrpc.Keys);
        Assert.Equal([key, key], overRest.Keys);
        Assert.Equal(key is null ? 2 : 1, overGrpc.Notes.Count(note => note.EndsWith("added", StringComparison.Ordinal)));

        async Task<(string Response, IReadOnlyList<string> Notes, IReadOnlyList<string?> Keys)> EditAsync(bool overRest)
        {
            await using var server = await StartServerAsync(featureCount: 3);
            server.ReplyTo = edit => edit.ObjectId == 2 ? EditReply.RejectItem : EditReply.Accept;
            using var client = CreateClient(server, overRest);
            var request = new FeatureEditRequest
            {
                Source = Layer,
                Adds = [CreateFeature(null, "added")],
                Updates = [CreateFeature(1, "changed"), CreateFeature(2, "refused")],
                DeleteIds = ["3"],
                RollbackOnFailure = false,
            };

            var responses = new List<string>();
            for (var attempt = 0; attempt < 2; attempt++)
            {
                var response = await client.ApplyEditsAsync(request, key);
                responses.Add(string.Join(", ", response.AddResults.Concat(response.UpdateResults).Concat(response.DeleteResults)
                    .Select(result => $"{result.ObjectId} {result.Succeeded} {result.Error?.Message}")));
            }

            return (
                string.Join("; ", responses),
                [.. server.Notes.OrderBy(row => row.Key).Select(row => $"{row.Key} {row.Value}")],
                [.. server.ReceivedWrites.Select(write => write.IdempotencyKey)]);
        }
    }

    [Theory]
    [InlineData("deadline")]
    [InlineData("not signed in")]
    [InlineData("refused")]
    public async Task FailedRequest_ThrowsTheSameFailureAsRest(string cause)
    {
        await using var server = await StartServerAsync(featureCount: 3);
        server.BeforeAnswer = ct => cause == "deadline" ? Task.Delay(TimeSpan.FromSeconds(20), ct) : Task.CompletedTask;
        server.AcceptedToken = cause == "not signed in" ? "current" : null;
        server.ReplyToQuery = () => Task.FromResult(400);
        server.ReplyTo = _ => EditReply.BadRequest;
        var timeout = cause == "deadline" ? TimeSpan.FromMilliseconds(300) : TimeSpan.FromSeconds(30);

        foreach (var send in (Func<HonuaMobileClient, Task>[])
            [
                client => client.QueryAsync(new FeatureQueryRequest { Source = Layer }),
                client => client.QueryPagesAsync(new FeatureQueryRequest { Source = Layer }).ToListAsync().AsTask(),
                client => client.ApplyEditsAsync(new FeatureEditRequest { Source = Layer, DeleteObjectIds = [1] }),
                client => client.ApplyEditsAsync(new FeatureEditRequest { Source = Layer, DeleteObjectIds = [1] }, "key-1"),
            ])
        {
            var overGrpc = await FailAsync(send, overRest: false);
            var overRest = await FailAsync(send, overRest: true);

            Assert.Equal(cause == "deadline", overGrpc is HonuaTransportException);
            Assert.Equal(cause == "deadline", overRest is HonuaTransportException);
            Assert.Equal((overRest.FailureKind, overRest.Retryable), (overGrpc.FailureKind, overGrpc.Retryable));
        }

        Assert.Equal(3, server.Notes.Count);

        async Task<HonuaException> FailAsync(Func<HonuaMobileClient, Task> send, bool overRest)
        {
            using var client = CreateClient(server, overRest, timeout: timeout);
            return await Assert.ThrowsAnyAsync<HonuaException>(() => send(client).WaitAsync(TimeSpan.FromSeconds(10)));
        }
    }

    [Theory]
    [InlineData(false, null)]
    [InlineData(true, null)]
    [InlineData(false, 2)]
    [InlineData(true, 2)]
    public async Task ConnectionThatBreaksAfterAPage_FailsAndRepeatsNoFeature(bool allowsRestFallback, int? pageSize)
    {
        var firstPageIsRead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var server = await StartServerAsync(featureCount: 5, pageCap: 2);
        server.BeforePage = page => page == 1 ? firstPageIsRead.Task : Task.CompletedTask;
        server.InterruptsDownloadAt = page => page >= 1;
        using var client = CreateClient(server, allowsRestFallback: allowsRestFallback);
        var loaded = new List<string?>();

        await Assert.ThrowsAsync<HonuaTransportException>(async () =>
        {
            await foreach (var page in client.QueryPagesAsync(new FeatureQueryRequest { Source = Layer, Limit = pageSize }))
            {
                loaded.AddRange(page.Features.Select(feature => feature.Id));
                firstPageIsRead.TrySetResult();
            }
        });

        Assert.Equal(["1", "2"], loaded);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StreamThatBreaksBeforeAPage_ContinuesOverRestOnlyWhenAllowed(bool allowsRestFallback)
    {
        await using var server = await StartServerAsync(featureCount: 5, pageCap: 2);
        server.InterruptsGrpcQueries = true;
        using var client = CreateClient(server, allowsRestFallback: allowsRestFallback);

        var loaded = new List<string?>();
        var error = await Record.ExceptionAsync(async () =>
        {
            await foreach (var page in client.QueryPagesAsync(new FeatureQueryRequest { Source = Layer }))
            {
                loaded.AddRange(page.Features.Select(feature => feature.Id));
            }
        });

        Assert.Equal(allowsRestFallback ? null : typeof(HonuaTransportException), error?.GetType());
        Assert.Equal(allowsRestFallback ? ["1", "2", "3", "4", "5"] : [], loaded);
    }

    public static TheoryData<bool, bool> PinnedServers
    {
        get
        {
            var servers = new TheoryData<bool, bool> { { false, true } };
            if (OperatingSystem.IsLinux())
            {
                servers.Add(true, false);
                servers.Add(true, true);
            }

            return servers;
        }
    }

    [Theory]
    [MemberData(nameof(PinnedServers))]
    public async Task PinnedCertificate_IsAcceptedOnlyWhenItIsTrustedAndHasThePin(bool isTrusted, bool hasThePin)
    {
        using var certificate = new LoopbackCertificate();
        if (isTrusted)
        {
            certificate.Trust();
        }

        using var otherCertificate = new LoopbackCertificate();
        var pin = HonuaCertificatePinning.ComputeSpkiPin((hasThePin ? certificate : otherCertificate).Certificate);
        await using var server = new FeatureScenarioServer { Certificate = certificate.Certificate };
        server.SeedLayer(3);
        await server.StartAsync();
        using var overGrpc = CreateClient(server, pin: pin);
        using var overRest = CreateClient(server, overRest: true, pin: pin);

        foreach (var client in (HonuaMobileClient[])[overGrpc, overRest])
        {
            var layer = client.QueryAsync(new FeatureQueryRequest { Source = Layer });
            if (isTrusted && hasThePin)
            {
                Assert.Equal(["1", "2", "3"], (await layer).Features.Select(feature => feature.Id));
            }
            else
            {
                await Assert.ThrowsAsync<HonuaTransportException>(() => layer);
            }
        }
    }

    [Fact]
    public async Task DownloadReplicaPageAsync_GivesTheSameFeaturesAsRest()
    {
        await using var server = await StartServerAsync(featureCount: 250);
        using var client = CreateClient(server);
        var replica = new HonuaMobileSdkFeatureClient(client);
        var downloaded = new List<Feature>();
        DownloadReplicaPageResponse page;
        string? token = null;

        do
        {
            page = await replica.DownloadReplicaPageAsync(
                new DownloadReplicaPageRequest { ServiceId = "scenario", LayerId = 1, PageSize = 100, PageToken = token });
            Assert.InRange(page.Upserts.Count, 1, 100);
            downloaded.AddRange(page.Upserts);
            token = page.NextPageToken;
        }
        while (!string.IsNullOrEmpty(token));

        var overRest = await ReadAsync(server, rest => rest.QueryAsync(new FeatureQueryRequest { Source = Layer }), overRest: true);
        Assert.False(string.IsNullOrEmpty(page.Checkpoint));
        Assert.Equal(
            overRest.Features.Select(feature => (feature.Id, feature.Attributes["note"].GetString())),
            downloaded.Select(feature => ((string?)$"{feature.Id}", feature.Attributes["note"] as string)));
    }

    private static void AssertSamePage(FeatureQueryResult expected, FeatureQueryResult actual)
    {
        Assert.Equal((expected.NumberReturned, expected.HasMoreResults, expected.ObjectIdFieldName), (actual.NumberReturned, actual.HasMoreResults, actual.ObjectIdFieldName));
        Assert.Equal(expected.Features.Select(Describe), actual.Features.Select(Describe));

        static string Describe(FeatureRecord feature)
        {
            var attributes = feature.Attributes.OrderBy(attribute => attribute.Key).Select(attribute => $"{attribute.Key}={attribute.Value.GetRawText()}");
            var geometry = feature.Geometry!.Value;
            return $"{feature.Id}: {string.Join(", ", attributes)} at {geometry.GetProperty("x")}, {geometry.GetProperty("y")}";
        }
    }

    private static FeatureEditFeature CreateFeature(long? objectId, string note)
    {
        var attributes = new Dictionary<string, JsonElement> { ["note"] = JsonSerializer.SerializeToElement(note) };
        if (objectId is not null)
        {
            attributes["objectid"] = JsonSerializer.SerializeToElement(objectId);
        }

        return new FeatureEditFeature { ObjectId = objectId, Attributes = attributes };
    }

    private static async Task<T> ReadAsync<T>(FeatureScenarioServer server, Func<HonuaMobileClient, Task<T>> read, bool overRest = false)
    {
        using var client = CreateClient(server, overRest);
        return await read(client);
    }

    private static async Task<FeatureScenarioServer> StartServerAsync(int featureCount, int pageCap = int.MaxValue)
    {
        var server = new FeatureScenarioServer { PageCap = pageCap };
        for (var objectId = 1; objectId <= featureCount; objectId++)
        {
            server.Seed(objectId, $"feature {objectId}", new FeaturePosition(21.25, -157.5 + (objectId / 1024.0)));
        }

        await server.StartAsync();
        return server;
    }

    private static HonuaMobileClient CreateClient(
        FeatureScenarioServer server, bool overRest = false, bool allowsRestFallback = false, TimeSpan? timeout = null, string? pin = null)
    {
        var defaults = new HonuaMobileClientOptions { BaseUri = server.RestUri };
        return new HonuaMobileClient(new HonuaMobileClientOptions
        {
            BaseUri = server.RestUri,
            GrpcEndpoint = server.GrpcUri,
            PreferGrpcForFeatureQueries = !overRest && defaults.PreferGrpcForFeatureQueries,
            PreferGrpcForFeatureEdits = !overRest && defaults.PreferGrpcForFeatureEdits,
            AllowRestFallbackOnGrpcFailure = allowsRestFallback || defaults.AllowRestFallbackOnGrpcFailure,
            AllowInsecureTransportForDevelopment = true,
            CertificatePins = pin is null ? [] : [pin],
            Timeout = timeout ?? defaults.Timeout,
        });
    }
}
