// Copyright (c) Honua, Inc. and contributors.
// Licensed under the Apache License, Version 2.0. See the LICENSE file in the repository root.

using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Text.RegularExpressions;
using Honua.Mobile.Offline.Sync;

namespace Honua.Mobile.Maui.Maps.Tests;

/// <summary>
/// Reads the README files and every page in docs, except design studies of types that do not exist yet, and reports names that no built or referenced assembly declares.
/// </summary>
public sealed partial class GuideDocsAccuracyTests
{
    private static readonly ApiNames Api = ApiNames.FromReferencedAssemblies();
    private static readonly HashSet<string> BuildProperties = ReadBuildProperties();

    public static TheoryData<string> Guides
    {
        get
        {
            var data = new TheoryData<string>();
            var root = FindRepositoryRoot();
            var pages = Directory.EnumerateFiles(Path.Combine(root, "docs"), "*.md", SearchOption.AllDirectories)
                .Where(path => !Path.GetRelativePath(root, path).StartsWith(Path.Combine("docs", "spikes"), StringComparison.Ordinal))
                .Append(Path.Combine(root, "README.md"))
                .Append(Path.Combine(root, "templates", "honua-fieldcollector", "README.md"));
            foreach (var page in pages.Select(path => Path.GetRelativePath(root, path).Replace('\\', '/')).Order(StringComparer.Ordinal))
            {
                data.Add(page);
            }

            return data;
        }
    }

    private static string ReadPage(string page)
        => File.ReadAllText(Path.Combine(FindRepositoryRoot(), page));

    [Theory]
    [MemberData(nameof(Guides))]
    public void Guide_UsesOnlyNamesThatExist(string guide)
    {
        var missing = FindMissingNames(ReadPage(guide));

        Assert.True(missing.Count == 0, $"{guide} uses names that do not exist: {string.Join(", ", missing)}");
    }

    [Theory]
    [MemberData(nameof(Guides))]
    public void Guide_QualifiedHonuaNamesExist(string guide)
    {
        var markdown = ReadPage(guide);
        var missing = Names(QualifiedHonuaName(), markdown)
            .Where(name => !Api.Namespaces.Contains(name) && !Api.Types.Contains(name.Split('.')[^1]) && !IsTelemetrySource(name) && !IsInRepository(name))
            .Distinct(StringComparer.Ordinal)
            .ToArray();

        Assert.True(missing.Length == 0, $"{guide} names {string.Join(", ", missing)}, which do not exist.");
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
            ReadPage("docs/guides/advanced-features.md"),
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
    [InlineData("`HonuaMobileClient.SyncCompleted` belongs to another type.", "HonuaMobileClient.SyncCompleted")]
    [InlineData("Place a `HonuaImaginaryForm` on the page.", "HonuaImaginaryForm")]
    [InlineData("Call `HonuaImaginaryForm.Submit`.", "HonuaImaginaryForm")]
    [InlineData("Place an `ImaginaryFormView` on the page.", "ImaginaryFormView")]
    [InlineData("Read `HonuaMobileClient.Imaginary.Deep`.", "HonuaMobileClient.Imaginary")]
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

    [Theory]
    [InlineData("`BackgroundSyncOrchestrator.SyncCompleted`")]
    [InlineData("`HonuaMapView.IsVisible` is a member of a base type.")]
    [InlineData("`Permissions.LocationWhenInUse` is a nested type.")]
    public void ExistingMember_IsAccepted(string markdown)
        => Assert.Empty(FindMissingNames(markdown));

    private static IReadOnlyCollection<string> FindMissingNames(string markdown)
    {
        var missing = new SortedSet<string>(StringComparer.Ordinal);
        var allCode = string.Concat(CodeBlock().Matches(markdown).Select(block => block.Groups["code"].Value));
        var declaredTypes = new[] { TypeDeclaration(), UsingAlias(), NamedElement() }
            .SelectMany(pattern => Names(pattern, allCode))
            .Append("App")
            .ToHashSet(StringComparer.Ordinal);
        foreach (Match block in CodeBlock().Matches(markdown))
        {
            var code = block.Groups["code"].Value;
            if (block.Groups["language"].Value is "xml" or "xaml")
            {
                missing.UnionWith(Names(HonuaControl(), code).Where(name => !Api.Types.Contains(name)));
                continue;
            }

            code = CommentOrString().Replace(code, "\"\"");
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
            .Where(match => Api.Types.Contains(match.Groups["type"].Value) && !Api.HasMember(match.Groups["type"].Value, match.Groups["member"].Value))
            .Select(match => $"{match.Groups["type"].Value}.{match.Groups["member"].Value}"));
        missing.UnionWith(Names(InlineTypeName(), markdown).Where(name => !Api.Types.Contains(name) && !Api.Members.Contains(name) && !BuildProperties.Contains(name)));
        return missing;
    }

    private static bool IsTelemetrySource(string name)
        => name is MobileSyncTelemetry.ActivitySourceName or MobileSyncTelemetry.MeterName;

    private static bool IsInRepository(string name)
        => new[] { ".", "src", "tests", "apps", "tools" }.Any(directory => Path.Exists(Path.Combine(FindRepositoryRoot(), directory, name)));

    private static HashSet<string> ReadBuildProperties()
    {
        var root = FindRepositoryRoot();
        return new[] { "*.props", "*.csproj" }
            .SelectMany(pattern => new[] { root, Path.Combine(root, "build"), Path.Combine(root, "apps", "Honua.Mobile.App") }
                .SelectMany(directory => Directory.EnumerateFiles(directory, pattern)))
            .SelectMany(file => Names(BuildProperty(), File.ReadAllText(file)))
            .ToHashSet(StringComparer.Ordinal);
    }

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

    [GeneratedRegex(@"`(?<type>[A-Z]\w*)\.(?<member>[A-Z]\w*)(?!\w|\.[a-z])")]
    private static partial Regex InlineMember();

    [GeneratedRegex(@"`(?<name>I?Honua[A-Z]\w*|[A-Z]\w*(?:Indicator|View))(?=`|\.[A-Z])")]
    private static partial Regex InlineTypeName();

    [GeneratedRegex(@"<honua:(?<name>\w+)")]
    private static partial Regex HonuaControl();

    [GeneratedRegex(@"^\s*using\s+(?:static\s+)?(?<name>Honua[\w.]*)\s*;", RegexOptions.Multiline)]
    private static partial Regex HonuaNamespace();

    [GeneratedRegex(@"\b(?:class|record|struct|interface|enum)\s+(?:class\s+|struct\s+)?(?<name>[A-Z]\w*)(?:<(?<name>\w+)>)?")]
    private static partial Regex TypeDeclaration();

    [GeneratedRegex(@"^\s*using\s+(?<name>\w+)\s*=", RegexOptions.Multiline)]
    private static partial Regex UsingAlias();

    [GeneratedRegex(@"\bx:(?:Name=""|Class=""[\w.]*\.)(?<name>\w+)")]
    private static partial Regex NamedElement();

    [GeneratedRegex(@"[<(](?<name>Honua\w+)")]
    private static partial Regex BuildProperty();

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
        private readonly Dictionary<string, HashSet<string>> _membersByType = new(StringComparer.Ordinal);
        private readonly Dictionary<string, HashSet<string>> _baseTypes = new(StringComparer.Ordinal);

        /// <summary>Whether a type with this name declares or inherits the member.</summary>
        public bool HasMember(string type, string member)
        {
            var visited = new HashSet<string>(StringComparer.Ordinal);
            var pending = new Stack<string>([type]);
            while (pending.TryPop(out var current))
            {
                if (_membersByType.GetValueOrDefault(current)?.Contains(member) == true)
                {
                    return true;
                }

                if (visited.Add(current))
                {
                    foreach (var baseType in _baseTypes.GetValueOrDefault(current) ?? [])
                    {
                        pending.Push(baseType);
                    }
                }
            }

            return false;
        }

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

                var name = ReadName(metadata, type.Name);
                Types.Add(name);
                Namespaces.Add(metadata.GetString(type.Namespace));
                var members = ReadMembers(metadata, type).ToArray();
                Members.UnionWith(members);
                AddTo(_membersByType, name, members);
                AddTo(
                    _baseTypes,
                    name,
                    type.GetInterfaceImplementations()
                        .Select(handle => metadata.GetInterfaceImplementation(handle).Interface)
                        .Append(type.BaseType)
                        .Where(handle => !handle.IsNil)
                        .Select(handle => ReadTypeName(metadata, handle)));
                if (type.GetDeclaringType() is { IsNil: false } declaringType)
                {
                    AddTo(_membersByType, ReadName(metadata, metadata.GetTypeDefinition(declaringType).Name), [name]);
                }
            }
        }

        private static IEnumerable<string> ReadMembers(MetadataReader metadata, TypeDefinition type)
            => type.GetMethods()
                .Select(metadata.GetMethodDefinition)
                .Where(method => (method.Attributes & MethodAttributes.MemberAccessMask) is MethodAttributes.Public or MethodAttributes.Family)
                .Select(method => metadata.GetString(method.Name))
                .Concat(type.GetProperties().Select(handle => metadata.GetString(metadata.GetPropertyDefinition(handle).Name)))
                .Concat(type.GetEvents().Select(handle => metadata.GetString(metadata.GetEventDefinition(handle).Name)))
                .Concat(type.GetFields()
                    .Select(metadata.GetFieldDefinition)
                    .Where(field => (field.Attributes & FieldAttributes.FieldAccessMask) is FieldAttributes.Public)
                    .Select(field => metadata.GetString(field.Name)));

        private static string ReadTypeName(MetadataReader metadata, EntityHandle type)
        {
            switch (type.Kind)
            {
                case HandleKind.TypeDefinition:
                    return ReadName(metadata, metadata.GetTypeDefinition((TypeDefinitionHandle)type).Name);
                case HandleKind.TypeReference:
                    return ReadName(metadata, metadata.GetTypeReference((TypeReferenceHandle)type).Name);
                default:
                    var signature = metadata.GetBlobReader(metadata.GetTypeSpecification((TypeSpecificationHandle)type).Signature);
                    return signature.ReadSignatureTypeCode() == SignatureTypeCode.GenericTypeInstance && signature.ReadByte() != 0
                        ? ReadTypeName(metadata, signature.ReadTypeHandle())
                        : string.Empty;
            }
        }

        private static string ReadName(MetadataReader metadata, StringHandle name)
            => metadata.GetString(name).Split('`')[0];

        private static void AddTo(Dictionary<string, HashSet<string>> namesByType, string type, IEnumerable<string> names)
        {
            if (!namesByType.TryGetValue(type, out var known))
            {
                namesByType[type] = known = new HashSet<string>(StringComparer.Ordinal);
            }

            known.UnionWith(names);
        }
    }
}
