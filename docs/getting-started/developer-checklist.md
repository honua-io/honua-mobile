# Developer checklist

Work through this list on a new computer. Each step names how to check it.

## Tools

- [ ] **.NET 11 SDK**, the version in [`global.json`](../../global.json). Check: `dotnet --version`
- [ ] **MAUI workload** for your platform, for example
      `dotnet workload install maui-android --version 11.0.100.1`. Check: `dotnet workload list`
- [ ] **Android**: an emulator or device with API level 24 or later. Check: `adb devices`
- [ ] **iOS**: macOS, Xcode 27.2 or later and a simulator. A device also needs an Apple
      developer account.
- [ ] **Windows**: Windows 10 version 1809 or later, with developer mode on

## First app

- [ ] Install the template from the root of a `honua-mobile` checkout:

  ```bash
  dotnet new install ./templates/honua-fieldcollector
  ```

- [ ] Create an app and name your server. To start a server on your computer first, see the
      [template guide](../../templates/honua-fieldcollector/README.md).

  ```bash
  dotnet new honua-fieldcollector -n MyFieldApp --serverEndpoint https://honua.example.com
  ```

- [ ] Build it: `dotnet build`
- [ ] Run it on a device: `dotnet build -t:Run -f net11.0-android`

`--serverEndpoint` writes the address into `MauiProgram.cs`. Change it there at any time:

```csharp wrapper=startup
builder.Services.AddHonuaMobileSdk(new HonuaMobileClientOptions
{
    BaseUri = new Uri("https://honua.example.com"),
    ApiKey = "your-api-key-here",
});
```

The app works when:

- [ ] the map appears and shows your position
- [ ] an inspection that you save appears in the recent activity
- [ ] **Sync Now** sends it, and a query on the server returns it
- [ ] an inspection that you save in airplane mode is sent after you reconnect

## Your app

- [ ] Do the [tutorial](tutorial.md), which explains each part of an offline app
- [ ] Change the service and layers in `MauiProgram.cs` to yours
- [ ] Set the name and identifier of the app in the project file:

```xml
<ApplicationTitle>My Field App</ApplicationTitle>
<ApplicationId>com.mycompany.fieldapp</ApplicationId>
```

- [ ] Set your colors in `App.xaml`:

```xaml wrapper=resources
<Color x:Key="Primary">#1976D2</Color>
<Color x:Key="Secondary">#FFC107</Color>
```

- [ ] Replace the icon in `Resources/AppIcon`

## Before you give the app to others

- [ ] Users [sign in](../guides/security.md). No API key is in the code.
- [ ] The app uses HTTPS and does not allow plain HTTP
- [ ] Location and camera have a usage text on each platform, and the app works when the
      user refuses them
- [ ] Data survives a restart in airplane mode and [syncs](../guides/offline-sync.md) later
- [ ] The app shows changes that the server refused, and conflicts
- [ ] You have a way to receive [error reports](../guides/mobile-exception-reporting.md)

## Help

- [Troubleshooting](../guides/troubleshooting.md)
- [Advanced features](../guides/advanced-features.md) and [performance](../guides/performance.md)
- [Issues](https://github.com/honua-io/honua-mobile/issues)
