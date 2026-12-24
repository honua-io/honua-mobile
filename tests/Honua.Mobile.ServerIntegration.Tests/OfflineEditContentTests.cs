using System.Text.Json;
using Honua.Sdk.Abstractions.Features;
using Honua.Sdk.Offline.Abstractions;

namespace Honua.Mobile.ServerIntegration.Tests;

public sealed class OfflineEditContentTests
{
    public static TheoryData<OfflineSetup, string> EditsOnEveryTransport
    {
        get
        {
            var cases = new TheoryData<OfflineSetup, string>();
            foreach (var setup in Enum.GetValues<OfflineSetup>())
            {
                foreach (var edit in CreateEdits(setup).Keys)
                {
                    cases.Add(setup, edit);
                }
            }

            return cases;
        }
    }

    [Theory]
    [MemberData(nameof(EditsOnEveryTransport))]
    public async Task QueuedEdit_SendsTheSameBytesAsTheOnlineEdit(OfflineSetup setup, string editName)
    {
        await using var server = new FeatureScenarioServer();
        await using var device = new OfflineEditDevice(server, setup);
        await server.StartAsync();
        var (kind, edit) = CreateEdits(setup)[editName];
        var entry = device.CreateEntry("edit", kind) with
        {
            Feature = edit.Adds.Concat(edit.Updates).SingleOrDefault(),
            Patch = edit.Patches.SingleOrDefault(),
            DeleteIds = edit.DeleteIds,
            DeleteObjectIds = edit.DeleteObjectIds,
        };
        await device.QueueAsync(entry);
        await device.SyncAsync();
        var queued = server.ReceivedWrites;

        var onlineRequest = edit with { Source = entry.Source, RollbackOnFailure = false };
        var key = queued[0].IdempotencyKey;
        await (key is not null && setup is OfflineSetup.SdkOverGrpc or OfflineSetup.NativeReplica
            ? device.OnlineClient.ApplyIdempotentEditsAsync(onlineRequest, key!)
            : device.OnlineClient.ApplyEditsAsync(onlineRequest));
        var online = server.ReceivedWrites.Skip(queued.Count);

        Assert.NotEmpty(queued);
        Assert.Equal(
            online.Select(write => (write.Method, write.Path, write.Body)),
            queued.Select(write => (write.Method, write.Path, write.Body)));
    }

    [Theory]
    [InlineData(OfflineSetup.SdkOverGrpc)]
    [InlineData(OfflineSetup.SdkOverRest)]
    [InlineData(OfflineSetup.SdkOverOgc)]
    [InlineData(OfflineSetup.NativeReplica)]
    public async Task DeletingThreeFeaturesOffline_DeletesAllThree(OfflineSetup setup)
    {
        await using var server = new FeatureScenarioServer();
        await using var device = new OfflineEditDevice(server, setup);
        await server.StartAsync();
        for (var objectId = 1; objectId <= 4; objectId++)
        {
            server.Seed(objectId, "note");
        }

        await device.QueueAsync(device.CreateEntry("delete", OfflineEditOperationKind.Delete) with { DeleteIds = ["1", "2", "3"] });
        await device.SyncAsync();

        Assert.Equal([4], server.Notes.Keys);
        Assert.Equal(0, await device.Store.CountPendingAsync());
    }

    [Theory]
    [InlineData(OfflineSetup.SdkOverGrpc)]
    [InlineData(OfflineSetup.SdkOverRest)]
    [InlineData(OfflineSetup.SdkOverOgc)]
    [InlineData(OfflineSetup.NativeReplica)]
    public async Task WaitingDelete_HoldsBackLaterEditsOfEveryFeatureItNames(OfflineSetup setup)
    {
        await using var server = new FeatureScenarioServer
        {
            ReplyTo = edit => edit.Note.Length == 0 ? EditReply.ServerError : EditReply.Accept,
        };
        await using var device = new OfflineEditDevice(server, setup);
        await server.StartAsync();
        await device.QueueAsync(device.CreateEntry("delete", OfflineEditOperationKind.Delete) with { DeleteIds = ["7", "8"] });
        await device.QueueUpdateAsync("second-feature", 8, "later");
        await device.QueueUpdateAsync("other-feature", 9, "other");

        await device.SyncAsync();

        Assert.Equal([9], server.Notes.Keys);
    }

    [Theory]
    [InlineData(OfflineSetup.SdkOverGrpc)]
    [InlineData(OfflineSetup.SdkOverRest)]
    [InlineData(OfflineSetup.SdkOverOgc)]
    [InlineData(OfflineSetup.NativeReplica)]
    public async Task UpdateNamedOnlyByObjectId_KeepsItsPlaceInTheOrder(OfflineSetup setup)
    {
        await using var server = new FeatureScenarioServer
        {
            ReplyTo = edit => edit.Note == "older" ? EditReply.ServerError : EditReply.Accept,
        };
        await using var device = new OfflineEditDevice(server, setup);
        await server.StartAsync();
        await device.QueueAsync(CreateUpdate("first", "older"));
        await device.QueueAsync(CreateUpdate("second", "newer"));

        await device.SyncAsync();

        Assert.Equal([new ReceivedEdit(7, "older")], server.ReceivedEdits);

        OfflineChangeJournalEntry CreateUpdate(string operationId, string note)
            => device.CreateEntry(operationId, OfflineEditOperationKind.Update) with
            {
                Feature = new FeatureEditFeature
                {
                    ObjectId = 7,
                    Attributes = new Dictionary<string, JsonElement> { ["note"] = JsonSerializer.SerializeToElement(note) },
                },
            };
    }

    private static Dictionary<string, (OfflineEditOperationKind Kind, FeatureEditRequest Edit)> CreateEdits(OfflineSetup setup)
    {
        var isOgc = setup == OfflineSetup.SdkOverOgc;
        var geometry = isOgc ? """{"type":"Point","coordinates":[-157.80,21.30]}""" : """{"x":-157.80,"y":21.30}""";
        var attributes = Parse("""{"note":"Ala Moana <&> \u00e9","flow":1.50,"open":null,"tags":["a",{"b":2}]}""")
            .EnumerateObject().ToDictionary(attribute => attribute.Name, attribute => attribute.Value);
        var withoutId = new FeatureEditFeature { Attributes = attributes, Geometry = Parse(geometry) };
        var edits = new Dictionary<string, (OfflineEditOperationKind, FeatureEditRequest)>
        {
            ["add"] = (OfflineEditOperationKind.Add, new() { Adds = [withoutId] }),
            ["add without geometry"] = (OfflineEditOperationKind.Add, new() { Adds = [withoutId with { Geometry = null }] }),
            ["update by id"] = (OfflineEditOperationKind.Update, new() { Updates = [withoutId with { Id = "7" }] }),
            ["update by object id"] = (OfflineEditOperationKind.Update, new() { Updates = [withoutId with { ObjectId = 7 }] }),
            ["update by both ids"] = (OfflineEditOperationKind.Update, new() { Updates = [withoutId with { Id = "7", ObjectId = 7 }] }),
            ["delete by id"] = (OfflineEditOperationKind.Delete, new() { DeleteIds = ["7", "8", "9"] }),
            ["delete by object id"] = (OfflineEditOperationKind.Delete, new() { DeleteObjectIds = [7, 8, 9] }),
            ["delete by both ids"] = (OfflineEditOperationKind.Delete, new() { DeleteIds = ["7"], DeleteObjectIds = [8, 9] }),
        };
        if (isOgc)
        {
            var patch = new FeatureEditPatch { Id = "7", Patch = Parse("""{"properties":{"note":"new","open":null}}""") };
            edits["patch"] = (OfflineEditOperationKind.Patch, new() { Patches = [patch] });
            edits["patch by object id"] = (OfflineEditOperationKind.Patch, new() { Patches = [patch with { Id = null, ObjectId = 7 }] });
        }

        return edits;
    }

    private static JsonElement Parse(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }
}
