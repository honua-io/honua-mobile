// Copyright (c) Honua, Inc. and contributors.
// Licensed under the Apache License, Version 2.0. See the LICENSE file in the repository root.

using System.Buffers;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Honua.Mobile.Offline;
using Honua.Mobile.Offline.GeoPackage;
using Honua.Mobile.Sdk;
using Honua.Sdk.Abstractions.Scenes;

namespace Honua.Mobile.Offline.ScenePackages;

/// <summary>
/// HTTP downloader for immutable offline 3D scene packages.
/// </summary>
/// <remarks>
/// Downloaded asset files, <c>manifest.json</c>, and temporary <c>.partial</c> staging files are written
/// unencrypted to disk. SQLCipher encryption on the backing <see cref="IGeoPackageSyncStore"/> covers only
/// catalog metadata, not the package files in <see cref="ScenePackageDownloadRequest.OutputDirectory"/>.
/// </remarks>
public sealed class ScenePackageDownloader : IHonuaScenePackageDownloader
{
    private static readonly TimeSpan ProgressReportInterval = TimeSpan.FromMilliseconds(100);
    private static readonly HonuaMobileOfflineJsonContext IndentedManifestJsonContext = new(new JsonSerializerOptions
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
    });
    private readonly HttpClient _httpClient;
    private readonly IGeoPackageSyncStore _syncStore;

    /// <summary>
    /// Initializes a new <see cref="ScenePackageDownloader"/>.
    /// </summary>
    /// <param name="httpClient">HTTP client used to fetch package-local assets.</param>
    /// <param name="syncStore">Offline store where package metadata is registered.</param>
    public ScenePackageDownloader(HttpClient httpClient, IGeoPackageSyncStore syncStore)
    {
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _syncStore = syncStore ?? throw new ArgumentNullException(nameof(syncStore));
    }

    /// <inheritdoc />
    public async Task<ScenePackageDownloadResult> DownloadAsync(
        ScenePackageDownloadRequest request,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Manifest);
        ArgumentNullException.ThrowIfNull(request.AssetBaseUri);

        var utcNow = request.UtcNow ?? DateTimeOffset.UtcNow;
        ValidateRequest(request, utcNow);

        var outputDirectory = NormalizeOutputDirectory(request.OutputDirectory);
        var safePackageId = EncodePackageIdForPath(request.Manifest.PackageId!);
        var stagingDirectory = Path.Combine(outputDirectory, $"{safePackageId}.partial");
        var readyDirectory = Path.Combine(outputDirectory, safePackageId);
        var baseUri = EnsureDirectoryUri(request.AssetBaseUri);
        var downloadedAssetKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seenAssetPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var downloadedAssetCount = 0;
        var downloadedBytes = 0L;
        var storedPackageBytes = 0L;

        try
        {
            Directory.CreateDirectory(stagingDirectory);

            foreach (var asset in request.Manifest.Assets)
            {
                ct.ThrowIfCancellationRequested();
                if (asset is null)
                {
                    throw new InvalidOperationException("Scene package manifest contains a null asset entry.");
                }

                var assetKey = asset.Key ?? throw new InvalidOperationException("Scene package asset is missing key.");
                var normalizedPath = RequireSafeRelativePath(asset.Path, assetKey);
                if (!seenAssetPaths.Add(normalizedPath))
                {
                    throw new InvalidOperationException(
                        $"Scene package manifest contains duplicate or case-colliding asset path '{normalizedPath}'.");
                }

                try
                {
                    var assetBytes = await DownloadAssetAsync(
                        asset,
                        baseUri,
                        stagingDirectory,
                        request.Manifest.ByteBudget!.MaxPackageBytes!.Value,
                        downloadedBytes,
                        storedPackageBytes,
                        request.Progress,
                        downloadedAssetCount,
                        request.Manifest.Assets.Count,
                        request.Manifest.ByteBudget.DeclaredBytes,
                        ct).ConfigureAwait(false);

                    downloadedBytes += assetBytes;
                    checked
                    {
                        storedPackageBytes += asset.Bytes!.Value;
                    }

                    downloadedAssetCount++;
                    downloadedAssetKeys.Add(asset.Key!);
                }
                catch (Exception ex) when (!asset.Required && ex is not OperationCanceledException)
                {
                    DeletePartialAsset(stagingDirectory, asset.Path, asset.Key);
                }
            }

            var finalValidation = request.Manifest.Validate(utcNow, downloadedAssetKeys);
            if (!finalValidation.IsValid)
            {
                throw new InvalidOperationException(
                    $"Scene package '{request.Manifest.PackageId}' did not pass final validation: {FormatIssues(finalValidation)}");
            }

            await WriteManifestAsync(stagingDirectory, request.Manifest, ct).ConfigureAwait(false);
            var manifestPath = Path.Combine(readyDirectory, "manifest.json");

            var state = request.Manifest.Validate(utcNow, downloadedAssetKeys).State;
            var storedBytes = SumDownloadedAssetBytes(request.Manifest, downloadedAssetKeys);
            var catalogRecord = BuildCatalogRecord(
                request.Manifest,
                readyDirectory,
                manifestPath,
                state,
                storedBytes,
                downloadedAssetCount,
                downloadedAssetKeys,
                utcNow);

            await _syncStore.InitializeAsync(ct).ConfigureAwait(false);
            await PromotePackageAsync(stagingDirectory, readyDirectory, catalogRecord, ct).ConfigureAwait(false);

            return new ScenePackageDownloadResult
            {
                PackageDirectory = readyDirectory,
                ManifestPath = manifestPath,
                DownloadedAssetCount = downloadedAssetCount,
                DownloadedBytes = downloadedBytes,
                CatalogRecord = catalogRecord,
            };
        }
        catch
        {
            if (request.CleanupPartialPackageOnFailure)
            {
                DeleteDirectoryIfExists(stagingDirectory);
            }

            throw;
        }
    }

    private static void ValidateRequest(ScenePackageDownloadRequest request, DateTimeOffset utcNow)
    {
        if (string.IsNullOrWhiteSpace(request.OutputDirectory))
        {
            throw new InvalidOperationException("Output directory is required.");
        }

        var validation = request.Manifest.Validate(utcNow);
        if (!validation.IsValid)
        {
            throw new InvalidOperationException(
                $"Scene package manifest is invalid: {FormatIssues(validation)}");
        }

        if (request.Manifest.AuthExpiresAtUtc.HasValue && utcNow >= request.Manifest.AuthExpiresAtUtc.Value)
        {
            throw new InvalidOperationException(
                $"Scene package '{request.Manifest.PackageId}' download credentials have expired.");
        }

        if (string.IsNullOrWhiteSpace(request.Manifest.PackageId))
        {
            throw new InvalidOperationException("Scene package manifest is missing packageId.");
        }
    }

    private async Task<long> DownloadAssetAsync(
        HonuaScenePackageAsset asset,
        Uri baseUri,
        string stagingDirectory,
        long maxPackageBytes,
        long downloadedPackageBytes,
        long storedPackageBytes,
        IProgress<ScenePackageDownloadProgress>? progress,
        int completedAssetCount,
        int totalAssetCount,
        long? declaredBytes,
        CancellationToken ct)
    {
        var assetKey = asset.Key ?? throw new InvalidOperationException("Scene package asset is missing key.");
        var relativePath = RequireSafeRelativePath(asset.Path, assetKey);
        var assetUri = new Uri(baseUri, relativePath);
        var finalPath = BuildPackageFilePath(stagingDirectory, relativePath);
        var partialPath = finalPath + ".partial";
        Directory.CreateDirectory(Path.GetDirectoryName(finalPath)!);

        var expectedBytes = asset.Bytes ?? throw new InvalidOperationException($"Scene package asset '{assetKey}' is missing bytes.");
        if (expectedBytes < 0 || storedPackageBytes > maxPackageBytes || expectedBytes > maxPackageBytes - storedPackageBytes)
        {
            throw new InvalidOperationException(
                $"Scene package download exceeds package byte budget ({maxPackageBytes}).");
        }

        var partialExists = File.Exists(partialPath);
        var resumeBytes = partialExists ? new FileInfo(partialPath).Length : 0L;
        if (resumeBytes < 0 || resumeBytes > expectedBytes)
        {
            File.Delete(partialPath);
            partialExists = false;
            resumeBytes = 0;
        }
        else if (partialExists && resumeBytes == expectedBytes)
        {
            try
            {
                await ValidateSha256Async(partialPath, asset, ct).ConfigureAwait(false);
                if (File.Exists(finalPath))
                {
                    File.Delete(finalPath);
                }

                File.Move(partialPath, finalPath);
                return 0L;
            }
            catch (InvalidOperationException)
            {
                File.Delete(partialPath);
                resumeBytes = 0;
            }
        }

        using var request = new HttpRequestMessage(HttpMethod.Get, assetUri);
        if (resumeBytes > 0)
        {
            request.Headers.Range = new RangeHeaderValue(resumeBytes, null);
            if (!string.IsNullOrWhiteSpace(asset.ETag) && EntityTagHeaderValue.TryParse(asset.ETag, out var entityTag))
            {
                request.Headers.IfRange = new RangeConditionHeaderValue(entityTag);
            }
        }

        using var response = await ServerFailure.RunAsync(
            () => _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct), ct).ConfigureAwait(false);
        if (resumeBytes > 0 && response.StatusCode == HttpStatusCode.OK)
        {
            File.Delete(partialPath);
            resumeBytes = 0;
        }
        else if (resumeBytes > 0 && response.StatusCode != HttpStatusCode.PartialContent)
        {
            if (response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable)
            {
                File.Delete(partialPath);
            }

            await ServerFailure.ThrowIfRefusedAsync(response, ct).ConfigureAwait(false);
            throw new InvalidOperationException(
                $"Scene package asset '{assetKey}' did not return a resumable HTTP 206 response.");
        }
        else if (resumeBytes > 0)
        {
            ValidateResumeContentRange(assetKey, resumeBytes, expectedBytes, response.Content.Headers.ContentRange);
        }

        await ServerFailure.ThrowIfRefusedAsync(response, ct).ConfigureAwait(false);
        ValidateEtag(asset, response);

        if (response.Content.Headers.ContentLength is long contentLength &&
            (contentLength < 0 || contentLength > expectedBytes - resumeBytes))
        {
            throw new InvalidOperationException(
                $"Scene package asset '{assetKey}' exceeds declared bytes ({expectedBytes}).");
        }

        var bytesRead = await CopyAssetAsync(
            response.Content,
            partialPath,
            assetKey,
            resumeBytes,
            expectedBytes,
            maxPackageBytes,
            downloadedPackageBytes,
            storedPackageBytes,
            progress,
            completedAssetCount,
            totalAssetCount,
            declaredBytes,
            ct).ConfigureAwait(false);

        var finalBytes = checked(resumeBytes + bytesRead);
        if (finalBytes != expectedBytes)
        {
            throw new InvalidOperationException(
                $"Scene package asset '{assetKey}' downloaded {finalBytes} bytes but manifest declares {expectedBytes} bytes.");
        }

        if (storedPackageBytes > maxPackageBytes || finalBytes > maxPackageBytes - storedPackageBytes)
        {
            throw new InvalidOperationException(
                $"Scene package download exceeds package byte budget ({maxPackageBytes}).");
        }

        await ValidateSha256Async(partialPath, asset, ct).ConfigureAwait(false);
        if (File.Exists(finalPath))
        {
            File.Delete(finalPath);
        }

        File.Move(partialPath, finalPath);
        return bytesRead;
    }

    internal static async Task<long> CopyAssetAsync(
        HttpContent content,
        string partialPath,
        string assetKey,
        long resumeBytes,
        long expectedBytes,
        long maxPackageBytes,
        long downloadedPackageBytes,
        long storedPackageBytes,
        IProgress<ScenePackageDownloadProgress>? progress,
        int completedAssetCount,
        int totalAssetCount,
        long? declaredBytes,
        CancellationToken ct)
    {
        await using var source = await ServerAnswerStream.OpenAsync(content, ct).ConfigureAwait(false);
        await using var target = new FileStream(partialPath, FileMode.Append, FileAccess.Write, FileShare.Read);
        var buffer = ArrayPool<byte>.Shared.Rent(81920);
        var bytesRead = 0L;
        var percentBaseBytes = declaredBytes is > 0 ? declaredBytes.Value : expectedBytes;
        var progressByteStep = percentBaseBytes > 0 ? Math.Max(1L, percentBaseBytes / 100) : 0L;
        var lastReportedBytes = -1L;
        var lastReportTimestamp = 0L;

        try
        {
            while (true)
            {
                var read = await source.ReadAsync(buffer.AsMemory(0, buffer.Length), ct).ConfigureAwait(false);
                if (read == 0)
                {
                    break;
                }

                bytesRead = checked(bytesRead + read);
                if (bytesRead > expectedBytes - resumeBytes)
                {
                    throw new InvalidOperationException(
                        $"Scene package asset '{assetKey}' exceeds declared bytes ({expectedBytes}).");
                }

                var assetTotalBytes = resumeBytes + bytesRead;
                var packageTotalBytes = checked(downloadedPackageBytes + bytesRead);

                if (storedPackageBytes > maxPackageBytes || assetTotalBytes > maxPackageBytes - storedPackageBytes)
                {
                    throw new InvalidOperationException(
                        $"Scene package download exceeds package byte budget ({maxPackageBytes}).");
                }

                await target.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                if (progress is not null)
                {
                    var nowTimestamp = Stopwatch.GetTimestamp();
                    var shouldReport = lastReportedBytes < 0 ||
                        (progressByteStep > 0 && packageTotalBytes - lastReportedBytes >= progressByteStep) ||
                        Stopwatch.GetElapsedTime(lastReportTimestamp, nowTimestamp) >= ProgressReportInterval;

                    if (shouldReport)
                    {
                        progress.Report(new ScenePackageDownloadProgress
                        {
                            AssetKey = assetKey,
                            CompletedAssetCount = completedAssetCount,
                            TotalAssetCount = totalAssetCount,
                            DownloadedBytes = packageTotalBytes,
                            DeclaredBytes = declaredBytes,
                        });
                        lastReportedBytes = packageTotalBytes;
                        lastReportTimestamp = nowTimestamp;
                    }
                }
            }

            if (progress is not null && bytesRead > 0)
            {
                var finalPackageBytes = downloadedPackageBytes + bytesRead;
                if (finalPackageBytes != lastReportedBytes)
                {
                    progress.Report(new ScenePackageDownloadProgress
                    {
                        AssetKey = assetKey,
                        CompletedAssetCount = completedAssetCount,
                        TotalAssetCount = totalAssetCount,
                        DownloadedBytes = finalPackageBytes,
                        DeclaredBytes = declaredBytes,
                    });
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }

        return bytesRead;
    }

    private static async Task ValidateSha256Async(
        string partialPath,
        HonuaScenePackageAsset asset,
        CancellationToken ct)
    {
        await using var stream = File.OpenRead(partialPath);
        var hash = await SHA256.HashDataAsync(stream, ct).ConfigureAwait(false);
        var expected = asset.Sha256 ?? throw new InvalidOperationException($"Scene package asset '{asset.Key}' is missing sha256.");
        if (HashMatches(expected, hash))
        {
            return;
        }

        throw new InvalidOperationException($"Scene package asset '{asset.Key}' failed SHA-256 validation.");
    }

    private static bool HashMatches(string expected, byte[] actual)
    {
        var normalized = expected.Trim();
        if (normalized.Length == 64 && normalized.All(Uri.IsHexDigit))
        {
            return string.Equals(
                normalized,
                Convert.ToHexString(actual).ToLowerInvariant(),
                StringComparison.OrdinalIgnoreCase);
        }

        return string.Equals(normalized, Convert.ToBase64String(actual), StringComparison.Ordinal);
    }

    private static void ValidateEtag(HonuaScenePackageAsset asset, HttpResponseMessage response)
    {
        if (string.IsNullOrWhiteSpace(asset.ETag))
        {
            return;
        }

        if (response.Headers.ETag is null)
        {
            throw new InvalidOperationException($"Scene package asset '{asset.Key}' response is missing the manifest ETag.");
        }

        if (!string.Equals(asset.ETag, response.Headers.ETag.ToString(), StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"Scene package asset '{asset.Key}' ETag does not match the manifest.");
        }
    }

    private static void ValidateResumeContentRange(
        string assetKey,
        long resumeBytes,
        long expectedBytes,
        ContentRangeHeaderValue? contentRange)
    {
        if (contentRange is null ||
            !string.Equals(contentRange.Unit, "bytes", StringComparison.OrdinalIgnoreCase) ||
            !contentRange.HasRange ||
            contentRange.From != resumeBytes)
        {
            throw new InvalidOperationException(
                $"Scene package asset '{assetKey}' HTTP 206 response has a missing or mismatched Content-Range start offset (expected {resumeBytes}).");
        }

        if (contentRange.HasLength && contentRange.Length != expectedBytes)
        {
            throw new InvalidOperationException(
                $"Scene package asset '{assetKey}' HTTP 206 Content-Range total length ({contentRange.Length}) does not match manifest bytes ({expectedBytes}).");
        }

        if (contentRange.To.HasValue && (contentRange.To.Value < resumeBytes || contentRange.To.Value >= expectedBytes))
        {
            throw new InvalidOperationException(
                $"Scene package asset '{assetKey}' HTTP 206 Content-Range end offset ({contentRange.To.Value}) is out of bounds for manifest bytes ({expectedBytes}).");
        }
    }

    private static async Task WriteManifestAsync(
        string stagingDirectory,
        HonuaScenePackageManifest manifest,
        CancellationToken ct)
    {
        var manifestPath = Path.Combine(stagingDirectory, "manifest.json");
        await using var stream = File.Create(manifestPath);
        await JsonSerializer.SerializeAsync(
            stream,
            manifest,
            IndentedManifestJsonContext.HonuaScenePackageManifest,
            ct).ConfigureAwait(false);
    }

    private static ScenePackageRecord BuildCatalogRecord(
        HonuaScenePackageManifest manifest,
        string readyDirectory,
        string manifestPath,
        HonuaScenePackageState state,
        long downloadedBytes,
        int downloadedAssetCount,
        ISet<string> downloadedAssetKeys,
        DateTimeOffset utcNow)
        => new()
        {
            PackageId = manifest.PackageId!,
            SceneId = manifest.SceneId!,
            DisplayName = manifest.DisplayName,
            EditionGate = manifest.EditionGate!,
            ServerRevision = manifest.ServerRevision!,
            Extent = manifest.Extent,
            PackageDirectory = readyDirectory,
            ManifestPath = manifestPath,
            State = state,
            DeclaredBytes = manifest.ByteBudget?.DeclaredBytes ?? 0,
            DownloadedBytes = downloadedBytes,
            RequiredAssetCount = manifest.Assets.Count(asset => asset?.Required == true),
            DownloadedAssetCount = downloadedAssetCount,
            MissingOptionalAssetKeys = GetMissingOptionalAssetKeys(manifest, downloadedAssetKeys),
            StaleAfterUtc = manifest.StaleAfterUtc,
            OfflineUseExpiresAtUtc = manifest.OfflineUseExpiresAtUtc,
            AuthExpiresAtUtc = manifest.AuthExpiresAtUtc,
            UpdatedAtUtc = utcNow,
        };

    private static IReadOnlyList<string> GetMissingOptionalAssetKeys(
        HonuaScenePackageManifest manifest,
        ISet<string> downloadedAssetKeys)
        => manifest.Assets
            .Where(asset => asset is { Required: false, Key: not null } && !downloadedAssetKeys.Contains(asset.Key))
            .Select(asset => asset.Key!)
            .Order(StringComparer.OrdinalIgnoreCase)
            .ToArray();

    private static long SumDownloadedAssetBytes(
        HonuaScenePackageManifest manifest,
        ISet<string> downloadedAssetKeys)
    {
        var total = 0L;
        foreach (var asset in manifest.Assets)
        {
            if (asset?.Key is null || !downloadedAssetKeys.Contains(asset.Key))
            {
                continue;
            }

            checked
            {
                total += asset.Bytes ?? 0;
            }
        }

        return total;
    }

    private static string NormalizeOutputDirectory(string outputDirectory)
    {
        if (string.IsNullOrWhiteSpace(outputDirectory))
        {
            throw new InvalidOperationException("Output directory is required.");
        }

        var normalized = Path.GetFullPath(outputDirectory);
        Directory.CreateDirectory(normalized);
        return normalized;
    }

    private async Task PromotePackageAsync(
        string stagingDirectory,
        string readyDirectory,
        ScenePackageRecord catalogRecord,
        CancellationToken ct)
    {
        var backupDirectory = MoveReadyDirectoryAside(readyDirectory);
        var readyDirectoryPromoted = false;

        try
        {
            Directory.Move(stagingDirectory, readyDirectory);
            readyDirectoryPromoted = true;
            await _syncStore.UpsertScenePackageAsync(catalogRecord, ct).ConfigureAwait(false);
        }
        catch
        {
            if (readyDirectoryPromoted)
            {
                DeleteDirectoryIfExists(readyDirectory);
            }

            RestoreReadyDirectoryBackup(backupDirectory, readyDirectory);
            throw;
        }

        TryDeleteDirectoryIfExists(backupDirectory);
    }

    private static string EncodePackageIdForPath(string packageId)
    {
        var trimmed = packageId.Trim();
        if (string.IsNullOrWhiteSpace(trimmed))
        {
            throw new InvalidOperationException("Package ID must include at least one valid file-name character.");
        }

        var bytes = Encoding.UTF8.GetBytes(trimmed);
        var builder = new StringBuilder(bytes.Length);
        foreach (var value in bytes)
        {
            var character = (char)value;
            if (char.IsAsciiLetterOrDigit(character) || character is '-' or '_')
            {
                builder.Append(character);
                continue;
            }

            builder.Append('~');
            builder.Append(value.ToString("X2", CultureInfo.InvariantCulture));
        }

        return builder.ToString();
    }

    private static Uri EnsureDirectoryUri(Uri uri)
    {
        if (!uri.IsAbsoluteUri)
        {
            throw new InvalidOperationException("Asset base URI must be absolute.");
        }

        return uri.AbsoluteUri.EndsWith("/", StringComparison.Ordinal)
            ? uri
            : new Uri(uri.AbsoluteUri + "/");
    }

    private static string RequireSafeRelativePath(string? path, string assetKey)
    {
        if (string.IsNullOrWhiteSpace(path) ||
            path.Contains('\\', StringComparison.Ordinal) ||
            path.Contains('\0', StringComparison.Ordinal) ||
            path.Contains('?', StringComparison.Ordinal) ||
            path.Contains('#', StringComparison.Ordinal) ||
            path.StartsWith("/", StringComparison.Ordinal) ||
            Uri.TryCreate(path, UriKind.Absolute, out _))
        {
            throw new InvalidOperationException($"Scene package asset '{assetKey}' path must be package-local and relative.");
        }

        var segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0 ||
            segments.Any(segment =>
                segment is "." or ".." ||
                segment.Contains(':', StringComparison.Ordinal) ||
                string.IsNullOrWhiteSpace(segment) ||
                segment.EndsWith('.') ||
                char.IsWhiteSpace(segment[^1])))
        {
            throw new InvalidOperationException($"Scene package asset '{assetKey}' path must stay under the package root.");
        }

        if (segments.Length == 1 && string.Equals(segments[0], "manifest.json", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException($"Scene package asset '{assetKey}' path cannot overwrite the package manifest.");
        }

        return string.Join('/', segments);
    }

    private static string BuildPackageFilePath(string packageDirectory, string relativePath)
    {
        var fullPath = Path.GetFullPath(Path.Combine(packageDirectory, relativePath.Replace('/', Path.DirectorySeparatorChar)));
        var root = Path.GetFullPath(packageDirectory);
        var comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        var rootPrefix = Path.EndsInDirectorySeparator(root)
            ? root
            : root + Path.DirectorySeparatorChar;

        if (!fullPath.StartsWith(rootPrefix, comparison))
        {
            throw new InvalidOperationException("Resolved scene package asset path is outside the package directory.");
        }

        return fullPath;
    }

    private static string? MoveReadyDirectoryAside(string readyDirectory)
    {
        if (!Directory.Exists(readyDirectory))
        {
            return null;
        }

        var backupDirectory = readyDirectory + $".replacing.{Guid.NewGuid():N}";
        Directory.Move(readyDirectory, backupDirectory);
        return backupDirectory;
    }

    private static void RestoreReadyDirectoryBackup(string? backupDirectory, string readyDirectory)
    {
        if (string.IsNullOrWhiteSpace(backupDirectory) || !Directory.Exists(backupDirectory))
        {
            return;
        }

        DeleteDirectoryIfExists(readyDirectory);
        Directory.Move(backupDirectory, readyDirectory);
    }

    private static void DeletePartialAsset(string stagingDirectory, string? assetPath, string? assetKey)
    {
        if (string.IsNullOrWhiteSpace(assetPath))
        {
            return;
        }

        string relativePath;
        try
        {
            relativePath = RequireSafeRelativePath(
                assetPath,
                string.IsNullOrWhiteSpace(assetKey) ? "<unknown>" : assetKey);
        }
        catch (InvalidOperationException)
        {
            return;
        }

        var partialPath = BuildPackageFilePath(stagingDirectory, relativePath) + ".partial";
        if (File.Exists(partialPath))
        {
            File.Delete(partialPath);
        }
    }

    private static void DeleteDirectoryIfExists(string? path)
    {
        if (!string.IsNullOrWhiteSpace(path) && Directory.Exists(path))
        {
            Directory.Delete(path, recursive: true);
        }
    }

    private static void TryDeleteDirectoryIfExists(string? path)
    {
        try
        {
            DeleteDirectoryIfExists(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Backup directory cleanup runs after catalog commit; never fail or roll back a committed package.
        }
    }

    private static string FormatIssues(HonuaScenePackageValidationResult validation)
        => string.Join("; ", validation.Issues.Select(issue => $"{issue.Code}: {issue.Message}"));
}
