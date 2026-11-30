// Copyright (c) Honua, Inc. and contributors.
// Licensed under the Apache License, Version 2.0. See the LICENSE file in the repository root.

using System.ComponentModel;
using System.Globalization;

namespace Honua.Mobile.Maui.Annotations;

/// <summary>
/// XAML-compatible <see cref="TypeConverter"/> for <see cref="HonuaMapCoordinate"/> supporting
/// invariant <c>"latitude,longitude"</c> literals (for example <c>Center="47.6062,-122.3321"</c>).
/// </summary>
public sealed class HonuaMapCoordinateTypeConverter : TypeConverter
{
    /// <inheritdoc />
    public override bool CanConvertFrom(ITypeDescriptorContext? context, Type sourceType)
        => sourceType == typeof(string) || base.CanConvertFrom(context, sourceType);

    /// <inheritdoc />
    public override bool CanConvertTo(ITypeDescriptorContext? context, Type? destinationType)
        => destinationType == typeof(string) || base.CanConvertTo(context, destinationType);

    /// <inheritdoc />
    public override object? ConvertFrom(ITypeDescriptorContext? context, CultureInfo? culture, object value)
    {
        if (value is string text)
        {
            return HonuaMapCoordinate.Parse(text);
        }

        return base.ConvertFrom(context, culture, value);
    }

    /// <inheritdoc />
    public override object? ConvertTo(
        ITypeDescriptorContext? context,
        CultureInfo? culture,
        object? value,
        Type destinationType)
    {
        if (destinationType == typeof(string) && value is HonuaMapCoordinate coordinate)
        {
            return coordinate.ToInvariantString();
        }

        return base.ConvertTo(context, culture, value, destinationType);
    }
}
