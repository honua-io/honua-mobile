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
using PixelCopy = Android.Views.PixelCopy;

namespace Honua.Mobile.AndroidMap.Smoke;

public sealed class SmokeApp(IHonuaLocalResourceRegistry resources) : Application
{
    private static readonly HonuaMapCoordinate Site = new(21.31, -157.85);
    private static readonly Android.Graphics.Color BasemapColor = new(37, 102, 184);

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
                 "layers":[{"id":"basemap","type":"background","paint":{"background-color":"#2566b8"}},
                 {"id":"survey","type":"circle","source":"sites","paint":{"circle-radius":8}}]}
                """),
            Center = Site,
            Zoom = 12,
        };
        var ready = NewSignal();
        var runCancellation = new CancellationTokenSource();
        string? lastError = null;
        map.MapReady += (_, _) => ready.TrySetResult();
        map.MapError += OnMapError;

        void OnMapError(object? sender, HonuaMapErrorEventArgs error)
        {
            lastError = $"{error.Code}: {error.Message}";
            if (!error.IsRecoverable)
            {
                ready.TrySetException(new InvalidOperationException(lastError));
                runCancellation.Cancel();
            }
        }

        var grid = new Grid
        {
            BackgroundColor = Colors.White,
            RowDefinitions = { new RowDefinition(new GridLength(1)), new RowDefinition(GridLength.Star) },
        };
        grid.Add(map);
        var page = new ContentPage { Content = grid };
        page.Loaded += Run;
        return new Window(page);

        async void Run(object? sender, EventArgs args)
        {
            page.Loaded -= Run;
            var runId = Platform.CurrentActivity?.Intent?.GetStringExtra("honua-run-id") ?? "manual";
            var stage = "";
            void Enter(string next)
            {
                stage = next;
                Android.Util.Log.Info("HonuaMapSmoke", $"{runId} stage: {next}");
            }

            Enter("mount WebView at the initial one-DIP height");
            runCancellation.CancelAfter(TimeSpan.FromSeconds(120));
            var ct = runCancellation.Token;
            try
            {
                NativeWebView? web;
                while ((web = (map.Handler?.PlatformView as FrameLayout)?.GetChildAt(0) as NativeWebView) is null ||
                    web.Height <= 0 || map.Height <= 0 || grid.Height <= 2)
                {
                    await Task.Delay(50, ct);
                }

                var frame = (FrameLayout)map.Handler!.PlatformView!;
                Enter("construct the map canvas in the one-DIP row");
                while (await EvaluateAsync(web, "Boolean(document.querySelector('canvas.maplibregl-canvas'))", ct) != "true")
                {
                    await Task.Delay(50, ct);
                }

                var density = web.Resources!.DisplayMetrics!.Density;
                if (Math.Abs(map.Height - 1) > 0.5 || frame.Height != web.Height ||
                    frame.Height < Math.Floor(density) || frame.Height > Math.Ceiling(density))
                {
                    throw new InvalidOperationException(
                        $"Expected a one-DIP canvas at density {density}, got map {map.Height} DIP, frame {frame.Height}px, WebView {web.Height}px.");
                }

                // Navigation lays out Field's visible page independently of the first rendered frame.
                Enter("expand map to the initial visible viewport");
                var visibleHeight = Math.Floor(grid.Height / 2);
                grid.RowDefinitions[0].Height = new GridLength(visibleHeight);
                while (Math.Abs(map.Height - visibleHeight) > 2)
                {
                    await Task.Delay(50, ct);
                }

                Enter("wait for the packaged map to become ready");
                await ready.Task.WaitAsync(ct);
                Enter("initial projection and rendered GeoJSON");
                await CheckSiteAsync(map, ct);
                Enter("visible WebGL pixels after initial layout");
                var origin = new int[2];
                web.GetLocationInWindow(origin);
                // Probe away from the centered survey feature and map controls.
                var x = origin[0] + web.Width / 4;
                await CheckPixelAsync(x, origin[1] + web.Height / 4, BasemapColor, ct);
                await CaptureFrameAsync("initial-layout");
                Enter("WebView follows resized map bounds");
                // This point is halfway down the empty second row. A pre-resize frame is white here.
                var expandedY = origin[1] + web.Height + web.Height / 2;
                await CheckPixelAsync(x, expandedY, Android.Graphics.Color.White, ct);
                grid.RowDefinitions[0].Height = GridLength.Star;
                grid.RowDefinitions[1].Height = new GridLength(0);
                while (origin[1] + web.Height <= expandedY)
                {
                    await Task.Delay(50, ct);
                    web.GetLocationInWindow(origin);
                }

                await CheckSiteAsync(map, ct);
                await CheckPixelAsync(x, expandedY, BasemapColor, ct);
                await CaptureFrameAsync("resized");
                Enter("background and UI camera command order");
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

                Enter("native PMTiles and proxy ranges");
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

                Enter("renderer process recovery");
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
                Enter("handler disconnect");
                map.Handler!.DisconnectHandler();
                while (frame.ChildCount != 0)
                {
                    await Task.Delay(100, ct);
                }

                Android.Util.Log.Info("HonuaMapSmoke", $"{runId} PASS");
            }
            catch (Exception error)
            {
                var web = (map.Handler?.PlatformView as FrameLayout)?.GetChildAt(0) as NativeWebView;
                var document = "unavailable";
                if (web is not null)
                {
                    try
                    {
                        using var diagnostic = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                        document = await EvaluateAsync(web, """
                            ({url: location.href, document: document.readyState, viewport: [innerWidth, innerHeight],
                              canvas: document.querySelector('canvas')?.getBoundingClientRect(),
                              resources: performance.getEntriesByType('resource').map(e => new URL(e.name).pathname)})
                            """, diagnostic.Token);
                    }
                    catch (OperationCanceledException) { }
                }

                Android.Util.Log.Error("HonuaMapSmoke",
                    $"{runId} FAIL during {stage}. {lastError} Grid {grid.Width}x{grid.Height}, map {map.Width}x{map.Height}, " +
                    $"WebView {web?.Width}x{web?.Height}, document {document}. {error}");
            }
            finally
            {
                map.MapError -= OnMapError;
                runCancellation.Dispose();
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

    private static async Task CheckPixelAsync(int x, int y, Android.Graphics.Color expected, CancellationToken ct)
    {
        if (!OperatingSystem.IsAndroidVersionAtLeast(26))
        {
            throw new PlatformNotSupportedException("The visual smoke requires Android PixelCopy.");
        }

        using var bitmap = Android.Graphics.Bitmap.CreateBitmap(1, 1, Android.Graphics.Bitmap.Config.Argb8888!)!;
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            using var bounds = new Android.Graphics.Rect(x, y, x + 1, y + 1);
            var status = await CopyWindowAsync(bounds, bitmap).WaitAsync(ct);
            var pixel = new Android.Graphics.Color(bitmap.GetPixel(0, 0));
            if (status == 0 && Math.Abs(pixel.R - expected.R) <= 2 && Math.Abs(pixel.G - expected.G) <= 2 && Math.Abs(pixel.B - expected.B) <= 2)
            {
                return;
            }

            if (DateTime.UtcNow >= deadline)
            {
                throw new InvalidOperationException($"PixelCopy status {status}, expected {expected} at ({x},{y}), sampled {pixel}.");
            }

            await Task.Delay(100, ct);
        }
    }

    [System.Runtime.Versioning.SupportedOSPlatform("android26.0")]
    private static async Task<int> CopyWindowAsync(Android.Graphics.Rect? bounds, Android.Graphics.Bitmap destination)
    {
        using var queue = new Android.OS.Handler(Android.OS.Looper.MainLooper!);
        var copied = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var listener = new PixelResult(copied);
        PixelCopy.Request(Platform.CurrentActivity!.Window!, bounds, destination, listener, queue);
        return await copied.Task;
    }

    /// <summary>Keeps the frame that the user saw at this point. The smoke script collects the files.</summary>
    private static async Task CaptureFrameAsync(string name)
    {
        if (!OperatingSystem.IsAndroidVersionAtLeast(26) || Platform.CurrentActivity is not { Window.DecorView: { Width: > 0 } view } activity)
        {
            return;
        }

        using var bitmap = Android.Graphics.Bitmap.CreateBitmap(view.Width, view.Height, Android.Graphics.Bitmap.Config.Argb8888!)!;
        var status = await CopyWindowAsync(null, bitmap);
        using var frames = activity.GetExternalFilesDir("frames")!;
        await using var file = File.Create(Path.Combine(frames.AbsolutePath, $"{name}-{status}.png"));
        await bitmap.CompressAsync(Android.Graphics.Bitmap.CompressFormat.Png!, 100, file);
    }

    private sealed class PixelResult(TaskCompletionSource<int> result) : Java.Lang.Object, PixelCopy.IOnPixelCopyFinishedListener
    {
        public void OnPixelCopyFinished(int copyResult) => result.TrySetResult(copyResult);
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
