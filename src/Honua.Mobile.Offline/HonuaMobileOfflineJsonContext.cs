// Copyright (c) Honua, Inc. and contributors.
// Licensed under the Apache License, Version 2.0. See the LICENSE file in the repository root.

using System.Text.Json;
using System.Text.Json.Serialization;
using Honua.Mobile.Offline.GeoPackage;
using Honua.Mobile.Offline.Sync;
using Honua.Sdk.Abstractions.Scenes;
using Honua.Sdk.Offline.Abstractions;

using BoundingBox = Honua.Sdk.Geometry.GeographicBoundingBox;

namespace Honua.Mobile.Offline;

[JsonSourceGenerationOptions(GenerationMode = JsonSourceGenerationMode.Metadata, PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(BoundingBox))]
[JsonSerializable(typeof(HonuaSceneBounds))]
[JsonSerializable(typeof(OfflineOperationPayload))]
[JsonSerializable(typeof(OfflineSyncCheckpoint))]
[JsonSerializable(typeof(OfflineSyncState))]
[JsonSerializable(typeof(string[]))]
internal sealed partial class HonuaMobileOfflineJsonContext : JsonSerializerContext;

[JsonSourceGenerationOptions(GenerationMode = JsonSourceGenerationMode.Metadata)]
[JsonSerializable(typeof(NativeReplicaCursor))]
[JsonSerializable(typeof(NativeReplicaScope))]
[JsonSerializable(typeof(object))]
[JsonSerializable(typeof(string))]
[JsonSerializable(typeof(int))]
[JsonSerializable(typeof(long))]
[JsonSerializable(typeof(double))]
[JsonSerializable(typeof(bool))]
[JsonSerializable(typeof(DateTime))]
[JsonSerializable(typeof(DateTimeOffset))]
[JsonSerializable(typeof(DateOnly))]
[JsonSerializable(typeof(TimeOnly))]
[JsonSerializable(typeof(decimal))]
[JsonSerializable(typeof(byte[]))]
[JsonSerializable(typeof(JsonElement))]
[JsonSerializable(typeof(List<object?>))]
[JsonSerializable(typeof(Dictionary<string, object?>))]
[JsonSerializable(typeof(IReadOnlyDictionary<string, object?>))]
internal sealed partial class HonuaMobileNativeReplicaJsonContext : JsonSerializerContext;

[JsonSourceGenerationOptions(GenerationMode = JsonSourceGenerationMode.Metadata, PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, WriteIndented = true)]
[JsonSerializable(typeof(HonuaScenePackageAsset))]
[JsonSerializable(typeof(HonuaScenePackageByteBudget))]
[JsonSerializable(typeof(HonuaScenePackageLod))]
[JsonSerializable(typeof(HonuaScenePackageManifest))]
internal sealed partial class HonuaMobileScenePackageJsonContext : JsonSerializerContext;

internal static class HonuaMobileOfflineJson
{
    public static string Serialize<T>(T value)
        => JsonSerializer.Serialize(value, typeof(T), HonuaMobileOfflineJsonContext.Default);

    public static T? Deserialize<T>(string json)
        => (T?)JsonSerializer.Deserialize(json, typeof(T), HonuaMobileOfflineJsonContext.Default);
}
