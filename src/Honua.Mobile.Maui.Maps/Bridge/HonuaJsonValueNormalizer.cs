// Copyright (c) Honua, Inc. and contributors.
// Licensed under the Apache License, Version 2.0. See the LICENSE file in the repository root.

using System.Buffers;
using System.Collections;
using System.Globalization;
using System.Text.Json;

namespace Honua.Mobile.Maui.Maps.Bridge;

/// <summary>
/// 100% reflection-free converter that normalizes arbitrary <see cref="object"/> attribute/hint bags
/// (such as <see cref="Display.HonuaNativeMapLayer.RendererHints"/> or <see cref="Annotations.HonuaAnnotation.Metadata"/>)
/// into NativeAOT-safe <see cref="JsonElement"/> dictionaries using an explicit primitive switch.
/// </summary>
public static class HonuaJsonValueNormalizer
{
    private const int MaxDepth = 16;

    /// <summary>
    /// Normalizes a dictionary of <see cref="object"/> values into a dictionary of cloned <see cref="JsonElement"/> values.
    /// </summary>
    public static IReadOnlyDictionary<string, JsonElement> NormalizeDictionary(
        IReadOnlyDictionary<string, object?>? source)
    {
        if (source is null || source.Count == 0)
        {
            return new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        }

        var result = new Dictionary<string, JsonElement>(source.Count, StringComparer.Ordinal);
        foreach (var (key, value) in source)
        {
            if (string.IsNullOrEmpty(key))
            {
                continue;
            }

            result[key] = ToJsonElement(value);
        }

        return result;
    }

    /// <summary>
    /// Converts a single value into a standalone cloned <see cref="JsonElement"/> without reflection.
    /// </summary>
    public static JsonElement ToJsonElement(object? value)
    {
        if (value is JsonElement element)
        {
            return element.Clone();
        }

        var buffer = new ArrayBufferWriter<byte>(64);
        using (var writer = new Utf8JsonWriter(buffer))
        {
            WriteValue(writer, value, depth: 0);
        }

        using var document = JsonDocument.Parse(buffer.WrittenMemory);
        return document.RootElement.Clone();
    }

    /// <summary>
    /// Writes a value directly into a <see cref="Utf8JsonWriter"/> using an explicit primitive switch.
    /// </summary>
    public static void WriteValue(Utf8JsonWriter writer, object? value, int depth = 0)
    {
        ArgumentNullException.ThrowIfNull(writer);

        if (value is null)
        {
            writer.WriteNullValue();
            return;
        }

        if (depth > MaxDepth)
        {
            writer.WriteNullValue();
            return;
        }

        switch (value)
        {
            case JsonElement jsonElement:
                jsonElement.WriteTo(writer);
                break;
            case bool b:
                writer.WriteBooleanValue(b);
                break;
            case sbyte sb:
                writer.WriteNumberValue(sb);
                break;
            case byte b8:
                writer.WriteNumberValue(b8);
                break;
            case short s16:
                writer.WriteNumberValue(s16);
                break;
            case ushort u16:
                writer.WriteNumberValue(u16);
                break;
            case int i32:
                writer.WriteNumberValue(i32);
                break;
            case uint u32:
                writer.WriteNumberValue(u32);
                break;
            case long i64:
                writer.WriteNumberValue(i64);
                break;
            case ulong u64:
                writer.WriteNumberValue(u64);
                break;
            case float f:
                if (float.IsFinite(f))
                {
                    writer.WriteNumberValue(f);
                }
                else
                {
                    writer.WriteNullValue();
                }

                break;
            case double d:
                if (double.IsFinite(d))
                {
                    writer.WriteNumberValue(d);
                }
                else
                {
                    writer.WriteNullValue();
                }

                break;
            case decimal m:
                writer.WriteNumberValue(m);
                break;
            case string str:
                writer.WriteStringValue(str);
                break;
            case char ch:
                writer.WriteStringValue(ch.ToString());
                break;
            case Guid guid:
                writer.WriteStringValue(guid);
                break;
            case DateTime dt:
                writer.WriteStringValue(dt);
                break;
            case DateTimeOffset dto:
                writer.WriteStringValue(dto);
                break;
            case DateOnly dateOnly:
                writer.WriteStringValue(dateOnly.ToString("O", CultureInfo.InvariantCulture));
                break;
            case TimeOnly timeOnly:
                writer.WriteStringValue(timeOnly.ToString("O", CultureInfo.InvariantCulture));
                break;
            case TimeSpan timeSpan:
                writer.WriteStringValue(timeSpan.ToString("c", CultureInfo.InvariantCulture));
                break;
            case Uri uri:
                writer.WriteStringValue(uri.OriginalString);
                break;
            case byte[] bytes:
                writer.WriteBase64StringValue(bytes);
                break;
            case Enum enumValue:
                writer.WriteStringValue(enumValue.ToString());
                break;
            case IReadOnlyDictionary<string, JsonElement> jsonMap:
                writer.WriteStartObject();
                foreach (var (k, v) in jsonMap)
                {
                    writer.WritePropertyName(k);
                    v.WriteTo(writer);
                }

                writer.WriteEndObject();
                break;
            case IReadOnlyDictionary<string, object?> objMap:
                writer.WriteStartObject();
                foreach (var (k, v) in objMap)
                {
                    writer.WritePropertyName(k);
                    WriteValue(writer, v, depth + 1);
                }

                writer.WriteEndObject();
                break;
            case IDictionary<string, object?> mutableObjMap:
                writer.WriteStartObject();
                foreach (var (k, v) in mutableObjMap)
                {
                    writer.WritePropertyName(k);
                    WriteValue(writer, v, depth + 1);
                }

                writer.WriteEndObject();
                break;
            case IEnumerable enumerable:
                writer.WriteStartArray();
                foreach (var item in enumerable)
                {
                    WriteValue(writer, item, depth + 1);
                }

                writer.WriteEndArray();
                break;
            default:
                writer.WriteStringValue(Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty);
                break;
        }
    }
}
