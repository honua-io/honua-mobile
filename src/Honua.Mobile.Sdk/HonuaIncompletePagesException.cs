// Copyright (c) Honua, Inc. and contributors.
// Licensed under the Apache License, Version 2.0. See the LICENSE file in the repository root.

namespace Honua.Mobile.Sdk;

/// <summary>
/// Thrown after the last usable page of a query when the server has more features that paging cannot reach: the server
/// ignores the paging offset, or its pages are so small that the client stops. The pages before it are valid. A
/// refused request or a failed sign-in never raises this exception.
/// </summary>
public sealed class HonuaIncompletePagesException : InvalidOperationException
{
    /// <summary>Initializes a new <see cref="HonuaIncompletePagesException"/>.</summary>
    /// <param name="message">Why paging stopped.</param>
    /// <param name="innerException">Exception of the shared client that stopped paging, if any.</param>
    public HonuaIncompletePagesException(string message, Exception? innerException = null)
        : base(message, innerException)
    {
    }
}
