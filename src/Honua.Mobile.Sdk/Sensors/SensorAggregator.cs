// Copyright (c) Honua, Inc. and contributors.
// Licensed under the Apache License, Version 2.0. See the LICENSE file in the repository root.

namespace Honua.Mobile.Sdk.Sensors;

/// <summary>How a window of <see cref="SensorReading"/> values collapses to a single value.</summary>
public enum SensorAggregation
{
    /// <summary>The most recent reading's value.</summary>
    Latest = 0,

    /// <summary>The arithmetic mean of the window.</summary>
    Average = 1,

    /// <summary>The minimum value in the window.</summary>
    Minimum = 2,

    /// <summary>The maximum value in the window.</summary>
    Maximum = 3,
}

/// <summary>
/// The result of aggregating a window of readings: the value, the unit it carries
/// (taken from the newest contributing reading), the timestamp of the newest contributing
/// reading, the worst quality seen, and how many readings contributed.
/// </summary>
/// <param name="Value">The aggregated value.</param>
/// <param name="Unit">The unit of the contributing readings, or <see langword="null"/>.</param>
/// <param name="TimestampUtc">Timestamp of the newest contributing reading.</param>
/// <param name="Quality">The worst (highest) quality flag among contributors.</param>
/// <param name="SampleCount">Number of readings that contributed.</param>
public readonly record struct SensorAggregateResult(
    double Value,
    string? Unit,
    DateTimeOffset TimestampUtc,
    SensorQuality Quality,
    int SampleCount);

/// <summary>
/// Collapses a window of readings into a single value. Operates over a snapshot from a
/// <see cref="SensorReadingBuffer"/> as a pure function of the readings.
/// </summary>
public static class SensorAggregator
{
    /// <summary>
    /// Aggregates a window of readings. Readings flagged <see cref="SensorQuality.Bad"/>
    /// are excluded; the result's quality is the worst flag among the readings that
    /// did contribute. The unit and timestamp come from the newest contributing reading,
    /// and earlier usable readings with compatible units are converted to that unit
    /// before computing the aggregate.
    /// </summary>
    /// <param name="readings">The window to aggregate (oldest to newest).</param>
    /// <param name="aggregation">The aggregation to apply.</param>
    /// <returns>The aggregate, or <see langword="null"/> when no usable readings exist.</returns>
    /// <exception cref="InvalidOperationException">
    /// Thrown when usable readings in the window carry incompatible units that cannot
    /// be converted to the newest reading's unit.
    /// </exception>
    public static SensorAggregateResult? Aggregate(
        IReadOnlyList<SensorReading> readings,
        SensorAggregation aggregation)
    {
        ArgumentNullException.ThrowIfNull(readings);

        SensorReading? newest = null;
        foreach (var reading in readings)
        {
            if (!reading.IsUsable)
            {
                continue;
            }

            if (newest is null || reading.TimestampUtc >= newest.Value.TimestampUtc)
            {
                newest = reading;
            }
        }

        if (newest is null)
        {
            return null;
        }

        var targetUnit = newest.Value.Unit;
        var quality = SensorQuality.Good;
        var count = 0;
        var sum = 0.0;
        var min = double.PositiveInfinity;
        var max = double.NegativeInfinity;

        foreach (var reading in readings)
        {
            if (!reading.IsUsable)
            {
                continue;
            }

            if (!SensorUnits.TryConvert(reading.Value, reading.Unit, targetUnit, out var converted))
            {
                throw new InvalidOperationException(
                    $"Cannot aggregate incompatible sensor units '{reading.Unit}' and '{targetUnit}'.");
            }

            if (!double.IsFinite(converted))
            {
                continue;
            }

            count++;
            sum += converted;
            min = Math.Min(min, converted);
            max = Math.Max(max, converted);

            if (reading.Quality > quality)
            {
                quality = reading.Quality;
            }
        }

        if (count == 0)
        {
            return null;
        }

        var value = aggregation switch
        {
            SensorAggregation.Latest => newest.Value.Value,
            SensorAggregation.Average => sum / count,
            SensorAggregation.Minimum => min,
            SensorAggregation.Maximum => max,
            _ => throw new ArgumentOutOfRangeException(nameof(aggregation), aggregation, "Unknown aggregation."),
        };

        return new SensorAggregateResult(value, targetUnit, newest.Value.TimestampUtc, quality, count);
    }
}
