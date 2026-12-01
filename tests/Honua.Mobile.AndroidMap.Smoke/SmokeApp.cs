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
                stage = "initial projection and rendered GeoJSON";
                await CheckSiteAsync(map, ct);
                stage = "WebView follows resized map bounds";
                var originalHeight = map.Height;
                page.Padding = new Thickness(0, 0, 0, 64);
                while (map.Height > originalHeight - 32)
                {
                    await Task.Delay(50, ct);
                }

                await CheckSiteAsync(map, ct);
                stage = "background and UI camera command order";
                // Keep the UI queue occupied until the older background send has been enqueued.
                var controller = ((HonuaMapViewHandler)map.Handler!).ActiveController!;
                var enqueued = Task.Factory.StartNew(() => controller.SetCameraAsync(new HonuaCameraUpdate
                {
                    Center = new HonuaMapCoordinate(0, 0),
                }, ct), ct, TaskCreationOptions.None, TaskScheduler.Default);
                var olderSend = enqueued.WaitAsync(ct).GetAwaiter().GetResult();
                var newerSend = controller.SetCameraAsync(new HonuaCameraUpdate { Center = Site }, ct);
                await Task.WhenAll(olderSend, newerSend);
                await CheckSiteAsync(map, ct);

                stage = "native PMTiles and proxy ranges";
                var fixture = Path.Combine(FileSystem.CacheDirectory, "world.pmtiles");
                using (var package = await FileSystem.OpenAppPackageFileAsync("world.pmtiles"))
                await using (var file = File.Create(fixture))
                {
                    await package.CopyToAsync(file, ct);
                }

                resources.Archives.RegisterArchive("world", fixture, HonuaOfflineArchiveKind.PmTiles);
                resources.RegisterSceneAssetProxy("range-smoke", new RangeProxy());
                await EvaluateAsync(web, """
                    (async () => {
                        const path = '/offline/pmtiles/world';
                        const r = await fetch(path, {headers: {Range: 'bytes=1-6'}});
                        const head = await fetch(path, {method:'HEAD'});
                        const size = Number(head.headers.get('Content-Length'));
                        if (head.clone().headers.get('Content-Length') !== String(size) || r.headers.get('Content-Length') !== '6')
                            throw Error('Invalid intercepted Content-Length: ' + head.headers.get('Content-Length'));
                        if (!(size > 6) || r.status !== 206 || r.headers.get('Accept-Ranges') !== 'bytes' ||
                            r.headers.get('Content-Range') !== 'bytes 1-6/' + size || await r.text() !== 'MTiles')
                            throw Error('PMTiles range ' + r.status + ' ' + size);
                        const full = new Uint8Array(await (await fetch(path)).arrayBuffer());
                        const suffix = await fetch(path, {headers: {Range: 'bytes=-3'}});
                        const tail = new Uint8Array(await suffix.arrayBuffer());
                        if (suffix.status !== 206 || tail.length !== 3 ||
                            !tail.every((b, i) => b === full[size - 3 + i])) throw Error('PMTiles suffix');
                        const proxy = await fetch('/proxy/scene/range-smoke/scene.pmtiles', {headers: {Range: 'bytes=51-54'}});
                        if (proxy.status !== 206 || proxy.headers.get('Content-Range') !== 'bytes 51-54/100' ||
                            await proxy.text() !== 'tile') throw Error('Proxied range ' + proxy.status);
                        const large = await fetch('/proxy/scene/range-smoke/scene.pmtiles', {headers: {Range: 'bytes=2147483648-2147483648'}});
                        if (large.status !== 206 || large.headers.get('Content-Range') !== 'bytes 2147483648-2147483648/2147483649' ||
                            large.headers.get('Content-Length') !== '1' || await large.text() !== 'z') throw Error('Large archive offset ' + large.status);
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

    private sealed class RangeProxy : IHonuaSceneAssetProxy
    {
        public Task<HttpResponseMessage> SendAsync(string relativeAssetPath, HttpMethod method, string? rangeHeader = null,
            string? ifNoneMatchHeader = null, CancellationToken ct = default)
        {
            if (relativeAssetPath != "scene.pmtiles" || method != HttpMethod.Get)
            {
                throw new InvalidOperationException("Expected the original ranged scene request.");
            }

            var (body, start, end, size) = rangeHeader switch
            {
                "bytes=51-54" => ("tile"u8.ToArray(), 51L, 54L, 100L),
                "bytes=2147483648-2147483648" => ("z"u8.ToArray(), 2147483648L, 2147483648L, 2147483649L),
                _ => throw new InvalidOperationException("Expected the original range header."),
            };
            var response = new HttpResponseMessage(System.Net.HttpStatusCode.PartialContent)
            {
                Content = new ByteArrayContent(body),
            };
            response.Content.Headers.ContentRange = new(start, end, size);
            return Task.FromResult(response);
        }
    }

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static async Task CheckSiteAsync(HonuaMapView map, CancellationToken ct)
    {
        var nextDiagnostic = DateTime.UtcNow;
        while (true)
        {
            var point = await map.CoordinateToScreenAsync(Site, ct);
            if (point is { } p)
            {
                var coordinate = await map.ScreenToCoordinateAsync(p, ct);
                var hits = await map.QueryRenderedFeaturesAsync(p, layerIds: ["survey"], ct: ct);
                if (Math.Abs(p.X - map.Width / 2) < 2 && Math.Abs(p.Y - map.Height / 2) < 2 &&
                    coordinate is { } c && Math.Abs(c.Latitude - Site.Latitude) < 1e-5 && Math.Abs(c.Longitude - Site.Longitude) < 1e-5 &&
                    hits.Any(f => f.Properties.TryGetValue("name", out var name) && name.GetString() == "Survey site"))
                {
                    return;
                }

                if (DateTime.UtcNow >= nextDiagnostic)
                {
                    var web = (NativeWebView)((FrameLayout)map.Handler!.PlatformView!).GetChildAt(0)!;
                    var viewport = await EvaluateAsync(web, """
                        ({width: innerWidth, height: innerHeight, canvas: document.querySelector('canvas')?.getBoundingClientRect().toJSON(),
                          resources: performance.getEntriesByType('resource').map(e => new URL(e.name).pathname)})
                        """, ct);
                    Android.Util.Log.Info("HonuaMapSmoke",
                        $"Site projected to {p} in {map.Width}x{map.Height}, round trip {coordinate}, hits {hits.Count}, camera {map.GetCameraState()}, WebView {viewport}");
                    nextDiagnostic = DateTime.UtcNow.AddSeconds(20);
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
