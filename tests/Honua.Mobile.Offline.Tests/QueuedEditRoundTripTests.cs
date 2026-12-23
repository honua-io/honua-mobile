using System.Text;
using System.Text.Json;
using Honua.Mobile.Offline.GeoPackage;
using Honua.Sdk.Abstractions.Features;
using Honua.Sdk.Offline.Abstractions;

namespace Honua.Mobile.Offline.Tests;

public sealed class QueuedEditRoundTripTests
{
    private const string PackageId = "area";

    [Fact]
    public async Task Queue_RoundTrips_AnyEdit()
    {
        const int editCount = 10_000;
        var databasePath = Path.Combine(Path.GetTempPath(), $"honua-queued-edits-{Guid.NewGuid():N}.gpkg");
        try
        {
            await using var store = new GeoPackageSyncStore(new GeoPackageSyncStoreOptions { DatabasePath = databasePath, AllowUnencryptedStore = true });
            var journal = new GeoPackageSdkOfflineStoreAdapter(store);
            var edits = new EditGenerator(seed: 546);
            var queued = Enumerable.Range(0, editCount).Select(edits.Next).ToDictionary(edit => edit.OperationId);
            foreach (var edit in queued.Values)
            {
                await journal.EnqueueAsync(edit);
            }

            var restored = await journal.GetPendingAsync(PackageId, editCount);

            Assert.Equal(editCount, restored.Count);
            Assert.Equal(Enum.GetValues<OfflineEditOperationKind>().Order(), restored.Select(edit => edit.OperationKind).Distinct().Order());
            Assert.All(restored, edit => Assert.Equal(Describe(queued[edit.OperationId]), Describe(edit)));
        }
        finally
        {
            File.Delete(databasePath);
        }
    }

    /// <summary>Lists every value of an edit and keeps an absent JSON value distinct from a JSON null.</summary>
    private static string Describe(OfflineChangeJournalEntry edit)
    {
        var feature = edit.Feature;
        var description = new StringBuilder()
            .AppendLine($"{edit.OperationId} {edit.PackageId} {edit.SourceId} {edit.OperationKind} {edit.CreatedAtUtc:O} {edit.AttemptCount}")
            .AppendLine(JsonSerializer.Serialize(edit.Source))
            .AppendLine(JsonSerializer.Serialize(edit.BaseSyncToken))
            .AppendLine(JsonSerializer.Serialize(edit.Metadata))
            .AppendLine(JsonSerializer.Serialize(edit.DeleteIds))
            .AppendLine(JsonSerializer.Serialize(edit.DeleteObjectIds))
            .AppendLine(feature is null
                ? "no feature"
                : $"{JsonSerializer.Serialize(feature.Id)} {feature.ObjectId} {JsonSerializer.Serialize(feature.Attributes)} {Describe(feature.Geometry)}")
            .AppendLine(edit.Patch is null
                ? "no patch"
                : $"{JsonSerializer.Serialize(edit.Patch.Id)} {edit.Patch.ObjectId} {Describe(edit.Patch.Patch)}");
        return description.ToString();
    }

    private static string Describe(JsonElement? value) => value is { } element ? JsonSerializer.Serialize(element) : "absent";

    private sealed class EditGenerator(int seed)
    {
        private static readonly string[] Texts =
            ["", " ", "null", "7", "007", "-3", "parcel-a", "{0F1E}", "caf\u00e9 \ud83c\udf34", "a\"b\\c\n<&>'", "1,2", "\u0000"];

        private static readonly string[] AttributeNames =
            ["note", "objectid", "OBJECTID", "id", "objectId", "GlobalID", "attributes", "properties", "geometry", "Straße", "a b", ""];

        private readonly Random _random = new(seed);

        public OfflineChangeJournalEntry Next(int index)
        {
            var kind = (OfflineEditOperationKind)Pick(Enum.GetValues<OfflineEditOperationKind>().Cast<object>().ToArray());
            var isOgc = kind == OfflineEditOperationKind.Patch || Chance();
            var edit = new OfflineChangeJournalEntry
            {
                OperationId = $"operation-{index}",
                PackageId = PackageId,
                SourceId = $"source-{index}",
                Source = new FeatureSource
                {
                    CollectionId = isOgc ? "parks/open space" : null,
                    ServiceId = isOgc ? Maybe(Pick(Texts)) : "field/parks",
                    LayerId = isOgc && Chance() ? null : _random.Next(5),
                    TypeName = Maybe("app:parks"),
                },
                OperationKind = kind,
                BaseSyncToken = Maybe(Pick(Texts)),
                CreatedAtUtc = DateTimeOffset.UnixEpoch.AddTicks(_random.NextInt64(1L << 60)).ToOffset(TimeSpan.FromHours(_random.Next(-12, 15))),
                AttemptCount = _random.Next(4),
                Metadata = AttributeNames.Where(_ => Chance()).ToDictionary(name => name, _ => Pick(Texts)),
            };
            return kind switch
            {
                OfflineEditOperationKind.Patch => edit with { Patch = CreatePatch() },
                OfflineEditOperationKind.Delete => CreateDelete(edit),
                _ => edit with { Feature = CreateFeature() },
            };
        }

        private FeatureEditFeature CreateFeature()
            => new()
            {
                Id = Maybe(Pick(Texts)),
                ObjectId = Chance() ? _random.NextInt64(long.MinValue, long.MaxValue) : null,
                Attributes = AttributeNames.Where(_ => Chance()).ToDictionary(name => name, _ => CreateJson(depth: 2)),
                Geometry = Chance() ? CreateJson(depth: 3) : null,
            };

        private FeatureEditPatch CreatePatch()
        {
            var objectId = Chance() ? _random.NextInt64() : (long?)null;
            return new FeatureEditPatch
            {
                Id = objectId is null ? "parcel-a" : Maybe(Pick(Texts)),
                ObjectId = objectId,
                Patch = CreateJson(depth: 3),
            };
        }

        private OfflineChangeJournalEntry CreateDelete(OfflineChangeJournalEntry edit)
            => edit with
            {
                DeleteIds = Enumerable.Range(0, _random.Next(4)).Select(_ => Pick(Texts)).ToArray(),
                DeleteObjectIds = Enumerable.Range(0, _random.Next(4)).Select(_ => _random.NextInt64()).ToArray(),
            };

        private JsonElement CreateJson(int depth)
        {
            using var document = JsonDocument.Parse(CreateJsonText(depth));
            return document.RootElement.Clone();
        }

        private string CreateJsonText(int depth)
            => _random.Next(depth > 0 ? 8 : 6) switch
            {
                0 => "null",
                1 => "true",
                2 => Pick(["0", "-1", "1.50", "1e5", "9007199254740993", "0.1000000000000000055"]),
                3 => _random.NextInt64().ToString(System.Globalization.CultureInfo.InvariantCulture),
                4 or 5 => JsonSerializer.Serialize(Pick(Texts)),
                6 => $"[{string.Join(',', Enumerable.Range(0, _random.Next(4)).Select(_ => CreateJsonText(depth - 1)))}]",
                _ => $"{{{string.Join(',', AttributeNames.Where(_ => Chance()).Select(name => $"{JsonSerializer.Serialize(name)}:{CreateJsonText(depth - 1)}"))}}}",
            };

        private bool Chance() => _random.Next(2) == 0;

        private T Pick<T>(T[] values) => values[_random.Next(values.Length)];

        private string? Maybe(string value) => Chance() ? value : null;
    }
}
