// Copyright (c) Honua, Inc. and contributors.
// Licensed under the Apache License, Version 2.0. See the LICENSE file in the repository root.

#if WINDOWS
using System.Runtime.InteropServices;
using Honua.Mobile.Maui.Maps.Bridge;
using Honua.Mobile.Maui.Maps.VirtualBridge;
using Microsoft.Maui.Storage;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Web.WebView2.Core;
using Windows.Foundation;
using Grid = Microsoft.UI.Xaml.Controls.Grid;

namespace Honua.Mobile.Maui.Maps;

internal sealed class WindowsHonuaMapRenderer : HonuaWebMapRenderer
{
    private const string AppHost = "app.honua.local";
    private const string AppOrigin = "https://" + AppHost;
    private const string DocumentUri = AppOrigin + "/map-host.html";
    private const string ResourceOrigin = "https://honua-local.invalid";
    private const string ResourceFilter = ResourceOrigin + "/*";
    private readonly HashSet<Deferral> _deferrals = [];
    private Grid? _container;
    private WebView2? _webView;
    private CoreWebView2? _core;
    private DispatcherQueue? _dispatcher;
    private HonuaVirtualResourceRouter? _router;
    private HonuaBridgeInitMessage? _init;
    private bool _startedNavigation;
    private int _disposed;

    public override async Task InitializeAsync(HonuaMapRendererInitContext context, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed != 0, this);
        using var startup = CancellationTokenSource.CreateLinkedTokenSource(ct, Lifetime.Token);
        startup.Token.ThrowIfCancellationRequested();

        var container = context.PlatformContainer as Grid ?? throw new ArgumentException("Expected a WinUI Grid.", nameof(context));
        var assets = Path.Combine(AppContext.BaseDirectory, "HonuaMapAssets");
        if (!File.Exists(Path.Combine(assets, "map-host.html")))
        {
            // Windows App SDK places project-reference content under the library's resource name.
            assets = Path.Combine(AppContext.BaseDirectory, "Honua.Mobile.Maui.Maps", "HonuaMapAssets");
        }

        if (!File.Exists(Path.Combine(assets, "map-host.html")))
        {
            throw new FileNotFoundException("The packaged HonuaMapAssets/map-host.html is missing.");
        }

        _container = container;
        _dispatcher = container.DispatcherQueue;
        _router = context.ResourceRouter;
        _init = CreateInit(context, ResourceOrigin);
        var web = new WebView2();
        _webView = web;
        container.Children.Add(web);
        try
        {
            var profile = Path.Combine(FileSystem.CacheDirectory, "HonuaWebView2");
            var environment = await CoreWebView2Environment.CreateWithOptionsAsync(null, profile, null);
            startup.Token.ThrowIfCancellationRequested();
            await web.EnsureCoreWebView2Async(environment);
        }
        catch (Exception ex) when (ex.HResult == unchecked((int)0x80070002))
        {
            throw new HonuaMapInitializationException(HonuaMapErrorCode.RuntimeUnavailable, "The Microsoft Edge WebView2 Runtime is unavailable.", ex);
        }

        startup.Token.ThrowIfCancellationRequested();
        var core = web.CoreWebView2;
        _core = core;
        core.Settings.AreHostObjectsAllowed = false;
#if !DEBUG
        core.Settings.AreDevToolsEnabled = false;
        core.Settings.AreDefaultContextMenusEnabled = false;
#endif
        core.SetVirtualHostNameToFolderMapping(AppHost, assets, CoreWebView2HostResourceAccessKind.DenyCors);
        // Document includes MapLibre's dedicated workers and scopes requests to this map view.
        core.AddWebResourceRequestedFilter(ResourceFilter, CoreWebView2WebResourceContext.All, CoreWebView2WebResourceRequestSourceKinds.Document);
        core.NavigationStarting += OnNavigationStarting;
        core.NavigationCompleted += OnNavigationCompleted;
        core.NewWindowRequested += OnNewWindowRequested;
        core.WebMessageReceived += OnWebMessageReceived;
        core.WebResourceRequested += OnWebResourceRequested;
        core.ProcessFailed += OnProcessFailed;
        core.Navigate(DocumentUri);
        await HostInitialized.Task.WaitAsync(TimeSpan.FromSeconds(45), startup.Token);
    }

    private void OnNavigationStarting(CoreWebView2 sender, CoreWebView2NavigationStartingEventArgs args)
    {
        args.Cancel = _startedNavigation || !string.Equals(args.Uri, DocumentUri, StringComparison.Ordinal);
        if (!args.Cancel)
        {
            _startedNavigation = true;
        }
    }

    private static void OnNewWindowRequested(CoreWebView2 sender, CoreWebView2NewWindowRequestedEventArgs args)
        => args.Handled = true;

    private void OnNavigationCompleted(CoreWebView2 sender, CoreWebView2NavigationCompletedEventArgs args)
    {
        try
        {
            if (args.IsSuccess && _init is not null && sender.Source == DocumentUri)
            {
                sender.PostWebMessageAsJson(HonuaMapBridgeSerializer.SerializeHostMessage(_init));
            }
            else if (!args.IsSuccess)
            {
                HostInitialized.TrySetException(new InvalidOperationException($"Map host navigation failed ({args.WebErrorStatus})."));
            }
        }
        catch (Exception ex)
        {
            HostInitialized.TrySetException(ex);
        }
    }

    private void OnWebMessageReceived(CoreWebView2 sender, CoreWebView2WebMessageReceivedEventArgs args)
    {
        if (args.Source == DocumentUri)
        {
            Receive(args.WebMessageAsJson);
        }
    }

    private void OnProcessFailed(CoreWebView2 sender, CoreWebView2ProcessFailedEventArgs args)
    {
        if (args.ProcessFailedKind is CoreWebView2ProcessFailedKind.BrowserProcessExited or
            CoreWebView2ProcessFailedKind.RenderProcessExited or CoreWebView2ProcessFailedKind.RenderProcessUnresponsive)
        {
            ReportError(HonuaMapErrorCode.RendererLost, $"WebView2 reported {args.ProcessFailedKind}.");
        }
    }

    protected override Task PostAsync(HonuaBridgeHostMessage message, CancellationToken ct)
    {
        var json = HonuaMapBridgeSerializer.SerializeHostMessage(message);
        return OnUiThreadAsync(() =>
        {
            ct.ThrowIfCancellationRequested();
            ObjectDisposedException.ThrowIf(_disposed != 0, this);
            (_core ?? throw new InvalidOperationException("The map host is initializing.")).PostWebMessageAsJson(json);
        }, alwaysEnqueue: true);
    }

    private async void OnWebResourceRequested(CoreWebView2 sender, CoreWebView2WebResourceRequestedEventArgs args)
    {
        try
        {
            await RespondToResourceRequestAsync(sender, args).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is COMException or OperationCanceledException or ObjectDisposedException)
        {
            // The browser or window may exit while its resource request or deferral is in flight.
        }
        catch (Exception ex)
        {
            // WinRT can project a disconnected COM request as a managed exception. Event callbacks
            // must return to WebView2 even when both the request and its error response are lost.
            System.Diagnostics.Trace.TraceError("WebView2 resource request failed: {0}", ex);
        }
    }

    private async Task RespondToResourceRequestAsync(CoreWebView2 sender, CoreWebView2WebResourceRequestedEventArgs args)
    {
        var deferral = args.GetDeferral();
        _deferrals.Add(deferral);
        HonuaVirtualResponse? response = null;
        try
        {
            var nativeRequest = args.Request;
            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var name in new[] { "Origin", "Range", "If-None-Match" })
            {
                if (nativeRequest.Headers.Contains(name))
                {
                    headers.Add(name, nativeRequest.Headers.GetHeader(name));
                }
            }

            if (!headers.TryGetValue("Origin", out var origin) || origin != AppOrigin)
            {
                args.Response = sender.Environment.CreateWebResourceResponse(null, 403, "Forbidden", "Vary: Origin\r\nX-Content-Type-Options: nosniff");
                return;
            }

            if (_router is not { } router)
            {
                args.Response = sender.Environment.CreateWebResourceResponse(null, 503, "Service Unavailable", string.Empty);
                return;
            }

            var request = new HonuaVirtualRequest { Method = nativeRequest.Method, Uri = new Uri(nativeRequest.Uri), Headers = headers };
            var token = Lifetime.Token;
            try
            {
                response = await Task.Run(() => router.HandleAsync(request, token), token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                await OnUiThreadAsync(() =>
                {
                    if (_disposed == 0)
                    {
                        args.Response = sender.Environment.CreateWebResourceResponse(null, 500, "Internal Server Error", string.Empty);
                        ReportError(HonuaMapErrorCode.ResourceLoadFailed, ex.Message);
                    }
                }).ConfigureAwait(false);
                return;
            }

            await OnUiThreadAsync(() =>
            {
                if (_disposed == 0)
                {
                    // WebView2 may keep reading after deferral completion. The router returns seekable
                    // buffers or file slices whose lifetime follows the projected stream.
                    args.Response = sender.Environment.CreateWebResourceResponse(response.Content?.AsRandomAccessStream(),
                        response.StatusCode, response.ReasonPhrase, response.FormatHeadersForWebView2());
                    response = null;
                }
            }).ConfigureAwait(false);
        }
        finally
        {
            response?.Dispose();
            // Disconnect completes every pending deferral before closing the control.
            if (_disposed == 0)
            {
                await OnUiThreadAsync(() => CompleteDeferral(deferral)).ConfigureAwait(false);
            }
        }
    }

    private void CompleteDeferral(Deferral deferral)
    {
        if (_deferrals.Remove(deferral))
        {
            try
            {
                deferral.Complete();
            }
            catch (COMException)
            {
                // A failed WebView2 process no longer accepts completions.
            }
        }
    }

    private Task OnUiThreadAsync(Action action, bool alwaysEnqueue = false)
    {
        var dispatcher = _dispatcher ?? throw new InvalidOperationException("The map host has no dispatcher.");
        if (!alwaysEnqueue && dispatcher.HasThreadAccess)
        {
            action();
            return Task.CompletedTask;
        }

        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!dispatcher.TryEnqueue(() =>
        {
            try
            {
                action();
                completion.TrySetResult();
            }
            catch (Exception ex)
            {
                completion.TrySetException(ex);
            }
        }))
        {
            completion.TrySetCanceled();
        }
        return completion.Task;
    }

    public override async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        Lifetime.Cancel();
        try
        {
            if (_dispatcher is not null)
            {
                await OnUiThreadAsync(Close);
            }
        }
        finally
        {
            Lifetime.Dispose();
        }
    }

    private void Close()
    {
        try
        {
            if (_core is { } core)
            {
                foreach (var deferral in _deferrals.ToArray())
                {
                    CompleteDeferral(deferral);
                }

                core.NavigationStarting -= OnNavigationStarting;
                core.NavigationCompleted -= OnNavigationCompleted;
                core.NewWindowRequested -= OnNewWindowRequested;
                core.WebMessageReceived -= OnWebMessageReceived;
                core.WebResourceRequested -= OnWebResourceRequested;
                core.ProcessFailed -= OnProcessFailed;
                core.ClearVirtualHostNameToFolderMapping(AppHost);
            }
        }
        catch (COMException)
        {
            // A failed browser process may have already released its handlers and mappings.
        }
        finally
        {
            _core = null;
            if (_webView is { } web)
            {
                _webView = null;
                _container?.Children.Remove(web);
                web.Close();
            }
        }

        _container = null;
        _router = null;
    }
}
#endif
