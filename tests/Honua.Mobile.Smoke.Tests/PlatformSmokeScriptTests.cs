using System.ComponentModel;
using System.Diagnostics;

namespace Honua.Mobile.Smoke.Tests;

public sealed class PlatformSmokeScriptTests
{
    [SkippableTheory]
    [InlineData("python3", "run-android-platform-smoke.py", "--apk", "app.apk", "--report-dir", "report")]
    [InlineData("python3", "run-android-native-replica-gate.py", "--apk", "app.apk", "--report-dir", "report")]
    [InlineData("bash", "run-ios-platform-smoke.sh")]
    public void PlatformSmokeScript_FailsWithoutServerSettings(string interpreter, string scriptName, params string[] arguments)
    {
        Skip.IfNot(IsInstalled(interpreter), $"{interpreter} is not installed.");
        var root = FindRepositoryRoot();
        var startInfo = new ProcessStartInfo(interpreter, [Path.Combine(root, "scripts", scriptName), .. arguments])
        {
            WorkingDirectory = root,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
        };
        foreach (var name in startInfo.Environment.Keys.Where(IsServerSetting).ToArray())
        {
            startInfo.Environment.Remove(name);
        }

        var (exitCode, output) = Run(startInfo);

        Assert.Equal(1, exitCode);
        Assert.Contains("::error::", output);
        Assert.Contains("server", output, StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsServerSetting(string name)
        => name.StartsWith("HONUA_MOBILE_SMOKE_", StringComparison.Ordinal) || name == "HONUA_SDK_CONFORMANCE_ENVIRONMENT";

    private static bool IsInstalled(string command)
    {
        try
        {
            return Run(new ProcessStartInfo(command, "--version") { RedirectStandardError = true, RedirectStandardOutput = true })
                .ExitCode == 0;
        }
        catch (Win32Exception)
        {
            return false;
        }
    }

    private static (int ExitCode, string Output) Run(ProcessStartInfo startInfo)
    {
        using var process = Process.Start(startInfo)!;
        var error = process.StandardError.ReadToEndAsync();
        var output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        return (process.ExitCode, output + error.Result);
    }

    private static string FindRepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);

        while (directory is not null)
        {
            var agentsPath = Path.Combine(directory.FullName, "AGENTS.md");
            var docsPath = Path.Combine(directory.FullName, "docs");

            if (File.Exists(agentsPath) && Directory.Exists(docsPath))
            {
                return directory.FullName;
            }

            directory = directory.Parent;
        }

        throw new InvalidOperationException("Could not locate repository root from test output directory.");
    }
}
