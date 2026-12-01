// Copyright (c) Honua, Inc. and contributors.
// Licensed under the Apache License, Version 2.0. See the LICENSE file in the repository root.

#if IOS || MACCATALYST
using CoreFoundation;
using Foundation;
using Honua.Mobile.Maui.Maps.Bridge;
using Microsoft.Maui.ApplicationModel;
using UIKit;
using WebKit;

namespace Honua.Mobile.Maui.Maps;

internal sealed class AppleHonuaMapRenderer : HonuaWebMapRenderer
{
    internal const string Scheme = "honua-local";
    internal const string Origin = Scheme + "://app";
    internal const string Document = Origin + "/map-host.html";
    private const string Channel = "honuaMap";
    private WKWebView? _web;
    private HostDelegate? _host;
    private AppleMapSchemeHandler? _scheme;
    private int _disposed;

    public override async Task InitializeAsync(HonuaMapRendererInitContext context, CancellationToken ct = default)
    {
        using var startup = CancellationTokenSource.CreateLinkedTokenSource(ct, Lifetime.Token);
        var token = startup.Token;
        await MainThread.InvokeOnMainThreadAsync(() =>
        {
            token.ThrowIfCancellationRequested();
            var container = context.PlatformContainer as UIView ?? throw new ArgumentException("Expected a UIKit view.", nameof(context));
            var assets = Path.Combine(NSBundle.MainBundle.ResourcePath!, "HonuaMapAssets");
            if (!File.Exists(Path.Combine(assets, "map-host.html")))
            {
                throw new FileNotFoundException("The packaged HonuaMapAssets/map-host.html is missing.");
            }

            _scheme = new AppleMapSchemeHandler(assets, context.ResourceRouter);
            _host = new HostDelegate(this, CreateInit(context, Origin));
            using var configuration = new WKWebViewConfiguration { WebsiteDataStore = WKWebsiteDataStore.NonPersistentDataStore };
            configuration.SetUrlSchemeHandler(_scheme, Scheme);
            configuration.UserContentController.AddScriptMessageHandler(_host, Channel);
            _web = new WKWebView(container.Bounds, configuration)
            {
                AutoresizingMask = UIViewAutoresizing.FlexibleWidth | UIViewAutoresizing.FlexibleHeight,
                NavigationDelegate = _host,
            };
            container.AddSubview(_web);
            using var url = new NSUrl(Document);
            using var request = new NSUrlRequest(url);
            _web.LoadRequest(request);
        });
        await HostInitialized.Task.WaitAsync(TimeSpan.FromSeconds(45), token).ConfigureAwait(false);
    }

    protected override async Task PostAsync(HonuaBridgeHostMessage message, CancellationToken ct)
    {
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(ct, Lifetime.Token);
        var token = cancellation.Token;
        var json = HonuaMapBridgeSerializer.SerializeHostMessage(message);
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        // Queue even on the main thread to preserve command order across UI and background callers.
        DispatchQueue.MainQueue.DispatchAsync(() =>
        {
            if (token.IsCancellationRequested)
            {
                completed.TrySetCanceled(token);
                return;
            }

            try
            {
                var web = _web ?? throw new ObjectDisposedException(nameof(AppleHonuaMapRenderer));
                using var name = new NSString("payload");
                using var payload = new NSString(json);
                using var arguments = new NSDictionary<NSString, NSObject>(name, payload);
                web.CallAsyncJavaScript("window.honuaMapReceive(JSON.parse(payload)); return true;", arguments,
                    null, WKContentWorld.Page, (_, error) =>
                    {
                        if (error is null)
                        {
                            completed.TrySetResult();
                        }
                        else
                        {
                            completed.TrySetException(new NSErrorException(error));
                        }
                    });
            }
            catch (Exception ex)
            {
                completed.TrySetException(ex);
            }
        });
        await completed.Task.WaitAsync(token).ConfigureAwait(false);
    }

    public override async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        Lifetime.Cancel();
        await MainThread.InvokeOnMainThreadAsync(() =>
        {
            _scheme?.CancelAll();
            if (_web is { } web)
            {
                web.Configuration.UserContentController.RemoveScriptMessageHandler(Channel);
                web.WeakNavigationDelegate = null;
                web.StopLoading();
                web.RemoveFromSuperview();
                _web = null;
                web.Dispose();
            }

            _host?.Dispose();
            _scheme?.Dispose();
            _host = null;
            _scheme = null;
        });
    }

    private sealed class HostDelegate(AppleHonuaMapRenderer owner, HonuaBridgeInitMessage init) : WKNavigationDelegate, IWKScriptMessageHandler
    {
        private bool _navigated;

        public override void DecidePolicy(WKWebView webView, WKNavigationAction navigationAction, Action<WKNavigationActionPolicy> decisionHandler)
        {
            var allow = !_navigated && navigationAction.TargetFrame?.MainFrame == true
                && navigationAction.Request.Url?.AbsoluteString == Document;
            _navigated |= allow;
            decisionHandler(allow ? WKNavigationActionPolicy.Allow : WKNavigationActionPolicy.Cancel);
        }

        public override async void DidFinishNavigation(WKWebView webView, WKNavigation navigation)
        {
            try
            {
                if (webView.Url?.AbsoluteString == Document)
                {
                    await owner.PostAsync(init, owner.Lifetime.Token);
                }
            }
            catch (Exception ex)
            {
                owner.HostInitialized.TrySetException(ex);
            }
        }

        public void DidReceiveScriptMessage(WKUserContentController userContentController, WKScriptMessage message)
        {
            if (owner._disposed == 0 && message.Name == Channel && message.FrameInfo.MainFrame
                && message.FrameInfo.Request.Url?.AbsoluteString == Document && owner._web?.Url?.AbsoluteString == Document
                && message.Body is NSString json)
            {
                owner.Receive(json.ToString());
            }
        }

        public override void DidFailNavigation(WKWebView webView, WKNavigation navigation, NSError error) =>
            owner.HostInitialized.TrySetException(new NSErrorException(error));

        public override void DidFailProvisionalNavigation(WKWebView webView, WKNavigation navigation, NSError error) =>
            owner.HostInitialized.TrySetException(new NSErrorException(error));

        public override void ContentProcessDidTerminate(WKWebView webView)
        {
            if (owner._disposed != 0)
            {
                return;
            }

            const string reason = "The WebKit map content process terminated.";
            if (!owner.HostInitialized.TrySetException(new HonuaMapInitializationException(HonuaMapErrorCode.RendererLost, reason)))
            {
                owner.ReportError(HonuaMapErrorCode.RendererLost, reason);
            }
        }
    }
}
#endif
