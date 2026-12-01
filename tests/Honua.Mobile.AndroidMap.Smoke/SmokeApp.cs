// Copyright (c) Honua, Inc. and contributors.
// Licensed under the Apache License, Version 2.0. See the LICENSE file in the repository root.

using System.Text.Json;
using Android.Webkit;
using Android.Widget;
using AndroidX.WebKit;
using Honua.Mobile.Maui.Annotations;
using Honua.Mobile.Maui.Controls;
using Honua.Mobile.Maui.Maps;
using Honua.Mobile.Maui.Maps.VirtualBridge;
using Honua.Mobile.Offline.Archives;
using NativeWebView = Android.Webkit.WebView;

namespace Honua.Mobile.AndroidMap.Smoke;

public sealed class SmokeApp(IHonuaLocalResourceRegistry resources) : Application
{
    private static readonly HonuaMapCoordinate Site = new(21.31, -157.85);

    protected override Window CreateWindow(IActivationState? activationState)
    {
        resources.SetDynamicGeoJsonLayer("sites", """
            {"type":"FeatureCollection","features":[{"type":"Feature","properties":{"name":"Survey site"},
            "geometry":{"type":"Point","coordinates":[-157.85,21.31]}}]}
            """u8.ToArray());
        var map = new HonuaMapView
        {
            StyleSource = HonuaMapStyleSource.FromJson("""
                {"version":8,"sources":{"sites":{"type":"geojson","data":"https://honua-local.invalid/offline/features/dynamic/sites"}},
                 "layers":[{"id":"survey","type":"circle","source":"sites","paint":{"circle-radius":8}}]}
                """),
            Center = Site,
            Zoom = 12,
        };
        var ready = NewSignal();
        string? lastError = null;
        map.MapReady += (_, _) => ready.TrySetResult();
        map.MapError += (_, error) =>
        {
            lastError = $"{error.Code}: {error.Message}";
            if (!error.IsRecoverable)
            {
                ready.TrySetException(new InvalidOperationException(lastError));
            }
        };
        var page = new ContentPage { Content = map };
        page.Loaded += Run;
        return new Window(page);

        async void Run(object? sender, EventArgs args)
        {
            page.Loaded -= Run;
            var runId = Platform.CurrentActivity?.Intent?.GetStringExtra("honua-run-id") ?? "manual";
            var stage = "load packaged map and worker";
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(120));
            var ct = timeout.Token;
            try
            {
                await ready.Task.WaitAsync(ct);
                var frame = (FrameLayout)map.Handler!.PlatformView!;
                var web = (NativeWebView)frame.GetChildAt(0)!;
                await CheckSiteAsync(map, ct);
                stage = "native PMTiles ranges";
                var fixture = Path.Combine(FileSystem.CacheDirectory, "world.pmtiles");
                using (var package = await FileSystem.OpenAppPackageFileAsync("world.pmtiles"))
                await using (var file = File.Create(fixture))
                {
                    await package.CopyToAsync(file, ct);
                }

                resources.Archives.RegisterArchive("world", fixture, HonuaOfflineArchiveKind.PmTiles);
                await EvaluateAsync(web, """
                    (async () => {
                        const path = '/offline/pmtiles/world';
                        const r = await fetch(path, {headers: {Range: 'bytes=1-6'}});
                        const size = Number((await fetch(path, {method:'HEAD'})).headers.get('Content-Length'));
                        if (!(size > 6) || r.status !== 206 || r.headers.get('Accept-Ranges') !== 'bytes' ||
                            r.headers.get('Content-Range') !== 'bytes 1-6/' + size || await r.text() !== 'MTiles')
                            throw Error('PMTiles range ' + r.status + ' ' + size);
                        const invalid = await fetch(path, {headers: {Range: 'bytes=' + size + '-'}});
                        if (invalid.status !== 416) throw Error('Unsatisfiable range returned ' + invalid.status);
                        const anchor = document.createElement('a');
                        anchor.href = '/offline/pmtiles/world';
                        anchor.click();
                    })().then(() => window.__smoke = 'PASS', e => window.__smoke = String(e))
                    """, ct);
                while (true)
                {
                    await Task.Delay(100, ct);
                    using var json = JsonDocument.Parse(await EvaluateAsync(web, "window.__smoke ?? null", ct));
                    if (json.RootElement.GetString() is { } result)
                    {
                        if (result != "PASS" || web.Url != "https://app.honua.local/assets/HonuaMapAssets/map-host.html")
                        {
                            throw new InvalidOperationException($"{web.Url}: {result}");
                        }

                        break;
                    }
                }

                stage = "renderer process recovery";
                ready = NewSignal();
                if (!WebViewFeature.IsFeatureSupported(WebViewFeature.WebViewRendererTerminate) ||
                    WebViewCompat.GetWebViewRenderProcess(web)?.Terminate() != true)
                {
                    throw new InvalidOperationException("Expected a multiprocess WebView supporting renderer termination.");
                }

                await ready.Task.WaitAsync(ct);
                if (frame.ChildCount != 1 || ReferenceEquals(web, frame.GetChildAt(0)))
                {
                    throw new InvalidOperationException("The failed WebView was not replaced.");
                }

                await CheckSiteAsync(map, ct);
                stage = "handler disconnect";
                map.Handler!.DisconnectHandler();
                while (frame.ChildCount != 0)
                {
                    await Task.Delay(100, ct);
                }

                Android.Util.Log.Info("HonuaMapSmoke", $"{runId} PASS");
            }
            catch (Exception error)
            {
                Android.Util.Log.Error("HonuaMapSmoke", $"{runId} FAIL during {stage}. {lastError} {error}");
            }
        }
    }

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static async Task CheckSiteAsync(HonuaMapView map, CancellationToken ct)
    {
        while (true)
        {
            if (await map.CoordinateToScreenAsync(Site, ct) is { } p &&
                Math.Abs(p.X - map.Width / 2) < 2 && Math.Abs(p.Y - map.Height / 2) < 2 &&
                await map.ScreenToCoordinateAsync(p, ct) is { } coordinate &&
                Math.Abs(coordinate.Latitude - Site.Latitude) < 1e-5 && Math.Abs(coordinate.Longitude - Site.Longitude) < 1e-5)
            {
                var hits = await map.QueryRenderedFeaturesAsync(p, layerIds: ["survey"], ct: ct);
                if (hits.Any(f => f.Properties.TryGetValue("name", out var name) && name.GetString() == "Survey site"))
                {
                    return;
                }
            }

            await Task.Delay(100, ct);
        }
    }

    private static Task<string> EvaluateAsync(NativeWebView web, string script, CancellationToken ct)
    {
        var value = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        web.EvaluateJavascript(script, new ScriptResult(value));
        return value.Task.WaitAsync(ct);
    }

    private sealed class ScriptResult(TaskCompletionSource<string> value) : Java.Lang.Object, IValueCallback
    {
        public void OnReceiveValue(Java.Lang.Object? result) => value.TrySetResult(result?.ToString() ?? "null");
    }
}
