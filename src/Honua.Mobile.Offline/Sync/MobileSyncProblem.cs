// Copyright (c) Honua, Inc. and contributors.
// Licensed under the Apache License, Version 2.0. See the LICENSE file in the repository root.

using System.Net;
using Grpc.Core;
using Honua.Mobile.Offline.GeoPackage;
using Honua.Mobile.Sdk;
using Honua.Mobile.Sdk.Auth;
using Honua.Sdk.Abstractions;
using Honua.Sdk.GeoServices.FeatureServer.Exceptions;
using Honua.Sdk.Grpc;

namespace Honua.Mobile.Offline.Sync;

/// <summary>
/// Per-feature <c>applyEdits</c> error-classification codes published by Honua Server in the
/// HTTP-200 edit result envelope (honua-server <c>GeoServicesEditErrorCodes</c>, renumbered in
/// honua-server #12522 to align with the published feature service error table and Honua-specific
/// 3001-3005 codes). Requires Honua Server with #12522 or later (earlier servers used 1003 for
/// delete-not-found and 1002/1004/1005 for conflict/lock). Clients branch on these codes rather
/// than parsing sanitized error text.
/// </summary>
internal static class GeoServicesEditErrorCodes
{
    /// <summary>Unclassified / fallback failure (unexpected provider error).</summary>
    public const int Generic = 1000;

    /// <summary>Rolled back because a sibling operation failed under <c>rollbackOnFailure=true</c>.</summary>
    public const int RolledBack = 1003;

    /// <summary>Denied by an owner-based edit policy.</summary>
    public const int NotPermitted = 1007;

    /// <summary>The target feature for an update or delete does not exist (or is hidden by row-level security).</summary>
    public const int NotFound = 1011;

    /// <summary>Update/delete object id missing, non-numeric, or unresolvable (request-shape error).</summary>
    public const int InvalidObjectId = 3001;

    /// <summary>Update conflict: optimistic-concurrency/version mismatch — the row changed since read.</summary>
    public const int UpdateConflict = 3002;

    /// <summary>The feature is locked by another editor/session (HTTP 423 semantics).</summary>
    public const int Locked = 3003;

    /// <summary>Invalid attributes/geometry, attribute-rule, or contingent-value violation (request-shape error).</summary>
    public const int ValidationFailed = 3004;

    /// <summary>The outcome of the commit is unknown and must not be blindly retried.</summary>
    public const int CommitOutcomeUnknown = 3005;
}

/// <summary>
/// Sanitized sync failure category safe to surface in mobile sync results.
/// </summary>
public enum MobileSyncProblemCategory
{
    /// <summary>Network, gRPC, HTTP, timeout, or reachability problem.</summary>
    Transport,
    /// <summary>Server-side version conflict.</summary>
    Conflict,
    /// <summary>Local offline storage problem.</summary>
    LocalStorage,
    /// <summary>Malformed queued payload or unsupported operation.</summary>
    InvalidOperation,
    /// <summary>Unclassified failure.</summary>
    Unknown,
    /// <summary>The server gave no answer: the device is offline, the host is unreachable or the request timed out.</summary>
    Unreachable,
    /// <summary>The server does not accept the current sign-in.</summary>
    Authentication,
}

/// <summary>
/// Sanitized sync problem information used for queue state, result failures, and telemetry.
/// </summary>
/// <param name="Category">Failure category.</param>
/// <param name="Message">Safe user-facing message.</param>
/// <param name="Retryable">Whether the failed operation can be retried.</param>
public sealed record MobileSyncProblem(MobileSyncProblemCategory Category, string Message, bool Retryable)
{
    /// <summary>
    /// Whether the problem affects every queued edit, so that sync stops and leaves the queue unchanged.
    /// </summary>
    public bool PausesSync => Category is MobileSyncProblemCategory.Unreachable or MobileSyncProblemCategory.Authentication;
}

/// <summary>
/// Exception raised when sync cannot continue, with provider-specific exception details redacted from the public message.
/// </summary>
public sealed class MobileSyncException : Exception
{
    /// <summary>
    /// Initializes a new <see cref="MobileSyncException"/>.
    /// </summary>
    /// <param name="problem">Sanitized problem details.</param>
    /// <param name="innerException">Original exception retained for diagnostics.</param>
    public MobileSyncException(MobileSyncProblem problem, Exception innerException)
        : base(problem.Message, innerException)
    {
        Problem = problem;
    }

    /// <summary>
    /// Sanitized sync problem details.
    /// </summary>
    public MobileSyncProblem Problem { get; }
}

/// <summary>
/// Shared mapper from provider-specific exceptions to sanitized mobile sync problems.
/// </summary>
public static class MobileSyncProblemHelper
{
    private const string TransportRetryMessage = "Sync transport is unavailable; the operation will retry.";
    private const string TransportTimeoutMessage = "Sync transport timed out; the operation will retry.";
    private const string SignInMessage = "Sign-in is required; queued edits are kept and sync resumes after sign-in.";
    private const string LocalStorageMessage = "Local offline sync storage is unavailable.";
    private const string UnknownRetryMessage = "Sync operation failed; the operation will retry.";

    /// <summary>
    /// Maps an exception to a sanitized sync problem.
    /// </summary>
    /// <param name="exception">Exception to classify.</param>
    /// <returns>Sanitized problem details.</returns>
    public static MobileSyncProblem FromException(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);

        if (exception is MobileSyncException syncException)
        {
            return syncException.Problem;
        }

        if (exception is GeoPackageStorageException or OfflineStoreKeyException || IsSqliteException(exception))
        {
            return new MobileSyncProblem(MobileSyncProblemCategory.LocalStorage, LocalStorageMessage, Retryable: true);
        }

        if (exception is HonuaMobileAuthException)
        {
            return new MobileSyncProblem(MobileSyncProblemCategory.Authentication, SignInMessage, Retryable: true);
        }

        if (exception is HttpRequestException { StatusCode: { } answeredStatus })
        {
            return FromStatusCode(answeredStatus, message: null);
        }

        if (exception is HttpRequestException or HonuaTransportException or HonuaGrpcException { StatusCode: StatusCode.Unavailable })
        {
            return new MobileSyncProblem(MobileSyncProblemCategory.Unreachable, TransportRetryMessage, Retryable: true);
        }

        if (exception is OperationCanceledException or TimeoutException or HonuaGrpcException { StatusCode: StatusCode.DeadlineExceeded or StatusCode.Cancelled })
        {
            return new MobileSyncProblem(MobileSyncProblemCategory.Unreachable, TransportTimeoutMessage, Retryable: true);
        }

        if (exception is HonuaException honuaException)
        {
            return FromHonuaException(honuaException);
        }

        if (exception is ArgumentException)
        {
            return new MobileSyncProblem(MobileSyncProblemCategory.InvalidOperation, exception.Message, Retryable: false);
        }

        if (IsGrpcException(exception))
        {
            return new MobileSyncProblem(MobileSyncProblemCategory.Transport, TransportRetryMessage, Retryable: true);
        }

        return new MobileSyncProblem(MobileSyncProblemCategory.Unknown, UnknownRetryMessage, Retryable: true);
    }

    /// <summary>
    /// Maps a server edit error code to a sync problem.
    /// </summary>
    /// <remarks>
    /// Handles both transport-level HTTP status codes (409/412/429/5xx) and the
    /// per-feature <c>applyEdits</c> classification codes Honua Server emits inside an HTTP-200
    /// result envelope (<see cref="GeoServicesEditErrorCodes"/>, honua-server #12522). The
    /// conflict classes (not-found on update/delete, update-update) are routed to
    /// <see cref="MobileSyncProblemCategory.Conflict"/> so they flow through conflict
    /// resolution instead of being dropped as fatal; transient classes (locked, rolled-back)
    /// are marked retryable.
    /// </remarks>
    /// <param name="code">Provider edit error code.</param>
    /// <param name="message">Optional provider message.</param>
    /// <returns>Sanitized problem details.</returns>
    public static MobileSyncProblem FromErrorCode(int? code, string? message)
    {
        // Per-feature applyEdits conflict classes: surface as Conflict so the offline engine
        // reconciles them rather than discarding the edit as a fatal failure.
        if (code is GeoServicesEditErrorCodes.NotFound
                 or GeoServicesEditErrorCodes.UpdateConflict
                 or 409 or 412)
        {
            return new MobileSyncProblem(MobileSyncProblemCategory.Conflict, message ?? "Conflict", Retryable: false);
        }

        // Per-feature classes that can succeed on a later attempt: a held lock clears, and a
        // sibling-triggered rollback under rollbackOnFailure can re-run once the sibling is fixed.
        if (code is GeoServicesEditErrorCodes.Locked or GeoServicesEditErrorCodes.RolledBack)
        {
            return new MobileSyncProblem(
                MobileSyncProblemCategory.Transport,
                message ?? UnknownRetryMessage,
                Retryable: true);
        }

        if (code is 401 or 498 or 499)
        {
            return new MobileSyncProblem(MobileSyncProblemCategory.Authentication, SignInMessage, Retryable: true);
        }

        // HTTP-style transport codes only (5xx). Bounded to < 600 so it does not swallow the
        // four-digit per-feature classification codes, which are a separate code space.
        if (code is 408 or 425 or 429 or (>= 500 and < 600))
        {
            return new MobileSyncProblem(
                MobileSyncProblemCategory.Transport,
                message ?? TransportRetryMessage,
                Retryable: true);
        }

        // Remaining per-feature classes (generic, invalid-object-id, validation, not-permitted,
        // commit-outcome-unknown) and any other non-success code will not safely succeed on a blind retry.
        return new MobileSyncProblem(
            MobileSyncProblemCategory.InvalidOperation,
            message ?? "Fatal error",
            Retryable: false);
    }

    /// <summary>
    /// Maps an HTTP status code to a sync problem.
    /// </summary>
    /// <param name="statusCode">HTTP status code.</param>
    /// <param name="message">Optional server message.</param>
    /// <returns>Sanitized problem details.</returns>
    public static MobileSyncProblem FromStatusCode(HttpStatusCode statusCode, string? message)
    {
        if (statusCode is HttpStatusCode.Conflict or HttpStatusCode.PreconditionFailed)
        {
            return new MobileSyncProblem(MobileSyncProblemCategory.Conflict, message ?? "Conflict", Retryable: false);
        }

        if (statusCode == HttpStatusCode.RequestTimeout ||
            (int)statusCode is 425 or 429 ||
            (int)statusCode >= 500)
        {
            return new MobileSyncProblem(
                MobileSyncProblemCategory.Transport,
                string.IsNullOrWhiteSpace(message) ? TransportRetryMessage : message,
                Retryable: true);
        }

        // A lapsed sign-in says nothing about the edit, so the edit must survive until the user signs in
        // again. 403 Forbidden is a denial of this edit and stays permanent.
        if (statusCode == HttpStatusCode.Unauthorized)
        {
            return new MobileSyncProblem(MobileSyncProblemCategory.Authentication, SignInMessage, Retryable: true);
        }

        return new MobileSyncProblem(
            MobileSyncProblemCategory.InvalidOperation,
            string.IsNullOrWhiteSpace(message) ? "Sync request was rejected." : message,
            Retryable: false);
    }

    private static MobileSyncProblem FromHonuaException(HonuaException exception)
        => exception switch
        {
            { FailureKind: HonuaFailureKind.Authentication } =>
                new MobileSyncProblem(MobileSyncProblemCategory.Authentication, SignInMessage, Retryable: true),
            HonuaGrpcException
            {
                StatusCode: StatusCode.FailedPrecondition or StatusCode.OutOfRange or StatusCode.Unimplemented or StatusCode.DataLoss,
            } => new MobileSyncProblem(MobileSyncProblemCategory.InvalidOperation, exception.Message, Retryable: false),
            HonuaFeatureServerException { StatusCode: HttpStatusCode.OK } answered =>
                FromErrorCode(answered.GeoServicesErrorCode, answered.Message),
            { HttpStatus: { } status } => FromStatusCode((HttpStatusCode)status, exception.Message),
            { Retryable: true } or { FailureKind: HonuaFailureKind.Unknown } =>
                new MobileSyncProblem(MobileSyncProblemCategory.Transport, exception.Message, Retryable: true),
            { FailureKind: HonuaFailureKind.Conflict } =>
                new MobileSyncProblem(MobileSyncProblemCategory.Conflict, exception.Message, Retryable: false),
            _ => new MobileSyncProblem(MobileSyncProblemCategory.InvalidOperation, exception.Message, Retryable: false),
        };

    private static bool IsGrpcException(Exception exception)
    {
        var typeName = exception.GetType().FullName;
        return ContainsOrdinalIgnoreCase(typeName, "Grpc") ||
               ContainsOrdinalIgnoreCase(exception.Message, "RpcException") ||
               ContainsOrdinalIgnoreCase(exception.Message, "StatusCode=");
    }

    private static bool IsSqliteException(Exception exception)
    {
        var typeName = exception.GetType().FullName;
        return ContainsOrdinalIgnoreCase(typeName, "Sqlite") ||
               ContainsOrdinalIgnoreCase(exception.Message, "SQLite Error");
    }

    private static bool ContainsOrdinalIgnoreCase(string? value, string token)
        => value is not null && value.Contains(token, StringComparison.OrdinalIgnoreCase);
}
