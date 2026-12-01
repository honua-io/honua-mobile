// Copyright (c) Honua, Inc. and contributors.
// Licensed under the Apache License, Version 2.0. See the LICENSE file in the repository root.

using Foundation;
using Honua.Mobile.Maui.Annotations;
using Honua.Mobile.Maui.Controls;
using Honua.Mobile.Maui.Maps;
using Honua.Mobile.Maui.Maps.VirtualBridge;
using Honua.Mobile.Offline.Archives;
using Microsoft.Extensions.DependencyInjection;
using UIKit;
using WebKit;

namespace Honua.Mobile.App;

internal static class AppleMapSmoke
{
    public static void Observe(MapPage page, IServiceProvider services)
    {
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        string? lastError = null;
        page.Map.MapReady += (_, _) => ready.TrySetResult();
        page.Map.MapError += (_, error) =>
        {
            lastError = $"{error.Code}: {error.Message}";
            if (!error.IsRecoverable)
            {
                ready.TrySetException(new InvalidOperationException(lastError));
            }
        };
        page.Loaded += RunOnce;

        async void RunOnce(object? sender, EventArgs args)
        {
            page.Loaded -= RunOnce;
            var resultFile = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "honua-ios-map-smoke.txt");
            var stage = "map readiness";
            string result;
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(110));
            var ct = timeout.Token;
            try
            {
                await ready.Task.WaitAsync(ct);
                var container = (UIView)page.Map.Handler!.PlatformView!;
                var web = container.Subviews.OfType<WKWebView>().Single();

                stage = "worker-backed GeoJSON hit and projection";
                var site = new HonuaMapCoordinate(21.312, -157.853);
                await page.Map.SetCameraAsync(new HonuaCameraUpdate { Center = site, Zoom = 13 }, ct);
                while (true)
                {
                    ct.ThrowIfCancellationRequested();
                    if (await page.Map.CoordinateToScreenAsync(site, ct) is { } point
                        && Math.Abs(point.X - page.Map.Width / 2) < 2 && Math.Abs(point.Y - page.Map.Height / 2) < 2
                        && await page.Map.ScreenToCoordinateAsync(point, ct) is { } coordinate
                        && Math.Abs(site.Longitude - coordinate.Longitude) < 0.0001
                        && Math.Abs(site.Latitude - coordinate.Latitude) < 0.0001)
                    {
                        var hits = await page.Map.QueryRenderedFeaturesAsync(point, layerIds: new[] { "sites" }, ct: ct);
                        if (hits.Any(hit => hit.Properties.TryGetValue("name", out var name) && name.GetString() == "Sample inspection site"))
                        {
                            break;
                        }
                    }

                    await Task.Delay(150, ct);
                }

                stage = "PMTiles range, HEAD, ETag and unsatisfiable range";
                var registry = services.GetRequiredService<IHonuaLocalResourceRegistry>();
                var archive = Path.Combine(NSBundle.MainBundle.ResourcePath!, "map-smoke-world.pmtiles");
                registry.Archives.RegisterArchive("world", archive, HonuaOfflineArchiveKind.PmTiles);
                await RunScriptAsync(web, """
                    const path = '/offline/pmtiles/world';
                    const head = await fetch(path, {method: 'HEAD'});
                    const size = head.headers.get('Content-Length');
                    const etag = head.headers.get('ETag');
                    if (head.status !== 200 || !etag || !(Number(size) > 7) || (await head.arrayBuffer()).byteLength)
                      throw Error('archive HEAD: ' + head.status);
                    const range = await fetch(path, {headers: {Range: 'bytes=1-6'}});
                    if (range.status !== 206 || range.headers.get('Content-Range') !== 'bytes 1-6/' + size ||
                      range.headers.get('Content-Length') !== '6' || range.headers.get('Accept-Ranges') !== 'bytes' ||
                      await range.text() !== 'MTiles') throw Error('PMTiles range: ' + range.status);
                    const unchanged = await fetch(path, {headers: {'If-None-Match': etag}});
                    if (unchanged.status !== 304 || (await unchanged.arrayBuffer()).byteLength)
                      throw Error('ETag response: ' + unchanged.status);
                    const invalid = await fetch(path, {headers: {Range: 'bytes=' + size + '-'}});
                    if (invalid.status !== 416 || invalid.headers.get('Content-Range') !== 'bytes */' + size)
                      throw Error('unsatisfiable range: ' + invalid.status);
                    return true;
                    """, ct);

                stage = "fetch abort cancels the native tile provider";
                var blocked = new PendingTile();
                registry.RegisterTileSource("pending", blocked);
                await RunScriptAsync(web, """
                    window.smokeAbort = new AbortController();
                    void fetch('/offline/tiles/pending/0/0/0', {signal: window.smokeAbort.signal}).catch(() => {});
                    return true;
                    """, ct);
                await blocked.Started.Task.WaitAsync(ct);
                await RunScriptAsync(web, "window.smokeAbort.abort(); return true;", ct);
                await blocked.Stopped.Task.WaitAsync(ct);

                stage = "disconnect cancels an active request and removes the native web view";
                var mounted = new PendingTile();
                registry.RegisterTileSource("mounted", mounted);
                await RunScriptAsync(web, "void fetch('/offline/tiles/mounted/0/0/0').catch(() => {}); return true;", ct);
                await mounted.Started.Task.WaitAsync(ct);
                page.Map.Handler.DisconnectHandler();
                await mounted.Stopped.Task.WaitAsync(ct);
                while (container.Subviews.OfType<WKWebView>().Any())
                {
                    await Task.Delay(50, ct);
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

    private static async Task RunScriptAsync(WKWebView web, string script, CancellationToken ct)
    {
        var result = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        web.CallAsyncJavaScript(script, null, null, WKContentWorld.Page, (_, error) =>
        {
            if (error is null)
            {
                result.TrySetResult();
            }
            else
            {
                result.TrySetException(new InvalidOperationException($"{error.LocalizedDescription} {error.UserInfo}"));
            }
        });
        await result.Task.WaitAsync(ct);
    }

    private sealed class PendingTile : IHonuaOfflineTileSource
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Stopped { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async ValueTask<byte[]?> ReadTileAsync(string sourceId, int z, int x, int y, CancellationToken ct = default)
        {
            Started.TrySetResult();
            try
            {
                await Task.Delay(Timeout.Infinite, ct);
                return null;
            }
            finally
            {
                Stopped.TrySetResult();
            }
        }
    }
}
