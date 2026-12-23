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
    private readonly Func<string, string?> _getReplacement;
    private readonly bool _isCachedFeature;

    private OfflineEditFeatureKeys(Func<string, string?> getReplacement, bool isCachedFeature = false)
    {
        _getReplacement = getReplacement;
        _isCachedFeature = isCachedFeature;
    }

    /// <summary>Reads the feature identifiers in a queued payload. The result is empty when it names no feature.</summary>
    public static IReadOnlyCollection<string> Read(string payloadJson)
    {
        var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var reader = new OfflineEditFeatureKeys(key =>
        {
            keys.Add(key);
            return null;
        });
        Rewrite(payloadJson, reader.WritePayload);
        return keys;
    }

    /// <summary>Reads the first numeric feature identifier in a queued payload.</summary>
    public static long? ReadObjectId(string payloadJson)
        => Read(payloadJson)
            .Select(key => long.TryParse(key, NumberStyles.Integer, CultureInfo.InvariantCulture, out var objectId) ? objectId : (long?)null)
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
        var writer = new OfflineEditFeatureKeys(CreateReplacement(objectId, replacement), isCachedFeature: true);
        return Rewrite(featureJson, writer.WriteFeatures);
    }

    private static Func<string, string?> CreateReplacement(long objectId, long replacement)
        => key => long.TryParse(key, NumberStyles.Integer, CultureInfo.InvariantCulture, out var keyObjectId) && keyObjectId == objectId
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
                    WriteFeatureMember(writer, name, value);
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
            WriteObject(writer, element, (name, value) => WriteFeatureMember(writer, name, value));
            return;
        }

        writer.WriteStartArray();
        foreach (var feature in element.EnumerateArray())
        {
            WriteFeatures(writer, feature);
        }

        writer.WriteEndArray();
    }

    private void WriteFeatureMember(Utf8JsonWriter writer, string name, JsonElement value)
    {
        if (name is "attributes" or "properties")
        {
            WriteObject(writer, value, (attributeName, attribute) => WriteAttribute(writer, attributeName, attribute));
        }
        else if (name == "id")
        {
            WriteId(writer, value);
        }
        else
        {
            WriteAttribute(writer, name, value);
        }
    }

    private void WriteAttribute(Utf8JsonWriter writer, string name, JsonElement value)
    {
        if (name is "objectid" or "globalid" || (name == "fid" && _isCachedFeature))
        {
            WriteId(writer, value);
        }
        else
        {
            value.WriteTo(writer);
        }
    }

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

    private void WriteId(Utf8JsonWriter writer, JsonElement id)
    {
        var replacement = id.ValueKind is JsonValueKind.String or JsonValueKind.Number ? GetReplacement(id.ToString()) : null;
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

    private string? GetReplacement(string id)
    {
        var key = id.Trim().Trim('{', '}');
        var isUnassignedId = long.TryParse(key, NumberStyles.Integer, CultureInfo.InvariantCulture, out var objectId) && objectId == 0;
        return key.Length == 0 || isUnassignedId ? null : _getReplacement(key);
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
