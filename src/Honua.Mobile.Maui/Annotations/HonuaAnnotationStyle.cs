// Copyright (c) Honua, Inc. and contributors.
// Licensed under the Apache License, Version 2.0. See the LICENSE file in the repository root.

namespace Honua.Mobile.Maui.Annotations;

/// <summary>
/// Visual styling shared by annotation primitives.
/// </summary>
public sealed record HonuaAnnotationStyle
{
    /// <summary>Fill color of polygons, or <see langword="null"/> for no fill.</summary>
    public string? FillColor { get; init; }

    /// <summary>Color of points, lines and outlines.</summary>
    public string StrokeColor { get; init; } = "#2A7FDB";

    /// <summary>Width of lines and outlines.</summary>
    public double StrokeWidth { get; init; } = 2;

    /// <summary>Opacity from 0, which is invisible, to 1.</summary>
    public double Opacity { get; init; } = 1;

    /// <summary>Color of text.</summary>
    public string TextColor { get; init; } = "#1A1A1A";

    /// <summary>Size of text.</summary>
    public double TextSize { get; init; } = 14;

    /// <summary>Style of an annotation that sets none.</summary>
    public static HonuaAnnotationStyle Default { get; } = new();

    /// <summary>Returns a copy with another fill color.</summary>
    public HonuaAnnotationStyle SetFillColor(string fillColor)
    {
        ValidateColor(fillColor, nameof(fillColor));
        return this with { FillColor = fillColor };
    }

    /// <summary>Returns a copy with another line color.</summary>
    public HonuaAnnotationStyle SetStrokeColor(string strokeColor)
    {
        ValidateColor(strokeColor, nameof(strokeColor));
        return this with { StrokeColor = strokeColor };
    }

    /// <summary>Returns a copy with another line width.</summary>
    public HonuaAnnotationStyle SetStrokeWidth(double strokeWidth)
    {
        if (strokeWidth <= 0 || double.IsNaN(strokeWidth) || double.IsInfinity(strokeWidth))
        {
            throw new ArgumentOutOfRangeException(nameof(strokeWidth), "Stroke width must be greater than zero.");
        }

        return this with { StrokeWidth = strokeWidth };
    }

    /// <summary>Returns a copy with another opacity.</summary>
    public HonuaAnnotationStyle SetOpacity(double opacity)
    {
        if (opacity is < 0 or > 1 || double.IsNaN(opacity) || double.IsInfinity(opacity))
        {
            throw new ArgumentOutOfRangeException(nameof(opacity), "Opacity must be between 0 and 1.");
        }

        return this with { Opacity = opacity };
    }

    /// <summary>Throws when a value cannot be drawn, such as an empty color or an opacity above 1.</summary>
    public void Validate()
    {
        ValidateColor(StrokeColor, nameof(StrokeColor));
        ValidateColor(TextColor, nameof(TextColor));

        if (!string.IsNullOrWhiteSpace(FillColor))
        {
            ValidateColor(FillColor, nameof(FillColor));
        }

        if (StrokeWidth <= 0 || double.IsNaN(StrokeWidth) || double.IsInfinity(StrokeWidth))
        {
            throw new ArgumentOutOfRangeException(nameof(StrokeWidth), "Stroke width must be greater than zero.");
        }

        if (Opacity is < 0 or > 1 || double.IsNaN(Opacity) || double.IsInfinity(Opacity))
        {
            throw new ArgumentOutOfRangeException(nameof(Opacity), "Opacity must be between 0 and 1.");
        }

        if (TextSize <= 0 || double.IsNaN(TextSize) || double.IsInfinity(TextSize))
        {
            throw new ArgumentOutOfRangeException(nameof(TextSize), "Text size must be greater than zero.");
        }
    }

    private static void ValidateColor(string color, string parameterName)
    {
        if (string.IsNullOrWhiteSpace(color))
        {
            throw new ArgumentException("Color values cannot be empty.", parameterName);
        }
    }
}
