// Copyright (c) Honua, Inc. and contributors.
// Licensed under the Apache License, Version 2.0. See the LICENSE file in the repository root.

using System.Globalization;

namespace Honua.Mobile.Sdk;

public sealed partial class HonuaMobileClient
{
    private const int MaxIdempotencyKeyLength = 200;
    private const string IdempotencyKeyHeader = "Idempotency-Key";

    private readonly AsyncLocal<IdempotencyKeySequence?> _currentKeys = new();

    /// <summary>
    /// Sends the writes of one edit through a shared SDK client, with the caller's key on each of them. Those
    /// clients take no key, so the key travels with the call and is attached when the request leaves.
    /// </summary>
    private async Task<T> SendWithKeyAsync<T>(string? idempotencyKey, Func<Task<T>> send, int writeCount = 1)
    {
        EnsureUsableIdempotencyKey(idempotencyKey, writeCount);
        _currentKeys.Value = idempotencyKey is null ? null : new IdempotencyKeySequence(idempotencyKey);
        return await send().ConfigureAwait(false);
    }

    private ValueTask PrepareSdkRequestAsync(HttpRequestMessage request, CancellationToken ct)
    {
        StartRestRead();
        if (request.Method != HttpMethod.Get && _currentKeys.Value is { } keys)
        {
            AttachIdempotencyKey(request, keys.Next());
        }

        return ApplyHttpAuthenticationAsync(request, ct);
    }

    private static void AttachIdempotencyKey(HttpRequestMessage request, string? idempotencyKey)
    {
        if (idempotencyKey is not null)
        {
            request.Headers.Add(IdempotencyKeyHeader, idempotencyKey);
        }
    }

    private static void EnsureUsableIdempotencyKey(string? idempotencyKey, int writeCount = 1)
    {
        if (idempotencyKey is null)
        {
            return;
        }

        var longestKey = IdempotencyKeySequence.GetKey(idempotencyKey, writeCount);
        if (idempotencyKey.Length == 0 || longestKey.Length > MaxIdempotencyKeyLength || idempotencyKey.Any(character => character is < '!' or > '~'))
        {
            throw new ArgumentException(
                $"An idempotency key must have 1 to {MaxIdempotencyKeyLength} ASCII characters without spaces or control characters.",
                nameof(idempotencyKey));
        }
    }

    private static void EnsureNoIdempotencyKey(string? idempotencyKey, string operation)
    {
        EnsureUsableIdempotencyKey(idempotencyKey);
        if (idempotencyKey is not null)
        {
            throw new HonuaIdempotencyNotSupportedException(operation);
        }
    }

    /// <summary>Gives each request of one edit its own key, so that the server does not take the second for a repeat of the first.</summary>
    private sealed class IdempotencyKeySequence(string key)
    {
        private int _used;

        public string Next() => GetKey(key, Interlocked.Increment(ref _used));

        public static string GetKey(string key, int position)
            => position <= 1 ? key : string.Create(CultureInfo.InvariantCulture, $"{key}:{position}");
    }
}
