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
    // An HTML navigation can finish even if its ES module is still loading or failed to execute.
    // Install observers before parsing so a blocked import has a useful error by the time init runs.
    private const string ObserveBootstrap = """
        if (location.href === 'honua-local://app/map-host.html') {
            let complete;
            const result = new Promise(resolve => { complete = resolve; });
            const loaded = () => finish(null);
            const failed = event => {
                if (event.target instanceof HTMLScriptElement)
                    finish('Failed to load module ' + event.target.src);
                else if (event instanceof ErrorEvent)
                    finish(event.message + ' at ' + event.filename + ':' + event.lineno);
            };
            const blocked = event => {
                if (event.effectiveDirective.startsWith('script-src'))
                    finish('Content Security Policy ' + event.effectiveDirective + ' blocked ' + event.blockedURI);
            };
            const rejected = event => finish('Unhandled rejection: ' + String(event.reason));
            const finish = error => {
                removeEventListener('honua-map-receiver-ready', loaded);
                removeEventListener('error', failed, true);
                removeEventListener('securitypolicyviolation', blocked);
                removeEventListener('unhandledrejection', rejected);
                complete(error);
            };
            addEventListener('honua-map-receiver-ready', loaded, { once: true });
            addEventListener('error', failed, true);
            addEventListener('securitypolicyviolation', blocked);
            addEventListener('unhandledrejection', rejected);
            window.honuaMapWaitForReceiver = async () => {
                const timer = setTimeout(() => finish('Map module did not register its receiver at ' + location.href), 30000);
                try { return await result; } finally { clearTimeout(timer); }
            };
        }
        """;
    private const string DeliverMessage = "window.honuaMapReceive(JSON.parse(payload)); return true;";
    private const string DeliverInit = """
        if (typeof window.honuaMapReceive !== 'function') {
            const failure = await window.honuaMapWaitForReceiver();
            if (failure || typeof window.honuaMapReceive !== 'function')
                throw new Error(failure || 'Map module reported readiness without a receiver.');
        }
        delete window.honuaMapWaitForReceiver;
        """ + "\n" + DeliverMessage;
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
            using var script = new WKUserScript((NSString)ObserveBootstrap, WKUserScriptInjectionTime.AtDocumentStart, true);
            configuration.UserContentController.AddUserScript(script);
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
                web.CallAsyncJavaScript(message is HonuaBridgeInitMessage ? DeliverInit : DeliverMessage, arguments,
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
        try
        {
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
            }).ConfigureAwait(false);
        }
        finally
        {
            Lifetime.Dispose();
        }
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
                var assets = await MainThread.InvokeOnMainThreadAsync(() => owner._scheme?.DescribeBootstrapResponses());
                owner.HostInitialized.TrySetException(new InvalidOperationException($"WebKit map startup failed. Bundle responses: {assets}. {ex.Message}", ex));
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
