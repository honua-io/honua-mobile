// Copyright (c) Honua, Inc. and contributors.
// Licensed under the Apache License, Version 2.0. See the LICENSE file in the repository root.

namespace Honua.Mobile.Offline.GeoPackage;

/// <summary>Names a feature that a download did not bring.</summary>
/// <param name="ObjectId">The object ID of the feature in the cache.</param>
/// <param name="ServerId">The identifier of the feature on the server when that is not the object ID, or null.</param>
public readonly record struct CachedFeatureKey(long ObjectId, string? ServerId);

/// <summary>Asks the server for features and returns the JSON of each one that it still has.</summary>
/// <param name="features">The features to look for.</param>
/// <param name="ct">Cancellation token.</param>
public delegate Task<IReadOnlyList<string>> FindServerFeatures(IReadOnlyList<CachedFeatureKey> features, CancellationToken ct);
