# YOUR_COMPANY_NAME Field Data Collection App

**A mobile field data collection app built on the open-source Honua Mobile SDK.**

This template creates a complete field data collection application with:

## ✨ Features Included

### 📝 **Field Inspection Capture**
- Site name, inspection status picker (`Pass`, `Fail`, `Needs Attention`, `Critical`), and inspector notes
- Input validation and loading indicator during offline writes

### 📍 **GPS & Location Services**
- Device coordinate capture on Android, iOS, and Mac Catalyst via `HonuaDeviceLocationCoordinator`
- Graceful fallback to map viewport center on desktop targets without mobile location sensors
- Displays latitude, longitude, and horizontal accuracy

### 🗺️ **Interactive Mapping**
- Cross-platform `HonuaMapView` control powered by `Honua.Mobile.Maui.Maps`
- Displays user location and inspection area with tap and error handlers

### 🔄 **Offline Storage & Sync**
- Local OGC GeoPackage spatial cache (`IGeoPackageSyncStore`) paired with `IOfflineChangeJournal`
- Automatic synchronization while the app is running, via `BackgroundSyncOrchestrator`, plus manual "Sync Now" trigger
- Queued upload and session record counters with recent activity log

## 🚀 Quick Start

### 1. Name Your Server

The app talks only to the server you name when you create the project:

```bash
dotnet new honua-fieldcollector -n MyFieldApp --serverEndpoint https://honua.example.com
```

`--serverEndpoint` is required. Add `--apiKey` only if your server needs a key and the
app does not sign users in. Both values are written to `MauiProgram.cs`:

```csharp wrapper=startup
builder.Services
    .AddHonuaMobileSdk(new HonuaMobileClientOptions
    {
        BaseUri = new Uri("https://honua.example.com"),
        ApiKey = "your-api-key-here",
    });
```

#### Start a local server in a container

With Docker (Compose v2) and Python 3 installed:

```bash
git clone https://github.com/honua-io/honua-server.git
cd honua-server
python3 scripts/docker/quickstart.py
docker compose ps
```

The first start builds the image, so allow a few minutes. The server then answers at
`http://localhost:8080` for HTTP and `http://localhost:8081` for gRPC. Point a
development build at both, and allow plain HTTP for local development only:

```csharp wrapper=startup
builder.Services
    .AddHonuaMobileSdk(new HonuaMobileClientOptions
    {
        BaseUri = new Uri("http://localhost:8080"),
        GrpcEndpoint = new Uri("http://localhost:8081"),
        AllowInsecureTransportForDevelopment = true,
    });
```

From the Android emulator, use `10.0.2.2` in place of `localhost`. Android and iOS block
plain HTTP by default, so allow it for the debug build in the platform settings.

The template uses the SDK-backed offline path by default. `Honua.Sdk.Offline`
owns the portable package manifest and sync engine; the mobile app still owns
GeoPackage storage, native file placement, connectivity, permissions, and
background scheduling.

With Honua packages newer than 0.1.0, the offline store is encrypted and its key is kept in
the platform's secure storage. With 0.1.0 the store is plaintext unless you set
`GeoPackageSyncStoreOptions.EncryptionKey`.

The checked-in manifest expects a service named `mobile_offline_demo` with the editable
layer `68910` and the read-only context layer `68920`. Change
`CreateOfflinePackageManifest()` in `MauiProgram.cs` to match a service on your server.

### 2. Customize Your Inspection Form and Map

Update the inspection fields or `HonuaMapView` configuration in `MainPage.xaml`:

```xaml wrapper=page
<honua:HonuaMapView x:Name="MapView"
                    ShowUserLocation="True"
                    IsInteractive="True"
                    Zoom="13"
                    FeatureTapped="OnMapFeatureTapped"
                    MapError="OnMapError" />
```

### 3. Brand Your App

- Update `YOUR_COMPANY_NAME` throughout the code
- Replace app icons in `Resources/AppIcon/`
- Customize colors in `App.xaml`
- Update app metadata in the `.csproj` file

### 4. Build and Deploy

```bash
# Build for development
dotnet build

# Build for release
dotnet build -c Release

# Deploy to device
dotnet build -t:Run -f net11.0-android     # Android
dotnet build -t:Run -f net11.0-ios         # iOS
dotnet build -t:Run -f net11.0-windows10.0.19041.0 # Windows
```

## 📱 Platform Support

| Platform | Version | Status | Notes |
|----------|---------|---------|-------|
| **Android** | API 24+ | ✅ Full Support | `HonuaMapView`, device location, GeoPackage offline sync |
| **iOS** | 15.0+ | ✅ Full Support | `HonuaMapView`, device location, GeoPackage offline sync |
| **Windows** | 10 1809+ | ✅ Supported | `HonuaMapView` (WebView2), offline GeoPackage sync (map-center fallback) |

## 🎨 Customization

### Theming

Customize your app's appearance in `App.xaml`:

```xaml wrapper=resources
<Color x:Key="Primary">#2E7D32</Color>
<Color x:Key="Secondary">#66BB6A</Color>
```

### Extending Inspection Fields

Add extra controls in `MainPage.xaml` and include them in `featureAttributes` and `cachedPayload` inside `OnSaveInspectionClicked` in `MainPage.xaml.cs` before enqueuing via `IOfflineChangeJournal`.

### Adding New Pages

To add new pages to your app:

1. Create a new XAML `ContentPage` (for example `Views/CustomPage.xaml` + `Views/CustomPage.xaml.cs`).
2. Register `builder.Services.AddTransient<CustomPage>();` in `MauiProgram.cs` and navigate with `Navigation.PushAsync(...)`.

## 🔧 Development Tips

### Debugging

Debug console logging is wired automatically in `MauiProgram.cs`:

```csharp wrapper=startup
#if DEBUG
builder.Logging.AddDebug();
#endif
```

### Testing Offline Writes

1. Save inspections without network connectivity — they are cached locally in `IGeoPackageSyncStore` and queued in `IOfflineChangeJournal`.
2. Reconnect and tap **Sync Now** (or wait: sync starts by itself when the running app is online again) to replay pending edits to your Honua server.

## 📚 Resources

### Documentation
- [Honua Mobile SDK Docs](https://github.com/honua-io/honua-mobile/tree/trunk/docs)
- [Getting Started Guide](https://github.com/honua-io/honua-mobile/tree/trunk/docs/getting-started)
- [API Reference](https://github.com/honua-io/honua-mobile/tree/trunk/docs/api)

### Community
- [GitHub Discussions](https://github.com/honua-io/honua-server/discussions)
- [GitHub Issues](https://github.com/honua-io/honua-mobile/issues)

### Enterprise
- [Support options](https://honua.io/support.html)

## 📄 License

This template and generated code is licensed under the **Apache License 2.0**.

- ✅ Commercial use permitted
- ✅ Modification and distribution permitted
- ✅ Patent use permitted
- ✅ Private use permitted

**[📚 Documentation](https://github.com/honua-io/honua-mobile/tree/trunk/docs) • [💬 Discussions](https://github.com/honua-io/honua-server/discussions)**
