// Copyright (c) Honua, Inc. and contributors.
// Licensed under the Apache License, Version 2.0. See the LICENSE file in the repository root.

using System.ComponentModel;
using System.Globalization;
using Honua.Mobile.Maui.Annotations;

namespace Honua.Mobile.Maui.Tests;

public sealed class HonuaMapCoordinateTypeConverterTests
{
    [Fact]
    public void TypeDescriptor_ResolvesHonuaMapCoordinateTypeConverter()
    {
        var converter = TypeDescriptor.GetConverter(typeof(HonuaMapCoordinate));
        Assert.IsType<HonuaMapCoordinateTypeConverter>(converter);
        Assert.True(converter.CanConvertFrom(typeof(string)));
        Assert.True(converter.CanConvertTo(typeof(string)));
    }

    [Theory]
    [InlineData("47.6062,-122.3321", 47.6062, -122.3321)]
    [InlineData(" 0 , 0 ", 0.0, 0.0)]
    [InlineData("-90,180", -90.0, 180.0)]
    [InlineData("90,-180", 90.0, -180.0)]
    [InlineData("21.3069, -157.8583", 21.3069, -157.8583)]
    public void ConvertFrom_ValidString_ReturnsCoordinate(string input, double expectedLat, double expectedLon)
    {
        var converter = new HonuaMapCoordinateTypeConverter();
        var result = converter.ConvertFrom(context: null, culture: new CultureInfo("de-DE"), value: input);

        var coordinate = Assert.IsType<HonuaMapCoordinate>(result);
        Assert.Equal(expectedLat, coordinate.Latitude, precision: 6);
        Assert.Equal(expectedLon, coordinate.Longitude, precision: 6);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("47.6062")]
    [InlineData("47.6062,-122.3321,10")]
    [InlineData("abc,-122.3321")]
    [InlineData("47.6062,xyz")]
    [InlineData(",-122.3321")]
    [InlineData("47.6062,")]
    public void ConvertFrom_MalformedString_ThrowsFormatException(string input)
    {
        var converter = new HonuaMapCoordinateTypeConverter();
        Assert.Throws<FormatException>(() => converter.ConvertFromInvariantString(input));
        Assert.False(HonuaMapCoordinate.TryParse(input, out _));
    }

    [Theory]
    [InlineData("91,0")]
    [InlineData("-90.0001,0")]
    [InlineData("0,181")]
    [InlineData("0,-180.5")]
    [InlineData("NaN,0")]
    [InlineData("Infinity,0")]
    public void ConvertFrom_OutOfRangeString_ThrowsArgumentOutOfRangeException(string input)
    {
        var converter = new HonuaMapCoordinateTypeConverter();
        Assert.Throws<ArgumentOutOfRangeException>(() => converter.ConvertFromInvariantString(input));
        Assert.False(HonuaMapCoordinate.TryParse(input, out _));
    }

    [Fact]
    public void ConvertTo_String_RoundTripsWithInvariantCulture()
    {
        var converter = new HonuaMapCoordinateTypeConverter();
        var original = new HonuaMapCoordinate(47.6062095, -122.3320708);

        var serialized = Assert.IsType<string>(
            converter.ConvertTo(context: null, culture: new CultureInfo("fr-FR"), value: original, destinationType: typeof(string)));
        Assert.Equal("47.6062095,-122.3320708", serialized);

        var roundTripped = Assert.IsType<HonuaMapCoordinate>(converter.ConvertFromInvariantString(serialized));
        Assert.Equal(original, roundTripped);
    }
}
