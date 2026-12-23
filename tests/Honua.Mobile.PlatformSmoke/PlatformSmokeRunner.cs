using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Honua.Mobile.Maui;
using Honua.Mobile.Offline.GeoPackage;
using Honua.Mobile.Sdk;
using Honua.Mobile.Sdk.Features;
using Honua.Mobile.Sdk.Security;
using Honua.Sdk.Abstractions.Features;
using Honua.Sdk.Offline.Abstractions;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Maui.Devices;

namespace Honua.Mobile.PlatformSmoke;

internal sealed class PlatformSmokeRunner
{
    public const string ConfigFileName = "honua-mobile-platform-smoke-config.json";
    public const string ResultFileName = "honua-mobile-platform-smoke-result.json";

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
    };

    public async Task<PlatformSmokeResult> RunAsync()
    {
        PlatformSmokeConfiguration? configuration = null;

        try
        {
            configuration = PlatformSmokeConfiguration.Load();
            int? queriedFeatureCount = configuration.Mode == PlatformSmokeConfiguration.QueryAndDownloadMode
                ? await CountQueriedFeaturesAsync(configuration).ConfigureAwait(false)
                : null;
            var result = await DownloadReplicaAsync(configuration).ConfigureAwait(false) with
            {
                QueriedFeatureCount = queriedFeatureCount,
            };
            await WriteResultAsync(result, configuration.ResultDirectory).ConfigureAwait(false);
            return result;
        }
        catch (Exception ex)
        {
            var result = PlatformSmokeResult.Failed(
                platform: DeviceInfo.Platform.ToString(),
                elapsedMilliseconds: 0,
                errorMessage: ex.Message,
                errorType: ex.GetType().FullName ?? ex.GetType().Name,
                mode: configuration?.Mode);

            await WriteResultAsync(result, configuration?.ResultDirectory ?? PlatformSmokeConfiguration.DefaultResultDirectory)
                .ConfigureAwait(false);
            return result;
        }
    }

    private static async Task<int> CountQueriedFeaturesAsync(PlatformSmokeConfiguration configuration)
    {
        using var client = new HonuaMobileClient(CreateGrpcOnlyOptions(configuration));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(configuration.TimeoutSeconds));
        var request = new FeatureQueryRequest
        {
            Source = new FeatureSource
            {
                ServiceId = configuration.ServiceId,
                LayerId = configuration.LayerId,
            },
        };

        var featureCount = 0;
        await foreach (var page in new HonuaMobileSdkFeatureClient(client)
            .QueryPagesAsync(request, timeout.Token).ConfigureAwait(false))
        {
            featureCount += page.Features.Count;
        }

        return featureCount;
    }

    private static HonuaMobileClientOptions CreateGrpcOnlyOptions(PlatformSmokeConfiguration configuration)
    {
        var grpcEndpoint = configuration.GrpcUri ?? configuration.BaseUri;
        return new HonuaMobileClientOptions
        {
            BaseUri = configuration.BaseUri,
            GrpcEndpoint = grpcEndpoint,
            ApiKey = configuration.ApiKey,
            AllowInsecureTransportForDevelopment =
                HonuaEndpointSecurity.IsDevelopmentLoopback(configuration.BaseUri) &&
                HonuaEndpointSecurity.IsDevelopmentLoopback(grpcEndpoint),
            PreferGrpcForFeatureQueries = true,
            PreferGrpcForFeatureEdits = true,
            AllowRestFallbackOnGrpcFailure = false,
            Timeout = TimeSpan.FromSeconds(configuration.TimeoutSeconds),
        };
    }

    private static async Task<PlatformSmokeResult> DownloadReplicaAsync(PlatformSmokeConfiguration configuration)
    {
        var stopwatch = Stopwatch.StartNew();
        var databasePath = Path.Combine(configuration.ResultDirectory, configuration.DatabaseFileName);
        var layerKey = $"sdk-package:{configuration.PackageId}:{configuration.SourceId}";

        var storeOptions = new GeoPackageSyncStoreOptions
        {
            DatabasePath = databasePath,
            AllowUnencryptedStore = true,
        };

        var manifest = new OfflinePackageManifest
        {
            PackageId = configuration.PackageId,
            Sources =
            [
                new OfflineSourceDescriptor
                {
                    SourceId = configuration.SourceId,
                    PageSize = configuration.PageSize,
                    ReturnGeometry = true,
                    Source = new SourceDescriptor
                    {
                        Id = configuration.SourceId,
                        Protocol = FeatureProtocolIds.Grpc,
                        Locator = new SourceLocator
                        {
                            ServiceId = configuration.ServiceId,
                            LayerId = configuration.LayerId,
                        },
                    },
                },
            ],
        };

        await using var provider = new ServiceCollection()
            .AddHonuaMobileSdk(CreateGrpcOnlyOptions(configuration))
            .AddHonuaNativeGeoPackageOfflineSync(
                storeOptions,
                manifest,
                configuration.AccountScope)
            .BuildServiceProvider();

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(configuration.TimeoutSeconds));
        var runner = provider.GetRequiredService<Honua.Mobile.Offline.Sync.IOfflineSyncRunner>();
        var syncResult = await runner.SyncAsync(cts.Token).ConfigureAwait(false);
        stopwatch.Stop();

        if (syncResult.Failed > 0)
        {
            var reason = string.Join("; ", syncResult.Failures.Select(f => $"{f.OperationId}: {f.Reason}"));
            return PlatformSmokeResult.Failed(
                platform: DeviceInfo.Platform.ToString(),
                elapsedMilliseconds: stopwatch.ElapsedMilliseconds,
                errorMessage: $"Native replica sync failed ({syncResult.Failed} failures): {reason}",
                errorType: "NativeReplicaSyncFailure",
                mode: configuration.Mode);
        }

        var store = provider.GetRequiredService<IGeoPackageSyncStore>();
        var rawFeatures = await store.GetFeaturesAsync(layerKey, cts.Token).ConfigureAwait(false);
        var features = rawFeatures
            .Select(ParseCachedFeature)
            .OrderBy(feature => feature.ObjectId)
            .ToArray();

        var (checkpoint, pageToken, stagingRowCount) = await ReadReplicaCursorStateAsync(
            databasePath,
            layerKey,
            cts.Token).ConfigureAwait(false);

        return PlatformSmokeResult.Passed(
            mode: configuration.Mode,
            platform: DeviceInfo.Platform.ToString(),
            elapsedMilliseconds: stopwatch.ElapsedMilliseconds,
            checkpoint: checkpoint,
            pageToken: pageToken,
            stagingRowCount: stagingRowCount,
            features: features);
    }

    private static PlatformSmokeReplicaFeature ParseCachedFeature(string json)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        var objectId = root.GetProperty("objectId").GetInt64();
        var hasGeometry = root.TryGetProperty("geometry", out var geometryElement) &&
            geometryElement.ValueKind != JsonValueKind.Null &&
            geometryElement.ValueKind != JsonValueKind.Undefined;

        string? globalId = TryGetString(root, "globalId");
        string? name = null;
        string? status = null;
        double? amount = null;

        if (root.TryGetProperty("attributes", out var attributes) && attributes.ValueKind == JsonValueKind.Object)
        {
            globalId ??= TryGetString(attributes, "globalid") ?? TryGetString(attributes, "GLOBALID");
            name = TryGetString(attributes, "name");
            status = TryGetString(attributes, "status");
            amount = attributes.TryGetProperty("amount", out var value) && value.ValueKind == JsonValueKind.Number
                ? value.GetDouble()
                : null;
        }

        return new PlatformSmokeReplicaFeature
        {
            ObjectId = objectId,
            GlobalId = globalId,
            Name = name,
            Status = status,
            Amount = amount,
            HasGeometry = hasGeometry,
        };
    }

    private static string? TryGetString(JsonElement element, string propertyName)
    {
        if (!element.TryGetProperty(propertyName, out var value) || value.ValueKind != JsonValueKind.String)
        {
            return null;
        }

        return value.GetString();
    }

    private static async Task<(string? Checkpoint, string? PageToken, int StagingRowCount)> ReadReplicaCursorStateAsync(
        string databasePath,
        string layerKey,
        CancellationToken ct)
    {
        await using var connection = new SqliteConnection(
            new SqliteConnectionStringBuilder { DataSource = databasePath }.ToString());
        await connection.OpenAsync(ct).ConfigureAwait(false);

        string? checkpoint = null;
        string? pageToken = null;

        await using (var cursorCommand = connection.CreateCommand())
        {
            cursorCommand.CommandText = """
                SELECT cursor_value FROM honua_sync_state
                WHERE cursor_key = (SELECT cursor_key FROM honua_native_replica_layers WHERE layer_key = $layer);
                """;
            cursorCommand.Parameters.AddWithValue("$layer", layerKey);
            var rawCursor = await cursorCommand.ExecuteScalarAsync(ct).ConfigureAwait(false) as string;
            if (!string.IsNullOrWhiteSpace(rawCursor))
            {
                using var doc = JsonDocument.Parse(rawCursor);
                checkpoint = TryGetString(doc.RootElement, "Checkpoint");
                pageToken = TryGetString(doc.RootElement, "PageToken");
            }
        }

        int stagingRowCount;
        await using (var stagingCommand = connection.CreateCommand())
        {
            stagingCommand.CommandText = "SELECT COUNT(*) FROM honua_native_replica_staging;";
            stagingRowCount = Convert.ToInt32(
                await stagingCommand.ExecuteScalarAsync(ct).ConfigureAwait(false),
                CultureInfo.InvariantCulture);
        }

        return (checkpoint, pageToken, stagingRowCount);
    }

    private static async Task WriteResultAsync(PlatformSmokeResult result, string directory)
    {
        Directory.CreateDirectory(directory);
        var resultPath = Path.Combine(directory, ResultFileName);
        var tempPath = Path.Combine(directory, $".{ResultFileName}.tmp");
        var json = JsonSerializer.Serialize(result, JsonOptions);
        await File.WriteAllTextAsync(tempPath, json).ConfigureAwait(false);
        File.Move(tempPath, resultPath, overwrite: true);
    }
}
