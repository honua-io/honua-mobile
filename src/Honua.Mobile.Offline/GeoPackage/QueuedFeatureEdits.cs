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
        => (await FindObjectIdsAsync(connection, layerKey, ct).ConfigureAwait(false)).ToHashSet();

    /// <summary>
    /// Finds the object ID of the feature that a single edit changes. A number that names it can be the ID on the server or
    /// the object ID, and a feature with that server ID comes first.
    /// </summary>
    public async Task<long?> FindObjectIdAsync(SqliteConnection connection, string layerKey, CancellationToken ct)
    {
        var objectIds = await FindObjectIdsAsync(connection, layerKey, ct).ConfigureAwait(false);
        return objectIds.Count == 0 ? null : objectIds[0];
    }

    private async Task<IReadOnlyList<long>> FindObjectIdsAsync(SqliteConnection connection, string layerKey, CancellationToken ct)
    {
        var named = EditedObjectIds.ToArray();
        var found = await FindByServerIdAsync(connection, layerKey, named, ct).ConfigureAwait(false);
        if (HasNamesThatAreNotObjectIds)
        {
            found = [.. found, .. await FindByTextNameAsync(connection, layerKey, ct).ConfigureAwait(false)];
        }

        return found.Intersect(named).Concat(found).Concat(named).Distinct().ToArray();
    }

    private static async Task<IReadOnlyList<long>> FindByServerIdAsync(
        SqliteConnection connection, string layerKey, IReadOnlyCollection<long> serverIds, CancellationToken ct)
    {
        var objectIds = new List<long>();
        if (serverIds.Count == 0)
        {
            return objectIds;
        }

        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT object_id FROM honua_features
            WHERE layer_key = $layer_key AND server_id IS NOT NULL AND server_id IN (SELECT value FROM json_each($server_ids))
            UNION
            SELECT object_id FROM honua_server_features
            WHERE layer_key = $layer_key AND CAST(json_extract(feature_json, '$.id') AS TEXT) IN (SELECT value FROM json_each($server_ids));
            """;
        command.Parameters.AddWithValue("$layer_key", layerKey);
        command.Parameters.AddWithValue("$server_ids", $"[{string.Join(',', serverIds.Select(id => $"\"{ToKey(id)}\""))}]");
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            objectIds.Add(reader.GetInt64(0));
        }

        return objectIds;
    }

    /// <summary>Uses the names that were read when a row was written. A row from an earlier version of the app has none yet.</summary>
    private async Task<IReadOnlyList<long>> FindByTextNameAsync(SqliteConnection connection, string layerKey, CancellationToken ct)
    {
        var objectIds = new List<long>();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT object_id, NULL FROM honua_feature_names WHERE layer_key = $layer_key AND name IN (SELECT value FROM json_each($names))
            UNION ALL
            SELECT object_id, feature_json FROM honua_features WHERE layer_key = $layer_key AND has_read_names IS NULL
            UNION ALL
            SELECT object_id, feature_json FROM honua_server_features WHERE layer_key = $layer_key AND feature_json IS NOT NULL;
            """;
        command.Parameters.AddWithValue("$layer_key", layerKey);
        command.Parameters.AddWithValue("$names", ToTextNamesJson(_editedKeys));
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            if (reader.IsDBNull(1) || IsEdited(reader.GetInt64(0), reader.GetString(1)))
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

    /// <summary>Lists the names that are not numbers, in the form that the database compares.</summary>
    public static string ToTextNamesJson(IEnumerable<string> names)
        => OfflineSyncQueueStore.ToNonBlankIdsJson(names.Where(name => ToObjectId(name) is null).Select(name => name.ToUpperInvariant()));

    private bool Contains(HashSet<string> keys, long objectId, string featureJson)
        => keys.Contains(ToKey(objectId)) ||
           (keys.Count > 0 && CanHaveOtherName(featureJson) && OfflineEditFeatureKeys.Read(featureJson).Any(keys.Contains));

    /// <summary>A number names a feature by its object ID or by the ID that the server uses, which is in the member "id".</summary>
    private bool CanHaveOtherName(string featureJson)
        => HasNamesThatAreNotObjectIds || featureJson.Contains("\"id\"", StringComparison.Ordinal);

    private static long? ToObjectId(string key)
        => long.TryParse(key, NumberStyles.Integer, CultureInfo.InvariantCulture, out var objectId) ? objectId : null;

    private static string ToKey(long objectId) => objectId.ToString(CultureInfo.InvariantCulture);
}

/// <summary>The identifiers of the features that one queued edit changes, and the local object ID of a feature that it adds.</summary>
internal sealed record EditedFeature(IReadOnlyCollection<string> Keys, bool IsAdd, bool IsDelete, long? AddedObjectId);
