# Installation Guide

Install the tools, add the packages to an app and check that the app reaches your server.
The [tutorial](tutorial.md) then builds a complete app.

## Prerequisites

### Development Environment
- **Visual Studio** or a current IDE with the .NET MAUI workload
- **.NET 11.0.1xx** SDK for builds from this checkout (see `global.json` for the SDK pin)
- **MAUI workload set 11.0.100.1** for platform builds, for example `dotnet workload install maui-android --version 11.0.100.1`
- **Git** for version control

### Platform Requirements

#### For iOS Development
- **macOS** (required for iOS development)
- **Xcode 27.2** or later
- **iOS Simulator** or physical iOS device
- **Apple Developer Account** (for device testing and App Store)

#### For Android Development
- **Android SDK** with platform API 37 for builds. Devices require API 24 (Android 7.0) or later.
- **Android Emulator** or physical Android device
- **Java Development Kit (JDK)** 21

#### For Windows Development
- **Windows 10** version 1809 or later
- **Windows 11 SDK** (latest version recommended)

## Installation Methods

The package commands below apply to versions visible on nuget.org. Honua's
release gate restores the complete package set and its `Honua.Sdk.*`
dependencies anonymously before declaring a mobile release complete. Do not
add the private GitHub Packages feed to work around a version that is absent
from nuget.org; use a source checkout until that public cut completes.

This page describes the source in this checkout, which can be newer than the last
published version. To use the packages of a checkout, build them into a folder, add that
folder as a NuGet source and install the version that you gave them:

```bash
npm ci --prefix src/Honua.Mobile.MapHost
npm run build --prefix src/Honua.Mobile.MapHost
bash scripts/pack-local.sh ../packages 0.1.0-local --android
```

### Select one SQLite provider

`Honua.Mobile.Offline` uses `Microsoft.Data.Sqlite.Core` and leaves native SQLite
selection to the application. Install exactly one provider in the application
project before opening an offline store. The field collector template and
the examples for adding Honua to a new MAUI app use
`SQLitePCLRaw.bundle_e_sqlcipher` **2.1.11**, the version used by the encrypted-store
tests. Do not combine it with `Microsoft.Data.Sqlite` (the non-Core package),
`SQLitePCLRaw.bundle_e_sqlite3`, or another native SQLite bundle. Check transitive
package references as well when upgrading an existing app.

Offline stores are encrypted unless the app sets
`GeoPackageSyncStoreOptions.AllowUnencryptedStore`. The dependency-injection
registration creates the key and keeps it in the platform's secure storage. With a
plaintext provider, opening an encrypted store fails before anything is written.
See [encrypted offline storage](../guides/encrypted-offline-storage.md) for key
handling and physical-device validation.

### Method 1: Project Templates (Recommended)

From the root of a `honua-mobile` checkout, install the field collector template:

```bash
dotnet new install ./templates/honua-fieldcollector

dotnet new list honua-fieldcollector
```

Available templates:
- `honua-fieldcollector` - Complete field data collection app

Create and build a project. Name your Honua server when you create it.

```bash
dotnet new honua-fieldcollector -n MyFieldApp --serverEndpoint https://honua.example.com
cd MyFieldApp
dotnet build
```

### Method 2: NuGet Package Manager (Visual Studio)

1. **Create new MAUI project**:
   - File → New → Project
   - Select ".NET MAUI App" template
   - Configure project settings

2. **Install Honua packages**:
   - Right-click project → Manage NuGet Packages
   - Search for "Honua.Mobile"
   - Install these packages:

```xml
<PackageReference Include="Honua.Mobile.Maui" Version="0.1.0" />
<PackageReference Include="Honua.Mobile.Offline" Version="0.1.0" />
<PackageReference Include="SQLitePCLRaw.bundle_e_sqlcipher" Version="2.1.11" />
<PackageReference Include="Honua.Mobile.Sdk" Version="0.1.0" />
```

### Method 3: .NET CLI

```bash
# Create new MAUI project
dotnet new maui -n MyHonuaApp
cd MyHonuaApp

# Add Honua packages
dotnet add package Honua.Mobile.Maui --version 0.1.0
dotnet add package Honua.Mobile.Offline --version 0.1.0
dotnet add package SQLitePCLRaw.bundle_e_sqlcipher --version 2.1.11
dotnet add package Honua.Mobile.Sdk --version 0.1.0

# Restore packages
dotnet restore
```

For offline assigned work, also install the adapter from nuget.org:

```bash
dotnet add package Honua.Mobile.Offline.Tasks --version 0.1.0
```

The adapter uses the asset-request client in `Honua.Sdk.Field` 7.0.0.
See [offline assigned work](../offline-assigned-work.md) for queue and replay behavior.

### Method 4: Package Manager Console

```powershell
# In Visual Studio Package Manager Console
Install-Package Honua.Mobile.Maui -Version 0.1.0
Install-Package Honua.Mobile.Offline -Version 0.1.0
Install-Package SQLitePCLRaw.bundle_e_sqlcipher -Version 2.1.11
Install-Package Honua.Mobile.Sdk -Version 0.1.0
```

## Configuration

### 1. Register the client

Add the client in `MauiProgram.cs` and name your server:

```csharp
using Honua.Mobile.Maui;
using Honua.Mobile.Sdk;

namespace MyHonuaApp;

public static class MauiProgram
{
    public static MauiApp CreateMauiApp()
    {
        var builder = MauiApp.CreateBuilder();
        builder.UseMauiApp<App>();

        builder.Services
            .AddHonuaMobileSdk(new HonuaMobileClientOptions
            {
                BaseUri = new Uri("https://honua.example.com"),
                ApiKey = "your-api-key-here",
            })
            .AddTransient<ConnectionPage>();

        return builder.Build();
    }
}
```

Leave `ApiKey` out when users sign in. See the [security guide](../guides/security.md).
To add offline storage and sync, follow the [tutorial](tutorial.md) or the
[offline sync guide](../guides/offline-sync.md).

### 2. Platform-Specific Configuration

#### Android Configuration

**AndroidManifest.xml** (`Platforms/Android/AndroidManifest.xml`):
```xml
<manifest xmlns:android="http://schemas.android.com/apk/res/android">

    <!-- Required permissions -->
    <uses-permission android:name="android.permission.ACCESS_FINE_LOCATION" />
    <uses-permission android:name="android.permission.ACCESS_COARSE_LOCATION" />
    <uses-permission android:name="android.permission.CAMERA" />

    <!-- Network permissions -->
    <uses-permission android:name="android.permission.INTERNET" />
    <uses-permission android:name="android.permission.ACCESS_NETWORK_STATE" />

    <!-- Feature declarations -->
    <uses-feature android:name="android.hardware.camera" android:required="false" />
    <uses-feature android:name="android.hardware.location.gps" android:required="false" />

    <application android:allowBackup="false" android:icon="@mipmap/appicon" android:supportsRtl="true">
    </application>

</manifest>
```

#### iOS Configuration

**Info.plist** (`Platforms/iOS/Info.plist`):
```xml
<?xml version="1.0" encoding="UTF-8"?>
<plist version="1.0">
<dict>
    <!-- Location permissions -->
    <key>NSLocationWhenInUseUsageDescription</key>
    <string>This app needs location access for GPS-based data collection.</string>

    <key>NSLocationAlwaysAndWhenInUseUsageDescription</key>
    <string>This app needs location access for background sync and tracking.</string>

    <!-- Camera permissions -->
    <key>NSCameraUsageDescription</key>
    <string>This app needs camera access for photo capture and documentation.</string>

</dict>
</plist>
```

#### Windows Configuration

**Package.appxmanifest** (`Platforms/Windows/Package.appxmanifest`):
```xml
<Package xmlns="http://schemas.microsoft.com/appx/manifest/foundation/windows10">

  <Capabilities>
    <Capability Name="internetClient" />
    <DeviceCapability Name="location" />
    <DeviceCapability Name="webcam" />
  </Capabilities>

</Package>
```

### 3. Application Configuration

The SDK is configured in code through `HonuaMobileClientOptions`, which you pass to
`AddHonuaMobileSdk`. It reads no configuration file. If you keep the address of the server
in a file of your own, read it before you create the options.

## Verification

### Test the connection

Add a page that asks the server for one feature. Set the service and layer to one on your
server. The page turns green only when the server has answered.

`ConnectionPage.xaml`:

```xaml
<?xml version="1.0" encoding="utf-8" ?>
<ContentPage x:Class="MyHonuaApp.ConnectionPage"
             xmlns="http://schemas.microsoft.com/dotnet/2021/maui"
             xmlns:x="http://schemas.microsoft.com/winfx/2009/xaml"
             Title="Connection">
    <VerticalStackLayout Padding="20" Spacing="20">
        <Button Text="Test connection" Clicked="OnTestClicked" />
        <Label x:Name="StatusLabel" Text="Not tested" />
    </VerticalStackLayout>
</ContentPage>
```

`ConnectionPage.xaml.cs`:

```csharp
using Honua.Mobile.Sdk;
using Honua.Sdk.Abstractions;
using Honua.Sdk.Abstractions.Features;

namespace MyHonuaApp;

public partial class ConnectionPage : ContentPage
{
    private readonly HonuaMobileClient _client;

    public ConnectionPage(HonuaMobileClient client)
    {
        InitializeComponent();
        _client = client;
    }

    private async void OnTestClicked(object? sender, EventArgs e) => await TestAsync();

    public async Task TestAsync()
    {
        try
        {
            var result = await _client.QueryAsync(new FeatureQueryRequest
            {
                Source = new FeatureSource { ServiceId = "mobile_offline_demo", LayerId = 68910 },
                Limit = 1,
            });
            Show($"Connected. Features received: {result.Features.Count}", Colors.Green);
        }
        catch (HonuaTransportException)
        {
            Show("The server cannot be reached.", Colors.Red);
        }
        catch (HonuaException ex)
        {
            Show($"The server refused the request: {ex.Message}", Colors.Red);
        }
    }

    private void Show(string message, Color color)
    {
        StatusLabel.Text = message;
        StatusLabel.TextColor = color;
    }
}
```

Show the page in `AppShell.xaml`:

```xaml
<?xml version="1.0" encoding="utf-8" ?>
<Shell x:Class="MyHonuaApp.AppShell"
       xmlns="http://schemas.microsoft.com/dotnet/2021/maui"
       xmlns:x="http://schemas.microsoft.com/winfx/2009/xaml"
       xmlns:local="clr-namespace:MyHonuaApp">
    <ShellContent Title="Connection" ContentTemplate="{DataTemplate local:ConnectionPage}" />
</Shell>
```

### Build and Run

```bash
# Build the project
dotnet build

# Run on specific platform
dotnet build -t:Run -f net11.0-android     # Android
dotnet build -t:Run -f net11.0-ios         # iOS (macOS only)
dotnet build -t:Run -f net11.0-windows10.0.19041.0 # Windows
```

## Troubleshooting

- **A package is not found**: list the sources with `dotnet nuget list source`. nuget.org
  must be one of them. A version that you built yourself also needs its folder.
- **Restore reports NU1605 for `Microsoft.Maui.Controls`**: the installed workload is older
  than the MAUI version that Honua needs. Add the version that the message names, for
  example `dotnet add package Microsoft.Maui.Controls --version 11.0.10`.
- **The Android build fails**: install the platform and build tools for the API level that
  the error names.
- **The connection test fails**: see
  [the app cannot reach the server](../guides/troubleshooting.md#the-app-cannot-reach-the-server).

### Getting Help

If you encounter issues:

1. **Check the documentation**: Browse our [troubleshooting guide](../guides/troubleshooting.md)
2. **Search existing issues**: [GitHub Issues](https://github.com/honua-io/honua-mobile/issues)
3. **Community support**: [GitHub Discussions](https://github.com/honua-io/honua-server/discussions)
4. **Professional support**: [Support options](https://honua.io/support.html)

## Next Steps

1. [Tutorial](tutorial.md): build an app that works offline
2. [Examples](../../examples/): runnable samples
3. [API reference](../api/core.md)
