// Copyright (c) Honua, Inc. and contributors.
// Licensed under the Apache License, Version 2.0. See the LICENSE file in the repository root.

using System.Runtime.CompilerServices;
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

        var directory = GetQueueDirectory();
        Directory.CreateDirectory(directory);

        var path = Path.Combine(directory, $"{report.OccurredAtUtc:yyyyMMddHHmmssfff}-{report.Id}.json");
        var tempPath = Path.Combine(directory, $".{report.OccurredAtUtc:yyyyMMddHHmmssfff}-{report.Id}-{Guid.NewGuid():N}.tmp");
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
        DeleteFile(report.QueueId);
        return Task.CompletedTask;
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
