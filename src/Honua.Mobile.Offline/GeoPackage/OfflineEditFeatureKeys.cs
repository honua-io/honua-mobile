// Copyright (c) Honua, Inc. and contributors.
// Licensed under the Apache License, Version 2.0. See the LICENSE file in the repository root.

using System.Globalization;
using System.Text.Json;

namespace Honua.Mobile.Offline.GeoPackage;

/// <summary>Finds which features a queued edit changes, so that edits to one feature can be sent in order.</summary>
internal static class OfflineEditFeatureKeys
{
    /// <summary>Reads the feature identifiers in a queued payload. The result is empty when it names no feature.</summary>
    public static IReadOnlyCollection<string> Read(string payloadJson)
    {
        var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        ReadJsonText(payloadJson, root => ReadPayload(root, keys));
        return keys;
    }

    private static void ReadPayload(JsonElement payload, HashSet<string> keys)
    {
        if (payload.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        ReadFeatures(payload, keys);
        foreach (var property in payload.EnumerateObject())
        {
            switch (property.Name.ToLowerInvariant())
            {
                case "featureid" or "patchobjectid":
                    AddKey(property.Value, keys);
                    break;
                case "deleteobjectids" when property.Value.ValueKind == JsonValueKind.Array:
                    AddKeys(property.Value, keys);
                    break;
                case "deletescsv" when property.Value.ValueKind == JsonValueKind.String:
                    foreach (var id in property.Value.GetString()!.Split(',', StringSplitOptions.TrimEntries))
                    {
                        AddKey(id, keys);
                    }

                    break;
                case "edit":
                    ReadEdit(property.Value, keys);
                    break;
                case "feature":
                    ReadFeatures(property.Value, keys);
                    break;
                case "addsjson" or "updatesjson" when property.Value.ValueKind == JsonValueKind.String:
                    ReadJsonText(property.Value.GetString()!, features => ReadFeatures(features, keys));
                    break;
            }
        }
    }

    private static void ReadEdit(JsonElement edit, HashSet<string> keys)
    {
        foreach (var property in edit.EnumerateObject())
        {
            switch (property.Name)
            {
                case "feature" or "patch":
                    ReadFeatures(property.Value, keys);
                    break;
                case "deleteIds" or "deleteObjectIds":
                    AddKeys(property.Value, keys);
                    break;
            }
        }
    }

    private static void ReadFeatures(JsonElement element, HashSet<string> keys)
    {
        if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var feature in element.EnumerateArray())
            {
                ReadFeatures(feature, keys);
            }

            return;
        }

        if (element.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        foreach (var property in element.EnumerateObject())
        {
            switch (property.Name.ToLowerInvariant())
            {
                case "id" or "objectid" or "globalid":
                    AddKey(property.Value, keys);
                    break;
                case "attributes" or "properties" when property.Value.ValueKind == JsonValueKind.Object:
                    foreach (var attribute in property.Value.EnumerateObject()
                        .Where(attribute => attribute.Name.ToLowerInvariant() is "objectid" or "globalid"))
                    {
                        AddKey(attribute.Value, keys);
                    }

                    break;
            }
        }
    }

    private static void AddKeys(JsonElement ids, HashSet<string> keys)
    {
        foreach (var id in ids.EnumerateArray())
        {
            AddKey(id, keys);
        }
    }

    private static void AddKey(JsonElement value, HashSet<string> keys)
    {
        if (value.ValueKind is JsonValueKind.String or JsonValueKind.Number)
        {
            AddKey(value.ToString(), keys);
        }
    }

    private static void AddKey(string value, HashSet<string> keys)
    {
        var key = value.Trim().Trim('{', '}');
        var isUnassignedId = long.TryParse(key, NumberStyles.Integer, CultureInfo.InvariantCulture, out var objectId) && objectId <= 0;
        if (key.Length > 0 && !isUnassignedId)
        {
            keys.Add(key);
        }
    }

    private static void ReadJsonText(string json, Action<JsonElement> read)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            read(document.RootElement);
        }
        catch (JsonException)
        {
            // A payload that is not JSON names no feature. The sync engine reports it when it is sent.
        }
    }
}
