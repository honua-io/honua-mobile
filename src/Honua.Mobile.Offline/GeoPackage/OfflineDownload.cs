// Copyright (c) Honua, Inc. and contributors.
// Licensed under the Apache License, Version 2.0. See the LICENSE file in the repository root.

using Honua.Sdk.Abstractions.Features;

namespace Honua.Mobile.Offline.GeoPackage;

/// <summary>
/// The pages of one source that belong together. A feature that is missing can only have been deleted on the server when
/// every page was saved and no other download wrote to the layer in between.
/// </summary>
internal sealed class OfflineDownload
{
    public string Id { get; } = Guid.NewGuid().ToString("N");

    /// <summary>The page that completes the source, or null while more features can follow.</summary>
    public FeatureQueryResult? LastPage { get; set; }

    /// <summary>Queries the source of the download for some of its features, or null when the download cannot be completed.</summary>
    public Func<IReadOnlyList<CachedFeatureKey>, CancellationToken, Task<IReadOnlyList<FeatureQueryResult>>>? FindOnServer { get; init; }

    public bool HasSavedPages { get; set; }

    public bool HasSavedLastPage { get; set; }

    public bool HasOverlap { get; set; }
}
