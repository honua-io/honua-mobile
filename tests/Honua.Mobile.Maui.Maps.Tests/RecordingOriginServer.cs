// Copyright (c) Honua, Inc. and contributors.
// Licensed under the Apache License, Version 2.0. See the LICENSE file in the repository root.

using System.Collections.Concurrent;
using System.Net;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.Logging;

namespace Honua.Mobile.Maui.Maps.Tests;

/// <summary>A loopback HTTP server on its own port, and therefore its own origin, that records what it receives.</summary>
internal sealed class RecordingOriginServer : IAsyncDisposable
{
    private readonly WebApplication _app;
    private readonly ConcurrentQueue<string> _receivedRequests;

    private RecordingOriginServer(WebApplication app, ConcurrentQueue<string> receivedRequests)
    {
        _app = app;
        _receivedRequests = receivedRequests;
        BaseUri = new Uri(app.Urls.Single());
    }

    public Uri BaseUri { get; }

    /// <summary>Request line, headers and body of every request, in arrival order.</summary>
    public IReadOnlyList<string> ReceivedRequests => [.. _receivedRequests];

    public static async Task<RecordingOriginServer> StartAsync(HttpProtocols protocols, RequestDelegate respond)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(options =>
            options.Listen(IPAddress.Loopback, 0, listen => listen.Protocols = protocols));

        var receivedRequests = new ConcurrentQueue<string>();
        var app = builder.Build();
        app.Run(async context =>
        {
            context.Request.EnableBuffering();
            receivedRequests.Enqueue(await DescribeAsync(context.Request));
            context.Request.Body.Position = 0;
            await respond(context);
        });

        await app.StartAsync();
        return new RecordingOriginServer(app, receivedRequests);
    }

    public ValueTask DisposeAsync() => _app.DisposeAsync();

    private static async Task<string> DescribeAsync(HttpRequest request)
    {
        var description = new StringBuilder().AppendLine($"{request.Method} {request.Path}{request.QueryString}");
        foreach (var header in request.Headers)
        {
            description.AppendLine($"{header.Key}: {header.Value}");
        }

        using var body = new StreamReader(request.Body, leaveOpen: true);
        return description.Append(await body.ReadToEndAsync()).ToString();
    }
}
