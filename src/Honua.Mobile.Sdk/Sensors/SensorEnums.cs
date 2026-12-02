// Copyright (c) Honua, Inc. and contributors.
// Licensed under the Apache License, Version 2.0. See the LICENSE file in the repository root.

namespace Honua.Mobile.Sdk.Sensors;

/// <summary>Quality flag carried by a <see cref="SensorReading"/>.</summary>
public enum SensorQuality
{
    /// <summary>The reading is trustworthy.</summary>
    Good = 0,

    /// <summary>The reading is suspect (for example out of calibration range) but not invalid.</summary>
    Uncertain = 1,

    /// <summary>The reading is invalid and must not be bound to a field.</summary>
    Bad = 2,
}

/// <summary>
/// Connection state of an <see cref="ISensorSource"/> and its underlying transport.
/// Platform radio implementations map their own lifecycle (scanning, pairing, GATT subscribe)
/// onto these states.
/// </summary>
public enum SensorConnectionState
{
    /// <summary>Not connected; no readings will arrive.</summary>
    Disconnected = 0,

    /// <summary>A connection attempt is in progress.</summary>
    Connecting = 1,

    /// <summary>Connected and streaming readings.</summary>
    Connected = 2,

    /// <summary>The connection faulted; the source may auto-retry to <see cref="Connecting"/>.</summary>
    Faulted = 3,
}

/// <summary>
/// Broad family of a sensor, allowing UI and downstream bindings to reason about a source
/// without knowing the concrete hardware device.
/// </summary>
public enum SensorType
{
    /// <summary>Unknown or unspecified sensor family.</summary>
    Unknown = 0,

    /// <summary>Environmental probe (temperature, humidity, pressure, gas).</summary>
    Environmental = 1,

    /// <summary>External GNSS or positioning receiver.</summary>
    Positioning = 2,

    /// <summary>Laser or ultrasonic rangefinder or distance meter.</summary>
    Rangefinder = 3,

    /// <summary>Radiation, sound-level, or other physical-quantity meter.</summary>
    Meter = 4,

    /// <summary>Generic industrial or IoT telemetry source.</summary>
    Industrial = 5,
}
