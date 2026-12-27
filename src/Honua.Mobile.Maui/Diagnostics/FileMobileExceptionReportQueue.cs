// Copyright (c) Honua, Inc. and contributors.
// Licensed under the Apache License, Version 2.0. See the LICENSE file in the repository root.

using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;

namespace Honua.Mobile.Maui.Diagnostics;

/// <summary>
/// File-backed local queue for sanitized mobile exception reports.
/// </summary>
public sealed class FileMobileExceptionReportQueue : IMobileExceptionReportQueue
{
    private readonly MobileExceptionReportingOptions _options;
    private readonly ILogger<FileMobileExceptionReportQueue>? _logger;

    /// <summary>Creates a queue in <see cref="MobileExceptionReportingOptions.QueueDirectory"/>.</summary>
    public FileMobileExceptionReportQueue(
        MobileExceptionReportingOptions options,
        ILogger<FileMobileExceptionReportQueue>? logger = null)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _options.Validate();
        _logger = logger;
    }

    /// <inheritdoc />
    public async Task EnqueueAsync(MobileExceptionReport report, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(report);

        var directory = Path.GetFullPath(GetQueueDirectory());
        Directory.CreateDirectory(directory);

        var safeId = SanitizeReportId(report.Id);
        var path = EnsurePathWithinDirectory(directory, Path.Combine(directory, $"{report.OccurredAtUtc:yyyyMMddHHmmssfff}-{safeId}.json"));
        var tempPath = EnsurePathWithinDirectory(directory, Path.Combine(directory, $".{report.OccurredAtUtc:yyyyMMddHHmmssfff}-{safeId}-{Guid.NewGuid():N}.tmp"));
        var json = JsonSerializer.Serialize(report, HonuaMobileMauiDiagnosticsJsonContext.Default.MobileExceptionReport);
        try
        {
            await File.WriteAllTextAsync(tempPath, json, cancellationToken).ConfigureAwait(false);
            File.Move(tempPath, path, overwrite: true);
        }
        catch
        {
            DeleteFile(tempPath);
            throw;
        }

        TrimQueue(directory);
    }

    /// <inheritdoc />
    public async IAsyncEnumerable<QueuedMobileExceptionReport> ReadPendingAsync(
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var directory = GetQueueDirectory();
        if (!Directory.Exists(directory))
        {
            yield break;
        }

        foreach (var path in Directory.EnumerateFiles(directory, "*.json").OrderBy(static path => path, StringComparer.Ordinal))
        {
            cancellationToken.ThrowIfCancellationRequested();

            MobileExceptionReport? report = null;
            try
            {
                var json = await File.ReadAllTextAsync(path, cancellationToken).ConfigureAwait(false);
                report = JsonSerializer.Deserialize(json, HonuaMobileMauiDiagnosticsJsonContext.Default.MobileExceptionReport);
            }
            catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
            {
                _logger?.LogWarning(ex, "Discarding unreadable mobile exception report {Path}", path);
                DeleteFile(path);
            }

            if (report is not null)
            {
                yield return new QueuedMobileExceptionReport(path, report);
            }
        }
    }

    /// <inheritdoc />
    public Task DeleteAsync(QueuedMobileExceptionReport report, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(report);
        cancellationToken.ThrowIfCancellationRequested();
        var directory = Path.GetFullPath(GetQueueDirectory());
        if (IsPathWithinDirectory(directory, report.QueueId))
        {
            DeleteFile(Path.GetFullPath(report.QueueId));
        }

        return Task.CompletedTask;
    }

    private static string SanitizeReportId(string? id)
    {
        if (!string.IsNullOrWhiteSpace(id))
        {
            var trimmed = id.Trim();
            if (trimmed.Length <= 64 &&
                trimmed.All(static c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'))
            {
                return trimmed;
            }

            var digest = SHA256.HashData(Encoding.UTF8.GetBytes(trimmed));
            return Convert.ToHexString(digest).ToLowerInvariant()[..32];
        }

        return Guid.NewGuid().ToString("N");
    }

    private static string EnsurePathWithinDirectory(string directory, string candidatePath)
    {
        var fullPath = Path.GetFullPath(candidatePath);
        if (!IsPathWithinDirectory(directory, fullPath))
        {
            throw new InvalidOperationException("Resolved exception report path is outside the queue directory.");
        }

        return fullPath;
    }

    private static bool IsPathWithinDirectory(string directory, string? candidatePath)
    {
        if (string.IsNullOrWhiteSpace(candidatePath))
        {
            return false;
        }

        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(candidatePath);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }

        var root = Path.EndsInDirectorySeparator(directory)
            ? directory
            : directory + Path.DirectorySeparatorChar;
        var comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        return fullPath.StartsWith(root, comparison);
    }

    private string GetQueueDirectory()
    {
        if (!string.IsNullOrWhiteSpace(_options.QueueDirectory))
        {
            return _options.QueueDirectory;
        }

        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrWhiteSpace(localAppData))
        {
            localAppData = Path.GetTempPath();
        }

        return Path.Combine(localAppData, "Honua", "exception-reports");
    }

    private void TrimQueue(string directory)
    {
        var files = Directory.EnumerateFiles(directory, "*.json")
            .OrderByDescending(static path => path, StringComparer.Ordinal)
            .Skip(_options.MaxQueuedReports)
            .ToArray();

        foreach (var file in files)
        {
            DeleteFile(file);
        }
    }

    private static void DeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(MobileExceptionReport))]
[JsonSerializable(typeof(MobileExceptionReportMetadata))]
[JsonSerializable(typeof(Dictionary<string, string?>))]
internal sealed partial class HonuaMobileMauiDiagnosticsJsonContext : JsonSerializerContext;
