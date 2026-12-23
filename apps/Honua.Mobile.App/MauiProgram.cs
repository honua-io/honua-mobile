using Honua.Mobile.Maui;
#if WINDOWS || (IOS && HONUA_MAP_SMOKE)
using Honua.Mobile.Maui.Maps;
#endif
using Honua.Mobile.Offline.GeoPackage;
using Honua.Mobile.Offline.Sync;
using Honua.Mobile.Sdk;
using Honua.Sdk.Abstractions.Features;
using Honua.Sdk.Offline.Abstractions;
using Microsoft.Extensions.Logging;
using SdkOfflineSyncEngineOptions = Honua.Sdk.Offline.OfflineSyncEngineOptions;

namespace Honua.Mobile.App;

public static class MauiProgram
{
    public static MauiApp CreateMauiApp()
    {
        var builder = MauiApp.CreateBuilder();
        builder
            .UseMauiApp<App>()
            .ConfigureFonts(fonts =>
            {
                fonts.AddFont("OpenSans-Regular.ttf", "OpenSansRegular");
                fonts.AddFont("OpenSans-Semibold.ttf", "OpenSansSemibold");
            });

#if WINDOWS || (IOS && HONUA_MAP_SMOKE)
        builder.UseHonuaMaps();
#if WINDOWS && HONUA_MAP_SMOKE
        WindowsMapSmoke.ConfigureServices(builder.Services);
#endif
#endif
        var offlineDb = Path.Combine(FileSystem.Current.AppDataDirectory, "honua-sync-store.gpkg");

        builder.Services
            .AddSingleton<MainPage>()
            .AddHonuaMobileSdk(new HonuaMobileClientOptions
            {
                BaseUri = ReadServerAddress(),
            })
            .AddHonuaNativeGeoPackageOfflineSync(
                new GeoPackageSyncStoreOptions
                {
                    DatabasePath = offlineDb,
                    DefaultFeatureCacheTtl = TimeSpan.FromDays(7),
                },
                CreateCloudDemoOfflineManifest(),
                accountScope: "demo-anonymous",
                syncOptions: new SdkOfflineSyncEngineOptions
                {
                    BatchSize = 50,
                    ConflictStrategy = OfflineConflictStrategy.ManualReview,
                })
            .AddHonuaMapAreaDownload()
            .AddHonuaBackgroundSync(new BackgroundSyncOrchestratorOptions
            {
                SyncInterval = TimeSpan.FromMinutes(2),
                RunImmediately = false,
            });

#if DEBUG
        builder.Logging.AddDebug();
#endif

        return builder.Build();
    }

    private static Uri ReadServerAddress()
        => Uri.TryCreate(AppContext.GetData("Honua.Mobile.App.ServerAddress") as string, UriKind.Absolute, out var address)
            ? address
            : throw new InvalidOperationException(
                "This build names no Honua server. Rebuild with -p:HonuaMobileApiBaseUrl=https://honua.example.com, using your server's address.");

    private static OfflinePackageManifest CreateCloudDemoOfflineManifest()
        => new()
        {
            PackageId = "mobile-offline-field-ops-v1",
            DisplayName = "Mobile Offline Field Operations",
            Version = "2026.05",
            Sources =
            [
                new OfflineSourceDescriptor
                {
                    SourceId = "mobile_offline_demo/FeatureServer/68910",
                    Source = new SourceDescriptor
                    {
                        Id = "mobile-offline-field-sites",
                        Protocol = FeatureProtocolIds.Grpc,
                        Locator = new SourceLocator { ServiceId = "mobile_offline_demo", LayerId = 68910 },
                    },
                    Where = "1=1",
                    OutFields =
                    [
                        "objectid",
                        "globalid",
                        "site_name",
                        "status",
                        "priority",
                        "assigned_to",
                        "inspection_date",
                        "sync_version",
                        "offline_action",
                        "notes"
                    ],
                    ReturnGeometry = true,
                    PageSize = 100,
                },
                new OfflineSourceDescriptor
                {
                    SourceId = "mobile_offline_demo/FeatureServer/68920",
                    Source = new SourceDescriptor
                    {
                        Id = "mobile-offline-work-zones",
                        Protocol = FeatureProtocolIds.Grpc,
                        Locator = new SourceLocator { ServiceId = "mobile_offline_demo", LayerId = 68920 },
                    },
                    Where = "1=1",
                    OutFields = ["objectid", "globalid", "zone_name", "zone_status", "sync_version", "notes"],
                    ReturnGeometry = true,
                    PageSize = 100,
                },
            ],
            Metadata = new Dictionary<string, string>
            {
                ["fixture"] = "mobile-offline-field-ops-v1",
                ["serviceId"] = "mobile_offline_demo",
                ["editableLayerId"] = "68910",
                ["contextLayerId"] = "68920",
            },
        };
}
