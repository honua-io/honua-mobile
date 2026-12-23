// Copyright (c) Honua, Inc. and contributors.
// Licensed under the Apache License, Version 2.0. See the LICENSE file in the repository root.

using System.Text.Json;

namespace Honua.Mobile.Offline.GeoPackage;

/// <summary>A queued edit that cannot be read, so it cannot be sent.</summary>
internal sealed record DamagedEdit(string OperationId, Exception Cause)
{
    public string Reason => $"The queued edit is damaged and cannot be sent. {Cause.Message}";

    /// <summary>Whether reading a stored edit failed because of its content and not because of the database.</summary>
    public static bool IsDamage(Exception exception)
        => exception is JsonException or FormatException or OverflowException or ArgumentException
            or InvalidOperationException or InvalidCastException or KeyNotFoundException or NotSupportedException;
}
