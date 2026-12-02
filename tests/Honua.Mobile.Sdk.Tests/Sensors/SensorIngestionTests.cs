// Copyright (c) Honua, Inc. and contributors.
// Licensed under the Apache License, Version 2.0. See the LICENSE file in the repository root.

using Honua.Mobile.Sdk.Sensors;

namespace Honua.Mobile.Sdk.Tests.Sensors;

public sealed class SensorIngestionTests
{
    private static readonly DateTimeOffset Origin = new(2026, 6, 24, 12, 0, 0, TimeSpan.Zero);

    private static SensorReading R(double value, string unit = "degC", int secondsAgo = 0, SensorQuality q = SensorQuality.Good)
        => new("probe-1", "temperature", value, unit, Origin.AddSeconds(-secondsAgo), q);

    // ---- Buffer: bounded + rolling window ---------------------------------

    [Fact]
    public void Buffer_keeps_only_the_most_recent_readings_within_capacity()
    {
        var buffer = new SensorReadingBuffer(capacity: 3);

        for (var i = 1; i <= 5; i++)
        {
            buffer.Add(R(i));
        }

        Assert.Equal(3, buffer.Capacity);
        Assert.Equal(BufferOverflowPolicy.DropOldest, buffer.OverflowPolicy);
        Assert.Equal(3, buffer.Count);
        Assert.Equal([3, 4, 5], buffer.Snapshot().Select(r => r.Value));
        Assert.Equal(5, buffer.Latest!.Value.Value);
        Assert.Equal(2, buffer.DroppedCount);
    }

    [Fact]
    public void Buffer_backpressure_rejects_new_readings_when_full_under_DropNewest()
    {
        var buffer = new SensorReadingBuffer(capacity: 2, BufferOverflowPolicy.DropNewest);

        Assert.True(buffer.Add(R(1)));
        Assert.True(buffer.Add(R(2)));
        Assert.False(buffer.Add(R(3)));
        Assert.False(buffer.Add(R(4)));

        Assert.Equal([1, 2], buffer.Snapshot().Select(r => r.Value));
        Assert.Equal(2, buffer.Latest!.Value.Value);
        Assert.Equal(2, buffer.DroppedCount);
    }

    [Fact]
    public void Buffer_clear_empties_window_and_latest_while_retaining_drop_count()
    {
        var buffer = new SensorReadingBuffer(capacity: 2);
        buffer.Add(R(1));
        buffer.Add(R(2));
        buffer.Add(R(3));

        buffer.Clear();

        Assert.Equal(0, buffer.Count);
        Assert.Null(buffer.Latest);
        Assert.Empty(buffer.Snapshot());
        Assert.Equal(1, buffer.DroppedCount);
    }

    [Fact]
    public void Buffer_rejects_nonpositive_capacity()
        => Assert.Throws<ArgumentOutOfRangeException>(() => new SensorReadingBuffer(0));

    // ---- Reading metadata -------------------------------------------------

    [Fact]
    public void Reading_age_is_non_negative()
    {
        var past = R(20, secondsAgo: 15);
        var future = new SensorReading("probe-1", "temperature", 20, "degC", Origin.AddSeconds(10));

        Assert.Equal(TimeSpan.FromSeconds(15), past.AgeAt(Origin));
        Assert.Equal(TimeSpan.Zero, future.AgeAt(Origin));
        Assert.True(past.IsUsable);
        Assert.False(R(20, q: SensorQuality.Bad).IsUsable);
    }

    // ---- Aggregation: latest / avg / min / max ----------------------------

    [Fact]
    public void Aggregation_computes_latest_average_min_max()
    {
        var window = new[] { R(10, secondsAgo: 4), R(20, secondsAgo: 2), R(30, secondsAgo: 0) };

        Assert.Equal(30, SensorAggregator.Aggregate(window, SensorAggregation.Latest)!.Value.Value);
        Assert.Equal(20, SensorAggregator.Aggregate(window, SensorAggregation.Average)!.Value.Value);
        Assert.Equal(10, SensorAggregator.Aggregate(window, SensorAggregation.Minimum)!.Value.Value);
        Assert.Equal(30, SensorAggregator.Aggregate(window, SensorAggregation.Maximum)!.Value.Value);
    }

    [Fact]
    public void Aggregation_excludes_bad_readings_and_reports_worst_quality()
    {
        var window = new[]
        {
            R(10, secondsAgo: 2),
            R(999, secondsAgo: 1, q: SensorQuality.Bad),
            R(20, secondsAgo: 0, q: SensorQuality.Uncertain),
        };

        var avg = SensorAggregator.Aggregate(window, SensorAggregation.Average)!.Value;
        Assert.Equal(15, avg.Value);
        Assert.Equal(2, avg.SampleCount);
        Assert.Equal(SensorQuality.Uncertain, avg.Quality);
        Assert.Equal("degC", avg.Unit);
        Assert.Equal(Origin, avg.TimestampUtc);
    }

    [Fact]
    public void Aggregation_of_empty_or_all_bad_window_is_null()
    {
        Assert.Null(SensorAggregator.Aggregate([], SensorAggregation.Latest));
        Assert.Null(SensorAggregator.Aggregate([R(1, q: SensorQuality.Bad)], SensorAggregation.Latest));
    }

    [Fact]
    public void Aggregation_rejects_unknown_mode()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            SensorAggregator.Aggregate([R(10)], (SensorAggregation)99));
    }

    [Fact]
    public void Aggregation_converts_mixed_compatible_units_to_newest_reading_unit()
    {
        var window = new[]
        {
            R(0.0, unit: "degC", secondsAgo: 2),    // 32 degF
            R(68.0, unit: "degF", secondsAgo: 0),   // newest -> target unit is degF
        };

        var latest = SensorAggregator.Aggregate(window, SensorAggregation.Latest)!.Value;
        var avg = SensorAggregator.Aggregate(window, SensorAggregation.Average)!.Value;
        var min = SensorAggregator.Aggregate(window, SensorAggregation.Minimum)!.Value;
        var max = SensorAggregator.Aggregate(window, SensorAggregation.Maximum)!.Value;

        Assert.Equal("degF", avg.Unit);
        Assert.Equal(68.0, latest.Value, 6);
        Assert.Equal(50.0, avg.Value, 6);
        Assert.Equal(32.0, min.Value, 6);
        Assert.Equal(68.0, max.Value, 6);
        Assert.Equal(2, avg.SampleCount);
    }

    [Fact]
    public void Aggregation_throws_for_incompatible_units()
    {
        var window = new[]
        {
            R(5.0, unit: "m", secondsAgo: 2),
            R(20.0, unit: "degC", secondsAgo: 0),
        };

        Assert.Throws<InvalidOperationException>(() =>
            SensorAggregator.Aggregate(window, SensorAggregation.Average));
    }

    // ---- Source over replay transport -------------------------------------

    [Fact]
    public async Task Replay_transport_feeds_source_buffers_per_channel()
    {
        await using var transport = new ReplaySensorTransport(
        [
            new SensorReading("env", "temperature", 21.0, "degC", Origin, SensorQuality.Good),
            new SensorReading("env", "humidity", 55.0, "%", Origin, SensorQuality.Good),
            new SensorReading("env", "temperature", 22.0, "degC", Origin, SensorQuality.Good),
        ]);
        await using var source = new SensorSource("env", SensorType.Environmental, transport, windowCapacity: 8);

        Assert.Equal(3, transport.Pending);

        var received = 0;
        source.ReadingReceived += (_, _) => received++;

        await source.ConnectAsync();
        var delivered = transport.EmitAll();

        Assert.Equal(3, delivered);
        Assert.Equal(0, transport.Pending);
        Assert.Equal(3, received);
        Assert.Equal("env", source.SensorId);
        Assert.Equal(SensorType.Environmental, source.Type);
        Assert.Equal(["temperature", "humidity"], source.Channels.OrderByDescending(c => c).ToArray());
        Assert.Equal(22.0, source.Latest("temperature")!.Value.Value);
        Assert.Equal(22.0, source.Latest("TEMPERATURE")!.Value.Value);
        Assert.Null(source.Latest("pressure"));
        Assert.Equal(2, source.Window("temperature").Count);
        Assert.Single(source.Window("humidity"));
        Assert.Empty(source.Window("pressure"));
    }

    [Fact]
    public async Task Disconnected_transport_drops_readings()
    {
        await using var transport = new ReplaySensorTransport();
        await using var source = new SensorSource("env", SensorType.Environmental, transport);

        Assert.False(transport.Emit(R(1)));
        Assert.Empty(source.Channels);

        await source.ConnectAsync();
        Assert.True(transport.Emit(R(2)));
        Assert.Single(source.Channels);
    }
}
