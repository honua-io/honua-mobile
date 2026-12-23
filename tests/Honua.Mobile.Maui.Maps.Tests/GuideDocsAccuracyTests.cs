// Copyright (c) Honua, Inc. and contributors.
// Licensed under the Apache License, Version 2.0. See the LICENSE file in the repository root.

using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Text.RegularExpressions;
using Honua.Mobile.Offline.Sync;

namespace Honua.Mobile.Maui.Maps.Tests;

/// <summary>
/// Reads every guide and reports names that no built or referenced assembly declares.
/// </summary>
public sealed partial class GuideDocsAccuracyTests
{
    private static readonly ApiNames Api = ApiNames.FromReferencedAssemblies();

    public static TheoryData<string> Guides
    {
        get
        {
            var data = new TheoryData<string>();
            foreach (var path in Directory.EnumerateFiles(GuidesDirectory, "*.md").Order(StringComparer.Ordinal))
            {
                data.Add(Path.GetFileName(path));
            }

            return data;
        }
    }

    private static string GuidesDirectory
        => Path.Combine(FindRepositoryRoot(), "docs", "guides");

    [Theory]
    [MemberData(nameof(Guides))]
    public void Guide_UsesOnlyNamesThatExist(string guide)
    {
        var missing = FindMissingNames(File.ReadAllText(Path.Combine(GuidesDirectory, guide)));

        Assert.True(missing.Count == 0, $"docs/guides/{guide} uses names that do not exist: {string.Join(", ", missing)}");
    }

    [Theory]
    [MemberData(nameof(Guides))]
    public void Guide_QualifiedHonuaNamesExist(string guide)
    {
        var markdown = File.ReadAllText(Path.Combine(GuidesDirectory, guide));
        var missing = Names(QualifiedHonuaName(), markdown)
            .Where(name => !Api.Namespaces.Contains(name) && !Api.Types.Contains(name.Split('.')[^1]) && !IsTelemetrySource(name) && !IsInRepository(name))
            .Distinct(StringComparer.Ordinal)
            .ToArray();

        Assert.True(missing.Length == 0, $"docs/guides/{guide} names {string.Join(", ", missing)}, which do not exist.");
    }

    [Theory]
    [InlineData("ICustomLayerRenderer")]
    [InlineData("HeatmapLayerRenderer")]
    [InlineData("ISymbolRenderer")]
    [InlineData("IARSession")]
    [InlineData("ARObject")]
    [InlineData("IElevationService")]
    [InlineData("ISyncStrategy")]
    [InlineData("AdvancedConflictResolver")]
    [InlineData("ConflictContext")]
    [InlineData("UserBehaviorTracker")]
    [InlineData("PredictedArea")]
    [InlineData("AdaptiveQualityManager")]
    [InlineData("QualitySettings")]
    [InlineData("ITelemetryService")]
    [InlineData("IExternalDataClient")]
    public void AdvancedFeaturesGuide_DoesNotNameTypesThatNeverShipped(string typeName)
        => Assert.DoesNotContain(
            typeName,
            File.ReadAllText(Path.Combine(GuidesDirectory, "advanced-features.md")),
            StringComparison.Ordinal);

    [Theory]
    [InlineData("```csharp\nvar client = new HonuaImaginaryClient();\n```", "HonuaImaginaryClient")]
    [InlineData("```csharp\nHonuaImaginaryResult result = await Load();\n```", "HonuaImaginaryResult")]
    [InlineData("```csharp\nservices.AddSingleton<HonuaImaginaryService>();\n```", "HonuaImaginaryService")]
    [InlineData("```csharp\nHonuaImaginaryPinning.Create();\n```", "HonuaImaginaryPinning")]
    [InlineData("```csharp\nawait client.RepairImaginaryDatabaseAsync();\n```", "RepairImaginaryDatabaseAsync()")]
    [InlineData("```csharp\nusing Honua.Imaginary;\n```", "Honua.Imaginary")]
    [InlineData("```xml\n<honua:HonuaImaginaryView />\n```", "HonuaImaginaryView")]
    [InlineData("Subscribe to `BackgroundSyncOrchestrator.ImaginaryEvent`.", "BackgroundSyncOrchestrator.ImaginaryEvent")]
    public void MissingName_IsReported(string markdown, string expected)
        => Assert.Contains(expected, FindMissingNames(markdown));

    [Fact]
    public void ExistingAndLocallyDeclaredNames_AreAccepted()
        => Assert.Empty(FindMissingNames("""
            ```csharp
            using Honua.Mobile.Sdk;
            var options = new HonuaMobileClientOptions { BaseUri = new Uri("https://honua.example.com") };
            var client = new HonuaMobileClient(options); // HonuaImaginaryClient.Create() in a comment
            var catalog = new SiteCatalog();
            catalog.LoadSites();
            public sealed class SiteCatalog
            {
                public void LoadSites() => Console.WriteLine("HonuaImaginaryClient.Create()");
            }
            ```
            """));

    private static IReadOnlyCollection<string> FindMissingNames(string markdown)
    {
        var missing = new SortedSet<string>(StringComparer.Ordinal);
        foreach (Match block in CodeBlock().Matches(markdown))
        {
            var code = block.Groups["code"].Value;
            if (block.Groups["language"].Value is "xml" or "xaml")
            {
                missing.UnionWith(Names(HonuaControl(), code).Where(name => !Api.Types.Contains(name)));
                continue;
            }

            code = CommentOrString().Replace(code, "\"\"");
            var declaredTypes = Names(TypeDeclaration(), code).Concat(Names(UsingAlias(), code)).ToHashSet(StringComparer.Ordinal);
            var declaredMethods = Names(MethodDeclaration(), code).ToHashSet(StringComparer.Ordinal);

            missing.UnionWith(Names(HonuaNamespace(), code).Where(name => !Api.Namespaces.Contains(name)));
            missing.UnionWith(Names(TypeUse(), code)
                .Select(name => name.Split('.')[^1])
                .Where(name => !declaredTypes.Contains(name) && !Api.Types.Contains(name)));
            missing.UnionWith(Names(StaticUse(), code)
                .Where(name => !declaredTypes.Contains(name) && !Api.Types.Contains(name) && !Api.Members.Contains(name) && !Api.IsNamespaceRoot(name)));
            missing.UnionWith(Names(MethodCall(), code)
                .Where(name => !declaredMethods.Contains(name) && !Api.Members.Contains(name) && !Api.Types.Contains(name))
                .Select(name => name + "()"));
        }

        missing.UnionWith(InlineMember().Matches(markdown)
            .Where(match => Api.Types.Contains(match.Groups["type"].Value) && !Api.Members.Contains(match.Groups["member"].Value))
            .Select(match => $"{match.Groups["type"].Value}.{match.Groups["member"].Value}"));
        return missing;
    }

    private static bool IsTelemetrySource(string name)
        => name is MobileSyncTelemetry.ActivitySourceName or MobileSyncTelemetry.MeterName;

    private static bool IsInRepository(string name)
        => new[] { ".", "src", "tests", "apps", "tools" }.Any(directory => Path.Exists(Path.Combine(FindRepositoryRoot(), directory, name)));

    private static string FindRepositoryRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "AGENTS.md")) &&
                Directory.Exists(Path.Combine(directory.FullName, "docs", "guides")))
            {
                return directory.FullName;
            }
        }

        throw new InvalidOperationException("Could not locate repository root from test output directory.");
    }

    private static IEnumerable<string> Names(Regex pattern, string code)
        => pattern.Matches(code).SelectMany(match => match.Groups["name"].Captures).Select(capture => capture.Value);

    [GeneratedRegex(@"^[ \t]*```(?<language>csharp|cs|xml|xaml)[^\n]*\n(?<code>.*?)^[ \t]*```", RegexOptions.Singleline | RegexOptions.Multiline)]
    private static partial Regex CodeBlock();

    [GeneratedRegex("""//[^\n]*|/\*.*?\*/|\"{3}.*?\"{3}|[$@]*"(?:\\.|[^"\\\n])*"|'(?:\\.|[^'\\\n])'""", RegexOptions.Singleline)]
    private static partial Regex CommentOrString();

    [GeneratedRegex(@"`(?<name>Honua(?:\.[A-Za-z0-9_]+)+)`")]
    private static partial Regex QualifiedHonuaName();

    [GeneratedRegex(@"`(?<type>[A-Z]\w*)\.(?<member>[A-Z]\w*)(?![\w.])")]
    private static partial Regex InlineMember();

    [GeneratedRegex(@"<honua:(?<name>\w+)")]
    private static partial Regex HonuaControl();

    [GeneratedRegex(@"^\s*using\s+(?:static\s+)?(?<name>Honua[\w.]*)\s*;", RegexOptions.Multiline)]
    private static partial Regex HonuaNamespace();

    [GeneratedRegex(@"\b(?:class|record|struct|interface|enum)\s+(?:class\s+|struct\s+)?(?<name>[A-Z]\w*)(?:<(?<name>\w+)>)?")]
    private static partial Regex TypeDeclaration();

    [GeneratedRegex(@"^\s*using\s+(?<name>\w+)\s*=", RegexOptions.Multiline)]
    private static partial Regex UsingAlias();

    [GeneratedRegex(@"[\w>\]?]\s+(?<name>[A-Z]\w*)(?:<\w+>)?\s*\([^;{]*?\)\s*(?:where[^{]*)?(?:=>|\{)")]
    private static partial Regex MethodDeclaration();

    [GeneratedRegex("""
        \bnew\s+(?<name>[A-Z][\w.]*)
        | <(?<name>[A-Z][\w.]*)\??(?:\[\])?(?:,\s*(?<name>[A-Z][\w.]*)\??)*>
        | \btypeof\((?<name>[A-Z][\w.]*)
        | (?<![\w.])(?<name>[A-Z][\w.]*)(?:<[\w<>,.?\s\[\]]*>)?(?:\[\])?\??\s+[a-z_]\w*\s*(?:=(?!=)|;|,|\)|\bin\b|\{)
        | \bcatch\s*\((?<name>[A-Z][\w.]*)
        | \bclass\s+\w+(?:\([^)]*\))?\s*:\s*(?<name>[A-Z][\w.]*)(?:,\s*(?<name>[A-Z][\w.]*))*
        """, RegexOptions.IgnorePatternWhitespace)]
    private static partial Regex TypeUse();

    [GeneratedRegex(@"(?<![\w.])(?<name>[A-Z]\w*)\.[A-Z]")]
    private static partial Regex StaticUse();

    [GeneratedRegex(@"\.(?<name>[A-Z]\w*)(?:<[^()\n]*>)?\(")]
    private static partial Regex MethodCall();

    private sealed record ApiNames(HashSet<string> Types, HashSet<string> Members, HashSet<string> Namespaces)
    {
        public bool IsNamespaceRoot(string name)
            => Namespaces.Any(ns => ns == name || ns.StartsWith(name + ".", StringComparison.Ordinal));

        public static ApiNames FromReferencedAssemblies()
        {
            var api = new ApiNames([], [], []);
            var paths = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator);
            foreach (var path in paths.Where(path => Path.GetFileName(path) is var name && !name.Contains("Tests", StringComparison.Ordinal)))
            {
                api.AddPublicNames(path);
            }

            return api;
        }

        private void AddPublicNames(string path)
        {
            using var file = File.OpenRead(path);
            using var image = new PEReader(file);
            if (!image.HasMetadata)
            {
                return;
            }

            var metadata = image.GetMetadataReader();
            foreach (var type in metadata.TypeDefinitions.Select(metadata.GetTypeDefinition))
            {
                if ((type.Attributes & TypeAttributes.VisibilityMask) is not (TypeAttributes.Public or TypeAttributes.NestedPublic))
                {
                    continue;
                }

                Types.Add(metadata.GetString(type.Name).Split('`')[0]);
                Namespaces.Add(metadata.GetString(type.Namespace));
                Members.UnionWith(type.GetMethods()
                    .Select(metadata.GetMethodDefinition)
                    .Where(method => (method.Attributes & MethodAttributes.MemberAccessMask) is MethodAttributes.Public or MethodAttributes.Family)
                    .Select(method => metadata.GetString(method.Name)));
                Members.UnionWith(type.GetProperties().Select(handle => metadata.GetString(metadata.GetPropertyDefinition(handle).Name)));
                Members.UnionWith(type.GetEvents().Select(handle => metadata.GetString(metadata.GetEventDefinition(handle).Name)));
                Members.UnionWith(type.GetFields()
                    .Select(metadata.GetFieldDefinition)
                    .Where(field => (field.Attributes & FieldAttributes.FieldAccessMask) is FieldAttributes.Public)
                    .Select(field => metadata.GetString(field.Name)));
            }
        }
    }
}
