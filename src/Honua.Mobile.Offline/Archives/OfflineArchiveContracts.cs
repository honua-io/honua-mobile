// Copyright (c) Honua, Inc. and contributors.
// Licensed under the Apache License, Version 2.0. See the LICENSE file in the repository root.

namespace Honua.Mobile.Offline.Archives;

/// <summary>
/// Supported local random-access geospatial archive formats.
/// </summary>
public enum HonuaOfflineArchiveKind
{
    /// <summary>PMTiles v3 archive (<c>.pmtiles</c>).</summary>
    PmTiles,

    /// <summary>Cloud Optimized GeoTIFF (<c>.tif</c> / <c>.tiff</c>).</summary>
    Cog,
}

/// <summary>
/// Metadata describing a registered local random-access archive.
/// </summary>
public sealed record HonuaOfflineArchiveDescriptor
{
    /// <summary>Opaque caller-assigned archive identifier.</summary>
    public required string ArchiveId { get; init; }

    /// <summary>Expected geospatial archive format.</summary>
    public required HonuaOfflineArchiveKind Kind { get; init; }

    /// <summary>Canonical local file path.</summary>
    public required string FilePath { get; init; }

    /// <summary>Total file length in bytes.</summary>
    public required long Length { get; init; }

    /// <summary>MIME content type returned to virtual-resource consumers.</summary>
    public required string ContentType { get; init; }

    /// <summary>Deterministic entity tag derived from file length and last-write timestamp.</summary>
    public required string ETag { get; init; }

    /// <summary>Last-modified timestamp in UTC.</summary>
    public required DateTimeOffset LastModifiedUtc { get; init; }
}

/// <summary>
/// Bounded byte slice read from a local <see cref="IHonuaOfflineArchiveStore"/>.
/// </summary>
public sealed class HonuaOfflineArchiveReadResult : IDisposable
{
    private int _disposed;

    /// <summary>
    /// Initializes a new <see cref="HonuaOfflineArchiveReadResult"/>.
    /// </summary>
    public HonuaOfflineArchiveReadResult(
        Stream content,
        long offset,
        long length,
        long totalLength,
        string contentType,
        string eTag,
        DateTimeOffset lastModifiedUtc,
        bool isBuffered)
    {
        Content = content ?? throw new ArgumentNullException(nameof(content));
        Offset = offset;
        Length = length;
        TotalLength = totalLength;
        ContentType = contentType ?? throw new ArgumentNullException(nameof(contentType));
        ETag = eTag ?? throw new ArgumentNullException(nameof(eTag));
        LastModifiedUtc = lastModifiedUtc;
        IsBuffered = isBuffered;
    }

    /// <summary>Seekable, read-only stream bounded to <see cref="Length"/> bytes starting at <see cref="Offset"/>.</summary>
    public Stream Content { get; }

    /// <summary>Zero-based byte offset within the underlying archive.</summary>
    public long Offset { get; }

    /// <summary>Number of bytes exposed by <see cref="Content"/>.</summary>
    public long Length { get; }

    /// <summary>Total byte length of the underlying archive.</summary>
    public long TotalLength { get; }

    /// <summary>MIME content type for the archive.</summary>
    public string ContentType { get; }

    /// <summary>Deterministic entity tag for the archive.</summary>
    public string ETag { get; }

    /// <summary>Last-modified timestamp in UTC.</summary>
    public DateTimeOffset LastModifiedUtc { get; }

    /// <summary>
    /// <see langword="true"/> when the slice was copied into an in-memory buffer;
    /// <see langword="false"/> when backed directly by a reference-counted <c>SafeFileHandle</c>.
    /// </summary>
    public bool IsBuffered { get; }

    /// <inheritdoc />
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            Content.Dispose();
        }
    }
}

/// <summary>
/// Catalog of local random-access geospatial archives (<c>.pmtiles</c>, Cloud Optimized GeoTIFFs)
/// served via opaque archive identifiers and safe <c>SafeFileHandle</c> / <c>RandomAccess</c> reads.
/// </summary>
public interface IHonuaOfflineArchiveStore : IDisposable
{
    /// <summary>
    /// Registers or replaces a local archive file under <paramref name="archiveId"/>.
    /// </summary>
    /// <param name="archiveId">Opaque identifier exposed in virtual resource URLs.</param>
    /// <param name="filePath">Local file path to the archive.</param>
    /// <param name="kind">Archive format classification.</param>
    /// <param name="contentType">Optional MIME content type override.</param>
    void RegisterArchive(
        string archiveId,
        string filePath,
        HonuaOfflineArchiveKind kind,
        string? contentType = null);

    /// <summary>
    /// Removes a registered archive from the catalog and releases its cached handle when no active streams remain.
    /// </summary>
    /// <param name="archiveId">Opaque archive identifier.</param>
    /// <returns><see langword="true"/> if an archive was removed; otherwise <see langword="false"/>.</returns>
    bool UnregisterArchive(string archiveId);

    /// <summary>
    /// Looks up metadata for a registered archive matching <paramref name="expectedKind"/>.
    /// </summary>
    /// <param name="archiveId">Opaque archive identifier.</param>
    /// <param name="expectedKind">Expected archive format.</param>
    /// <param name="metadata">When successful, receives the archive descriptor.</param>
    /// <returns><see langword="true"/> if found and matching <paramref name="expectedKind"/>; otherwise <see langword="false"/>.</returns>
    bool TryGetMetadata(
        string archiveId,
        HonuaOfflineArchiveKind expectedKind,
        out HonuaOfflineArchiveDescriptor? metadata);

    /// <summary>
    /// Reads a bounded byte range from a registered archive.
    /// Small ranges are buffered in memory; larger ranges return a seekable stream that pins the underlying handle.
    /// </summary>
    /// <param name="archiveId">Opaque archive identifier.</param>
    /// <param name="expectedKind">Expected archive format.</param>
    /// <param name="offset">Zero-based start offset in bytes.</param>
    /// <param name="length">Requested number of bytes to read.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>A disposable read result, or <see langword="null"/> if the archive is not registered.</returns>
    ValueTask<HonuaOfflineArchiveReadResult?> ReadRangeAsync(
        string archiveId,
        HonuaOfflineArchiveKind expectedKind,
        long offset,
        long length,
        CancellationToken ct = default);
}
