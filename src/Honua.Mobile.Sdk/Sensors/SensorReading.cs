// Copyright (c) Honua, Inc. and contributors.
// Licensed under the Apache License, Version 2.0. See the LICENSE file in the repository root.

namespace Honua.Mobile.Sdk.Sensors;

/// <summary>
/// A single measurement emitted by a sensor. A platform transport decodes wire frames
/// into readings, and the portable ingestion pipeline buffers and aggregates them for
/// downstream consumers.
/// </summary>
/// <param name="SensorId">
/// Stable identifier of the physical sensor or IoT device (for example a BLE
/// peripheral address or a logical device name).
/// </param>
/// <param name="Channel">
/// The measurement channel on that sensor — a single device can expose several
/// (for example <c>temperature</c>, <c>humidity</c>, <c>battery</c>). The
/// channel is the unit of aggregation and binding.
/// </param>
/// <param name="Value">The measured value.</param>
/// <param name="Unit">
/// The unit the value is expressed in (for example <c>degC</c>, <c>%</c>,
/// <c>ppm</c>), or <see langword="null"/> when dimensionless. Compatible with
/// <see cref="SensorUnits"/> conversions.
/// </param>
/// <param name="TimestampUtc">When the measurement was taken (UTC).</param>
/// <param name="Quality">The reading's quality flag.</param>
public readonly record struct SensorReading(
    string SensorId,
    string Channel,
    double Value,
    string? Unit,
    DateTimeOffset TimestampUtc,
    SensorQuality Quality = SensorQuality.Good)
{
    /// <summary>Whether this reading is usable for aggregation or binding (its quality is not <see cref="SensorQuality.Bad"/> and its value is finite).</summary>
    public bool IsUsable => Quality != SensorQuality.Bad && double.IsFinite(Value);

    /// <summary>The age of this reading relative to a reference instant (typically UTC now).</summary>
    /// <param name="asOfUtc">Reference instant.</param>
    /// <returns>The non-negative age; zero for readings stamped in the future.</returns>
    public TimeSpan AgeAt(DateTimeOffset asOfUtc)
    {
        var age = asOfUtc - TimestampUtc;
        return age < TimeSpan.Zero ? TimeSpan.Zero : age;
    }
}
