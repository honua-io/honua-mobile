// Copyright (c) Honua, Inc. and contributors.
// Licensed under the Apache License, Version 2.0. See the LICENSE file in the repository root.

using Honua.Mobile.Offline.Sync;
using Microsoft.Maui.Networking;

namespace Honua.Mobile.Maui;

/// <summary>
/// Reports the network state of the device. Any network counts as online, because a server may be reachable on a
/// local network without internet access.
/// </summary>
public sealed class MauiConnectivityStateProvider : IConnectivityStateProvider, IDisposable
{
    private readonly IConnectivity _connectivity;

    /// <summary>Initializes a new <see cref="MauiConnectivityStateProvider"/>.</summary>
    /// <param name="connectivity">The platform connectivity service.</param>
    public MauiConnectivityStateProvider(IConnectivity connectivity)
    {
        _connectivity = connectivity ?? throw new ArgumentNullException(nameof(connectivity));
        _connectivity.ConnectivityChanged += OnPlatformConnectivityChanged;
    }

    /// <inheritdoc />
    public event EventHandler? ConnectivityChanged;

    /// <inheritdoc />
    public bool IsOnline => _connectivity.NetworkAccess != NetworkAccess.None;

    /// <summary>Stops listening for platform network changes.</summary>
    public void Dispose() => _connectivity.ConnectivityChanged -= OnPlatformConnectivityChanged;

    private void OnPlatformConnectivityChanged(object? sender, ConnectivityChangedEventArgs e)
        => ConnectivityChanged?.Invoke(this, EventArgs.Empty);
}
