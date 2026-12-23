// Copyright (c) Honua, Inc. and contributors.
// Licensed under the Apache License, Version 2.0. See the LICENSE file in the repository root.

using System.Text.Json;
using System.Text.Json.Serialization;
using Honua.Sdk.Offline.Abstractions;

namespace Honua.Mobile.Offline;

/// <summary>Stores a queued edit as a whole, so that the edit that is sent is the edit that was queued.</summary>
internal static class QueuedEditJson
{
    public static JsonElement Serialize(OfflineChangeJournalEntry edit)
        => JsonSerializer.SerializeToElement(edit, QueuedEditJsonContext.Default.OfflineChangeJournalEntry);

    public static OfflineChangeJournalEntry Deserialize(JsonElement edit)
        => edit.Deserialize(QueuedEditJsonContext.Default.OfflineChangeJournalEntry)
           ?? throw new InvalidOperationException("A queued edit cannot be null.");
}

[JsonSourceGenerationOptions(
    GenerationMode = JsonSourceGenerationMode.Metadata,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    Converters = [typeof(ExplicitJsonNullConverter)])]
[JsonSerializable(typeof(OfflineChangeJournalEntry))]
internal sealed partial class QueuedEditJsonContext : JsonSerializerContext;

/// <summary>Keeps a JSON null value apart from a value that is not there: absent values are not written.</summary>
internal sealed class ExplicitJsonNullConverter : JsonConverter<JsonElement?>
{
    public override bool HandleNull => true;

    public override JsonElement? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        => JsonElement.ParseValue(ref reader);

    public override void Write(Utf8JsonWriter writer, JsonElement? value, JsonSerializerOptions options)
    {
        if (value is { } element)
        {
            element.WriteTo(writer);
        }
        else
        {
            writer.WriteNullValue();
        }
    }
}
