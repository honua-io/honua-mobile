// Copyright (c) Honua, Inc. and contributors.
// Licensed under the Apache License, Version 2.0. See the LICENSE file in the repository root.

namespace Honua.Mobile.Maui.Annotations;

/// <summary>
/// Supported map annotation primitives for programmatic markup.
/// </summary>
public enum HonuaAnnotationType
{
    /// <summary>One position.</summary>
    Point,
    /// <summary>A line through two or more positions.</summary>
    Polyline,
    /// <summary>An area inside a ring of positions.</summary>
    Polygon,
    /// <summary>Text at one position.</summary>
    Text,
}
