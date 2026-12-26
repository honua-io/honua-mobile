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
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var reader = new OfflineEditFeatureKeys((id, _) =>
        {
            ids.Add(id);
            return null;
        });
        reader.VisitPayload(writer: null, payload);
        return ids;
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
        return Rewrite(payloadJson, writer.VisitPayload);
    }

    /// <summary>Returns the cached feature with every use of one object identifier replaced by another.</summary>
    public static string ReplaceObjectIdInCachedFeature(string featureJson, long objectId, long replacement)
    {
        var writer = new OfflineEditFeatureKeys(CreateReplacement(objectId, replacement));
        return Rewrite(featureJson, writer.VisitFeatures);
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
            reader.VisitPayload(writer: null, document.RootElement);
        }
        catch (JsonException)
        {
            // A text that is not JSON names no feature; the sync engine reports it when sent.
        }

        return ids;
    }

    private static GetReplacementId CreateReplacement(long objectId, long replacement)
        => (id, kind) => kind != IdKind.GlobalId &&
            long.TryParse(id, NumberStyles.Integer, CultureInfo.InvariantCulture, out var idAsNumber) && idAsNumber == objectId
            ? replacement.ToString(CultureInfo.InvariantCulture)
            : null;

    private void VisitPayload(Utf8JsonWriter? writer, JsonElement payload)
        => VisitObject(writer, payload, (name, value) =>
        {
            switch (name)
            {
                case "featureid" or "patchobjectid":
                    VisitId(writer, value);
                    break;
                case "deleteobjectids":
                    VisitIds(writer, value);
                    break;
                case "deletescsv" when value.ValueKind == JsonValueKind.String:
                    var parts = value.GetString()!.Split(',', StringSplitOptions.TrimEntries);
                    if (writer is not null)
                    {
                        writer.WriteStringValue(string.Join(',', parts.Select(id => GetReplacement(id) ?? id)));
                    }
                    else
                    {
                        foreach (var part in parts)
                        {
                            GetReplacement(part);
                        }
                    }

                    break;
                case "edit":
                    VisitEdit(writer, value);
                    break;
                case "feature":
                    VisitFeatures(writer, value);
                    break;
                case "addsjson" or "updatesjson" when value.ValueKind == JsonValueKind.String:
                    if (writer is not null)
                    {
                        writer.WriteStringValue(Rewrite(value.GetString()!, VisitFeatures));
                    }
                    else
                    {
                        VisitNested(value.GetString()!);
                    }

                    break;
                default:
                    VisitFeatureMember(writer, payload, name, value);
                    break;
            }
        });

    private void VisitNested(string json)
    {
        try
        {
            using var nested = JsonDocument.Parse(json);
            VisitFeatures(writer: null, nested.RootElement);
        }
        catch (JsonException)
        {
        }
    }

    private void VisitEdit(Utf8JsonWriter? writer, JsonElement edit)
        => VisitObject(writer, edit, (name, value) =>
        {
            switch (name)
            {
                case "feature" or "patch":
                    VisitFeatures(writer, value);
                    break;
                case "deleteids" or "deleteobjectids":
                    VisitIds(writer, value);
                    break;
                default:
                    if (writer is not null)
                    {
                        value.WriteTo(writer);
                    }

                    break;
            }
        });

    private void VisitFeatures(Utf8JsonWriter? writer, JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Array)
        {
            VisitObject(writer, element, (name, value) => VisitFeatureMember(writer, element, name, value));
            return;
        }

        writer?.WriteStartArray();
        foreach (var feature in element.EnumerateArray())
        {
            VisitFeatures(writer, feature);
        }

        writer?.WriteEndArray();
    }

    private void VisitFeatureMember(Utf8JsonWriter? writer, JsonElement feature, string name, JsonElement value)
    {
        if (name is "attributes" or "properties")
        {
            VisitObject(writer, value, (attributeName, attribute) => VisitAttribute(writer, value, attributeName, attribute));
        }
        else if (name == "id")
        {
            VisitId(writer, value);
        }
        else
        {
            VisitAttribute(writer, feature, name, value);
        }
    }

    private void VisitAttribute(Utf8JsonWriter? writer, JsonElement attributes, string name, JsonElement value)
    {
        if (name == "objectid")
        {
            VisitId(writer, value, IdKind.ObjectId);
        }
        else if (name == "fid" && !HasObjectId(attributes))
        {
            VisitId(writer, value, IdKind.Fid);
        }
        else if (name == "globalid")
        {
            VisitId(writer, value, IdKind.GlobalId);
        }
        else if (writer is not null)
        {
            value.WriteTo(writer);
        }
    }

    /// <summary>FID can be the key of a layer or an attribute of the user. It is an attribute when there is an OBJECTID.</summary>
    private static bool HasObjectId(JsonElement attributes)
        => attributes.EnumerateObject().Any(attribute => attribute.Name.Equals("objectid", StringComparison.OrdinalIgnoreCase));

    private void VisitIds(Utf8JsonWriter? writer, JsonElement ids)
    {
        if (ids.ValueKind != JsonValueKind.Array)
        {
            if (writer is not null)
            {
                ids.WriteTo(writer);
            }

            return;
        }

        writer?.WriteStartArray();
        foreach (var id in ids.EnumerateArray())
        {
            VisitId(writer, id);
        }

        writer?.WriteEndArray();
    }

    private void VisitId(Utf8JsonWriter? writer, JsonElement id, IdKind kind = IdKind.FeatureId)
    {
        var replacement = id.ValueKind is JsonValueKind.String or JsonValueKind.Number ? GetReplacement(id.ToString(), kind) : null;
        if (writer is null)
        {
            return;
        }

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

    private static void VisitObject(Utf8JsonWriter? writer, JsonElement element, Action<string, JsonElement> visitMember)
    {
        if (element.ValueKind != JsonValueKind.Object)
        {
            if (writer is not null)
            {
                element.WriteTo(writer);
            }

            return;
        }

        writer?.WriteStartObject();
        foreach (var property in element.EnumerateObject())
        {
            writer?.WritePropertyName(property.Name);
            visitMember(property.Name.ToLowerInvariant(), property.Value);
        }

        writer?.WriteEndObject();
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
