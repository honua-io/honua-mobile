using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace Honua.Mobile.Smoke.Tests;

public sealed partial class RepoScaffoldingGateTests
{
    private static readonly string[] MobilePackageProjects =
    [
        "src/Honua.Mobile.Sdk/Honua.Mobile.Sdk.csproj",
        "src/Honua.Mobile.Offline/Honua.Mobile.Offline.csproj",
        "src/Honua.Mobile.Maui/Honua.Mobile.Maui.csproj",
    ];

    [Fact]
    public void Repository_OffersNoSourceRewriteTool()
    {
        var root = RepositoryRoot.Path;
        string[] maintainedFolders = ["apps", "docs", "examples", "quality", "scripts", "src", "templates", "tests", "tools", ".github"];
        string[] textExtensions = [".csproj", ".json", ".md", ".props", ".sh", ".sln", ".targets", ".yml"];
        string[] generatedFolders = ["bin", "obj", "node_modules", "worktrees"];

        var mentions = Directory.EnumerateFiles(root)
            .Concat(maintainedFolders.Select(folder => Path.Combine(root, folder)).Where(Directory.Exists)
                .SelectMany(folder => Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories)))
            .Where(file => textExtensions.Contains(Path.GetExtension(file)))
            .Select(file => Path.GetRelativePath(root, file))
            .Where(file => !file.Split(Path.DirectorySeparatorChar).Intersect(generatedFolders).Any())
            .Where(file => Regex.IsMatch(File.ReadAllText(Path.Combine(root, file)), @"honua[.-]migrate|codemod", RegexOptions.IgnoreCase));

        Assert.Empty(mentions);
    }

    /// <summary>The failure names only files, so that a real address does not reach a public log.</summary>
    [Fact]
    public void SampleAndMockFiles_UseOnlyReservedExampleDomainsInEmailAddresses()
    {
        var root = RepositoryRoot.Path;
        string[] sampleFolders = ["examples", "templates", "tests/fixtures", "tests/seed", "tests/Honua.Mobile.Sdk.Tests/Fixtures", "contracts/fixtures"];
        string[] textExtensions = [".cs", ".html", ".json", ".md", ".sql", ".svg", ".txt", ".xaml", ".xml"];
        const string emailOutsideReservedDomains =
            @"[\w.%+-]+@(?!(?:[\w-]+\.)*(?:example\.(?:com|net|org)|example|invalid|localhost|test)\b(?![.-]\w))[A-Za-z0-9-]+(?:\.[A-Za-z0-9-]+)*\.[A-Za-z]{2,}";

        var files = sampleFolders.Select(folder => Path.Combine(root, folder))
            .SelectMany(folder => Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories))
            .Where(file => textExtensions.Contains(Path.GetExtension(file)))
            .ToArray();
        var violations = files
            .Where(file => Regex.IsMatch(File.ReadAllText(file), emailOutsideReservedDomains, RegexOptions.IgnoreCase))
            .Select(file => Path.GetRelativePath(root, file));

        Assert.Contains(files, file => file.EndsWith("mobile-offline-demo-v1.sql", StringComparison.Ordinal));
        Assert.Empty(violations);
    }

    [Fact]
    public void DotNetPublishWorkflow_IsSignedTagOnlyAndPublicRestoreGated()
    {
        var root = RepositoryRoot.Path;
        var workflow = File.ReadAllText(Path.Combine(root, ".github", "workflows", "publish-dotnet-mobile.yml"));

        Assert.Contains("- \"mobile-dotnet-v*\"", workflow);
        Assert.Contains(".verification.verified", workflow);
        Assert.Contains("verify-remote honua-mobile", workflow);
        Assert.Contains("--target \"${TAG_TARGET}\"", workflow);
        Assert.Contains("Release tag changed after signature verification.", workflow);
        Assert.Contains("Require the checked-in packages to match the release", workflow);
        Assert.Contains("Block manual publishing outside signed releases", workflow);
        Assert.Contains("github.event.inputs.dry_run != 'true'", workflow);
        Assert.Contains("Mobile .NET packages publish only from signed mobile-dotnet-v* release tags", workflow);
        Assert.Contains("if: ${{ github.event_name == 'push' }}", workflow);
        Assert.Contains("environment: public-nuget", workflow);
        Assert.Contains("id-token: write", workflow);
        Assert.Contains("uses: NuGet/login@", workflow);
        Assert.Contains("NUGET_API_KEY: ${{ steps.nuget-login.outputs.NUGET_API_KEY }}", workflow);
        Assert.DoesNotContain("secrets.NUGET_API_KEY", workflow);
        Assert.Contains("https://api.nuget.org/v3/index.json", workflow);
        Assert.Contains("Create anonymous public NuGet configuration", workflow);
        Assert.Contains("Verify anonymous nuget.org restore", workflow);
        Assert.Contains("Attest NuGet package provenance", workflow);
        Assert.Contains("scripts/check-maps-package.py", workflow);
        Assert.Contains("Honua.Mobile.Maui.Maps", workflow);
        Assert.DoesNotContain("github-honua", workflow);
        Assert.DoesNotContain("packages: read", workflow);
        Assert.DoesNotContain("dotnet nuget push nupkgs/*.nupkg", workflow);
        Assert.DoesNotContain("--skip-duplicate", workflow);
        AssertActionsArePinned(workflow);

        foreach (var projectPath in MobilePackageProjects)
        {
            Assert.Contains(projectPath, workflow);
        }
    }

    [Fact]
    public void DotNetSigningWorkflow_UsesProtectedTrunkAndCandidateEvidence()
    {
        var root = RepositoryRoot.Path;
        var workflows = Path.Combine(root, ".github", "workflows");
        var signing = File.ReadAllText(Path.Combine(workflows, "sign-dotnet-mobile.yml"));
        var publish = File.ReadAllText(Path.Combine(workflows, "publish-dotnet-mobile.yml"));

        Assert.Contains("github.ref == 'refs/heads/trunk' && github.ref_protected", signing);
        Assert.Contains(".head_sha == $sha", signing);
        Assert.Contains("mobile-nuget-candidate-${CANDIDATE_RUN_ID}-${attempt}", signing);
        Assert.Contains("mobile-nuget-candidate-${{ github.run_id }}-${{ github.run_attempt }}", publish);
        Assert.Contains("permission-contents: write", signing);
        Assert.Contains("GH_TOKEN: ${{ steps.bot-token.outputs.token }}", signing);
        Assert.DoesNotContain("git push --force", signing);
        AssertActionsArePinned(signing);

        const string policyPin = @"repository: honua-io/honua-release\s+ref: ([0-9a-f]{40})";
        var signingPolicy = Regex.Match(signing, policyPin);
        var publishPolicy = Regex.Match(publish, policyPin);
        Assert.True(signingPolicy.Success && publishPolicy.Success);
        Assert.Equal(signingPolicy.Groups[1].Value, publishPolicy.Groups[1].Value);
    }

    [Fact]
    public void CiWorkflow_DefinesMobilePlatformSmokeMatrix()
    {
        var root = RepositoryRoot.Path;
        var workflow = File.ReadAllText(Path.Combine(root, ".github", "workflows", "ci.yml"));

        Assert.Contains("scripts/check-maps-package.py", workflow);
        Assert.Contains("scripts/validate-template.sh", workflow);
        Assert.Contains("scripts/run-windows-map-smoke.ps1", workflow);
        Assert.Contains("npm run test:browser", workflow);

        Assert.Contains("MAUI Android Build & Trim Smoke", workflow);
        Assert.Contains("dotnet workload install maui-android", workflow);
        Assert.Contains("--framework net11.0-android", workflow);
        Assert.Contains("Android trim smoke", workflow);
        Assert.Contains("/p:PublishTrimmed=true", workflow);
        Assert.Contains("/p:TrimMode=full", workflow);
        Assert.Contains("api-level: 33", workflow);
        Assert.Contains("reactivecircus/android-emulator-runner@v2", workflow);

        Assert.Contains("MAUI iOS Build & Simulator Smoke", workflow);
        Assert.Contains("Verify iOS 27+ simulator runtime", workflow);
        Assert.Contains("Verify iOS asset compiler", workflow);
        Assert.DoesNotContain("actool_available=false", workflow);
        Assert.DoesNotContain("skipping iOS app asset and publish smoke", workflow);
        Assert.Contains("iOS (2[7-9]|[3-9][0-9])", workflow);
        Assert.Contains("--framework net11.0-ios", workflow);
        Assert.Contains("scripts/with-scenario-server.sh scripts/run-ios-platform-smoke.sh", workflow);
        Assert.Contains("iOS trim and NativeAOT smoke", workflow);
        Assert.Contains("/p:PublishAot=true", workflow);
        Assert.Contains("/p:PublishAotUsingRuntimePack=true", workflow);

        Assert.Contains("honua-server/.github/actions/sdk-conformance@", workflow);
        Assert.Contains("scripts/run-android-platform-smoke.py", workflow);
    }

    [Theory]
    [InlineData("live-server=core")]
    [InlineData("planted-bugs=core")]
    [InlineData("maui-android=platform")]
    [InlineData("maui-ios=platform")]
    [InlineData("maui-windows=platform")]
    [InlineData("android-replica=platform")]
    [InlineData("ios-aot=packaging")]
    [InlineData("maps-package=packaging")]
    [InlineData("maps-windows-package=packaging")]
    public void RequiredGate_CoversEveryJob(string jobAndScope)
    {
        var workflow = File.ReadAllText(Path.Combine(RepositoryRoot.Path, ".github", "workflows", "ci.yml"));
        var gate = workflow[workflow.IndexOf("  ci-gate:", StringComparison.Ordinal)..];

        Assert.Contains("name: CI Gate", gate);
        Assert.Contains(jobAndScope, gate);
    }

    [Theory]
    [InlineData("ci.yml")]
    [InlineData("pr-validation.yml")]
    public void PullRequestJobs_NeverDependOnWhoOpenedThePullRequest(string name)
    {
        var workflow = File.ReadAllText(Path.Combine(RepositoryRoot.Path, ".github", "workflows", name));

        Assert.DoesNotContain("user.login", workflow);
        Assert.DoesNotContain("github.actor ==", workflow);
        Assert.DoesNotContain("github.actor !=", workflow);
        Assert.DoesNotContain("dependabot", workflow, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Tests_NeverReturnBeforeTheyAssert()
    {
        var root = Path.Combine(RepositoryRoot.Path, "tests");
        var silentPasses = Directory.EnumerateFiles(root, "*.cs", SearchOption.AllDirectories)
            .SelectMany(path => FindSilentPasses(File.ReadAllText(path)).Select(line => $"{Path.GetRelativePath(root, path)}:{line}"));

        Assert.Empty(silentPasses);
    }

    [Theory]
    [InlineData("if (!IsConfigured)\n        {\n            return;\n        }\n        Assert.True(Works());", 1)]
    [InlineData("if (!IsConfigured) return;\n        Assert.True(Works());", 1)]
    [InlineData("Assert.True(Works());\n        if (isOffline)\n        {\n            return;\n        }\n        Assert.True(Syncs());", 0)]
    [InlineData("Skip.IfNot(IsConfigured, \"No server\");\n        Assert.True(Works());", 0)]
    public void FindSilentPasses_FindsAReturnWithoutAnAssertion(string body, int count)
        => Assert.Equal(count, FindSilentPasses($"    [Fact]\n    public void Test()\n    {{\n        {body}\n    }}\n").Count());

    [Fact]
    public void Tests_ShareOneHttpStubOneRootHelperAndOneFeatureServer()
    {
        var root = Path.Combine(RepositoryRoot.Path, "tests");
        var copies = Directory.EnumerateFiles(root, "*.cs", SearchOption.AllDirectories)
            .Where(path => !path.Contains("Honua.Mobile.TestSupport", StringComparison.Ordinal))
            .Where(path => Path.GetFileName(path) != "RepoScaffoldingGateTests.cs")
            .SelectMany(path => SharedHelperCopyPattern().Matches(File.ReadAllText(path))
                .Select(copy => $"{Path.GetRelativePath(root, path)}: {copy.Value.Trim()}"));

        Assert.Empty(copies);
    }

    [Theory]
    [InlineData("private sealed class StubHandler : HttpMessageHandler", true)]
    [InlineData("private sealed class Answer(HttpStatusCode status) : HttpMessageHandler", true)]
    [InlineData("private static string FindRepositoryRoot()", true)]
    [InlineData("var directory = new DirectoryInfo(AppContext.BaseDirectory);", true)]
    [InlineData("var request = QueryFeaturesRequest.Parser.ParseFrom(body);", true)]
    [InlineData("private sealed class LoseReceipt() : DelegatingHandler(new HttpClientHandler())", false)]
    public void SharedHelperCopyPattern_FindsACopy(string code, bool isCopy)
        => Assert.Equal(isCopy, SharedHelperCopyPattern().IsMatch(code));

    [GeneratedRegex(@"class \w+(\([^\n]*\))? : HttpMessageHandler\b|string Find\w*Root\(|new DirectoryInfo\(AppContext\.BaseDirectory\)|QueryFeaturesRequest\.Parser")]
    private static partial Regex SharedHelperCopyPattern();

    /// <summary>Gives the line of every bare return that a test method can reach before its first assertion.</summary>
    private static IEnumerable<int> FindSilentPasses(string source)
        => TestMethodPattern().Matches(source)
            .Select(method => method.Groups["body"])
            .Select(body => (body.Index, Return: BareReturnPattern().Match(body.Value), Assertion: body.Value.IndexOf("Assert.", StringComparison.Ordinal)))
            .Where(found => found.Return.Success && (found.Assertion < 0 || found.Return.Index < found.Assertion))
            .Select(found => source[..(found.Index + found.Return.Index)].Count(character => character == '\n') + 1);

    [GeneratedRegex(@"^    \[(Skippable)?(Fact|Theory)[^\n]*\n(    \[[^\n]*\n)*    public [^\n]*(\n        [^\n]*)*\n    \{(?<body>.*?)^    \}", RegexOptions.Multiline | RegexOptions.Singleline)]
    private static partial Regex TestMethodPattern();

    [GeneratedRegex(@"\breturn;")]
    private static partial Regex BareReturnPattern();

    [Fact]
    public void SecurityAndDependencyAutomation_CoverDependabotAndTrivy()
    {
        var root = RepositoryRoot.Path;
        var dependabot = File.ReadAllText(Path.Combine(root, ".github", "dependabot.yml"));
        var ci = File.ReadAllText(Path.Combine(root, ".github", "workflows", "ci.yml"));

        Assert.Contains("package-ecosystem: \"nuget\"", dependabot);
        Assert.Contains("registries:", dependabot);
        Assert.Contains("github-honua", dependabot);
        Assert.Contains("package-ecosystem: \"npm\"", dependabot);
        Assert.Contains("directory: \"/src/Honua.Mobile.MapHost\"", dependabot);
        Assert.Contains("package-ecosystem: \"github-actions\"", dependabot);
        Assert.Contains("groups:", dependabot);

        Assert.Contains("aquasecurity/trivy-action@", ci);
        Assert.Contains("scan-type: fs", ci);
        Assert.Contains("format: sarif", ci);
        Assert.Contains("severity: CRITICAL,HIGH", ci);
        Assert.Contains("ignore-unfixed: true", ci);
        Assert.Contains("github/codeql-action/upload-sarif@", ci);
    }

    [Fact]
    public void ReadmeAndDocs_LinkServerRoadmapAndScaffoldingRunbook()
    {
        var root = RepositoryRoot.Path;
        var readme = File.ReadAllText(Path.Combine(root, "README.md"));
        var guideIndex = File.ReadAllText(Path.Combine(root, "docs", "guides", "README.md"));
        var runbook = File.ReadAllText(Path.Combine(root, "docs", "guides", "repo-scaffolding-gates.md"));

        Assert.Contains("[RELEASING.md](RELEASING.md)", readme);
        Assert.Contains("https://github.com/honua-io/honua-server)", readme);
        Assert.Contains("[SDK Contract Stability Roadmap](docs/guides/sdk-contract-stability.md)", readme);
        Assert.Contains("[Repo Scaffolding Gates](docs/guides/repo-scaffolding-gates.md)", readme);
        Assert.Contains("[Repo Scaffolding Gates](repo-scaffolding-gates.md)", guideIndex);
        Assert.Contains("honua-server #826", runbook);
        Assert.Contains("dotnet test tests/Honua.Mobile.Smoke.Tests/Honua.Mobile.Smoke.Tests.csproj --filter RepoScaffolding", runbook);
        Assert.Contains("bash scripts/verify-branch-protection.sh main", runbook);
    }

    [Fact]
    public void LicenseAndNugetPackageMetadata_AreReleaseReady()
    {
        var root = RepositoryRoot.Path;
        var license = File.ReadAllText(Path.Combine(root, "LICENSE"));

        Assert.Contains("Apache License", license);
        Assert.Contains("Version 2.0, January 2004", license);

        foreach (var projectPath in MobilePackageProjects.Append("src/Honua.Mobile.Maui.Maps/Honua.Mobile.Maui.Maps.csproj"))
        {
            var document = XDocument.Load(Path.Combine(root, projectPath));

            Assert.Equal(Path.GetFileNameWithoutExtension(projectPath), GetProperty(document, "PackageId"));
            Assert.Equal("Honua", GetProperty(document, "Authors"));
            Assert.Equal("Apache-2.0", GetProperty(document, "PackageLicenseExpression"));
            Assert.Equal("README.md", GetProperty(document, "PackageReadmeFile"));
            Assert.Equal("https://github.com/honua-io/honua-mobile", GetProperty(document, "PackageProjectUrl"));
            Assert.Equal("https://github.com/honua-io/honua-mobile", GetProperty(document, "RepositoryUrl"));
            Assert.Equal("git", GetProperty(document, "RepositoryType"));

            var description = GetProperty(document, "Description");
            Assert.False(string.IsNullOrWhiteSpace(description));

            var tags = GetProperty(document, "PackageTags");
            Assert.Contains("honua", tags);
            Assert.Contains("mobile", tags);

            var readme = document
                .Descendants("None")
                .SingleOrDefault(element =>
                    string.Equals(element.Attribute("Include")?.Value, @"..\..\README.md", StringComparison.Ordinal));
            Assert.NotNull(readme);
            Assert.Equal("true", readme.Attribute("Pack")?.Value);
            Assert.Equal(@"\", readme.Attribute("PackagePath")?.Value);
        }
    }

    [Fact]
    public void BranchProtectionVerification_IsDocumentedAndRunnable()
    {
        var root = RepositoryRoot.Path;
        var script = File.ReadAllText(Path.Combine(root, "scripts", "verify-branch-protection.sh"));
        var ci = File.ReadAllText(Path.Combine(root, ".github", "workflows", "ci.yml"));
        var checklist = File.ReadAllText(Path.Combine(root, "quality", "release-checklist.md"));

        Assert.Contains("required_pull_request_reviews", script);
        Assert.Contains("required_status_checks", script);
        Assert.Contains("allow_force_pushes", script);
        Assert.Contains("gh api", script);
        Assert.Contains("HONUA_VERIFY_BRANCH_PROTECTION", ci);
        Assert.Contains("HONUA_BRANCH_PROTECTION_READ_TOKEN", ci);
        Assert.Contains("bash scripts/verify-branch-protection.sh \"${GITHUB_REF_NAME}\"", ci);
        Assert.Contains("branch protection confirmed", checklist);
    }

    private static string GetProperty(XDocument document, string propertyName)
    {
        return document
            .Descendants(propertyName)
            .Select(element => element.Value)
            .FirstOrDefault() ?? string.Empty;
    }

    private static void AssertActionsArePinned(string workflow)
    {
        foreach (var line in workflow.Split('\n').Where(line => line.Contains("uses:", StringComparison.Ordinal)))
        {
            Assert.Matches(@"uses:\s+\S+@[0-9a-f]{40}\s+#\s+v\S+\s*$", line);
        }
    }
}
