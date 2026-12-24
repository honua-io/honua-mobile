// Copyright (c) Honua, Inc. and contributors.
// Licensed under the Apache License, Version 2.0. See the LICENSE file in the repository root.

using Microsoft.Win32.SafeHandles;

namespace Honua.Mobile.Offline.Archives;

/// <summary>
/// Read-only, seekable <see cref="Stream"/> bounded to a byte slice of a <see cref="SafeFileHandle"/>.
/// Calls <see cref="System.Runtime.InteropServices.SafeHandle.DangerousAddRef"/> on construction and
/// <see cref="System.Runtime.InteropServices.SafeHandle.DangerousRelease"/> on disposal so archive eviction or catalog
/// disposal never invalidates an in-flight asynchronous read.
/// </summary>
public sealed class HonuaBoundedSafeHandleStream : Stream
{
    private readonly SafeFileHandle? _handle;
    private readonly long _baseOffset;
    private readonly long _length;
    private long _position;
    private int _hasHandleRef;
    private int _disposed;

    /// <summary>
    /// Initializes a new <see cref="HonuaBoundedSafeHandleStream"/> and acquires a reference on <paramref name="handle"/>.
    /// </summary>
    /// <param name="handle">Open, readable <see cref="SafeFileHandle"/>.</param>
    /// <param name="baseOffset">Zero-based byte offset in the file where the slice starts.</param>
    /// <param name="length">Length of the bounded slice in bytes.</param>
    public HonuaBoundedSafeHandleStream(SafeFileHandle handle, long baseOffset, long length)
    {
        ArgumentNullException.ThrowIfNull(handle);
        ArgumentOutOfRangeException.ThrowIfNegative(baseOffset);
        ArgumentOutOfRangeException.ThrowIfNegative(length);

        var addedRef = false;
        handle.DangerousAddRef(ref addedRef);
        if (!addedRef)
        {
            throw new ObjectDisposedException(nameof(SafeFileHandle));
        }

        _handle = handle;
        _hasHandleRef = 1;
        _baseOffset = baseOffset;
        _length = length;
    }

    /// <summary>Finalizer ensuring <see cref="System.Runtime.InteropServices.SafeHandle.DangerousRelease"/> runs even if a native consumer drops the stream without disposing it.</summary>
    ~HonuaBoundedSafeHandleStream() => Dispose(disposing: false);

    /// <inheritdoc />
    public override bool CanRead => Volatile.Read(ref _disposed) == 0;

    /// <inheritdoc />
    public override bool CanSeek => Volatile.Read(ref _disposed) == 0;

    /// <inheritdoc />
    public override bool CanWrite => false;

    /// <inheritdoc />
    public override long Length
    {
        get
        {
            ThrowIfDisposed();
            return _length;
        }
    }

    /// <inheritdoc />
    public override long Position
    {
        get
        {
            ThrowIfDisposed();
            return _position;
        }
        set
        {
            ThrowIfDisposed();
            ArgumentOutOfRangeException.ThrowIfNegative(value, nameof(Position));
            _position = value;
        }
    }

    /// <inheritdoc />
    public override void Flush()
    {
    }

    /// <inheritdoc />
    public override int Read(byte[] buffer, int offset, int count)
    {
        ArgumentNullException.ThrowIfNull(buffer);
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        if (offset > buffer.Length - count)
        {
            throw new ArgumentException("Offset and length exceed buffer bounds.", nameof(count));
        }

        return Read(buffer.AsSpan(offset, count));
    }

    /// <inheritdoc />
    public override int Read(Span<byte> buffer)
    {
        ThrowIfDisposed();
        if (buffer.IsEmpty || _position >= _length)
        {
            return 0;
        }

        var remaining = _length - _position;
        var toRead = (int)Math.Min(buffer.Length, remaining);
        var read = RandomAccess.Read(_handle!, buffer[..toRead], _baseOffset + _position);
        _position += read;
        return read;
    }

    /// <inheritdoc />
    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(buffer);
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        if (offset > buffer.Length - count)
        {
            throw new ArgumentException("Offset and length exceed buffer bounds.", nameof(count));
        }

        return ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
    }

    /// <inheritdoc />
    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        if (buffer.IsEmpty || _position >= _length)
        {
            return 0;
        }

        var remaining = _length - _position;
        var toRead = (int)Math.Min(buffer.Length, remaining);
        var read = await RandomAccess.ReadAsync(_handle!, buffer[..toRead], _baseOffset + _position, cancellationToken)
            .ConfigureAwait(false);
        _position += read;
        return read;
    }

    /// <inheritdoc />
    public override long Seek(long offset, SeekOrigin origin)
    {
        ThrowIfDisposed();

        var target = origin switch
        {
            SeekOrigin.Begin => offset,
            SeekOrigin.Current => _position + offset,
            SeekOrigin.End => _length + offset,
            _ => throw new ArgumentOutOfRangeException(nameof(origin), origin, "Invalid seek origin."),
        };

        if (target < 0)
        {
            throw new IOException("Attempted to seek before the beginning of the stream.");
        }

        _position = target;
        return _position;
    }

    /// <inheritdoc />
    public override void SetLength(long value)
        => throw new NotSupportedException("HonuaBoundedSafeHandleStream is read-only.");

    /// <inheritdoc />
    public override void Write(byte[] buffer, int offset, int count)
        => throw new NotSupportedException("HonuaBoundedSafeHandleStream is read-only.");

    /// <inheritdoc />
    protected override void Dispose(bool disposing)
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0
            && Interlocked.Exchange(ref _hasHandleRef, 0) != 0
            && _handle is not null)
        {
            _handle.DangerousRelease();
        }

        base.Dispose(disposing);
    }

    private void ThrowIfDisposed()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
    }
}
