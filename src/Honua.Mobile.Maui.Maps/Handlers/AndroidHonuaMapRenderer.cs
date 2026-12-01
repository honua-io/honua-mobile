// Copyright (c) Honua, Inc. and contributors.
// Licensed under the Apache License, Version 2.0. See the LICENSE file in the repository root.

#if ANDROID
using Android.Webkit;
using Android.Widget;
using AndroidX.WebKit;
using Honua.Mobile.Maui.Maps.Bridge;
using Honua.Mobile.Maui.Maps.VirtualBridge;
using Microsoft.Maui.ApplicationModel;
using NativeWebView = Android.Webkit.WebView;

namespace Honua.Mobile.Maui.Maps;

internal sealed class AndroidHonuaMapRenderer : HonuaWebMapRenderer
{
    private const string Host = "app.honua.local";
    private const string Origin = "https://" + Host;
    private const string AssetPath = "/assets/HonuaMapAssets/";
    private const string Document = Origin + AssetPath + "map-host.html";
    private const string BridgeName = "honuaAndroid";
    private static readonly Android.OS.Handler MainQueue = new(Android.OS.Looper.MainLooper!);
    private FrameLayout? _container;
    private NativeWebView? _webView;
    private bool _listening;
    private bool _processGone;
    private int _disposed;

    public override async Task InitializeAsync(HonuaMapRendererInitContext context, CancellationToken ct = default)
    {
        using var startup = CancellationTokenSource.CreateLinkedTokenSource(ct, Lifetime.Token);
        var container = context.PlatformContainer as FrameLayout ?? throw new ArgumentException("Expected an Android FrameLayout.", nameof(context));
        await MainThread.InvokeOnMainThreadAsync(() =>
        {
            startup.Token.ThrowIfCancellationRequested();
            if (!WebViewFeature.IsFeatureSupported(WebViewFeature.WebMessageListener) ||
                !WebViewFeature.IsFeatureSupported(WebViewFeature.PostWebMessage))
            {
                throw new HonuaMapInitializationException(HonuaMapErrorCode.RuntimeUnavailable,
                    "The installed Android System WebView does not support origin-scoped web messages.");
            }

            _container = container;
            var web = new NativeWebView(container.Context!);
            _webView = web;
            web.Settings.JavaScriptEnabled = true;
            web.Settings.AllowFileAccess = false;
            web.Settings.AllowContentAccess = false;
            web.Settings.MixedContentMode = MixedContentHandling.NeverAllow;
            // Do not let target=_blank replace the document. No chrome client creates popup windows.
            web.Settings.SetSupportMultipleWindows(true);
            using var builder = new WebViewAssetLoader.Builder();
            builder.SetDomain(Host);
            builder.AddPathHandler("/assets/", new WebViewAssetLoader.AssetsPathHandler(container.Context!));
            var loader = builder.Build() ?? throw new InvalidOperationException("The Android map asset loader could not be created.");
            web.SetWebViewClient(new MapClient(this, loader, context.ResourceRouter, CreateInit(context, Origin), Lifetime.Token));
            WebViewCompat.AddWebMessageListener(web, BridgeName, [Origin], new MessageListener(this));
            _listening = true;
            container.LayoutChange += ArrangeWebView;
            container.AddView(web, new FrameLayout.LayoutParams(-1, -1));
            web.LoadUrl(Document);
        }).ConfigureAwait(false);
        await HostInitialized.Task.WaitAsync(TimeSpan.FromSeconds(45), startup.Token).ConfigureAwait(false);
    }

    private void ArrangeWebView(object? sender, Android.Views.View.LayoutChangeEventArgs bounds)
    {
        // MAUI can measure with a loose height, then arrange the parent to the final page bounds.
        // Android's FrameLayout lays out a match-parent child using its earlier measured size.
        var width = bounds.Right - bounds.Left;
        var height = bounds.Bottom - bounds.Top;
        if (_webView is { } web && (web.Width != width || web.Height != height))
        {
            web.Measure(Android.Views.View.MeasureSpec.MakeMeasureSpec(width, Android.Views.MeasureSpecMode.Exactly),
                Android.Views.View.MeasureSpec.MakeMeasureSpec(height, Android.Views.MeasureSpecMode.Exactly));
            web.Layout(0, 0, width, height);
        }
    }

    private sealed class MessageListener(AndroidHonuaMapRenderer owner) : Java.Lang.Object, WebViewCompat.IWebMessageListener
    {
        public void OnPostMessage(NativeWebView? view, WebMessageCompat? message, Android.Net.Uri? sourceOrigin,
            bool isMainFrame, JavaScriptReplyProxy? replyProxy)
        {
            if (owner._disposed == 0 && !owner._processGone && view == owner._webView && isMainFrame &&
                view?.Url == Document && sourceOrigin?.ToString()?.TrimEnd('/') == Origin &&
                message?.Type == WebMessageCompat.TypeString &&
                message.Data is { } json)
            {
                owner.Receive(json);
            }
        }
    }

    private sealed class MapClient(AndroidHonuaMapRenderer owner, WebViewAssetLoader assets,
        HonuaVirtualResourceRouter? router, HonuaBridgeInitMessage init, CancellationToken lifetime) : WebViewClient
    {
        private int _documentRequested;
        private bool _initialized;

        // Programmatic LoadUrl does not call this callback. All page-initiated navigations are denied.
        public override bool ShouldOverrideUrlLoading(NativeWebView? view, IWebResourceRequest? request) => true;

        public override WebResourceResponse? ShouldInterceptRequest(NativeWebView? view, IWebResourceRequest? request)
        {
            if (request?.Url is not { } url || !Uri.TryCreate(url.ToString(), UriKind.Absolute, out var uri) ||
                uri.Scheme != Uri.UriSchemeHttps || uri.Host != Host || !uri.IsDefaultPort || uri.UserInfo.Length != 0 ||
                lifetime.IsCancellationRequested)
            {
                return ErrorResponse(403, "Forbidden");
            }

            if (request.IsForMainFrame && (url.ToString() != Document || request.Method != "GET" ||
                Interlocked.Exchange(ref _documentRequested, 1) != 0))
            {
                return ErrorResponse(403, "Forbidden");
            }

            try
            {
                var path = url.EncodedPath ?? "";
                if (path.StartsWith(AssetPath, StringComparison.Ordinal))
                {
                    var file = path[AssetPath.Length..];
                    if (request.Method != "GET" || file.Length == 0 || file[0] == '.' ||
                        !file.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_'))
                    {
                        return ErrorResponse(403, "Forbidden");
                    }

                    return assets.ShouldInterceptRequest(url) ?? ErrorResponse(404, "Not Found");
                }

                if (request.IsForMainFrame || !(path.StartsWith("/offline/", StringComparison.Ordinal) ||
                    path.StartsWith("/proxy/", StringComparison.Ordinal)))
                {
                    return ErrorResponse(403, "Forbidden");
                }

                if (router is null)
                {
                    return ErrorResponse(503, "Service Unavailable");
                }

                var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                if (request.RequestHeaders is { } incoming)
                {
                    foreach (var (name, value) in incoming)
                    {
                        // Android's WebResourceResponse cannot represent 3xx, including 304.
                        // Fetch a fresh representation for conditional requests.
                        if (name.Equals("Origin", StringComparison.OrdinalIgnoreCase) ||
                            name.Equals("Range", StringComparison.OrdinalIgnoreCase))
                        {
                            headers[name] = value;
                        }
                    }
                }

                if (headers.TryGetValue("Origin", out var origin) && origin != Origin)
                {
                    return ErrorResponse(403, "Forbidden");
                }

                // Android invokes interception on a WebView I/O thread. Its InputStream adapter
                // takes ownership of the managed body and closes it when Chromium finishes reading.
                var response = router.HandleAsync(new HonuaVirtualRequest
                {
                    Uri = uri,
                    Method = request.Method ?? "GET",
                    Headers = headers
                }, lifetime).GetAwaiter().GetResult();
                try
                {
                    if (response.StatusCode is >= 300 and < 400)
                    {
                        response.Dispose();
                        return ErrorResponse(502, "Bad Gateway");
                    }

                    var body = response.Content ?? Stream.Null;
                    if (headers.ContainsKey("Range"))
                    {
                        body = new Android.Runtime.InputStreamInvoker(new RoutedRangeStream(body));
                    }

                    return new WebResourceResponse(response.ContentType?.Split(';', 2)[0], null,
                        response.StatusCode, response.ReasonPhrase, new Dictionary<string, string>(response.Headers), body);
                }
                catch
                {
                    response.Dispose();
                    throw;
                }
            }
            catch (OperationCanceledException)
            {
                return ErrorResponse(503, "Service Unavailable");
            }
            catch (Exception error)
            {
                System.Diagnostics.Trace.TraceError("Android map resource request failed: {0}", error);
                return ErrorResponse(500, "Internal Server Error");
            }
        }

        // Chromium seeks the intercepted InputStream using the original HTTP Range before reading it.
        // The router (or upstream proxy) already positioned and bounded the response body.
        private sealed class RoutedRangeStream(Stream body) : Java.IO.FilterInputStream(body)
        {
            private long? _remainingOffset;

            // The length of the returned slice cannot be used to validate full-resource offsets.
            public override int Available() => 0;

            public override long Skip(long count)
            {
                if (count <= 0)
                {
                    return 0;
                }

                _remainingOffset ??= count;
                if (_remainingOffset == 0)
                {
                    return base.Skip(count);
                }

                // Chromium narrows each individual JNI result to a signed int and loops.
                var skipped = Math.Min(Math.Min(count, _remainingOffset.Value), int.MaxValue);
                _remainingOffset -= skipped;
                return skipped;
            }
        }

        private static WebResourceResponse ErrorResponse(int status, string reason) =>
            new("text/plain", "UTF-8", status, reason, new Dictionary<string, string> { ["Cache-Control"] = "no-store" }, null);

        public override void OnPageFinished(NativeWebView? view, string? url)
        {
            if (!_initialized && !lifetime.IsCancellationRequested && url == Document && view?.Url == Document)
            {
                _initialized = true;
                try
                {
                    Send(view, init);
                }
                catch (Exception error)
                {
                    owner.HostInitialized.TrySetException(error);
                }
            }
        }

        public override void OnReceivedError(NativeWebView? view, IWebResourceRequest? request, WebResourceError? error)
        {
            if (request?.IsForMainFrame == true)
            {
                owner.HostInitialized.TrySetException(new InvalidOperationException($"Android map host navigation failed ({error?.ErrorCode})."));
            }
        }

        public override bool OnRenderProcessGone(NativeWebView? view, RenderProcessGoneDetail? detail)
        {
            if (owner._disposed == 0 && owner._webView == view)
            {
                owner._processGone = true;
                owner.ReportError(HonuaMapErrorCode.RendererLost, "The Android WebView renderer process exited.");
            }

            return true;
        }
    }

    private static void Send(NativeWebView web, HonuaBridgeHostMessage message)
    {
        using var payload = new WebMessageCompat(HonuaMapBridgeSerializer.SerializeHostMessage(message));
        using var origin = Android.Net.Uri.Parse(Origin)!;
        WebViewCompat.PostWebMessage(web, payload, origin);
    }

    protected override Task PostAsync(HonuaBridgeHostMessage message, CancellationToken ct)
    {
        // An inline send from the UI thread could overtake a previously enqueued background send.
        var sent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!MainQueue.Post(() =>
        {
            if (ct.IsCancellationRequested)
            {
                sent.TrySetCanceled(ct);
                return;
            }

            try
            {
                ObjectDisposedException.ThrowIf(_disposed != 0 || _processGone, this);
                Send(_webView ?? throw new InvalidOperationException("The map host is initializing."), message);
                sent.TrySetResult();
            }
            catch (Exception error)
            {
                sent.TrySetException(error);
            }
        }))
        {
            sent.TrySetException(new InvalidOperationException("The Android UI thread could not enqueue the map message."));
        }

        return sent.Task;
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
            await MainThread.InvokeOnMainThreadAsync(() =>
            {
                if (_webView is not { } web)
                {
                    return;
                }

                if (!_processGone)
                {
                    if (_listening)
                    {
                        WebViewCompat.RemoveWebMessageListener(web, BridgeName);
                    }

                    web.StopLoading();
                }

                if (_container is { } container)
                {
                    container.LayoutChange -= ArrangeWebView;
                    container.RemoveView(web);
                }

                _container = null;
                _webView = null;
                web.Destroy();
                web.Dispose();
            }).ConfigureAwait(false);
        }
        finally
        {
            Lifetime.Dispose();
        }
    }
}
#endif
