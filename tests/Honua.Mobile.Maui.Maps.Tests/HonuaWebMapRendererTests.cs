// Copyright (c) Honua, Inc. and contributors.
// Licensed under the Apache License, Version 2.0. See the LICENSE file in the repository root.

using Honua.Mobile.Maui.Annotations;
using Honua.Mobile.Maui.Maps.Bridge;

namespace Honua.Mobile.Maui.Maps.Tests;

public sealed class HonuaWebMapRendererTests
{
    [Fact]
    public async Task ProjectionReplies_MatchConcurrentRequestsOutOfOrder_AndCancellationIgnoresLateReply()
    {
        await using var renderer = new TestRenderer();
        var coordinate = new HonuaMapCoordinate(21.31, -157.85);
        var point = new HonuaScreenPoint(180.5, 94.25);
        var project = renderer.CoordinateToScreenAsync(coordinate);
        var unproject = renderer.ScreenToCoordinateAsync(point);
        var first = Assert.IsType<HonuaBridgeProjectMessage>(renderer.Commands[0]);
        var second = Assert.IsType<HonuaBridgeUnprojectMessage>(renderer.Commands[1]);

        renderer.ReceiveJson($$$"""{"v":1,"type":"rpcResponse","requestId":"{{{second.RequestId}}}","coordinate":{"latitude":21.31,"longitude":-157.85}}""");
        Assert.False(project.IsCompleted);
        Assert.Equal(coordinate, await unproject);
        renderer.ReceiveJson($$$"""{"v":1,"type":"rpcResponse","requestId":"{{{first.RequestId}}}","screenPoint":{"x":180.5,"y":94.25}}""");
        Assert.Equal(point, await project);

        using var cts = new CancellationTokenSource();
        var canceled = renderer.CoordinateToScreenAsync(coordinate, cts.Token);
        var last = Assert.IsType<HonuaBridgeProjectMessage>(renderer.Commands[^1]);
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => canceled);
        renderer.ReceiveJson($$$"""{"v":1,"type":"rpcResponse","requestId":"{{{last.RequestId}}}","screenPoint":{"x":42,"y":99}}""");
    }

    [Fact]
    public async Task TapUsesWgs84CoordinatesAndDips_AndReportsInvalidCoordinates()
    {
        await using var renderer = new TestRenderer();
        HonuaMapTappedEventArgs? tap = null;
        HonuaMapErrorEventArgs? error = null;
        renderer.MapTapped += (_, args) => tap = args;
        renderer.ErrorOccurred += (_, args) => error = args;
        renderer.ReceiveJson("""{"v":1,"type":"mapTapped","coordinate":{"latitude":21.31,"longitude":-157.85},"screenPoint":{"x":12,"y":34}}""");
        Assert.Equal(new HonuaMapCoordinate(21.31, -157.85), tap?.Coordinate);
        Assert.Equal(new HonuaScreenPoint(12, 34), tap?.ScreenPoint);
        renderer.ReceiveJson("""{"v":1,"type":"mapTapped","coordinate":{"latitude":99,"longitude":0},"screenPoint":{"x":0,"y":0}}""");
        Assert.Equal(HonuaMapErrorCode.BridgeProtocolError, error?.Code);
    }

    [Fact]
    public async Task InitialStyleFailure_AllowsSnapshotAndReplacement_BeforeReady()
    {
        await using var renderer = new TestRenderer();
        var style = HonuaMapStyleSource.FromUri(new Uri("https://honua-local.invalid/offline/styles/missing"));
        var initialized = renderer.InitializeAsync(new() { PlatformContainer = new object(), InitialStyle = style });
        var readyCount = 0;
        HonuaMapErrorEventArgs? error = null;
        renderer.Ready += (_, _) => readyCount++;
        renderer.ErrorOccurred += (_, args) => error = args;
        renderer.ReceiveJson("""{"v":1,"type":"error","code":"StyleLoadFailed","message":"404","isRecoverable":true}""");
        await initialized.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(HonuaMapErrorCode.StyleLoadFailed, error?.Code);
        Assert.Equal(0, readyCount);

        await renderer.SetStyleAsync(style);
        Assert.IsType<HonuaBridgeInitMessage>(Assert.Single(renderer.Commands));
        var replacement = HonuaMapStyleSource.FromJson("""{"version":8,"sources":{},"layers":[]}""");
        await renderer.SetStyleAsync(replacement);
        Assert.Equal(replacement.StyleJson, Assert.IsType<HonuaBridgeSetStyleMessage>(renderer.Commands[1]).StyleJson);
        renderer.ReceiveJson("""{"v":1,"type":"ready"}""");
        renderer.ReceiveJson("""{"v":1,"type":"ready"}""");
        Assert.Equal(1, readyCount);
    }

    [Fact]
    public async Task ControllerCanRetrySameStyleUriAfterInitialFailure()
    {
        await using var renderer = new TestRenderer();
        using var controller = new HonuaMapController();
        var uri = new Uri("https://honua-local.invalid/offline/styles/retry");
        var style = HonuaMapStyleSource.FromUri(uri);
        await controller.SetStyleAsync(style);
        var initialized = renderer.InitializeAsync(new() { PlatformContainer = new object(), InitialStyle = style });
        renderer.ReceiveJson("""{"v":1,"type":"error","code":"StyleLoadFailed","message":"503","isRecoverable":true}""");
        await initialized.WaitAsync(TimeSpan.FromSeconds(2));
        await controller.AttachRendererAsync(renderer);
        Assert.Empty(renderer.Commands.OfType<HonuaBridgeSetStyleMessage>());

        await controller.SetStyleAsync(HonuaMapStyleSource.FromUri(uri));

        var retry = Assert.Single(renderer.Commands.OfType<HonuaBridgeSetStyleMessage>());
        Assert.Equal(uri.AbsoluteUri, retry.StyleUri);
    }

    private sealed class TestRenderer : HonuaWebMapRenderer
    {
        public List<HonuaBridgeHostMessage> Commands { get; } = [];
        public void ReceiveJson(string json) => Receive(json);

        public override Task InitializeAsync(HonuaMapRendererInitContext context, CancellationToken ct = default)
        {
            Commands.Add(CreateInit(context, "https://honua-local.invalid"));
            return HostInitialized.Task.WaitAsync(ct);
        }

        protected override Task PostAsync(HonuaBridgeHostMessage message, CancellationToken ct)
        {
            Commands.Add(message);
            return Task.CompletedTask;
        }

        public override ValueTask DisposeAsync()
        {
            Lifetime.Cancel();
            Lifetime.Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
