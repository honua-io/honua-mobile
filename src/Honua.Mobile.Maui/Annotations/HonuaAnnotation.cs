// Copyright (c) Honua, Inc. and contributors.
// Licensed under the Apache License, Version 2.0. See the LICENSE file in the repository root.

namespace Honua.Mobile.Maui.Annotations;

/// <summary>
/// Programmatic map annotation that can be rendered by platform-specific map adapters.
/// </summary>
public sealed record HonuaAnnotation
{
    /// <summary>Identifier that is unique within its layer.</summary>
    public required string Id { get; init; }

    /// <summary>Kind of drawing.</summary>
    public required HonuaAnnotationType Type { get; init; }

    /// <summary>Position of a point or text, or the vertices of a line or polygon in order.</summary>
    public required IReadOnlyList<HonuaMapCoordinate> Coordinates { get; init; }

    /// <summary>Text to draw, or <see langword="null"/> when the annotation is not text.</summary>
    public string? Text { get; init; }

    /// <summary>Colors, line width and text size.</summary>
    public HonuaAnnotationStyle Style { get; init; } = HonuaAnnotationStyle.Default;

    /// <summary>Values that the app keeps with the annotation. They are not drawn.</summary>
    public IReadOnlyDictionary<string, object?> Metadata { get; init; } = new Dictionary<string, object?>();

    /// <summary>Time when the annotation was made.</summary>
    public DateTimeOffset CreatedAt { get; init; } = DateTimeOffset.UtcNow;

    /// <summary>Time of the last change.</summary>
    public DateTimeOffset UpdatedAt { get; init; } = DateTimeOffset.UtcNow;

    /// <summary>Smallest box that holds every coordinate.</summary>
    public HonuaAnnotationBounds Bounds => HonuaAnnotationBounds.FromCoordinates(Coordinates);

    /// <summary>Returns a copy with another style and a new <see cref="UpdatedAt"/>.</summary>
    public HonuaAnnotation WithStyle(HonuaAnnotationStyle style)
    {
        ArgumentNullException.ThrowIfNull(style);
        style.Validate();

        return this with
        {
            Style = style,
            UpdatedAt = DateTimeOffset.UtcNow,
        };
    }
}
