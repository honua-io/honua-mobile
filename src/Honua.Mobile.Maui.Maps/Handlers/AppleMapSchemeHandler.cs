// Copyright (c) Honua, Inc. and contributors.
// Licensed under the Apache License, Version 2.0. See the LICENSE file in the repository root.

#if IOS || MACCATALYST
using System.Buffers;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using Foundation;
using Honua.Mobile.Maui.Maps.VirtualBridge;
using Microsoft.Maui.ApplicationModel;
using WebKit;

namespace Honua.Mobile.Maui.Maps;

/// <summary>Serves a single packaged document, its worker and offline/proxy requests in the same WebKit origin.</summary>
internal sealed class AppleMapSchemeHandler(string assetDirectory, HonuaVirtualResourceRouter? router) : NSObject, IWKUrlSchemeHandler
{
    private const int StreamChunkSizeBytes = 256 * 1024;
    // WebKit delivers start and stop on the main thread. All task callbacks use the same queue:
    // calling even didFailWithError after WebKit has stopped a task raises an Objective-C exception.
    private readonly Dictionary<IntPtr, CancellationTokenSource> _active = [];
    private readonly Dictionary<string, string> _bootstrapResponses = new(StringComparer.Ordinal);
    private bool _closed;

    internal string DescribeBootstrapResponses() => _bootstrapResponses.Count == 0 ? "none" : string.Join(", ", _bootstrapResponses.Values);

    public void StartUrlSchemeTask(WKWebView webView, IWKUrlSchemeTask urlSchemeTask)
    {
        if (_closed)
        {
            return;
        }

        var taskId = (IntPtr)urlSchemeTask.Handle;
        var request = urlSchemeTask.Request;
        var cancellation = new CancellationTokenSource();
        _active.Add(taskId, cancellation);
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (request.Headers is { } fields)
        {
            foreach (var key in fields.Keys)
            {
                if (key.ToString() is { } name && fields[key]?.ToString() is { } value)
                {
                    headers[name] = value;
                }
            }
        }

        _ = ServeAsync(taskId, urlSchemeTask, request.Url, request.HttpMethod ?? "GET", headers, cancellation);
    }

    public void StopUrlSchemeTask(WKWebView webView, IWKUrlSchemeTask urlSchemeTask)
    {
        if (_active.Remove((IntPtr)urlSchemeTask.Handle, out var cancellation))
        {
            cancellation.Cancel();
        }
    }

    internal void CancelAll()
    {
        _closed = true;
        var running = _active.Values.ToArray();
        _active.Clear();
        foreach (var cancellation in running)
        {
            cancellation.Cancel();
        }
    }

    private async Task ServeAsync(IntPtr id, IWKUrlSchemeTask task, NSUrl? url, string method,
        Dictionary<string, string> headers, CancellationTokenSource cancellation)
    {
        var token = cancellation.Token;
        try
        {
            if (url?.AbsoluteString is not { } raw || !Uri.TryCreate(raw, UriKind.Absolute, out var uri))
            {
                throw new InvalidDataException("Invalid map resource URL.");
            }

            using var response = await Task.Run(() => OpenAsync(new HonuaVirtualRequest
            {
                Uri = uri,
                Method = method,
                Headers = headers,
            }, token), token).ConfigureAwait(false);
            await MainThread.InvokeOnMainThreadAsync(() =>
            {
                token.ThrowIfCancellationRequested();
                using var fields = new NSMutableDictionary();
                foreach (var (key, value) in response.Headers)
                {
                    fields[(NSString)key] = (NSString)value;
                }
                if (response.ContentType is { } type)
                {
                    fields[(NSString)"Content-Type"] = (NSString)type;
                }

                using var native = new NSHttpUrlResponse(url, response.StatusCode, "HTTP/1.1", fields);
                if (GetAssetContentType(uri.AbsolutePath) is not null)
                {
                    _bootstrapResponses[uri.AbsolutePath] = $"{uri.AbsolutePath} {native.StatusCode} {native.MimeType ?? "(no MIME)"}";
                }
                task.DidReceiveResponse(native);
            }).ConfigureAwait(false);

            if (response.Content is { } content)
            {
                var buffer = ArrayPool<byte>.Shared.Rent(StreamChunkSizeBytes);
                try
                {
                    int count;
                    while ((count = await content.ReadAsync(buffer.AsMemory(0, StreamChunkSizeBytes), token).ConfigureAwait(false)) > 0)
                    {
                        var bytesRead = count;
                        await MainThread.InvokeOnMainThreadAsync(() =>
                        {
                            token.ThrowIfCancellationRequested();
                            var pinned = GCHandle.Alloc(buffer, GCHandleType.Pinned);
                            try
                            {
                                using var data = NSData.FromBytes(pinned.AddrOfPinnedObject(), (nuint)bytesRead);
                                task.DidReceiveData(data);
                            }
                            finally
                            {
                                pinned.Free();
                            }
                        }).ConfigureAwait(false);
                    }
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(buffer);
                }
            }

            await MainThread.InvokeOnMainThreadAsync(() =>
            {
                token.ThrowIfCancellationRequested();
                task.DidFinish();
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            Trace.TraceError("Apple map resource request failed for {0}: {1}", url?.AbsoluteString ?? "<null>", ex);
            await MainThread.InvokeOnMainThreadAsync(() =>
            {
                if (!token.IsCancellationRequested)
                {
                    using var failure = new NSError((NSString)"HonuaMapResources", 1, null);
                    task.DidFailWithError(failure);
                }
            }).ConfigureAwait(false);
        }
        finally
        {
            await MainThread.InvokeOnMainThreadAsync(() =>
            {
                if (_active.TryGetValue(id, out var current) && ReferenceEquals(current, cancellation))
                {
                    _active.Remove(id);
                }
                cancellation.Dispose();
            }).ConfigureAwait(false);
        }
    }

    private Task<HonuaVirtualResponse> OpenAsync(HonuaVirtualRequest request, CancellationToken token)
    {
        var uri = request.Uri;
        if (uri.Scheme != AppleHonuaMapRenderer.Scheme || uri.Authority != "app"
            || uri.UserInfo.Length != 0 || (request.TryGetHeader("Origin", out var origin) && origin != AppleHonuaMapRenderer.Origin))
        {
            return Empty(403, "Forbidden");
        }

        if (uri.AbsolutePath.StartsWith("/offline/", StringComparison.Ordinal) || uri.AbsolutePath.StartsWith("/proxy/", StringComparison.Ordinal))
        {
            return router?.HandleAsync(request, token) ?? Empty(404, "Not Found");
        }

        var mime = GetAssetContentType(uri.AbsolutePath);
        if (mime is null)
        {
            return Empty(404, "Not Found");
        }
        if (request.Method is not ("GET" or "HEAD"))
        {
            return Empty(405, "Method Not Allowed");
        }

        var file = new FileInfo(Path.Combine(assetDirectory, uri.AbsolutePath[1..]));
        if (!file.Exists)
        {
            return Empty(404, "Not Found");
        }

        var headers = new Dictionary<string, string>
        {
            ["Content-Length"] = file.Length.ToString(CultureInfo.InvariantCulture),
            ["X-Content-Type-Options"] = "nosniff",
        };
        if (origin is not null)
        {
            headers["Access-Control-Allow-Origin"] = origin;
        }
        return Task.FromResult(new HonuaVirtualResponse(200, "OK", mime, headers, request.Method == "HEAD" ? null : file.OpenRead()));
    }

    private static string? GetAssetContentType(string path) => path switch
    {
        "/map-host.html" => "text/html; charset=utf-8",
        "/map-host.css" or "/maplibre-gl.css" => "text/css; charset=utf-8",
        "/engine.js" or "/map-host.js" or "/maplibre-gl-csp.js" or "/maplibre-gl-csp-worker.js" => "text/javascript; charset=utf-8",
        _ => null,
    };

    private static Task<HonuaVirtualResponse> Empty(int status, string reason) =>
        Task.FromResult(new HonuaVirtualResponse(status, reason, null, new Dictionary<string, string>()));
}
#endif
