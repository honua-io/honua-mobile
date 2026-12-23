// Copyright (c) Honua, Inc. and contributors.
// Licensed under the Apache License, Version 2.0. See the LICENSE file in the repository root.

using System.Buffers.Binary;
using System.Globalization;
using System.Net;
using System.Text.Json;
using Honua.Mobile.Maui.Annotations;
using Honua.Mobile.Maui.Controls;
using Honua.Mobile.Maui.Maps;
using Honua.Mobile.Maui.Maps.VirtualBridge;
using Honua.Mobile.Offline.Archives;
using Honua.Mobile.Offline.MapAreas;
using Honua.Mobile.Sdk;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Web.WebView2.Core;
using NativeGrid = Microsoft.UI.Xaml.Controls.Grid;
using NativeWebView = Microsoft.UI.Xaml.Controls.WebView2;

namespace Honua.Mobile.App;

internal static class WindowsMapSmoke
{
    private const string Credential = "windows-map-smoke";
    private static readonly Uri Upstream = new("https://smoke.example/");
    private static readonly HonuaMapCoordinate Site = new(21.312, -157.853);

    public static void ConfigureServices(IServiceCollection services)
    {
        services.AddKeyedSingleton<HttpMessageHandler>("smoke-upstream", (_, _) => new SmokeUpstream());
        services.AddSingleton(sp => new HonuaVirtualResourceRouter(
            sp.GetRequiredService<IHonuaLocalResourceRegistry>(),
            new HonuaVirtualResourceRouterOptions { ServerBaseUri = Upstream },
            new AuthTokenProviderMapProxyAuthorizer(clientOptions: new HonuaMobileClientOptions { BaseUri = Upstream, BearerToken = Credential }),
            sp.GetRequiredKeyedService<HttpMessageHandler>("smoke-upstream")));
    }

    public static void Observe(MapPage page, IServiceProvider services)
    {
        var resultFile = Environment.GetEnvironmentVariable("HONUA_MAP_SMOKE_RESULT")
            ?? throw new InvalidOperationException("HONUA_MAP_SMOKE_RESULT is required.");
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var initialStyleFailed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var surveyStyle = page.Map.StyleSource;
        page.Map.StyleSource = HonuaMapStyleSource.FromUri(new Uri("https://honua-local.invalid/offline/styles/missing-initial"));
        string? lastError = null;
        page.Map.MapReady += (_, _) => ready.TrySetResult();
        page.Map.MapError += (_, error) =>
        {
            lastError = error.Message;
            if (error.Code == HonuaMapErrorCode.StyleLoadFailed && error.IsRecoverable)
            {
                initialStyleFailed.TrySetResult();
            }
            else if (!error.IsRecoverable)
            {
                var failure = new InvalidOperationException($"{error.Code}: {error.Message}", error.Exception);
                initialStyleFailed.TrySetException(failure);
                ready.TrySetException(failure);
            }
        };
        page.Loaded += RunOnce;

        async void RunOnce(object? sender, EventArgs args)
        {
            page.Loaded -= RunOnce;
            string result;
            var stage = "missing initial style";
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(120));
            var ct = timeout.Token;
            try
            {
                await initialStyleFailed.Task.WaitAsync(ct);
                if (ready.Task.IsCompleted)
                {
                    throw new InvalidOperationException("MapReady fired before a style loaded.");
                }

                var grid = (NativeGrid)page.Map.Handler!.PlatformView!;
                var webView = grid.Children.OfType<NativeWebView>().Single();

                stage = "style replacement on the mounted WebView";
                page.Map.StyleSource = surveyStyle;
                await ready.Task.WaitAsync(ct);
                if (!ReferenceEquals(webView, grid.Children.OfType<NativeWebView>().Single()))
                {
                    throw new InvalidOperationException("Replacing the failed style recreated the WebView.");
                }

                stage = "offline tiles, ranges, and authenticated proxy";
                var fixture = Path.Combine(AppContext.BaseDirectory, "map-smoke-world.pmtiles");
                var bytes = await File.ReadAllBytesAsync(fixture, ct);
                var tileOffset = checked((int)BinaryPrimitives.ReadUInt64LittleEndian(bytes.AsSpan(56)));
                var store = await SqliteXyzTileStore.OpenUnencryptedAsync(Path.ChangeExtension(resultFile, ".sqlite"), ct);
                await store.WriteAsync("survey", 0, 0, 0, bytes[tileOffset..], ct);
                var registry = services.GetRequiredService<IHonuaLocalResourceRegistry>();
                registry.RegisterSqliteTileStore("survey", store);
                registry.Archives.RegisterArchive("world", fixture, HonuaOfflineArchiveKind.PmTiles);
                await CheckVirtualResourcesAsync(webView, bytes.Length, ct);

                stage = "sample style and camera";
                await page.Map.SetCameraAsync(new HonuaCameraUpdate { Center = Site, Zoom = 13 }, ct);
                await CheckSiteAsync(page.Map, ct);
                stage = "renderer process recovery";
                ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                _ = CrashRendererAsync(webView);
                await ready.Task.WaitAsync(ct);
                if (ReferenceEquals(webView, grid.Children.OfType<NativeWebView>().Single()))
                {
                    throw new InvalidOperationException("The failed WebView was reused.");
                }

                stage = "replayed style and camera";
                await CheckSiteAsync(page.Map, ct);
                stage = "controller replacement clears the previous map overlays";
                var previous = ((HonuaMapViewHandler)page.Map.Handler!).ActiveController!;
                previous.Annotations.DrawPoint(Site, id: "previous-controller-pin");
                await previous.SyncAnnotationsAsync(ct);
                while (!await HasAnnotationAsync(page.Map, ct))
                {
                    await Task.Delay(100, ct);
                }

                using var replacement = new HonuaMapController();
                await replacement.SetCameraAsync(new HonuaCameraUpdate { Center = Site, Zoom = 13 }, ct);
                ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                page.Map.Controller = replacement;
                await ready.Task.WaitAsync(ct);
                await CheckSiteAsync(page.Map, ct);
                if (await HasAnnotationAsync(page.Map, ct))
                {
                    throw new InvalidOperationException("The replaced controller's annotation remained on the map.");
                }

                stage = "handler disconnect";
                page.Map.Handler!.DisconnectHandler();
                while (grid.Children.Count > 0)
                {
                    await Task.Delay(100, ct);
                }

                result = "PASS";
            }
            catch (Exception error)
            {
                result = $"FAIL during {stage}. Last map error: {lastError}. {error}";
            }

            await File.WriteAllTextAsync(resultFile + ".tmp", result);
            File.Move(resultFile + ".tmp", resultFile, overwrite: true);
        }
    }

    private static async Task CheckSiteAsync(HonuaMapView map, CancellationToken ct)
    {
        // At zoom 13 a degree of longitude spans 512 * 2^13 / 360 CSS pixels.
        while (true)
        {
            var center = await map.CoordinateToScreenAsync(Site, ct);
            var east = await map.CoordinateToScreenAsync(new HonuaMapCoordinate(Site.Latitude, Site.Longitude + 0.001), ct);
            if (center is { } p && east is { } q && Math.Abs(q.X - p.X - 11.65) < 0.25
                && Math.Abs(p.X - map.Width / 2) < 2 && Math.Abs(p.Y - map.Height / 2) < 2)
            {
                var hits = await map.QueryRenderedFeaturesAsync(p, layerIds: new[] { "sites" }, ct: ct);
                if (hits.Any(f => f.Properties.TryGetValue("name", out var name) && name.GetString() == "Sample inspection site"))
                {
                    return;
                }
            }

            await Task.Delay(150, ct);
        }
    }

    private static async Task<bool> HasAnnotationAsync(HonuaMapView map, CancellationToken ct)
    {
        if (await map.CoordinateToScreenAsync(Site, ct) is not { } point)
        {
            return false;
        }

        var hits = await map.QueryRenderedFeaturesAsync(point, ct: ct);
        return hits.Any(feature => feature.LayerId == "honua:annotations:point");
    }

    private static async Task CrashRendererAsync(NativeWebView webView)
    {
        try
        {
            // The renderer may exit before DevTools acknowledges this test command.
            await webView.CoreWebView2.CallDevToolsProtocolMethodAsync("Page.crash", "{}");
        }
        catch (System.Runtime.InteropServices.COMException)
        {
        }
    }

    private static async Task CheckVirtualResourcesAsync(NativeWebView webView, int archiveLength, CancellationToken ct)
    {
        var core = webView.CoreWebView2;
        var received = new HashSet<(string Path, string Method, int Status)>();
        var checkedHeaders = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        string? archiveETag = null;
        core.WebResourceResponseReceived += CheckHeaders;
        try
        {
            await CheckResourceFetchAsync(core, ct);
            await checkedHeaders.Task.WaitAsync(ct);
        }
        finally
        {
            core.WebResourceResponseReceived -= CheckHeaders;
        }

        void CheckHeaders(CoreWebView2 sender, CoreWebView2WebResourceResponseReceivedEventArgs args)
        {
            try
            {
                var uri = new Uri(args.Request.Uri);
                if (uri.Host != "honua-local.invalid" || args.Request.Method == "OPTIONS"
                    || uri.AbsolutePath is not ("/offline/pmtiles/world" or "/proxy/server/tiles/test"))
                {
                    return;
                }

                var response = args.Response;
                var key = (uri.AbsolutePath, args.Request.Method, response.StatusCode);
                var headers = response.Headers;
                RequireHeader("Access-Control-Allow-Origin", "https://app.honua.local");
                RequireHeader("X-Content-Type-Options", "nosniff");
                if (uri.AbsolutePath == "/offline/pmtiles/world")
                {
                    RequireHeader("Accept-Ranges", "bytes");
                    archiveETag ??= headers.GetHeader("ETag");
                    if (string.IsNullOrEmpty(archiveETag))
                    {
                        throw new InvalidOperationException("Missing native archive ETag.");
                    }

                    RequireHeader("ETag", archiveETag);
                    switch (key)
                    {
                        case (_, "GET", 206):
                            RequireHeader("Content-Range", $"bytes 1-6/{archiveLength}");
                            RequireHeader("Content-Length", "6");
                            break;
                        case (_, "HEAD", 200):
                            RequireHeader("Content-Length", archiveLength.ToString(CultureInfo.InvariantCulture));
                            break;
                        case (_, "GET", 304):
                            break;
                        default:
                            throw new InvalidOperationException($"Unexpected native archive response {key}.");
                    }
                }
                else if (key is not (_, "GET", 200) || headers.Contains("Authorization")
                    || headers.Contains("Set-Cookie") || headers.Contains("X-API-Key"))
                {
                    throw new InvalidOperationException($"Invalid native proxy response {key}.");
                }

                received.Add(key);
                if (received.Count == 4)
                {
                    checkedHeaders.TrySetResult();
                }

                void RequireHeader(string name, string expected)
                {
                    if (!headers.Contains(name) || headers.GetHeader(name) != expected)
                    {
                        throw new InvalidOperationException($"Expected {name}={expected} for native response {key}.");
                    }
                }
            }
            catch (Exception error)
            {
                checkedHeaders.TrySetException(error);
            }
        }
    }

    private static async Task CheckResourceFetchAsync(CoreWebView2 core, CancellationToken ct)
    {
        await core.ExecuteScriptAsync("""
            (async () => {
                const base = 'https://honua-local.invalid';
                const get = (path, init) => fetch(base + path, init);
                const tile = await get('/offline/tiles/survey/0/0/0');
                const png = new Uint8Array(await tile.arrayBuffer());
                if (tile.status !== 200 || tile.headers.get('Content-Type') !== 'image/png' ||
                    png[0] !== 137 || png[1] !== 80) throw Error('SQLite PNG');
                const missing = await get('/offline/tiles/survey/1/1/1');
                if (missing.status !== 204 || (await missing.arrayBuffer()).byteLength !== 0) throw Error('tile miss');
                const range = await get('/offline/pmtiles/world', {headers: {Range: 'bytes=1-6'}});
                if (range.status !== 206 || await range.text() !== 'MTiles') throw Error('PMTiles range');
                const head = await get('/offline/pmtiles/world', {method: 'HEAD'});
                if (head.status !== 200 || (await head.arrayBuffer()).byteLength !== 0) throw Error('archive HEAD');
                const etag = head.headers.get('ETag');
                if (!etag) throw Error('missing archive ETag');
                const cached = await get('/offline/pmtiles/world', {cache: 'no-store', headers: {'If-None-Match': etag}});
                if (cached.status !== 304 || (await cached.arrayBuffer()).byteLength !== 0) throw Error('archive 304');
                const proxy = await get('/proxy/server/tiles/test');
                if (proxy.status !== 200 || await proxy.text() !== 'authenticated' ||
                    proxy.headers.has('Authorization')) throw Error('native authorization');
                return 'PASS';
            })().then(value => window.__honuaSmoke = value,
                      error => window.__honuaSmoke = String(error));
            """);
        while (true)
        {
            var json = await core.ExecuteScriptAsync("window.__honuaSmoke ?? null");
            using var value = JsonDocument.Parse(json);
            if (value.RootElement.GetString() is { } result)
            {
                if (result != "PASS")
                {
                    throw new InvalidOperationException(result);
                }

                return;
            }

            await Task.Delay(100, ct);
        }
    }

    private sealed class SmokeUpstream : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri != new Uri(Upstream, "tiles/test")
                || request.Headers.Authorization?.Scheme != "Bearer" || request.Headers.Authorization.Parameter != Credential)
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Forbidden));
            }

            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("authenticated") };
            response.Headers.TryAddWithoutValidation("Authorization", Credential);
            response.Headers.TryAddWithoutValidation("Set-Cookie", "smoke=native-only");
            response.Headers.TryAddWithoutValidation("X-API-Key", Credential);
            return Task.FromResult(response);
        }
    }
}
