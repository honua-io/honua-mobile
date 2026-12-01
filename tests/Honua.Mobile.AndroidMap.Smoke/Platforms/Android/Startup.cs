// Copyright (c) Honua, Inc. and contributors.
// Licensed under the Apache License, Version 2.0. See the LICENSE file in the repository root.

using Android.App;
using Android.Content.PM;
using Android.Runtime;
using Honua.Mobile.Maui.Maps;

namespace Honua.Mobile.AndroidMap.Smoke;

[Activity(Name = "io.honua.mobile.androidmapsmoke.MainActivity", Theme = "@style/Maui.MainTheme",
    MainLauncher = true, Exported = true, ConfigurationChanges = ConfigChanges.ScreenSize | ConfigChanges.Orientation |
    ConfigChanges.UiMode | ConfigChanges.ScreenLayout | ConfigChanges.SmallestScreenSize | ConfigChanges.Density)]
public sealed class MainActivity : MauiAppCompatActivity
{
}

[Application]
public sealed class MainApplication(IntPtr handle, JniHandleOwnership ownership) : MauiApplication(handle, ownership)
{
    protected override MauiApp CreateMauiApp() => MauiApp.CreateBuilder().UseMauiApp<SmokeApp>().UseHonuaMaps().Build();
}
