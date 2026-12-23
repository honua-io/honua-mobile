// Copyright (c) Honua, Inc. and contributors.
// Licensed under the Apache License, Version 2.0. See the LICENSE file in the repository root.

using Honua.Sdk.Abstractions;

namespace Honua.Mobile.Sdk;

/// <summary>
/// The server answered a request with a failure that no protocol client of the Honua .NET SDK describes, for example
/// while a map area or a scene package is downloaded. Catch <see cref="HonuaException"/> to handle every failure.
/// </summary>
public sealed class HonuaRequestException : HonuaException
{
    /// <summary>
    /// Initializes a new <see cref="HonuaRequestException"/>.
    /// </summary>
    /// <param name="message">Reason that the server gave.</param>
    /// <param name="failureReceipt">Failure kind, code and retry advice.</param>
    /// <param name="innerException">Exception that reported the failure, if any.</param>
    public HonuaRequestException(string message, HonuaFailureReceipt failureReceipt, Exception? innerException = null)
        : base(message, innerException)
    {
        FailureReceipt = failureReceipt ?? throw new ArgumentNullException(nameof(failureReceipt));
    }

    /// <summary>HTTP status of the answer, or <see langword="null"/> for gRPC.</summary>
    public override int? HttpStatus => FailureReceipt.TransportStatus;

    /// <inheritdoc />
    public override HonuaProblemDetails? ProblemDetails
        => HonuaProblemDetailsParser.TryParse(ResponseBody, out var problem) ? problem : null;

    /// <inheritdoc />
    public override HonuaFailureReceipt FailureReceipt { get; }

    /// <summary>Body of the answer, cut after 65,536 characters.</summary>
    public string? ResponseBody { get; init; }
}
