// Copyright (c) Honua, Inc. and contributors.
// Licensed under the Apache License, Version 2.0. See the LICENSE file in the repository root.

using System.Globalization;
using Microsoft.Win32.SafeHandles;

namespace Honua.Mobile.Offline.Archives;

/// <summary>
/// Thread-safe, filesystem-backed <see cref="IHonuaOfflineArchiveStore"/> that serves local
/// <c>.pmtiles</c> and Cloud Optimized GeoTIFF (<c>.tif</c>) archives via <see cref="SafeFileHandle"/>
/// and <see cref="RandomAccess"/>.
/// </summary>
public sealed class FileSystemOfflineArchiveStore : IHonuaOfflineArchiveStore
{
    /// <summary>Default threshold below or equal to which slices are buffered into memory (512 KB).</summary>
    public const int DefaultSmallSliceBufferThresholdBytes = 512 * 1024;

    /// <summary>Default upper bound for a single range read (16 MB).</summary>
    public const int DefaultMaxRangeBytes = 16 * 1024 * 1024;

    private readonly Lock _gate = new();
    private readonly Dictionary<string, ArchiveEntry> _entries = new(StringComparer.Ordinal);
    private readonly int _smallSliceBufferThresholdBytes;
    private readonly int _maxRangeBytes;
    private bool _disposed;

    /// <summary>
    /// Initializes a new <see cref="FileSystemOfflineArchiveStore"/>.
    /// </summary>
    /// <param name="smallSliceBufferThresholdBytes">
    /// Maximum slice size in bytes buffered into a <see cref="MemoryStream"/> before switching to
    /// <see cref="HonuaBoundedSafeHandleStream"/>. Defaults to 512 KB.
    /// </param>
    /// <param name="maxRangeBytes">
    /// Maximum byte length allowed per range read. Defaults to 16 MB.
    /// </param>
    public FileSystemOfflineArchiveStore(
        int smallSliceBufferThresholdBytes = DefaultSmallSliceBufferThresholdBytes,
        int maxRangeBytes = DefaultMaxRangeBytes)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(smallSliceBufferThresholdBytes);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxRangeBytes);

        _smallSliceBufferThresholdBytes = smallSliceBufferThresholdBytes;
        _maxRangeBytes = maxRangeBytes;
    }

    /// <summary>Maximum slice size in bytes that will be buffered in memory.</summary>
    public int SmallSliceBufferThresholdBytes => _smallSliceBufferThresholdBytes;

    /// <summary>Maximum byte length returned for any single range request.</summary>
    public int MaxRangeBytes => _maxRangeBytes;

    /// <inheritdoc />
    public void RegisterArchive(
        string archiveId,
        string filePath,
        HonuaOfflineArchiveKind kind,
        string? contentType = null)
    {
        ValidateArchiveId(archiveId);
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);

        var fullPath = Path.GetFullPath(filePath);
        var fileInfo = new FileInfo(fullPath);
        if (!fileInfo.Exists)
        {
            throw new FileNotFoundException($"Offline archive file not found at '{fullPath}'.", fullPath);
        }

        var handle = File.OpenHandle(
            fullPath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            FileOptions.RandomAccess | FileOptions.Asynchronous);

        ArchiveEntry? newEntry = null;
        ArchiveEntry? previousEntry = null;

        try
        {
            var length = RandomAccess.GetLength(handle);
            var lastModifiedUtc = new DateTimeOffset(fileInfo.LastWriteTimeUtc, TimeSpan.Zero);
            var resolvedContentType = !string.IsNullOrWhiteSpace(contentType)
                ? contentType.Trim()
                : GetDefaultContentType(kind);
            var etag = BuildETag(length, lastModifiedUtc);

            var descriptor = new HonuaOfflineArchiveDescriptor
            {
                ArchiveId = archiveId,
                Kind = kind,
                FilePath = fullPath,
                Length = length,
                ContentType = resolvedContentType,
                ETag = etag,
                LastModifiedUtc = lastModifiedUtc,
            };

            newEntry = new ArchiveEntry(descriptor, handle);
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                _entries.TryGetValue(archiveId, out previousEntry);
                _entries[archiveId] = newEntry;
            }
        }
        catch
        {
            if (newEntry is not null)
            {
                newEntry.Dispose();
            }
            else
            {
                handle.Dispose();
            }

            throw;
        }

        previousEntry?.Dispose();
    }

    /// <inheritdoc />
    public bool UnregisterArchive(string archiveId)
    {
        if (string.IsNullOrWhiteSpace(archiveId))
        {
            return false;
        }

        ArchiveEntry? removed;
        lock (_gate)
        {
            if (_disposed || !_entries.Remove(archiveId, out removed))
            {
                return false;
            }
        }

        removed.Dispose();
        return true;
    }

    /// <inheritdoc />
    public bool TryGetMetadata(
        string archiveId,
        HonuaOfflineArchiveKind expectedKind,
        out HonuaOfflineArchiveDescriptor? metadata)
    {
        metadata = null;
        if (string.IsNullOrWhiteSpace(archiveId))
        {
            return false;
        }

        lock (_gate)
        {
            if (_disposed || !_entries.TryGetValue(archiveId, out var entry) || entry.Descriptor.Kind != expectedKind)
            {
                return false;
            }

            metadata = entry.Descriptor;
            return true;
        }
    }

    /// <inheritdoc />
    public async ValueTask<HonuaOfflineArchiveReadResult?> ReadRangeAsync(
        string archiveId,
        HonuaOfflineArchiveKind expectedKind,
        long offset,
        long length,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(archiveId))
        {
            return null;
        }

        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        ArgumentOutOfRangeException.ThrowIfNegative(length);
        ct.ThrowIfCancellationRequested();

        ArchiveEntry? entry;
        HonuaOfflineArchiveDescriptor descriptor;
        HonuaBoundedSafeHandleStream? pinnedStream = null;
        var tempRefAdded = false;
        long clampedLength;
        bool shouldBuffer;

        lock (_gate)
        {
            if (_disposed || !_entries.TryGetValue(archiveId, out entry) || entry.Descriptor.Kind != expectedKind)
            {
                return null;
            }

            descriptor = entry.Descriptor;
            if (offset >= descriptor.Length)
            {
                return new HonuaOfflineArchiveReadResult(
                    new MemoryStream(Array.Empty<byte>(), writable: false),
                    offset,
                    0,
                    descriptor.Length,
                    descriptor.ContentType,
                    descriptor.ETag,
                    descriptor.LastModifiedUtc,
                    isBuffered: true);
            }

            var available = descriptor.Length - offset;
            clampedLength = Math.Min(Math.Min(length, available), _maxRangeBytes);
            shouldBuffer = clampedLength <= _smallSliceBufferThresholdBytes;

            if (shouldBuffer)
            {
                if (clampedLength > 0)
                {
                    entry.Handle.DangerousAddRef(ref tempRefAdded);
                    if (!tempRefAdded)
                    {
                        return null;
                    }
                }
            }
            else
            {
                pinnedStream = new HonuaBoundedSafeHandleStream(entry.Handle, offset, clampedLength);
            }
        }

        if (!shouldBuffer)
        {
            return new HonuaOfflineArchiveReadResult(
                pinnedStream!,
                offset,
                clampedLength,
                descriptor.Length,
                descriptor.ContentType,
                descriptor.ETag,
                descriptor.LastModifiedUtc,
                isBuffered: false);
        }

        if (clampedLength == 0)
        {
            return new HonuaOfflineArchiveReadResult(
                new MemoryStream(Array.Empty<byte>(), writable: false),
                offset,
                0,
                descriptor.Length,
                descriptor.ContentType,
                descriptor.ETag,
                descriptor.LastModifiedUtc,
                isBuffered: true);
        }

        try
        {
            var buffer = new byte[(int)clampedLength];
            var totalRead = 0;
            while (totalRead < buffer.Length)
            {
                var read = await RandomAccess.ReadAsync(
                    entry.Handle,
                    buffer.AsMemory(totalRead),
                    offset + totalRead,
                    ct).ConfigureAwait(false);
                if (read == 0)
                {
                    break;
                }

                totalRead += read;
            }

            var memoryStream = new MemoryStream(buffer, 0, totalRead, writable: false, publiclyVisible: true);
            return new HonuaOfflineArchiveReadResult(
                memoryStream,
                offset,
                totalRead,
                descriptor.Length,
                descriptor.ContentType,
                descriptor.ETag,
                descriptor.LastModifiedUtc,
                isBuffered: true);
        }
        finally
        {
            if (tempRefAdded)
            {
                entry.Handle.DangerousRelease();
            }
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        List<ArchiveEntry> toDispose;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            toDispose = [.. _entries.Values];
            _entries.Clear();
        }

        foreach (var entry in toDispose)
        {
            entry.Dispose();
        }
    }

    private static void ValidateArchiveId(string archiveId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(archiveId);
        if (archiveId.Contains('/') || archiveId.Contains('\\') || archiveId.Contains("..", StringComparison.Ordinal))
        {
            throw new ArgumentException(
                "Archive ID must be an opaque identifier without path separators or traversal sequences.",
                nameof(archiveId));
        }
    }

    private static string GetDefaultContentType(HonuaOfflineArchiveKind kind) => kind switch
    {
        HonuaOfflineArchiveKind.PmTiles => "application/vnd.pmtiles",
        HonuaOfflineArchiveKind.Cog => "image/tiff; application=geotiff; profile=cloud-optimized",
        _ => "application/octet-stream",
    };

    private static string BuildETag(long length, DateTimeOffset lastModifiedUtc)
        => string.Create(CultureInfo.InvariantCulture, $"\"{length:x}-{lastModifiedUtc.UtcTicks:x}\"");

    private sealed class ArchiveEntry : IDisposable
    {
        public ArchiveEntry(HonuaOfflineArchiveDescriptor descriptor, SafeFileHandle handle)
        {
            Descriptor = descriptor;
            Handle = handle;
        }

        public HonuaOfflineArchiveDescriptor Descriptor { get; }

        public SafeFileHandle Handle { get; }

        public void Dispose() => Handle.Dispose();
    }
}
