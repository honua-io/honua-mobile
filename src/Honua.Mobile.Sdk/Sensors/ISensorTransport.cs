// Copyright (c) Honua, Inc. and contributors.
// Licensed under the Apache License, Version 2.0. See the LICENSE file in the repository root.

namespace Honua.Mobile.Sdk.Sensors;

/// <summary>
/// Platform-neutral transport abstraction for a sensor link. Platform layers implement
/// this contract with Bluetooth, USB-serial, or OS NFC stacks to open and close a link
/// and surface decoded <see cref="SensorReading"/> instances plus connection state.
/// </summary>
/// <remarks>
/// Buffering, aggregation, and downstream binding sit above this transport seam. A
/// deterministic <see cref="ReplaySensorTransport"/> ships alongside this interface so
/// the full ingestion pipeline can be exercised without physical hardware.
/// </remarks>
public interface ISensorTransport : IAsyncDisposable
{
    /// <summary>The current link state.</summary>
    SensorConnectionState State { get; }

    /// <summary>Raised whenever <see cref="State"/> changes.</summary>
    event EventHandler<SensorConnectionState>? StateChanged;

    /// <summary>Raised for each reading the transport decodes off the wire.</summary>
    event EventHandler<SensorReading>? ReadingReceived;

    /// <summary>Opens the link and begins streaming. Idempotent.</summary>
    /// <param name="cancellationToken">Cancels the connect attempt.</param>
    /// <returns>A task that completes when the connection attempt finishes.</returns>
    Task ConnectAsync(CancellationToken cancellationToken = default);

    /// <summary>Closes the link and stops streaming. Idempotent.</summary>
    /// <param name="cancellationToken">Cancels the disconnect.</param>
    /// <returns>A task that completes when the link is closed.</returns>
    Task DisconnectAsync(CancellationToken cancellationToken = default);
}
