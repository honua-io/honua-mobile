// Copyright (c) Honua, Inc. and contributors.
// Licensed under the Apache License, Version 2.0. See the LICENSE file in the repository root.

using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Honua.Mobile.Offline.GeoPackage;

/// <summary>
/// Finds which features a queued edit changes, so that edits to one feature can be sent in order, and gives a
/// feature that was added offline the object identifier that the server assigned.
/// </summary>
internal sealed class OfflineEditFeatureKeys
{
    private readonly GetReplacementId _getReplacement;

    private OfflineEditFeatureKeys(GetReplacementId getReplacement)
    {
        _getReplacement = getReplacement;
    }

    private delegate string? GetReplacementId(string id, IdKind kind);

    private enum IdKind
    {
        FeatureId,
        ObjectId,
        Fid,
        GlobalId,
    }

    /// <summary>Reads the feature identifiers in a queued payload. The result is empty when it names no feature.</summary>
    public static IReadOnlyCollection<string> Read(string payloadJson)
        => ReadIds(payloadJson)
            .Select(id => id.Id)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>Reads the feature identifiers from an already-parsed payload or feature element.</summary>
    public static IReadOnlyCollection<string> Read(JsonElement payload)
    {
        var ids = new List<(string Id, IdKind Kind)>();
        var reader = new OfflineEditFeatureKeys((id, kind) =>
        {
            ids.Add((id, kind));
            return null;
        });
        reader.CollectPayload(payload);
        return ids.Select(id => id.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>Reads the object identifier of the first feature in a queued payload, or else its first numeric identifier.</summary>
    public static long? ReadObjectId(string payloadJson)
        => ReadIds(payloadJson)
            .Where(id => id.Kind is IdKind.ObjectId or IdKind.FeatureId)
            .OrderByDescending(id => id.Kind == IdKind.ObjectId)
            .Select(id => long.TryParse(id.Id, NumberStyles.Integer, CultureInfo.InvariantCulture, out var objectId) ? objectId : (long?)null)
            .FirstOrDefault(objectId => objectId.HasValue);

    /// <summary>Returns the queued payload with every use of one object identifier replaced by another.</summary>
    public static string ReplaceObjectId(string payloadJson, long objectId, long replacement)
    {
        var writer = new OfflineEditFeatureKeys(CreateReplacement(objectId, replacement));
        return Rewrite(payloadJson, writer.WritePayload);
    }

    /// <summary>Returns the cached feature with every use of one object identifier replaced by another.</summary>
    public static string ReplaceObjectIdInCachedFeature(string featureJson, long objectId, long replacement)
    {
        var writer = new OfflineEditFeatureKeys(CreateReplacement(objectId, replacement));
        return Rewrite(featureJson, writer.WriteFeatures);
    }

    private static List<(string Id, IdKind Kind)> ReadIds(string payloadJson)
    {
        var ids = new List<(string Id, IdKind Kind)>();
        try
        {
            using var document = JsonDocument.Parse(payloadJson);
            var reader = new OfflineEditFeatureKeys((id, kind) =>
            {
                ids.Add((id, kind));
                return null;
            });
            reader.CollectPayload(document.RootElement);
        }
        catch (JsonException)
        {
            // A text that is not JSON names no feature; the sync engine reports it when sent.
        }

        return ids;
    }

    private void CollectPayload(JsonElement payload)
        => VisitObject(payload, (name, value) =>
        {
            switch (name)
            {
                case "featureid" or "patchobjectid":
                    CollectId(value);
                    break;
                case "deleteobjectids":
                    CollectIds(value);
                    break;
                case "deletescsv" when value.ValueKind == JsonValueKind.String:
                    foreach (var part in value.GetString()!.Split(',', StringSplitOptions.TrimEntries))
                    {
                        GetReplacement(part);
                    }

                    break;
                case "edit":
                    VisitObject(value, (editName, editValue) =>
                    {
                        switch (editName)
                        {
                            case "feature" or "patch":
                                CollectFeatures(editValue);
                                break;
                            case "deleteids" or "deleteobjectids":
                                CollectIds(editValue);
                                break;
                        }
                    });
                    break;
                case "feature":
                    CollectFeatures(value);
                    break;
                case "addsjson" or "updatesjson" when value.ValueKind == JsonValueKind.String:
                    try
                    {
                        using var nested = JsonDocument.Parse(value.GetString()!);
                        CollectFeatures(nested.RootElement);
                    }
                    catch (JsonException)
                    {
                    }

                    break;
                default:
                    CollectFeatureMember(payload, name, value);
                    break;
            }
        });

    private void CollectFeatures(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Array)
        {
            VisitObject(element, (name, value) => CollectFeatureMember(element, name, value));
            return;
        }

        foreach (var feature in element.EnumerateArray())
        {
            CollectFeatures(feature);
        }
    }

    private void CollectFeatureMember(JsonElement feature, string name, JsonElement value)
    {
        if (name is "attributes" or "properties")
        {
            VisitObject(value, (attributeName, attribute) => CollectAttribute(value, attributeName, attribute));
        }
        else if (name == "id")
        {
            CollectId(value);
        }
        else
        {
            CollectAttribute(feature, name, value);
        }
    }

    private void CollectAttribute(JsonElement attributes, string name, JsonElement value)
    {
        if (name == "objectid")
        {
            CollectId(value, IdKind.ObjectId);
        }
        else if (name == "fid" && !HasObjectId(attributes))
        {
            CollectId(value, IdKind.Fid);
        }
        else if (name == "globalid")
        {
            CollectId(value, IdKind.GlobalId);
        }
    }

    private void CollectIds(JsonElement ids)
    {
        if (ids.ValueKind != JsonValueKind.Array)
        {
            return;
        }

        foreach (var id in ids.EnumerateArray())
        {
            CollectId(id);
        }
    }

    private void CollectId(JsonElement id, IdKind kind = IdKind.FeatureId)
    {
        if (id.ValueKind is JsonValueKind.String or JsonValueKind.Number)
        {
            GetReplacement(id.ToString(), kind);
        }
    }

    private static void VisitObject(JsonElement element, Action<string, JsonElement> visitMember)
    {
        if (element.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        foreach (var property in element.EnumerateObject())
        {
            visitMember(property.Name.ToLowerInvariant(), property.Value);
        }
    }

    private static GetReplacementId CreateReplacement(long objectId, long replacement)
        => (id, kind) => kind != IdKind.GlobalId &&
            long.TryParse(id, NumberStyles.Integer, CultureInfo.InvariantCulture, out var idAsNumber) && idAsNumber == objectId
            ? replacement.ToString(CultureInfo.InvariantCulture)
            : null;

    private void WritePayload(Utf8JsonWriter writer, JsonElement payload)
        => WriteObject(writer, payload, (name, value) =>
        {
            switch (name)
            {
                case "featureid" or "patchobjectid":
                    WriteId(writer, value);
                    break;
                case "deleteobjectids":
                    WriteIds(writer, value);
                    break;
                case "deletescsv" when value.ValueKind == JsonValueKind.String:
                    writer.WriteStringValue(string.Join(',', value.GetString()!
                        .Split(',', StringSplitOptions.TrimEntries)
                        .Select(id => GetReplacement(id) ?? id)));
                    break;
                case "edit":
                    WriteEdit(writer, value);
                    break;
                case "feature":
                    WriteFeatures(writer, value);
                    break;
                case "addsjson" or "updatesjson" when value.ValueKind == JsonValueKind.String:
                    writer.WriteStringValue(Rewrite(value.GetString()!, WriteFeatures));
                    break;
                default:
                    WriteFeatureMember(writer, payload, name, value);
                    break;
            }
        });

    private void WriteEdit(Utf8JsonWriter writer, JsonElement edit)
        => WriteObject(writer, edit, (name, value) =>
        {
            switch (name)
            {
                case "feature" or "patch":
                    WriteFeatures(writer, value);
                    break;
                case "deleteids" or "deleteobjectids":
                    WriteIds(writer, value);
                    break;
                default:
                    value.WriteTo(writer);
                    break;
            }
        });

    private void WriteFeatures(Utf8JsonWriter writer, JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Array)
        {
            WriteObject(writer, element, (name, value) => WriteFeatureMember(writer, element, name, value));
            return;
        }

        writer.WriteStartArray();
        foreach (var feature in element.EnumerateArray())
        {
            WriteFeatures(writer, feature);
        }

        writer.WriteEndArray();
    }

    private void WriteFeatureMember(Utf8JsonWriter writer, JsonElement feature, string name, JsonElement value)
    {
        if (name is "attributes" or "properties")
        {
            WriteObject(writer, value, (attributeName, attribute) => WriteAttribute(writer, value, attributeName, attribute));
        }
        else if (name == "id")
        {
            WriteId(writer, value);
        }
        else
        {
            WriteAttribute(writer, feature, name, value);
        }
    }

    private void WriteAttribute(Utf8JsonWriter writer, JsonElement attributes, string name, JsonElement value)
    {
        if (name == "objectid")
        {
            WriteId(writer, value, IdKind.ObjectId);
        }
        else if (name == "fid" && !HasObjectId(attributes))
        {
            WriteId(writer, value, IdKind.Fid);
        }
        else if (name == "globalid")
        {
            WriteId(writer, value, IdKind.GlobalId);
        }
        else
        {
            value.WriteTo(writer);
        }
    }

    /// <summary>FID can be the key of a layer or an attribute of the user. It is an attribute when there is an OBJECTID.</summary>
    private static bool HasObjectId(JsonElement attributes)
        => attributes.EnumerateObject().Any(attribute => attribute.Name.Equals("objectid", StringComparison.OrdinalIgnoreCase));

    private void WriteIds(Utf8JsonWriter writer, JsonElement ids)
    {
        if (ids.ValueKind != JsonValueKind.Array)
        {
            ids.WriteTo(writer);
            return;
        }

        writer.WriteStartArray();
        foreach (var id in ids.EnumerateArray())
        {
            WriteId(writer, id);
        }

        writer.WriteEndArray();
    }

    private void WriteId(Utf8JsonWriter writer, JsonElement id, IdKind kind = IdKind.FeatureId)
    {
        var replacement = id.ValueKind is JsonValueKind.String or JsonValueKind.Number ? GetReplacement(id.ToString(), kind) : null;
        if (replacement is null)
        {
            id.WriteTo(writer);
        }
        else if (id.ValueKind == JsonValueKind.Number)
        {
            writer.WriteRawValue(replacement);
        }
        else
        {
            writer.WriteStringValue(replacement);
        }
    }

    private string? GetReplacement(string id, IdKind kind = IdKind.FeatureId)
    {
        var key = id.Trim().Trim('{', '}');
        var isUnassignedId = long.TryParse(key, NumberStyles.Integer, CultureInfo.InvariantCulture, out var objectId) && objectId == 0;
        return key.Length == 0 || isUnassignedId ? null : _getReplacement(key, kind);
    }

    private static void WriteObject(Utf8JsonWriter writer, JsonElement element, Action<string, JsonElement> writeMember)
    {
        if (element.ValueKind != JsonValueKind.Object)
        {
            element.WriteTo(writer);
            return;
        }

        writer.WriteStartObject();
        foreach (var property in element.EnumerateObject())
        {
            writer.WritePropertyName(property.Name);
            writeMember(property.Name.ToLowerInvariant(), property.Value);
        }

        writer.WriteEndObject();
    }

    /// <summary>A text that is not JSON names no feature and stays as it is. The sync engine reports it when it is sent.</summary>
    private static string Rewrite(string json, Action<Utf8JsonWriter, JsonElement> write)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            using var stream = new MemoryStream();
            using (var writer = new Utf8JsonWriter(stream))
            {
                write(writer, document.RootElement);
            }

            return Encoding.UTF8.GetString(stream.ToArray());
        }
        catch (JsonException)
        {
            return json;
        }
    }
}
