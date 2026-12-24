using System.Reflection;
using System.Text.Json;
using Honua.Mobile.Sdk;
using Honua.Mobile.Sdk.Features;
using Honua.Sdk.Abstractions.Features;
using Honua.Sdk.OgcFeatures.Models;

namespace Honua.Mobile.ServerIntegration.Tests;

/// <summary>A write method sends the app's key on every transport or refuses the call; it never drops the key.</summary>
public sealed class IdempotencyKeyContractTests
{
    private const string Key = "field-edit-7";
    private static readonly string[] ReadMethods =
    [
        "QueryAsync", "QueryPagesAsync", "GetOgcCollectionsAsync", "GetOgcItemsAsync", "ListAttachmentsAsync",
        "DownloadAttachmentAsync", "DownloadReplicaPageAsync", "DisposeAsync",
    ];

    private static readonly OfflineSetup[] FeatureServerTransports = [OfflineSetup.SdkOverGrpc, OfflineSetup.SdkOverRest];
    private static readonly OfflineSetup[] AllTransports = [.. FeatureServerTransports, OfflineSetup.SdkOverOgc];
    private static readonly OfflineSetup[] OgcTransport = [OfflineSetup.SdkOverOgc];

    private static readonly WriteCase[] Writes =
    [
        new(typeof(HonuaMobileClient), "ApplyEditsAsync", "add", AllTransports,
            device => device.OnlineTransport.ApplyEditsAsync(Add(device), Key), RefusedOver: OfflineSetup.SdkOverOgc),
        new(typeof(HonuaMobileClient), "ApplyEditsAsync", "update", AllTransports,
            device => device.OnlineTransport.ApplyEditsAsync(Update(device), Key)),
        new(typeof(HonuaMobileClient), "ApplyEditsAsync", "delete", AllTransports,
            device => device.OnlineTransport.ApplyEditsAsync(Delete(device), Key)),
        new(typeof(HonuaMobileClient), "CreateOgcItemAsync", "add", OgcTransport,
            device => device.OnlineTransport.CreateOgcItemAsync(
                new OgcCreateItemRequest { CollectionId = "field", Feature = Item }, Key), RefusedOver: OfflineSetup.SdkOverOgc),
        new(typeof(HonuaMobileClient), "ReplaceOgcItemAsync", "replace", OgcTransport,
            device => device.OnlineTransport.ReplaceOgcItemAsync(
                new OgcReplaceItemRequest { CollectionId = "field", FeatureId = "7", Feature = Item }, Key)),
        new(typeof(HonuaMobileClient), "PatchOgcItemAsync", "patch", OgcTransport,
            device => device.OnlineTransport.PatchOgcItemAsync(
                new OgcPatchItemRequest { CollectionId = "field", FeatureId = "7", Patch = Item }, Key)),
        new(typeof(HonuaMobileClient), "DeleteOgcItemAsync", "delete", OgcTransport,
            device => device.OnlineTransport.DeleteOgcItemAsync(
                new OgcDeleteItemRequest { CollectionId = "field", FeatureId = "7" }, Key)),
        new(typeof(HonuaMobileClient), "AddAttachmentAsync", "add", FeatureServerTransports,
            device => device.OnlineTransport.AddAttachmentAsync(AddAttachment(device), Key), RefusedOver: OfflineSetup.SdkOverRest),
        new(typeof(HonuaMobileClient), "UpdateAttachmentAsync", "update", FeatureServerTransports,
            device => device.OnlineTransport.UpdateAttachmentAsync(UpdateAttachment(device), Key)),
        new(typeof(HonuaMobileClient), "DeleteAttachmentAsync", "delete", FeatureServerTransports,
            device => device.OnlineTransport.DeleteAttachmentAsync(DeleteAttachment(device), Key)),
        new(typeof(HonuaMobileSdkFeatureClient), "ApplyIdempotentEditsAsync", "add", AllTransports,
            device => device.OnlineClient.ApplyIdempotentEditsAsync(Add(device), Key), RefusedOver: OfflineSetup.SdkOverOgc),
        new(typeof(HonuaMobileSdkFeatureClient), "ApplyIdempotentEditsAsync", "update", AllTransports,
            device => device.OnlineClient.ApplyIdempotentEditsAsync(Update(device), Key)),
        new(typeof(HonuaMobileSdkFeatureClient), "AddAttachmentAsync", "add", FeatureServerTransports,
            device => device.OnlineClient.AddAttachmentAsync(AddAttachment(device), Key), RefusedOver: OfflineSetup.SdkOverRest),
        new(typeof(HonuaMobileSdkFeatureClient), "UpdateAttachmentAsync", "update", FeatureServerTransports,
            device => device.OnlineClient.UpdateAttachmentAsync(UpdateAttachment(device), Key)),
        new(typeof(HonuaMobileSdkFeatureClient), "DeleteAttachmentAsync", "delete", FeatureServerTransports,
            device => device.OnlineClient.DeleteAttachmentAsync(DeleteAttachment(device), Key)),
    ];

    private static JsonElement Item => JsonSerializer.SerializeToElement(new
    {
        type = "Feature",
        geometry = (object?)null,
        properties = new { note = "new" },
    });

    public static TheoryData<int, OfflineSetup, string> Calls
    {
        get
        {
            var calls = new TheoryData<int, OfflineSetup, string>();
            foreach (var (index, write) in Writes.Index())
            {
                foreach (var transport in write.Transports)
                {
                    calls.Add(index, transport, $"{write.Client.Name}.{write.Method} {write.Kind}");
                }
            }

            return calls;
        }
    }

    [Theory]
    [MemberData(nameof(Calls))]
    public async Task Write_SendsTheKeyOrRefuses(int index, OfflineSetup transport, string name)
    {
        var write = Writes[index];
        await using var server = new FeatureScenarioServer();
        await using var device = new OfflineEditDevice(server, transport);
        await server.StartAsync();

        if (write.RefusedOver == transport)
        {
            await Assert.ThrowsAsync<HonuaIdempotencyNotSupportedException>(() => write.SendAsync(device));
            Assert.Empty(server.ReceivedWrites);
            return;
        }

        await write.SendAsync(device);

        Assert.True(Key == Assert.Single(server.ReceivedWrites).IdempotencyKey, $"{name} dropped the key over {transport}.");
    }

    [Theory]
    [InlineData(typeof(HonuaMobileClient))]
    [InlineData(typeof(HonuaMobileSdkFeatureClient))]
    public void EveryWriteMethod_AcceptsAKeyAndIsCoveredHere(Type client)
    {
        var writeMethods = client.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
            .Where(method => method.Name.EndsWith("Async", StringComparison.Ordinal) && !ReadMethods.Contains(method.Name))
            .ToArray();
        var keyedMethods = writeMethods
            .Where(method => method.GetParameters().Any(parameter => parameter.Name == "idempotencyKey"))
            .Select(method => method.Name)
            .ToHashSet();

        Assert.Equal(Writes.Where(write => write.Client == client).Select(write => write.Method).Distinct().Order(), keyedMethods.Order());
        Assert.DoesNotContain(writeMethods, method =>
            !keyedMethods.Contains(method.Name) && !keyedMethods.Contains(method.Name.Replace("Apply", "ApplyIdempotent", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task OgcEditWithSeveralRequests_GivesEachItsOwnKey()
    {
        await using var server = new FeatureScenarioServer();
        await using var device = new OfflineEditDevice(server, OfflineSetup.SdkOverOgc);
        await server.StartAsync();

        await device.OnlineTransport.ApplyEditsAsync(
            new FeatureEditRequest { Source = device.Source, DeleteObjectIds = [7, 8, 9], RollbackOnFailure = false }, Key);

        Assert.Equal([Key, $"{Key}:2", $"{Key}:3"], server.ReceivedWrites.Select(write => write.IdempotencyKey));
    }

    [Theory]
    [InlineData("")]
    [InlineData("two words")]
    [InlineData("line\nbreak")]
    [InlineData("é")]
    public async Task UnusableKey_IsRefusedBeforeSending(string key)
    {
        await using var server = new FeatureScenarioServer();
        await server.StartAsync();
        foreach (var transport in AllTransports)
        {
            await using var device = new OfflineEditDevice(server, transport);

            await Assert.ThrowsAsync<ArgumentException>(() => device.OnlineTransport.ApplyEditsAsync(Update(device), key));
            await Assert.ThrowsAsync<ArgumentException>(
                () => device.OnlineTransport.ApplyEditsAsync(Update(device), new string('k', 201)));
        }

        Assert.Empty(server.ReceivedWrites);
    }

    private static FeatureEditRequest Add(OfflineEditDevice device)
        => new() { Source = device.Source, Adds = [OfflineEditDevice.CreateFeature(0, "new")], RollbackOnFailure = false };

    private static FeatureEditRequest Update(OfflineEditDevice device)
        => new() { Source = device.Source, Updates = [OfflineEditDevice.CreateFeature(7, "new")], RollbackOnFailure = false };

    private static FeatureEditRequest Delete(OfflineEditDevice device)
        => new() { Source = device.Source, DeleteObjectIds = [7], RollbackOnFailure = false };

    private static FeatureAttachmentAddRequest AddAttachment(OfflineEditDevice device)
        => new() { Source = device.Source, ObjectId = 7, Name = "photo.txt", ContentType = "text/plain", Content = new MemoryStream([1]) };

    private static FeatureAttachmentUpdateRequest UpdateAttachment(OfflineEditDevice device)
        => new()
        {
            Source = device.Source,
            ObjectId = 7,
            AttachmentId = 5,
            Name = "photo.txt",
            ContentType = "text/plain",
            Content = new MemoryStream([1]),
        };

    private static FeatureAttachmentDeleteRequest DeleteAttachment(OfflineEditDevice device)
        => new() { Source = device.Source, ObjectId = 7, AttachmentId = 5 };

    private sealed record WriteCase(
        Type Client,
        string Method,
        string Kind,
        OfflineSetup[] Transports,
        Func<OfflineEditDevice, Task> SendAsync,
        OfflineSetup? RefusedOver = null);
}
