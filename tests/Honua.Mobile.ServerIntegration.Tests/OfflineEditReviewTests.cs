// Copyright (c) Honua, Inc. and contributors.
// Licensed under the Apache License, Version 2.0. See the LICENSE file in the repository root.

using System.Text.Json;
using Honua.Mobile.Offline.GeoPackage;
using Honua.Sdk.Abstractions.Features;
using Honua.Sdk.Offline;
using Honua.Sdk.Offline.Abstractions;
using Microsoft.AspNetCore.Http;

namespace Honua.Mobile.ServerIntegration.Tests;

/// <summary>Seeing, retrying and discarding the edits that stay in the queue.</summary>
public sealed class OfflineEditReviewTests
{
    [Theory]
    [InlineData(OfflineSetup.SdkOverGrpc, false)]
    [InlineData(OfflineSetup.SdkOverGrpc, true)]
    [InlineData(OfflineSetup.SdkOverRest, false)]
    [InlineData(OfflineSetup.SdkOverRest, true)]
    [InlineData(OfflineSetup.SdkOverOgc, false)]
    [InlineData(OfflineSetup.SdkOverOgc, true)]
    [InlineData(OfflineSetup.NativeReplica, false)]
    [InlineData(OfflineSetup.NativeReplica, true)]
    public async Task Conflict_IsListedAndResolvable(OfflineSetup setup, bool isDiscarded)
    {
        await using var server = CreateServerThatRefuses(1, EditReply.Conflict);
        await using var device = new OfflineEditDevice(server, setup);
        await server.StartAsync();
        await device.SyncAsync();
        await device.EditAsync("edit", 1, "mine");
        server.Seed(1, "theirs");
        server.Seed(2, "second");

        var result = await device.SyncAsync();

        Assert.Equal("edit", Assert.Single(result.Failures).OperationId);
        Assert.Equal("second", await device.ReadNoteAsync(2));
        var conflict = Assert.Single(await device.Store.ListEditsAsync(OfflineEditState.Conflicted));
        Assert.Equal("edit", conflict.OperationId);
        Assert.False(string.IsNullOrWhiteSpace(conflict.Reason));
        Assert.Equal("mine", ReadNote(conflict.LocalFeatureJson));
        Assert.Equal("theirs", ReadNote(conflict.ServerFeatureJson));

        await device.RestartAsync();

        Assert.Equal(conflict, Assert.Single(await device.Store.ListEditsAsync()));
        var envelope = Assert.Single(await device.ListSdkConflictsAsync());
        Assert.Equal("edit", envelope.OperationId);
        Assert.Equal(conflict.Reason, envelope.Reason);
        Assert.Equal("theirs", envelope.ServerFeature!.Attributes["note"].GetString());

        server.ReplyTo = _ => EditReply.Accept;
        server.Seed(2, "third");
        Assert.True(isDiscarded ? await device.Store.DiscardEditAsync("edit") : await device.Store.RetryEditAsync("edit"));
        Assert.Equal(isDiscarded ? "theirs" : "mine", await device.ReadNoteAsync(1));
        await device.SyncAsync();

        var expected = isDiscarded ? "theirs" : "mine";
        Assert.Equal(expected, server.Notes[1]);
        Assert.Equal(expected, await device.ReadNoteAsync(1));
        Assert.Equal("third", await device.ReadNoteAsync(2));
        Assert.Empty(await device.Store.ListEditsAsync());
        Assert.Empty(await device.ListSdkConflictsAsync());
    }

    [Theory]
    [InlineData(OfflineSetup.SdkOverGrpc)]
    [InlineData(OfflineSetup.SdkOverRest)]
    [InlineData(OfflineSetup.SdkOverOgc)]
    [InlineData(OfflineSetup.NativeReplica)]
    public async Task ServerWins_ShowsTheServerVersionAgain(OfflineSetup setup)
    {
        await using var server = CreateServerThatRefuses(1, EditReply.Conflict);
        await using var device = new OfflineEditDevice(server, setup, OfflineConflictStrategy.ServerWins);
        await server.StartAsync();
        await device.SyncAsync();
        await device.EditAsync("edit", 1, "mine");

        await device.SyncAsync();

        Assert.Equal("first", await device.ReadNoteAsync(1));
        Assert.Empty(await device.Store.ListEditsAsync());
    }

    [Theory]
    [InlineData(OfflineSetup.SdkOverRest)]
    [InlineData(OfflineSetup.NativeReplica)]
    public async Task ListingEdits_DoesNotDelayTheNextSync(OfflineSetup setup)
    {
        await using var server = new FeatureScenarioServer();
        await using var device = new OfflineEditDevice(server, setup);
        await server.StartAsync();
        await device.QueueUpdateAsync("first", 1, "one");
        await device.QueueUpdateAsync("second", 2, "two");

        var listed = await device.Store.ListEditsAsync();

        Assert.Equal(["first", "second"], listed.Select(edit => edit.OperationId));
        Assert.All(listed, edit => Assert.Equal(OfflineEditState.Pending, edit.State));
        Assert.Equal(listed, await device.Store.ListEditsAsync());
        Assert.Equal(2, (await device.SyncAsync()).Succeeded);
    }

    [Theory]
    [InlineData(OfflineSetup.SdkOverGrpc)]
    [InlineData(OfflineSetup.SdkOverRest)]
    [InlineData(OfflineSetup.SdkOverOgc)]
    [InlineData(OfflineSetup.NativeReplica)]
    public async Task FailedEdit_HoldsBackOnlyItsOwnFeature(OfflineSetup setup)
    {
        await using var server = CreateServerThatRefuses(1, EditReply.BadRequest);
        await using var device = new OfflineEditDevice(server, setup);
        await server.StartAsync();
        await device.QueueUpdateAsync("refused", 1, "one");
        await device.SyncAsync();
        server.ReplyTo = _ => EditReply.Accept;
        await device.QueueUpdateAsync("later", 1, "two");
        await device.QueueUpdateAsync("other", 2, "other");

        await device.SyncAsync();

        Assert.Equal("first", server.Notes[1]);
        Assert.Equal("other", server.Notes[2]);
        Assert.Equal(["refused", "later"], (await device.Store.ListEditsAsync()).Select(edit => edit.OperationId));

        await device.Store.RetryEditAsync("refused");
        await device.SyncAsync();
        await device.SyncAsync();

        Assert.Equal("two", server.Notes[1]);
        Assert.Empty(await device.Store.ListEditsAsync());
    }

    [Fact]
    public async Task RetryAndDiscard_EachChangeOneEdit()
    {
        await using var server = new FeatureScenarioServer { ReplyTo = _ => EditReply.BadRequest };
        await using var device = new OfflineEditDevice(server, OfflineSetup.SdkOverRest);
        await server.StartAsync();
        for (var objectId = 1; objectId <= 3; objectId++)
        {
            await device.QueueUpdateAsync($"edit-{objectId}", objectId, "note");
        }

        await device.SyncAsync();
        Assert.Equal(3, (await device.Store.ListEditsAsync(OfflineEditState.Failed)).Count);

        Assert.True(await device.Store.RetryEditAsync("edit-1"));
        Assert.True(await device.Store.DiscardEditAsync("edit-2"));
        Assert.False(await device.Store.RetryEditAsync("edit-2"));
        Assert.False(await device.Store.DiscardEditAsync("edit-2"));

        Assert.Equal(
            [("edit-1", OfflineEditState.Pending), ("edit-3", OfflineEditState.Failed)],
            (await device.Store.ListEditsAsync()).Select(edit => (edit.OperationId, edit.State)));
    }

    [Theory]
    [InlineData(OfflineSetup.SdkOverRest)]
    [InlineData(OfflineSetup.NativeReplica)]
    public async Task DiscardedAdd_LeavesTheMap_AfterItsLaterEdits(OfflineSetup setup)
    {
        await using var server = new FeatureScenarioServer();
        await using var device = new OfflineEditDevice(server, setup);
        await device.Store.InitializeAsync();
        await device.AddAsync("add", -1, "added");
        await device.EditAsync("later", -1, "changed");

        await Assert.ThrowsAsync<InvalidOperationException>(() => device.Store.DiscardEditAsync("add"));
        Assert.Equal("changed", await device.ReadNoteAsync(-1));

        await device.Store.DiscardEditAsync("later");
        await device.Store.DiscardEditAsync("add");

        Assert.Empty(await device.ReadCacheAsync());
        Assert.Empty(await device.Store.ListEditsAsync());
    }

    [Theory]
    [InlineData(OfflineSetup.SdkOverGrpc)]
    [InlineData(OfflineSetup.SdkOverRest)]
    [InlineData(OfflineSetup.SdkOverOgc)]
    [InlineData(OfflineSetup.NativeReplica)]
    public async Task DiscardedDelete_BringsTheFeatureBack(OfflineSetup setup)
    {
        await using var server = CreateServerThatRefuses(1, EditReply.BadRequest);
        await using var device = new OfflineEditDevice(server, setup);
        await server.StartAsync();
        await device.SyncAsync();
        await device.DeleteAsync("delete", 1);
        Assert.Equal([2L], (await device.ReadCacheAsync()).Select(row => row.ObjectId));

        await device.Store.DiscardEditAsync("delete");
        await device.SyncAsync();

        Assert.Equal("first", await device.ReadNoteAsync(1));
    }

    [Theory]
    [InlineData(OfflineSetup.SdkOverGrpc)]
    [InlineData(OfflineSetup.SdkOverRest)]
    [InlineData(OfflineSetup.SdkOverOgc)]
    public async Task ConflictOverAFeatureDeletedOnTheServer_SaysSo(OfflineSetup setup)
    {
        await using var server = CreateServerThatRefuses(1, EditReply.Conflict);
        await using var device = new OfflineEditDevice(server, setup);
        await server.StartAsync();
        await device.SyncAsync();
        await device.EditAsync("edit", 1, "mine");
        server.Remove(1);

        await device.SyncAsync();

        var conflict = Assert.Single(await device.Store.ListEditsAsync(OfflineEditState.Conflicted));
        Assert.True(conflict.IsDeletedOnServer);
        Assert.Null(conflict.ServerFeatureJson);
        await device.ConflictStore.ResolveConflictAsync("edit");
        Assert.Equal([2L], (await device.ReadCacheAsync()).Select(row => row.ObjectId));
    }

    [Theory]
    [InlineData("", OfflineEditOperationKind.Patch)]
    [InlineData("site-", OfflineEditOperationKind.Patch)]
    [InlineData("9000", OfflineEditOperationKind.Patch)]
    [InlineData("", OfflineEditOperationKind.Update)]
    [InlineData("site-", OfflineEditOperationKind.Update)]
    [InlineData("9000", OfflineEditOperationKind.Update)]
    [InlineData("", OfflineEditOperationKind.Delete)]
    [InlineData("site-", OfflineEditOperationKind.Delete)]
    [InlineData("9000", OfflineEditOperationKind.Delete)]
    public async Task RefusedEdit_ThatNamesItsFeatureByTheItemId_KeepsTheLocalVersion(string itemIdPrefix, OfflineEditOperationKind kind)
    {
        await using var server = new FeatureScenarioServer { ItemIdPrefix = itemIdPrefix, ReplyTo = _ => EditReply.Conflict };
        await using var device = new OfflineEditDevice(server, OfflineSetup.SdkOverOgc);
        server.Seed(1, "first");
        server.Seed(2, "first");
        await server.StartAsync();
        await device.SyncAsync();
        var itemId = $"{itemIdPrefix}1";
        var mine = OfflineEditDevice.CreateFeature(1, "mine");
        var entry = device.CreateEntry("edit", kind);
        if (kind == OfflineEditOperationKind.Delete)
        {
            await device.HideAsync(1);
            await device.QueueAsync(entry with { DeleteIds = [itemId] });
        }
        else
        {
            await device.ShowAsync(mine);
            await device.QueueAsync(kind == OfflineEditOperationKind.Patch
                ? entry with { Patch = new FeatureEditPatch { Id = itemId, Patch = JsonSerializer.SerializeToElement(new { properties = new { note = "mine" } }) } }
                : entry with { Feature = mine with { Id = itemId, ObjectId = null, Attributes = mine.Attributes.Where(value => value.Key == "note").ToDictionary() } });
        }

        server.Seed(1, "theirs");
        server.Seed(2, "theirs");

        await device.SyncAsync();
        await device.SyncAsync();

        ReceivedEdit[] expected = kind == OfflineEditOperationKind.Delete ? [new(2, "theirs")] : [new(1, "mine"), new(2, "theirs")];
        Assert.Equal(expected, await device.ReadCacheAsync());
        var edit = Assert.Single(await device.Store.ListEditsAsync());
        Assert.Equal(OfflineEditState.Conflicted, edit.State);
        Assert.Equal("theirs", ReadNote(edit.ServerFeatureJson));
        Assert.False(edit.IsDeletedOnServer);
        Assert.True(await device.Store.DiscardEditAsync("edit"));
        Assert.Equal([new(1, "theirs"), new(2, "theirs")], await device.ReadCacheAsync());
    }

    [Theory]
    [InlineData(OfflineSetup.SdkOverGrpc, "payload_json", "not json")]
    [InlineData(OfflineSetup.SdkOverRest, "payload_json", "not json")]
    [InlineData(OfflineSetup.SdkOverOgc, "payload_json", "not json")]
    [InlineData(OfflineSetup.NativeReplica, "payload_json", "not json")]
    [InlineData(OfflineSetup.NativeReplica, "payload_json", "{}")]
    [InlineData(OfflineSetup.SdkOverRest, "payload_json", "[]")]
    [InlineData(OfflineSetup.SdkOverRest, "payload_json", """{"edit":{"operationKind":"unknown"}}""")]
    [InlineData(OfflineSetup.SdkOverRest, "operation_type", "unknown")]
    [InlineData(OfflineSetup.SdkOverRest, "created_at_utc", "yesterday")]
    public async Task CorruptQueueRow_IsIsolated(OfflineSetup setup, string column, string value)
    {
        await using var server = new FeatureScenarioServer();
        await using var device = new OfflineEditDevice(server, setup);
        await server.StartAsync();
        for (var objectId = 1; objectId <= 5; objectId++)
        {
            await device.QueueUpdateAsync($"edit-{objectId}", objectId, "note");
        }

        await device.DamageQueueRowAsync("edit-3", column, value);

        var result = await device.SyncAsync();

        Assert.Equal(4, result.Succeeded);
        Assert.Equal([1, 2, 4, 5], server.Notes.Keys.Order());
        Assert.Equal("edit-3", Assert.Single(result.Failures).OperationId);
        var failed = Assert.Single(await device.Store.ListEditsAsync());
        Assert.Equal(("edit-3", OfflineEditState.Failed), (failed.OperationId, failed.State));
        Assert.Contains("damaged", failed.Reason, StringComparison.Ordinal);
        Assert.True(await device.Store.DiscardEditAsync("edit-3"));
        Assert.Empty(await device.Store.ListEditsAsync());
    }

    [Fact]
    public async Task DamagedFeatureKeys_DoNotStopTheQueue()
    {
        await using var server = new FeatureScenarioServer();
        await using var device = new OfflineEditDevice(server, OfflineSetup.SdkOverRest);
        await server.StartAsync();
        await device.QueueAddAsync("first", "one");
        await device.QueueUpdateAsync("second", 2, "two");
        await device.DamageQueueRowAsync("first", "feature_keys_json", "not json");
        await device.DamageQueueRowAsync("second", "feature_keys_json", "not json");

        Assert.Equal(2, (await device.SyncAsync()).Succeeded);
    }

    /// <summary>
    /// The pinned sync engine takes every rejection that mentions a conflict for a version conflict, so the client hides
    /// the server's reason from it. When this test fails, the engine keeps the reason: expect it here.
    /// </summary>
    [Fact]
    public async Task RejectionThatMentionsAConflict_IsListedWithoutTheReasonOfTheServer()
    {
        const string layerAndRejection = """
            {"objectIdField":"objectid","addResults":[],"updateResults":[{"objectId":1,"success":false,
            "error":{"code":400,"description":"The note is in conflict with the naming rule."}}],"deleteResults":[]}
            """;
        await using var server = new FeatureScenarioServer
        {
            AnswerInstead = context =>
            {
                context.Response.ContentType = "application/json";
                return context.Response.WriteAsync(layerAndRejection);
            },
        };
        await using var device = new OfflineEditDevice(server, OfflineSetup.SdkOverRest);
        await server.StartAsync();
        await device.QueueUpdateAsync("edit", 1, "mine");
        await device.SyncAsync();
        var edit = Assert.Single(await device.Store.ListEditsAsync());

        Assert.Equal(OfflineEditState.Failed, edit.State);
        Assert.NotNull(edit.Reason);
        Assert.DoesNotContain("naming rule", edit.Reason);
    }

    private static FeatureScenarioServer CreateServerThatRefuses(long objectId, EditReply reply)
    {
        var server = new FeatureScenarioServer
        {
            ReplyTo = edit => edit.ObjectId == objectId ? reply : EditReply.Accept,
        };
        server.Seed(1, "first");
        server.Seed(2, "first");
        return server;
    }

    private static string? ReadNote(string? featureJson)
    {
        using var feature = JsonDocument.Parse(featureJson!);
        return feature.RootElement.GetProperty("attributes").GetProperty("note").GetString();
    }
}
