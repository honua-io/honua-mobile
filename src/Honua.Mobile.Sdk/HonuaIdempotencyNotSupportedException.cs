// Copyright (c) Honua, Inc. and contributors.
// Licensed under the Apache License, Version 2.0. See the LICENSE file in the repository root.

namespace Honua.Mobile.Sdk;

/// <summary>
/// Thrown before anything is sent when an edit has an idempotency key that the server would ignore, so that a
/// retry could save the edit twice.
/// </summary>
public sealed class HonuaIdempotencyNotSupportedException : NotSupportedException
{
    /// <summary>Initializes a new <see cref="HonuaIdempotencyNotSupportedException"/>.</summary>
    /// <param name="operation">What the server cannot repeat safely, for example "adding an item".</param>
    public HonuaIdempotencyNotSupportedException(string operation)
        : base($"The server does not honour an idempotency key when {operation}, so a retry could save it twice. " +
               "Check the server for the first attempt before you send it again without a key.")
    {
    }
}
