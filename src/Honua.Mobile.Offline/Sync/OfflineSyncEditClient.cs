// Copyright (c) Honua, Inc. and contributors.
// Licensed under the Apache License, Version 2.0. See the LICENSE file in the repository root.

using Honua.Sdk.Abstractions.Features;

namespace Honua.Mobile.Offline.Sync;

/// <summary>
/// Edit client for the SDK offline sync engine. It stops the upload with a <see cref="MobileSyncException"/>
/// when the server gives no answer, so that no queued edit is charged for an outage.
/// </summary>
public sealed class OfflineSyncEditClient : IHonuaIdempotentFeatureEditClient
{
    private readonly IHonuaFeatureEditClient _inner;

    /// <summary>Initializes a new <see cref="OfflineSyncEditClient"/>.</summary>
    /// <param name="inner">Client that sends the edits.</param>
    public OfflineSyncEditClient(IHonuaFeatureEditClient inner)
    {
        _inner = inner ?? throw new ArgumentNullException(nameof(inner));
    }

    /// <inheritdoc />
    public string ProviderName => _inner.ProviderName;

    /// <inheritdoc />
    public FeatureEditCapabilities EditCapabilities => _inner.EditCapabilities;

    /// <inheritdoc />
    public Task<FeatureEditResponse> ApplyEditsAsync(FeatureEditRequest request, CancellationToken cancellationToken = default)
        => SendAsync(() => _inner.ApplyEditsAsync(request, cancellationToken), cancellationToken);

    /// <inheritdoc />
    public Task<FeatureEditResponse> ApplyIdempotentEditsAsync(
        FeatureEditRequest request, string idempotencyKey, CancellationToken cancellationToken = default)
    {
        var client = _inner as IHonuaIdempotentFeatureEditClient
            ?? throw new NotSupportedException("The registered feature edit client does not support idempotent edits.");
        return SendAsync(() => client.ApplyIdempotentEditsAsync(request, idempotencyKey, cancellationToken), cancellationToken);
    }

    private static async Task<FeatureEditResponse> SendAsync(
        Func<Task<FeatureEditResponse>> send, CancellationToken cancellationToken)
    {
        try
        {
            return await send().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var problem = MobileSyncProblemHelper.FromException(ex);
            if (problem.PausesSync)
            {
                throw new MobileSyncException(problem, ex);
            }

            throw;
        }
    }
}
