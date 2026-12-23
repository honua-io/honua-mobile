// Copyright (c) Honua, Inc. and contributors.
// Licensed under the Apache License, Version 2.0. See the LICENSE file in the repository root.

using Honua.Sdk.Abstractions.Features;

namespace Honua.Mobile.Offline.Sync;

/// <summary>
/// Edit client for the SDK offline sync engine. It stops the upload with a <see cref="MobileSyncException"/>
/// when the server gives no answer or needs a new sign-in, and turns every other server failure into a response
/// for the edit that caused it, so that one edit cannot stop the others.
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
        => SendAsync(request, () => _inner.ApplyEditsAsync(request, cancellationToken), cancellationToken);

    /// <inheritdoc />
    public Task<FeatureEditResponse> ApplyIdempotentEditsAsync(
        FeatureEditRequest request, string idempotencyKey, CancellationToken cancellationToken = default)
    {
        var client = _inner as IHonuaIdempotentFeatureEditClient
            ?? throw new NotSupportedException("The registered feature edit client does not support idempotent edits.");
        return SendAsync(request, () => client.ApplyIdempotentEditsAsync(request, idempotencyKey, cancellationToken), cancellationToken);
    }

    private async Task<FeatureEditResponse> SendAsync(
        FeatureEditRequest request, Func<Task<FeatureEditResponse>> send, CancellationToken cancellationToken)
    {
        try
        {
            var response = await send().ConfigureAwait(false);
            if (request.ForceWrite && response.Succeeded)
            {
                MobileSyncTelemetry.RecordConflict("client_wins");
            }

            return response with
            {
                Error = ToEngineError(response.Error),
                AddResults = ToEngineResults(response.AddResults),
                UpdateResults = ToEngineResults(response.UpdateResults),
                PatchResults = ToEngineResults(response.PatchResults),
                DeleteResults = ToEngineResults(response.DeleteResults),
            };
        }
        catch (Exception ex) when (ex is not MobileSyncException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var problem = MobileSyncProblemHelper.FromException(ex);
            if (problem.PausesSync)
            {
                throw new MobileSyncException(problem, ex);
            }

            if (problem.Category is MobileSyncProblemCategory.Unknown or MobileSyncProblemCategory.LocalStorage)
            {
                throw;
            }

            return new FeatureEditResponse
            {
                ProviderName = ProviderName,
                Error = CreateEngineError(problem, problem.Message),
            };
        }
    }

    private static FeatureEditResult[] ToEngineResults(IReadOnlyList<FeatureEditResult> results)
        => results.Select(result => result with { Error = ToEngineError(result.Error) }).ToArray();

    private static FeatureEditError? ToEngineError(FeatureEditError? error)
    {
        if (error?.Code is not { } code)
        {
            return error;
        }

        var problem = MobileSyncProblemHelper.FromErrorCode(code, error.Message);
        if (problem.PausesSync)
        {
            throw new MobileSyncException(problem, new InvalidOperationException(error.Message));
        }

        return CreateEngineError(problem, error.Message);
    }

    /// <summary>
    /// The engine decides from HTTP codes and knows only some of the retryable ones. It also takes any message that
    /// contains "conflict" for an edit conflict, which could overwrite or drop a rejected edit.
    /// </summary>
    private static FeatureEditError CreateEngineError(MobileSyncProblem problem, string message)
    {
        if (problem.Category == MobileSyncProblemCategory.Conflict)
        {
            return new FeatureEditError { Code = 409, Message = message };
        }

        var genericMessage = problem.Retryable ? "The server could not apply the edit yet." : "The server rejected the edit.";
        return new FeatureEditError
        {
            Code = problem.Retryable ? 503 : 400,
            Message = message.Contains("conflict", StringComparison.OrdinalIgnoreCase) ? genericMessage : message,
        };
    }
}
