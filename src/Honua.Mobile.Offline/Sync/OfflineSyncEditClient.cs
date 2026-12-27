// Copyright (c) Honua, Inc. and contributors.
// Licensed under the Apache License, Version 2.0. See the LICENSE file in the repository root.

using System.Net;
using Honua.Mobile.Offline.GeoPackage;
using Honua.Mobile.Sdk;
using Honua.Mobile.Sdk.Auth;
using Honua.Sdk.Abstractions;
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
    private readonly GeoPackageSdkOfflineStoreAdapter? _journal;

    /// <summary>Initializes a new <see cref="OfflineSyncEditClient"/>.</summary>
    /// <param name="inner">Client that sends the edits.</param>
    /// <param name="journal">
    /// Queue that the edits come from. It is needed to add OGC API Features items, because the server saves a repeated
    /// add twice and the queue records whether an add was already sent.
    /// </param>
    public OfflineSyncEditClient(IHonuaFeatureEditClient inner, GeoPackageSdkOfflineStoreAdapter? journal = null)
    {
        _inner = inner ?? throw new ArgumentNullException(nameof(inner));
        _journal = journal;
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
        return SendAsync(
            request,
            () => IsOneOgcAdd(request) && _journal is not null
                ? SendUnrepeatableAddAsync(_journal, request, cancellationToken)
                : IsOgcDelete(request) && _journal?.FindClaimedOperation(request) is { } operationId
                    ? SendDeleteAsync(
                        _journal,
                        operationId,
                        () => client.ApplyIdempotentEditsAsync(request, idempotencyKey, cancellationToken),
                        cancellationToken)
                    : client.ApplyIdempotentEditsAsync(request, idempotencyKey, cancellationToken),
            cancellationToken);
    }

    private static bool IsOgcDelete(FeatureEditRequest request)
        => !string.IsNullOrWhiteSpace(request.Source.CollectionId) &&
           request is { Adds.Count: 0, Updates.Count: 0, Patches.Count: 0 } &&
           request.DeleteIds.Count + request.DeleteObjectIds.Count > 0;

    private static bool IsOneOgcAdd(FeatureEditRequest request)
        => !string.IsNullOrWhiteSpace(request.Source.CollectionId) &&
           request is { Adds.Count: 1, Updates.Count: 0, Patches.Count: 0, DeleteIds.Count: 0, DeleteObjectIds.Count: 0 };

    /// <summary>
    /// Sends an add that the server would save again on a repeat. The queue records the send first, so that an add
    /// whose answer was lost is refused instead of repeated.
    /// </summary>
    private async Task<FeatureEditResponse> SendUnrepeatableAddAsync(
        GeoPackageSdkOfflineStoreAdapter journal, FeatureEditRequest request, CancellationToken cancellationToken)
    {
        await EnsureServerAnswersAsync(request.Source, cancellationToken).ConfigureAwait(false);
        if (journal.FindClaimedOperation(request) is not { } operationId ||
            !await journal.TryBeginUnrepeatableSendAsync(operationId, cancellationToken).ConfigureAwait(false))
        {
            throw new HonuaIdempotencyNotSupportedException("an OGC API Features item is added");
        }

        FeatureEditResponse response;
        try
        {
            response = await _inner.ApplyEditsAsync(request, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (IsBeforeSending(ex) || IsRefusal((ex as HonuaException)?.HttpStatus))
        {
            await journal.EndUnrepeatableSendAsync(operationId).ConfigureAwait(false);
            throw;
        }

        if (!response.Succeeded && IsRefusal((response.Error ?? response.AddResults.Select(result => result.Error).FirstOrDefault())?.Code))
        {
            await journal.EndUnrepeatableSendAsync(operationId).ConfigureAwait(false);
        }

        return response;
    }

    /// <summary>
    /// Sends a delete. The server does not recognise a repeat and answers that the feature is missing. When the answer to
    /// an earlier send was lost, that shows that the feature is deleted.
    /// </summary>
    private static async Task<FeatureEditResponse> SendDeleteAsync(
        GeoPackageSdkOfflineStoreAdapter journal,
        string operationId,
        Func<Task<FeatureEditResponse>> send,
        CancellationToken cancellationToken)
    {
        var isFirstSend = await journal.TryBeginUnrepeatableSendAsync(operationId, cancellationToken).ConfigureAwait(false);
        FeatureEditResponse response;
        try
        {
            response = await send().ConfigureAwait(false);
        }
        catch (Exception ex) when (isFirstSend && (IsBeforeSending(ex) || IsRefusal((ex as HonuaException)?.HttpStatus)))
        {
            await journal.EndUnrepeatableSendAsync(operationId).ConfigureAwait(false);
            throw;
        }

        if (!isFirstSend)
        {
            return response with
            {
                Error = IsMissing(response.Error) ? null : response.Error,
                DeleteResults = response.DeleteResults
                    .Select(result => IsMissing(result.Error) ? result with { Succeeded = true, Error = null } : result)
                    .ToArray(),
            };
        }

        var errors = response.DeleteResults.Select(result => result.Error).Append(response.Error).OfType<FeatureEditError>().ToArray();
        if (errors.Length > 0 && errors.All(error => IsRefusal(error.Code)) && !response.DeleteResults.Any(result => result.Succeeded))
        {
            await journal.EndUnrepeatableSendAsync(operationId).ConfigureAwait(false);
        }

        return response;
    }

    private static bool IsMissing(FeatureEditError? error)
        => (HttpStatusCode?)error?.Code is HttpStatusCode.NotFound or HttpStatusCode.Gone;

    /// <summary>
    /// Asks the server for one feature, so that a device without a connection stops here and the add stays unsent.
    /// The HTTP handlers of the platforms do not all report whether a failed request left the device.
    /// </summary>
    private async Task EnsureServerAnswersAsync(FeatureSource source, CancellationToken cancellationToken)
    {
        if (_inner is not IHonuaFeatureQueryClient queryClient)
        {
            return;
        }

        try
        {
            await queryClient.QueryAsync(
                new FeatureQueryRequest { Source = source, Limit = 1, IncludeGeometry = false }, cancellationToken).ConfigureAwait(false);
        }
        catch (HonuaException ex) when (!MobileSyncProblemHelper.FromException(ex).Retryable)
        {
            // A final answer shows that the server is working. The add gets its own.
        }
    }

    private static bool IsBeforeSending(Exception exception)
    {
        var cause = exception is HonuaTransportException ? exception.InnerException : exception;
        return cause is ArgumentException or NotSupportedException or HonuaMobileAuthException or HttpRequestException
        {
            HttpRequestError: HttpRequestError.NameResolutionError or HttpRequestError.ConnectionError
                or HttpRequestError.SecureConnectionError or HttpRequestError.ProxyTunnelError,
        };
    }

    private static bool IsRefusal(int? httpStatus)
        => (HttpStatusCode?)httpStatus is
            >= HttpStatusCode.BadRequest and < HttpStatusCode.InternalServerError and not HttpStatusCode.RequestTimeout;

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
            var problem = ex switch
            {
                NotSupportedException when request.Patches.Count == 0 =>
                    new MobileSyncProblem(MobileSyncProblemCategory.InvalidOperation, ex.Message, Retryable: false),
                HonuaException refused when IsFirstAttemptStillRunning(refused.HttpStatus, refused.Message) =>
                    CreateStillRunningProblem(refused.Message),
                _ => MobileSyncProblemHelper.FromException(ex),
            };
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
        if (error is null)
        {
            return null;
        }

        var problem = IsFirstAttemptStillRunning(error.Code, error.Message)
            ? CreateStillRunningProblem(error.Message)
            : MobileSyncProblemHelper.FromErrorCode(error.Code, error.Message);
        if (problem.PausesSync)
        {
            throw new MobileSyncException(problem, new InvalidOperationException(error.Message));
        }

        return CreateEngineError(problem, error.Message);
    }

    /// <summary>
    /// The server answers 409 when a repeat arrives before it has finished the first attempt. That is not an edit
    /// conflict: a later repeat gets the answer of the first attempt.
    /// </summary>
    private static bool IsFirstAttemptStillRunning(int? code, string? message)
        => code == (int)HttpStatusCode.Conflict &&
           message is not null &&
           message.Contains("same Idempotency-Key is already being processed", StringComparison.OrdinalIgnoreCase);

    private static MobileSyncProblem CreateStillRunningProblem(string? message)
        => new(MobileSyncProblemCategory.Transport, message ?? string.Empty, Retryable: true);

    /// <summary>
    /// The engine decides from HTTP codes and knows only some of the retryable ones. It also takes any message that
    /// contains "conflict" for an edit conflict, which could overwrite or drop a rejected edit.
    /// </summary>
    private static FeatureEditError CreateEngineError(MobileSyncProblem problem, string? message)
    {
        var safeMessage = message ?? string.Empty;
        if (problem.Category == MobileSyncProblemCategory.Conflict)
        {
            return new FeatureEditError { Code = 409, Message = safeMessage };
        }

        var genericMessage = problem.Retryable ? "The server could not apply the edit yet." : "The server rejected the edit.";
        return new FeatureEditError
        {
            Code = problem.Retryable ? 503 : 400,
            Message = safeMessage.Contains("conflict", StringComparison.OrdinalIgnoreCase) ? genericMessage : safeMessage,
        };
    }
}
