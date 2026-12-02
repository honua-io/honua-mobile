// Copyright (c) Honua, Inc. and contributors.
// Licensed under the Apache License, Version 2.0. See the LICENSE file in the repository root.

using Honua.Mobile.Sdk.Sensors;

namespace Honua.Mobile.Sdk.Tests.Sensors;

public sealed class SensorUnitsTests
{
    [Theory]
    [InlineData("degC", true)]
    [InlineData("°C", true)]
    [InlineData("degF", true)]
    [InlineData("K", true)]
    [InlineData("m", true)]
    [InlineData("ft", true)]
    [InlineData("hPa", true)]
    [InlineData("mbar", true)]
    [InlineData("ppm", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void IsKnown_identifies_supported_units(string? unit, bool expected)
    {
        Assert.Equal(expected, SensorUnits.IsKnown(unit));
    }

    [Theory]
    [InlineData(212.0, "degF", "degC", 100.0)]
    [InlineData(32.0, "°F", "°C", 0.0)]
    [InlineData(0.0, "C", "K", 273.15)]
    [InlineData(273.15, "K", "degC", 0.0)]
    [InlineData(100.0, "cm", "m", 1.0)]
    [InlineData(1.0, "ft", "m", 0.3048)]
    [InlineData(12.0, "in", "ft", 1.0)]
    [InlineData(1.5, "km", "m", 1500.0)]
    [InlineData(1013.25, "hPa", "kPa", 101.325)]
    [InlineData(1.0, "bar", "Pa", 100000.0)]
    [InlineData(1000.0, "mbar", "bar", 1.0)]
    public void TryConvert_converts_compatible_units(double value, string from, string to, double expected)
    {
        Assert.True(SensorUnits.TryConvert(value, from, to, out var converted));
        Assert.Equal(expected, converted, 6);
    }

    [Theory]
    [InlineData(42.5, null, "degC")]
    [InlineData(42.5, "degC", null)]
    [InlineData(42.5, "", "ppm")]
    [InlineData(42.5, "ppm", "PPM")]
    public void TryConvert_passes_through_when_dimensionless_or_identical(double value, string? from, string? to)
    {
        Assert.True(SensorUnits.TryConvert(value, from, to, out var converted));
        Assert.Equal(value, converted);
    }

    [Theory]
    [InlineData("m", "degC")]
    [InlineData("bar", "m")]
    [InlineData("ppm", "degC")]
    [InlineData("degC", "unknown")]
    public void TryConvert_rejects_incompatible_or_unknown_units(string from, string to)
    {
        Assert.False(SensorUnits.TryConvert(10.0, from, to, out var converted));
        Assert.Equal(10.0, converted);
    }
}
