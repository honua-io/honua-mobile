// Copyright (c) Honua, Inc. and contributors.
// Licensed under the Apache License, Version 2.0. See the LICENSE file in the repository root.

using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Honua.Mobile.Maui.Annotations;
using Honua.Mobile.Maui.Maps;
using Honua.Mobile.Maui.Maps.Bridge;

namespace Honua.Mobile.Maui.Maps.Tests;

public sealed class HonuaMapBridgeProtocolTests
{
    [Fact]
    public void HostMessages_AllPolymorphicTypesRoundTripWithTypeDiscriminatorAndCamelCase()
    {
        var hints = HonuaJsonValueNormalizer.NormalizeDictionary(new Dictionary<string, object?>
        {
            ["lineColor"] = "#ff0000",
            ["lineWidth"] = 3.5,
            ["visible"] = true,
            ["levels"] = new object?[] { 1, 2, 3 },
        });

        HonuaBridgeHostMessage[] messages =
        [
            new HonuaBridgeInitMessage
            {
                Camera = new HonuaBridgeCameraState(new HonuaBridgeCoordinate(47.6, -122.3), 12),
                StyleUri = "https://app.honua.local/style.json",
                VirtualResourceOrigin = "https://honua-local.invalid/",
                ShowUserLocation = true,
            },
            new HonuaBridgeSetStyleMessage { StyleUri = "https://app.honua.local/dark.json" },
            new HonuaBridgeSetCameraMessage
            {
                Center = new HonuaBridgeCoordinate(21.3, -157.8),
                Zoom = 14,
                Bearing = 10,
                Pitch = 25,
                Animate = true,
                DurationMs = 350,
            },
            new HonuaBridgeFitBoundsMessage
            {
                Bounds = new HonuaBridgeBounds(-122.4, 47.5, -122.2, 47.7, "EPSG:4326"),
                MaxZoom = 16,
                Animate = true,
            },
            new HonuaBridgeApplyLayerDiffMessage
            {
                Added =
                [
                    new HonuaBridgeLayerDescriptor(
                        "parcels",
                        "Feature",
                        "parcels-src",
                        "ogc-features",
                        "parcels",
                        "EPSG:4326",
                        "EPSG:3857",
                        IsVisible: true,
                        ZIndex: 1,
                        RendererHints: hints),
                ],
                RemovedIds = ["old-layer"],
                LayerOrder = ["parcels"],
            },
            new HonuaBridgeApplyAnnotationDiffMessage
            {
                Added =
                [
                    new HonuaBridgeAnnotationDescriptor(
                        "pin-1",
                        nameof(HonuaAnnotationType.Point),
                        [new HonuaBridgeCoordinate(47.6, -122.3)],
                        Style: HonuaBridgeAnnotationStyle.FromAnnotationStyle(HonuaAnnotationStyle.Default),
                        Metadata: hints),
                ],
                RemovedIds = ["pin-0"],
            },
            new HonuaBridgeSetUserLocationMessage
            {
                Coordinate = new HonuaBridgeCoordinate(47.61, -122.33),
                AccuracyMeters = 4.2,
                HeadingDegrees = 90,
                IsVisible = true,
                TrackingMode = nameof(HonuaUserLocationTrackingMode.FollowWithHeading),
            },
            new HonuaBridgeSetInteractionOptionsMessage { IsInteractive = false, MinZoom = 2, MaxZoom = 19 },
            new HonuaBridgeQueryRenderedFeaturesMessage
            {
                RequestId = "rpc-1",
                Point = new HonuaBridgeScreenPoint(100, 200),
                HitRadiusDips = 10,
                LayerIds = ["parcels"],
            },
            new HonuaBridgeProjectMessage
            {
                RequestId = "rpc-2",
                Coordinate = new HonuaBridgeCoordinate(47.6, -122.3),
            },
            new HonuaBridgeUnprojectMessage
            {
                RequestId = "rpc-3",
                Point = new HonuaBridgeScreenPoint(320, 240),
            },
            new HonuaBridgeSetFeatureLayerDataMessage
            {
                LayerId = "parcels",
                VirtualDataUri = "https://honua-local.invalid/offline/features/dynamic/parcels?rev=1",
            },
        ];

        var expectedTypes = new[]
        {
            "init",
            "setStyle",
            "setCamera",
            "fitBounds",
            "applyLayerDiff",
            "applyAnnotationDiff",
            "setUserLocation",
            "setInteractionOptions",
            "queryRenderedFeatures",
            "project",
            "unproject",
            "setFeatureLayerData",
        };

        for (var i = 0; i < messages.Length; i++)
        {
            var json = HonuaMapBridgeSerializer.SerializeHostMessage(messages[i]);
            using var doc = JsonDocument.Parse(json);
            Assert.Equal(expectedTypes[i], doc.RootElement.GetProperty("type").GetString());
            Assert.Equal(1, doc.RootElement.GetProperty("v").GetInt32());

            // Verify WhenWritingNull omits null optional fields.
            Assert.DoesNotContain(":null", json, StringComparison.Ordinal);

            var deserialized = HonuaMapBridgeSerializer.DeserializeHostMessage(json);
            Assert.NotNull(deserialized);
            Assert.Equal(messages[i].GetType(), deserialized.GetType());
        }
    }

    [Fact]
    public void ClientMessages_AllPolymorphicTypesRoundTripWithStrictlyJsonElementProperties()
    {
        var props = new Dictionary<string, JsonElement>
        {
            ["name"] = JsonDocument.Parse("\"Water Main\"").RootElement.Clone(),
            ["diameter"] = JsonDocument.Parse("12").RootElement.Clone(),
            ["active"] = JsonDocument.Parse("true").RootElement.Clone(),
        };

        HonuaBridgeClientMessage[] messages =
        [
            new HonuaBridgeReadyMessage { Camera = new HonuaBridgeCameraState(new HonuaBridgeCoordinate(0, 0), 1) },
            new HonuaBridgeCameraChangedMessage
            {
                Camera = new HonuaBridgeCameraState(new HonuaBridgeCoordinate(47.6, -122.3), 13, 15, 20),
                IsUserGesture = true,
                ViewportTransform = new HonuaBridgeViewportTransform(
                    new HonuaBridgeCoordinate(47.6, -122.3),
                    13,
                    15,
                    20,
                    1024,
                    768,
                    new HonuaBridgeBounds(-122.4, 47.5, -122.2, 47.7, "EPSG:4326")),
            },
            new HonuaBridgeCameraIdleMessage
            {
                Camera = new HonuaBridgeCameraState(new HonuaBridgeCoordinate(47.6, -122.3), 13),
                IsUserGesture = false,
            },
            new HonuaBridgeFeatureTappedMessage
            {
                Coordinate = new HonuaBridgeCoordinate(47.6, -122.3),
                ScreenPoint = new HonuaBridgeScreenPoint(512, 384),
                Features = [new HonuaBridgeRenderedFeature("pipes", Id: "p-99", GeometryType: "LineString", Properties: props)],
            },
            new HonuaBridgeMapTappedMessage
            {
                Coordinate = new HonuaBridgeCoordinate(47.6, -122.3),
                ScreenPoint = new HonuaBridgeScreenPoint(512, 384),
            },
            new HonuaBridgeMapLongPressedMessage
            {
                Coordinate = new HonuaBridgeCoordinate(47.6, -122.3),
                ScreenPoint = new HonuaBridgeScreenPoint(512, 384),
            },
            new HonuaBridgeRpcResponseMessage
            {
                RequestId = "rpc-1",
                Success = true,
                Features = [new HonuaBridgeRenderedFeature("pipes", Id: "p-99", Properties: props)],
            },
            new HonuaBridgeErrorMessage
            {
                Code = nameof(HonuaMapErrorCode.StyleLoadFailed),
                Message = "404 style missing",
                IsRecoverable = true,
            },
            new HonuaBridgeRendererLostMessage { Reason = "webglcontextlost" },
        ];

        var expectedTypes = new[]
        {
            "ready",
            "cameraChanged",
            "cameraIdle",
            "featureTapped",
            "mapTapped",
            "mapLongPressed",
            "rpcResponse",
            "error",
            "rendererLost",
        };

        for (var i = 0; i < messages.Length; i++)
        {
            var json = HonuaMapBridgeSerializer.SerializeClientMessage(messages[i]);
            using var doc = JsonDocument.Parse(json);
            Assert.Equal(expectedTypes[i], doc.RootElement.GetProperty("type").GetString());
            Assert.Equal(1, doc.RootElement.GetProperty("v").GetInt32());

            var deserialized = HonuaMapBridgeSerializer.DeserializeClientMessage(json);
            Assert.NotNull(deserialized);
            Assert.Equal(messages[i].GetType(), deserialized.GetType());
        }
    }

    [Fact]
    public void HonuaJsonValueNormalizer_ConvertsPrimitivesCollectionsAndSpecialNumbersWithoutReflection()
    {
        var guid = Guid.Parse("11111111-2222-3333-4444-555555555555");
        var timestamp = new DateTimeOffset(2026, 11, 30, 12, 0, 0, TimeSpan.Zero);
        var normalized = HonuaJsonValueNormalizer.NormalizeDictionary(new Dictionary<string, object?>
        {
            ["nullVal"] = null,
            ["boolVal"] = true,
            ["intVal"] = 42,
            ["longVal"] = 9_000_000_000L,
            ["doubleVal"] = 3.14,
            ["nanVal"] = double.NaN,
            ["infVal"] = float.PositiveInfinity,
            ["decimalVal"] = 19.95m,
            ["stringVal"] = "honua",
            ["guidVal"] = guid,
            ["timeVal"] = timestamp,
            ["uriVal"] = new Uri("https://api.honua.test/v1"),
            ["enumVal"] = HonuaMapErrorCode.RuntimeUnavailable,
            ["nested"] = new Dictionary<string, object?> { ["k"] = "v" },
            ["array"] = new object?[] { 1, "two", false },
        });

        Assert.Equal(JsonValueKind.Null, normalized["nullVal"].ValueKind);
        Assert.True(normalized["boolVal"].GetBoolean());
        Assert.Equal(42, normalized["intVal"].GetInt32());
        Assert.Equal(9_000_000_000L, normalized["longVal"].GetInt64());
        Assert.Equal(3.14, normalized["doubleVal"].GetDouble(), precision: 6);
        Assert.Equal(JsonValueKind.Null, normalized["nanVal"].ValueKind);
        Assert.Equal(JsonValueKind.Null, normalized["infVal"].ValueKind);
        Assert.Equal(19.95m, normalized["decimalVal"].GetDecimal());
        Assert.Equal("honua", normalized["stringVal"].GetString());
        Assert.Equal(guid, normalized["guidVal"].GetGuid());
        Assert.Equal(timestamp, normalized["timeVal"].GetDateTimeOffset());
        Assert.Equal("https://api.honua.test/v1", normalized["uriVal"].GetString());
        Assert.Equal("RuntimeUnavailable", normalized["enumVal"].GetString());
        Assert.Equal("v", normalized["nested"].GetProperty("k").GetString());
        Assert.Equal(3, normalized["array"].GetArrayLength());
    }

    [Fact]
    public void HostAndClientMessages_SerializedWireContractMatchesTypeScriptBridgeContract()
    {
        var repoRoot = FindRepositoryRoot();
        var tsContract = File.ReadAllText(Path.Combine(repoRoot, "src", "Honua.Mobile.MapHost", "src", "map-bridge-contract.ts"));
        var tsBridge = File.ReadAllText(Path.Combine(repoRoot, "src", "Honua.Mobile.MapHost", "src", "map-host-bridge.ts"));

        var tsHostVariants = ParseTypeScriptUnionVariants(tsContract, "HostMessage");
        var tsClientVariants = ParseTypeScriptUnionVariants(tsContract, "ClientMessage");
        var tsInterfaces = ParseTypeScriptInterfaces(tsContract);

        var csharpHostDerived = typeof(HonuaBridgeHostMessage)
            .GetCustomAttributes<JsonDerivedTypeAttribute>()
            .ToDictionary(attr => (string)attr.TypeDiscriminator!, attr => attr.DerivedType);
        Assert.Equal(
            csharpHostDerived.Keys.OrderBy(k => k, StringComparer.Ordinal),
            tsHostVariants.Keys.OrderBy(k => k, StringComparer.Ordinal));

        foreach (var (discriminator, derivedType) in csharpHostDerived)
        {
            var expectedProps = GetCamelCasePropertyNames(derivedType);
            expectedProps.Add("type");

            var actualProps = ResolveTypeScriptVariantProperties(tsHostVariants[discriminator], tsInterfaces);
            Assert.Equal(
                expectedProps.OrderBy(p => p, StringComparer.Ordinal),
                actualProps.OrderBy(p => p, StringComparer.Ordinal));

            if (!string.Equals(discriminator, "init", StringComparison.Ordinal))
            {
                Assert.Contains($"case '{discriminator}':", tsBridge, StringComparison.Ordinal);
            }
            else
            {
                Assert.Contains("message.type === 'init'", tsBridge, StringComparison.Ordinal);
                Assert.Contains("message.showUserLocation", tsBridge, StringComparison.Ordinal);
                Assert.Contains("message.trackingMode", tsBridge, StringComparison.Ordinal);
            }
        }

        var csharpClientDerived = typeof(HonuaBridgeClientMessage)
            .GetCustomAttributes<JsonDerivedTypeAttribute>()
            .ToDictionary(attr => (string)attr.TypeDiscriminator!, attr => attr.DerivedType);
        Assert.Equal(
            csharpClientDerived.Keys.OrderBy(k => k, StringComparer.Ordinal),
            tsClientVariants.Keys.OrderBy(k => k, StringComparer.Ordinal));

        foreach (var (discriminator, derivedType) in csharpClientDerived)
        {
            var expectedProps = GetCamelCasePropertyNames(derivedType);
            expectedProps.Add("type");

            var actualProps = ResolveTypeScriptVariantProperties(tsClientVariants[discriminator], tsInterfaces);
            Assert.Equal(
                expectedProps.OrderBy(p => p, StringComparer.Ordinal),
                actualProps.OrderBy(p => p, StringComparer.Ordinal));
        }
    }

    private static HashSet<string> GetCamelCasePropertyNames(Type type)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var prop in type.GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            names.Add(JsonNamingPolicy.CamelCase.ConvertName(prop.Name));
        }

        return names;
    }

    private static Dictionary<string, HashSet<string>> ParseTypeScriptInterfaces(string tsSource)
    {
        var interfaces = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        var regex = new Regex(@"(?:export\s+)?interface\s+(\w+)(?:<\w+>)?(?:\s+extends\s+(\w+))?\s*\{([^}]*)\}", RegexOptions.Multiline);
        foreach (Match match in regex.Matches(tsSource))
        {
            var name = match.Groups[1].Value;
            var baseName = match.Groups[2].Success ? match.Groups[2].Value : null;
            var props = ExtractObjectLiteralPropertyNames(match.Groups[3].Value);
            if (baseName is not null && interfaces.TryGetValue(baseName, out var baseProps))
            {
                props.UnionWith(baseProps);
            }

            interfaces[name] = props;
        }

        return interfaces;
    }

    private static Dictionary<string, string> ParseTypeScriptUnionVariants(string tsSource, string typeName)
    {
        var match = Regex.Match(
            tsSource,
            $@"export\s+type\s+{Regex.Escape(typeName)}\s*=\s*\{{[^}}]*\}}\s*&\s*\(([\s\S]*?)\n\);",
            RegexOptions.Multiline);
        Assert.True(match.Success, $"Could not locate export type {typeName} in map-bridge-contract.ts.");

        var variants = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var rawLine in match.Groups[1].Value.Split('\n'))
        {
            var line = rawLine.Trim();
            if (!line.StartsWith('|', StringComparison.Ordinal))
            {
                continue;
            }

            var typeMatch = Regex.Match(line, @"type:\s*'([^']+)'");
            Assert.True(typeMatch.Success, $"Missing literal type discriminator in {typeName} variant: {line}");
            variants[typeMatch.Groups[1].Value] = line[1..].Trim();
        }

        return variants;
    }

    private static HashSet<string> ResolveTypeScriptVariantProperties(
        string variantExpression,
        IReadOnlyDictionary<string, HashSet<string>> interfaces)
    {
        var props = new HashSet<string>(StringComparer.Ordinal) { "v" };
        foreach (var rawPart in variantExpression.Split('&'))
        {
            var part = rawPart.Trim();
            if (part.StartsWith('{') && part.EndsWith('}'))
            {
                props.UnionWith(ExtractObjectLiteralPropertyNames(part[1..^1]));
                continue;
            }

            var genericMatch = Regex.Match(part, @"^(?:Partial|Diff)<(\w+)>$");
            if (genericMatch.Success)
            {
                var argName = genericMatch.Groups[1].Value;
                if (part.StartsWith("Diff<", StringComparison.Ordinal))
                {
                    props.UnionWith(interfaces["Diff"]);
                }
                else if (interfaces.TryGetValue(argName, out var partialProps))
                {
                    props.UnionWith(partialProps);
                }

                continue;
            }

            if (interfaces.TryGetValue(part, out var namedProps))
            {
                props.UnionWith(namedProps);
            }
        }

        return props;
    }

    private static HashSet<string> ExtractObjectLiteralPropertyNames(string body)
    {
        var props = new HashSet<string>(StringComparer.Ordinal);
        foreach (Match propMatch in Regex.Matches(body, @"(?:^|[;{,])\s*(\w+)\??\s*:", RegexOptions.Multiline))
        {
            props.Add(propMatch.Groups[1].Value);
        }

        return props;
    }

    private static string FindRepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            if (File.Exists(Path.Combine(directory.FullName, "AGENTS.md")) &&
                Directory.Exists(Path.Combine(directory.FullName, "src", "Honua.Mobile.MapHost")))
            {
                return directory.FullName;
            }

            directory = directory.Parent;
        }

        throw new InvalidOperationException("Could not locate repository root from test output directory.");
    }
}
