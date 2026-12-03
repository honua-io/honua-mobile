// Copyright (c) Honua, Inc. and contributors.
// Licensed under the Apache License, Version 2.0. See the LICENSE file in the repository root.

using System.Reflection;
using System.Text.RegularExpressions;
using Honua.Mobile.Maui.Annotations;
using Honua.Mobile.Maui.Maps;
using Honua.Mobile.Offline.GeoPackage;
using Honua.Mobile.Sdk;
using Honua.Sdk.Abstractions.Features;
using Honua.Sdk.Geometry;
using Honua.Sdk.Offline;
using Honua.Sdk.Scenes;

namespace Honua.Mobile.Maui.Maps.Tests;

public sealed class AdvancedFeaturesDocsAccuracyTests
{
    [Fact]
    public void AdvancedFeaturesGuide_ReferencesOnlyShippedHonuaTypes()
    {
        var repoRoot = FindRepositoryRoot();
        var guidePath = Path.Combine(repoRoot, "docs", "guides", "advanced-features.md");
        var markdown = File.ReadAllText(guidePath);

        Assembly[] assemblies =
        [
            typeof(HonuaMobileClient).Assembly,
            typeof(GeoPackageSyncStore).Assembly,
            typeof(HonuaAnnotation).Assembly,
            typeof(HonuaMapController).Assembly,
            typeof(FeatureRecord).Assembly,
            typeof(HonuaSpatialReference).Assembly,
            typeof(OfflineSyncEngine).Assembly,
            typeof(HonuaSceneClient).Assembly,
        ];

        var exportedTypeNames = assemblies
            .SelectMany(a => a.GetExportedTypes())
            .Select(t => t.Name.Split('`')[0])
            .ToHashSet(StringComparer.Ordinal);

        var exportedNamespaces = assemblies
            .SelectMany(a => a.GetExportedTypes())
            .Select(t => t.Namespace)
            .Where(ns => !string.IsNullOrWhiteSpace(ns))
            .ToHashSet(StringComparer.Ordinal);

        // Every inline backticked Honua.* namespace or qualified Honua.* type in the guide must exist.
        foreach (Match match in Regex.Matches(markdown, @"`(Honua(?:\.[A-Za-z0-9_]+)+)`"))
        {
            var token = match.Groups[1].Value;
            if (token.EndsWith(".*", StringComparison.Ordinal))
            {
                continue;
            }

            var isNamespace = exportedNamespaces.Contains(token);
            var lastSegment = token.Split('.')[^1];
            var isType = exportedTypeNames.Contains(lastSegment);
            Assert.True(
                isNamespace || isType,
                $"docs/guides/advanced-features.md references '{token}', which does not exist in shipped Honua assemblies.");
        }

        // Explicitly assert none of the historical phantom types remain in advanced-features.md.
        string[] forbiddenPhantomTypes =
        [
            "ICustomLayerRenderer",
            "HeatmapLayerRenderer",
            "ISymbolRenderer",
            "IARSession",
            "ARObject",
            "IElevationService",
            "ISyncStrategy",
            "AdvancedConflictResolver",
            "ConflictContext",
            "UserBehaviorTracker",
            "PredictedArea",
            "AdaptiveQualityManager",
            "QualitySettings",
            "ITelemetryService",
            "IExternalDataClient",
        ];

        foreach (var phantom in forbiddenPhantomTypes)
        {
            Assert.DoesNotContain(phantom, markdown, StringComparison.Ordinal);
        }
    }

    private static string FindRepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            if (File.Exists(Path.Combine(directory.FullName, "AGENTS.md")) &&
                Directory.Exists(Path.Combine(directory.FullName, "docs", "guides")))
            {
                return directory.FullName;
            }

            directory = directory.Parent;
        }

        throw new InvalidOperationException("Could not locate repository root from test output directory.");
    }
}
