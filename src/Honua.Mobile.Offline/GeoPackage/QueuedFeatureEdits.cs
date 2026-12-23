// Copyright (c) Honua, Inc. and contributors.
// Licensed under the Apache License, Version 2.0. See the LICENSE file in the repository root.

using System.Globalization;
using Microsoft.Data.Sqlite;

namespace Honua.Mobile.Offline.GeoPackage;

/// <summary>
/// Tells which features of a layer have an edit in the queue, whatever the state of the edit. Their cached rows show
/// work that the server does not have, so downloads and expiry leave them alone.
/// </summary>
internal sealed class QueuedFeatureEdits
{
    private readonly HashSet<string> _editedKeys = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _deletedKeys = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<long> _addedObjectIds = [];

    private QueuedFeatureEdits()
    {
    }

    /// <summary>False when an edit names no feature, so that it is not known which cached row shows it.</summary>
    public bool NameEveryFeature { get; private set; } = true;

    /// <summary>False when an edit other than an add names no feature.</summary>
    public bool NameEveryChangedFeature { get; private set; } = true;

    private IEnumerable<long> EditedObjectIds => _editedKeys.Select(ToObjectId).OfType<long>();

    private bool HasNamesThatAreNotObjectIds { get; set; }

    public static async Task<QueuedFeatureEdits> ReadAsync(SqliteConnection connection, string layerKey, CancellationToken ct)
    {
        var edits = new QueuedFeatureEdits();
        foreach (var edit in await OfflineSyncQueueStore.ReadEditedFeaturesAsync(connection, layerKey, ct).ConfigureAwait(false))
        {
            edits.Add(edit);
        }

        return edits;
    }

    public static QueuedFeatureEdits From(EditedFeature edit)
    {
        var edits = new QueuedFeatureEdits();
        edits.Add(edit);
        return edits;
    }

    /// <summary>Whether this is the local object ID of a feature that was added offline.</summary>
    public bool IsAdded(long objectId) => _addedObjectIds.Contains(objectId);

    public bool IsEdited(long objectId, string featureJson) => Contains(_editedKeys, objectId, featureJson);

    public bool IsDeleted(long objectId, string featureJson) => Contains(_deletedKeys, objectId, featureJson);

    /// <summary>Lists the object IDs of the edited features, also when only a cached row or the server's version shows the ID.</summary>
    public async Task<IReadOnlySet<long>> ReadObjectIdsAsync(SqliteConnection connection, string layerKey, CancellationToken ct)
    {
        var objectIds = EditedObjectIds.ToHashSet();
        if (!HasNamesThatAreNotObjectIds)
        {
            return objectIds;
        }

        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT object_id, feature_json FROM honua_features WHERE layer_key = $layer_key
            UNION ALL
            SELECT object_id, feature_json FROM honua_server_features WHERE layer_key = $layer_key AND feature_json IS NOT NULL;
            """;
        command.Parameters.AddWithValue("$layer_key", layerKey);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            if (IsEdited(reader.GetInt64(0), reader.GetString(1)))
            {
                objectIds.Add(reader.GetInt64(0));
            }
        }

        return objectIds;
    }

    private void Add(EditedFeature edit)
    {
        NameEveryFeature &= edit.Keys.Count > 0;
        NameEveryChangedFeature &= edit.Keys.Count > 0 || edit.IsAdd;
        if (edit.AddedObjectId is { } addedObjectId)
        {
            _addedObjectIds.Add(addedObjectId);
        }

        foreach (var key in edit.Keys)
        {
            var normalizedKey = ToObjectId(key) is { } objectId ? ToKey(objectId) : key;
            HasNamesThatAreNotObjectIds |= ToObjectId(key) is null;
            _editedKeys.Add(normalizedKey);
            if (edit.IsDelete)
            {
                _deletedKeys.Add(normalizedKey);
            }
        }
    }

    private bool Contains(HashSet<string> keys, long objectId, string featureJson)
        => keys.Contains(ToKey(objectId)) ||
           (HasNamesThatAreNotObjectIds && OfflineEditFeatureKeys.Read(featureJson).Any(keys.Contains));

    private static long? ToObjectId(string key)
        => long.TryParse(key, NumberStyles.Integer, CultureInfo.InvariantCulture, out var objectId) ? objectId : null;

    private static string ToKey(long objectId) => objectId.ToString(CultureInfo.InvariantCulture);
}

/// <summary>The identifiers of the features that one queued edit changes, and the local object ID of a feature that it adds.</summary>
internal sealed record EditedFeature(IReadOnlyCollection<string> Keys, bool IsAdd, bool IsDelete, long? AddedObjectId);
