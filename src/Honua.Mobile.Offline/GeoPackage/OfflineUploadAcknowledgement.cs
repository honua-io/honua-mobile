// Copyright (c) Honua, Inc. and contributors.
// Licensed under the Apache License, Version 2.0. See the LICENSE file in the repository root.

namespace Honua.Mobile.Offline.GeoPackage;

/// <summary>What the server answered to an uploaded edit.</summary>
public sealed record OfflineUploadAcknowledgement
{
    /// <summary>Identifier of the edit.</summary>
    public required string OperationId { get; init; }

    /// <summary>Layer that was edited.</summary>
    public required string LayerKey { get; init; }

    /// <summary>Collection on the server that was edited.</summary>
    public required string TargetCollection { get; init; }

    /// <summary>Identifiers that the server gave the features.</summary>
    public required IReadOnlyList<string> ServerFeatureIds { get; init; }

    /// <summary>Time of the answer, in UTC.</summary>
    public required DateTimeOffset UploadedAtUtc { get; init; }
}
