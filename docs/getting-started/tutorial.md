# Tutorial: a field app that works offline

Build a small app from an empty project. It reads inspection sites from a Honua server,
shows them on a map, keeps them on the device, changes one of them without a network and
sends the change when the network is back.

You need:

- the .NET 11 SDK and the MAUI workload (see [installation](installation.md))
- Node.js 24, to build the map
- Docker with Compose v2, and Python 3, to run a server on your computer
- an Android emulator or device. The app code is the same on iOS and Windows.

Work in one empty folder. At the end it holds `honua-server`, `honua-mobile`, `packages`
and `FieldTutorial`.

## 1. Start a server

```bash
git clone https://github.com/honua-io/honua-server.git
git clone https://github.com/honua-io/honua-mobile.git
cd honua-server
export HONUA_DEV_GRANT_EDITION=Pro
python3 scripts/docker/quickstart.py
```

The first start builds the server, so allow a few minutes. Saving edits needs the Pro
edition; `HONUA_DEV_GRANT_EDITION` turns it on for a server that you use for development.

Load the sample data, which has three sites and two work zones, and restart the server so
that it reads them:

```bash
docker compose exec -T postgres psql -U honua_user -d honua_dev < ../honua-mobile/tests/seed/mobile-offline-demo-v1.sql
docker compose restart honua
cd ..
```

The server now answers at `http://localhost:8080` for HTTP and `http://localhost:8081` for
gRPC.

## 2. Create the project

This page describes the packages in the same checkout, which can be newer than the ones on
nuget.org. Build them into a folder:

```bash
cd honua-mobile
npm ci --prefix src/Honua.Mobile.MapHost
npm run build --prefix src/Honua.Mobile.MapHost
bash scripts/pack-local.sh ../packages 0.1.0-local --android
cd ..
```

Create an app that uses them:

```bash
dotnet new maui -n FieldTutorial
cd FieldTutorial
dotnet new nugetconfig
dotnet nuget add source ../packages --name honua-local --configfile nuget.config
dotnet add package Microsoft.Maui.Controls --version 11.0.10
dotnet add package Honua.Mobile.Maui.Maps --version 0.1.0-local
dotnet add package SQLitePCLRaw.bundle_e_sqlcipher --version 2.1.11
```

A new project uses the MAUI version of the installed workload, which can be older than the
one that the map needs, so the first package command sets it. `Honua.Mobile.Maui.Maps` brings the map, the client and the offline store.
`SQLitePCLRaw.bundle_e_sqlcipher` is the database that the encrypted store needs.

You built the packages for Android, so build the app for Android too. In
`FieldTutorial.csproj`, replace the three `TargetFrameworks` lines with one:

```xml
<TargetFrameworks>net11.0-android</TargetFrameworks>
```

Android refuses plain HTTP. Allow it while you use a server on your own computer: add
`android:usesCleartextTraffic="true"` to the `application` element in
`Platforms/Android/AndroidManifest.xml`. Remove it again before you use a real server over
HTTPS.

## 3. Name the server and the data

Replace `MauiProgram.cs`:

```csharp
using Honua.Mobile.Maui;
using Honua.Mobile.Maui.Maps;
using Honua.Mobile.Offline.GeoPackage;
using Honua.Mobile.Sdk;
using Honua.Sdk.Abstractions.Features;
using Honua.Sdk.Offline.Abstractions;

namespace FieldTutorial;

public static class MauiProgram
{
    public static MauiApp CreateMauiApp()
    {
        var builder = MauiApp.CreateBuilder();
        builder
            .UseMauiApp<App>()
            .UseHonuaMaps();

        builder.Services
            .AddHonuaMobileSdk(new HonuaMobileClientOptions
            {
                BaseUri = new Uri("http://localhost:8080"),
                GrpcEndpoint = new Uri("http://localhost:8081"),
                ApiKey = "your-api-key-here",
                AllowInsecureTransportForDevelopment = true,
            })
            .AddHonuaNativeGeoPackageOfflineSync(
                new GeoPackageSyncStoreOptions
                {
                    DatabasePath = Path.Combine(FileSystem.Current.AppDataDirectory, "sites.gpkg"),
                },
                Sites.OfflinePackage,
                accountScope: "tutorial")
            .AddHonuaBackgroundSync(new() { RunImmediately = false })
            .AddTransient<MapPage>()
            .AddTransient<OfflinePage>();

        return builder.Build();
    }
}
```

- `AddHonuaMobileSdk` adds the client. The SDK has no built-in server: it talks only to the
  address that you give it.
- `ApiKey` is needed to save edits. For this server, use the value of `HONUA_ADMIN_PASSWORD`
  in `honua-server/.env`. Never build a key into an app that you give to others: let users
  sign in, as the [security guide](../guides/security.md) shows.
- `AddHonuaNativeGeoPackageOfflineSync` adds the store on the device and the sync.
  `accountScope` keeps the data of one account apart from the next one.
- `AddHonuaBackgroundSync` syncs while the app runs and when the network comes back.

Add `Sites.cs`, which says where the sites are on the server and on the device:

```csharp
using Honua.Sdk.Abstractions.Features;
using Honua.Sdk.Offline.Abstractions;

namespace FieldTutorial;

public static class Sites
{
    public const string PackageId = "field-tutorial";
    public const string SourceId = "sites";
    public const string LayerKey = $"sdk-package:{PackageId}:{SourceId}";

    public static FeatureSource Source { get; } = new() { ServiceId = "mobile_offline_demo", LayerId = 68910 };

    public static OfflinePackageManifest OfflinePackage { get; } = new()
    {
        PackageId = PackageId,
        Sources =
        [
            new OfflineSourceDescriptor
            {
                SourceId = SourceId,
                Source = new SourceDescriptor
                {
                    Id = SourceId,
                    Protocol = FeatureProtocolIds.Grpc,
                    Locator = new SourceLocator { ServiceId = "mobile_offline_demo", LayerId = 68910 },
                },
            },
        ],
    };
}
```

## 4. Query the sites and show them on a map

Delete `MainPage.xaml` and `MainPage.xaml.cs`, and add `MapPage.xaml`:

```xaml
<?xml version="1.0" encoding="utf-8" ?>
<ContentPage x:Class="FieldTutorial.MapPage"
             xmlns="http://schemas.microsoft.com/dotnet/2021/maui"
             xmlns:x="http://schemas.microsoft.com/winfx/2009/xaml"
             xmlns:honua="clr-namespace:Honua.Mobile.Maui.Controls;assembly=Honua.Mobile.Maui.Maps"
             Title="Map">
    <Grid RowDefinitions="Auto,Auto,*" RowSpacing="12" Padding="16">
        <Button Text="Load sites" Clicked="OnLoadClicked" />
        <Label x:Name="StatusLabel" Grid.Row="1" Text="Not loaded" />
        <honua:HonuaMapView x:Name="Map" Grid.Row="2" LayerLoaded="OnLayerLoaded" MapError="OnMapError" />
    </Grid>
</ContentPage>
```

Add `MapPage.xaml.cs`:

```csharp
using Honua.Mobile.Maui.Display;
using Honua.Mobile.Maui.Maps;
using Honua.Mobile.Sdk;
using Honua.Sdk.Abstractions;
using Honua.Sdk.Abstractions.Features;

namespace FieldTutorial;

public partial class MapPage : ContentPage
{
    private readonly HonuaMobileClient _client;
    private readonly HonuaMapController _controller;

    public MapPage(HonuaMobileClient client, Func<HonuaMapController> createController)
    {
        InitializeComponent();
        _client = client;
        _controller = createController();
        Map.Controller = _controller;
    }

    private async void OnLoadClicked(object? sender, EventArgs e) => await LoadAsync();

    public async Task LoadAsync()
    {
        try
        {
            var result = await _client.QueryAsync(new FeatureQueryRequest
            {
                Source = Sites.Source,
                Filter = "status = 'open'",
                Fields = ["site_name", "status"],
            });
            var names = result.Features.Select(site => site.Attributes["site_name"].GetString());
            StatusLabel.Text = $"Open sites: {string.Join(", ", names)}";

            await _controller.SetCameraAsync(new HonuaCameraUpdate
            {
                Center = new(21.35, -157.97),
                Zoom = 9,
            });
            await _controller.SetSceneAsync(new HonuaNativeMapScene
            {
                Layers =
                [
                    new HonuaNativeMapLayer { Id = "sites", Source = Sites.OfflinePackage.Sources[0].Source },
                ],
            });
        }
        catch (HonuaTransportException)
        {
            StatusLabel.Text = "The server cannot be reached. Is it running?";
        }
        catch (HonuaException ex)
        {
            StatusLabel.Text = $"The server refused the request: {ex.Message}";
        }
    }

    private void OnLayerLoaded(object? sender, HonuaMapLayerLoad layer)
        => Title = $"Map ({layer.LoadedCount} sites)";

    private void OnMapError(object? sender, HonuaMapErrorEventArgs error)
        => StatusLabel.Text = error.Message;
}
```

`QueryAsync` returns the sites as data. The map asks for its own features: it loads the ones
in view and loads again when the user moves the map.

## 5. Take the sites offline, change one and sync

Add `OfflinePage.xaml`:

```xaml
<?xml version="1.0" encoding="utf-8" ?>
<ContentPage x:Class="FieldTutorial.OfflinePage"
             xmlns="http://schemas.microsoft.com/dotnet/2021/maui"
             xmlns:x="http://schemas.microsoft.com/winfx/2009/xaml"
             Title="Offline">
    <Grid RowDefinitions="Auto,Auto,Auto,*" RowSpacing="12" Padding="16">
        <Button Text="Sync" Clicked="OnSyncClicked" />
        <Button Grid.Row="1" Text="Resolve the first open site" Clicked="OnResolveSiteClicked" />
        <Label x:Name="StatusLabel" Grid.Row="2" Text="Press Sync to download the sites" />
        <CollectionView x:Name="SiteList" Grid.Row="3" />
    </Grid>
</ContentPage>
```

Add `OfflinePage.xaml.cs`:

```csharp
using System.Text.Json;
using System.Text.Json.Nodes;
using Honua.Mobile.Offline.GeoPackage;
using Honua.Mobile.Offline.Sync;
using Honua.Sdk.Abstractions.Features;
using Honua.Sdk.Offline.Abstractions;

namespace FieldTutorial;

public partial class OfflinePage : ContentPage
{
    private readonly IGeoPackageSyncStore _store;
    private readonly IOfflineChangeJournal _journal;
    private readonly BackgroundSyncOrchestrator _sync;

    public OfflinePage(IGeoPackageSyncStore store, IOfflineChangeJournal journal, BackgroundSyncOrchestrator sync)
    {
        InitializeComponent();
        _store = store;
        _journal = journal;
        _sync = sync;
    }

    protected override async void OnAppearing()
    {
        base.OnAppearing();
        await ShowSitesAsync();
    }

    private async void OnSyncClicked(object? sender, EventArgs e) => await SyncAsync();

    private async void OnResolveSiteClicked(object? sender, EventArgs e) => await ResolveFirstOpenSiteAsync();

    public async Task SyncAsync()
    {
        try
        {
            var run = await _sync.RunOnceIfOnlineAsync();
            StatusLabel.Text = run switch
            {
                null => "No network. Your changes are kept and sent later.",
                { PausedBy: { } problem } => $"Your changes are kept. {problem.Message}",
                { Failed: > 0 } => $"Sync did not finish. {run.Failures[0].Reason}",
                _ => $"In sync. Changes sent: {run.Succeeded}",
            };
        }
        catch (Exception ex)
        {
            StatusLabel.Text = $"Sync failed. Your changes are kept. {ex.Message}";
        }

        await ShowSitesAsync();
    }

    public async Task ResolveFirstOpenSiteAsync()
    {
        foreach (var json in await _store.GetFeaturesAsync(Sites.LayerKey))
        {
            var site = JsonNode.Parse(json)!;
            var attributes = site["attributes"]!;
            if (attributes["status"]!.GetValue<string>() != "open")
            {
                continue;
            }

            await _journal.EnqueueAsync(new OfflineChangeJournalEntry
            {
                OperationId = Guid.NewGuid().ToString("N"),
                PackageId = Sites.PackageId,
                SourceId = Sites.SourceId,
                Source = Sites.Source,
                OperationKind = OfflineEditOperationKind.Update,
                Feature = new FeatureEditFeature
                {
                    ObjectId = site["objectId"]!.GetValue<long>(),
                    Attributes = new Dictionary<string, JsonElement>
                    {
                        ["status"] = JsonSerializer.SerializeToElement("resolved"),
                    },
                },
            });
            attributes["status"] = "resolved";
            await _store.UpsertFeatureAsync(Sites.LayerKey, site.ToJsonString());

            StatusLabel.Text = $"Changes that wait for the next sync: {await _store.CountPendingAsync()}";
            await ShowSitesAsync();
            break;
        }
    }

    private async Task ShowSitesAsync()
    {
        await _store.InitializeAsync();
        var sites = new List<string>();
        foreach (var json in await _store.GetFeaturesAsync(Sites.LayerKey))
        {
            using var site = JsonDocument.Parse(json);
            var attributes = site.RootElement.GetProperty("attributes");
            sites.Add($"{attributes.GetProperty("site_name")}: {attributes.GetProperty("status")}");
        }

        SiteList.ItemsSource = sites;
    }
}
```

Replace `AppShell.xaml` so that the app shows both pages:

```xaml
<?xml version="1.0" encoding="utf-8" ?>
<Shell x:Class="FieldTutorial.AppShell"
       xmlns="http://schemas.microsoft.com/dotnet/2021/maui"
       xmlns:x="http://schemas.microsoft.com/winfx/2009/xaml"
       xmlns:local="clr-namespace:FieldTutorial"
       Title="Field tutorial">
    <TabBar>
        <ShellContent Title="Map" ContentTemplate="{DataTemplate local:MapPage}" />
        <ShellContent Title="Offline" ContentTemplate="{DataTemplate local:OfflinePage}" />
    </TabBar>
</Shell>
```

Resolving a site does two things. `EnqueueAsync` puts the change in a queue that survives a
restart of the app, and `UpsertFeatureAsync` changes the copy on the device so that the user
sees the result at once. `RunOnceIfOnlineAsync` sends the queue and downloads what changed on
the server.

## 6. Run it

Start an emulator or connect a device. Send its ports 8080 and 8081 to your computer, then
start the app:

```bash
adb reverse tcp:8080 tcp:8080
adb reverse tcp:8081 tcp:8081
dotnet build -t:Run -f net11.0-android
```

1. On **Map**, press **Load sites**. The status shows
   `Open sites: Pump Station Alpha, Generator Pad Charlie`, and the title counts the three
   sites on the map. The map has no background, because the app names no map style.
2. On **Offline**, press **Sync**. The list shows three sites.
3. Turn on airplane mode and press **Resolve the first open site**. Pump Station Alpha is now
   `resolved` on the device, and one change waits. **Sync** says that there is no network.
4. Turn airplane mode off, wait a few seconds and press **Sync**. The status shows `In sync`.
   It counts no change if the app has already sent it by itself when the network came back.
5. On **Map**, press **Load sites** again. Only Generator Pad Charlie is still open: the
   change is on the server.

Stop the server with `docker compose stop honua` in `honua-server` and press **Load sites**
to see how the app reports a server that it cannot reach.

## Next steps

- [Offline sync](../guides/offline-sync.md): conflicts, refused changes and background work
- [Security](../guides/security.md): sign users in instead of using a key
- [Maps and location](../guides/native-display-and-location.md): layers, styles and position
- [Field collector template](../../templates/honua-fieldcollector/README.md): a larger app to
  start from
