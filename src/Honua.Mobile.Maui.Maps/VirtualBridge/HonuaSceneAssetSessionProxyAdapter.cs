// Copyright (c) Honua, Inc. and contributors.
// Licensed under the Apache License, Version 2.0. See the LICENSE file in the repository root.

using Honua.Sdk.Scenes;

namespace Honua.Mobile.Maui.Maps.VirtualBridge;

/// <summary>
/// <see cref="IHonuaSceneAssetProxy"/> implementation backed directly by <see cref="HonuaSceneAssetSession"/>
/// (<c>Honua.Sdk.Scenes 5.3.0+</c>), preserving scope enforcement, non-redirecting dispatch, and automatic 401 refresh
/// for <c>GET|HEAD /proxy/scene/{sessionKey}/{*relativeAssetPath}</c>.
/// </summary>
public sealed class HonuaSceneAssetSessionProxyAdapter : IHonuaSceneAssetProxy
{
    private readonly HonuaSceneAssetSession _session;

    /// <summary>
    /// Initializes a new <see cref="HonuaSceneAssetSessionProxyAdapter"/> wrapping <paramref name="session"/>.
    /// </summary>
    public HonuaSceneAssetSessionProxyAdapter(HonuaSceneAssetSession session)
    {
        _session = session ?? throw new ArgumentNullException(nameof(session));
    }

    /// <summary>The underlying SDK scene asset session.</summary>
    public HonuaSceneAssetSession Session => _session;

    /// <inheritdoc />
    public async Task<HttpResponseMessage> SendAsync(
        string relativeAssetPath,
        HttpMethod method,
        string? rangeHeader = null,
        string? ifNoneMatchHeader = null,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(relativeAssetPath);
        ArgumentNullException.ThrowIfNull(method);

        var targetUri = _session.ResolveAssetUri(relativeAssetPath);
        using var request = new HttpRequestMessage(method, targetUri);

        if (!string.IsNullOrWhiteSpace(rangeHeader))
        {
            request.Headers.TryAddWithoutValidation("Range", rangeHeader);
        }

        if (!string.IsNullOrWhiteSpace(ifNoneMatchHeader))
        {
            request.Headers.TryAddWithoutValidation("If-None-Match", ifNoneMatchHeader);
        }

        return await _session.SendAsync(request, ct).ConfigureAwait(false);
    }
}
