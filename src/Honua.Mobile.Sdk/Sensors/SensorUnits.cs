// Copyright (c) Honua, Inc. and contributors.
// Licensed under the Apache License, Version 2.0. See the LICENSE file in the repository root.

using System.Globalization;

namespace Honua.Mobile.Sdk.Sensors;

/// <summary>
/// Platform-neutral unit conversion for the common dimensions field sensors emit
/// (temperature, length, and pressure). Consumers can convert a reading's unit to
/// a target unit so a probe reporting <c>degF</c> can supply a value in <c>degC</c>.
/// </summary>
public static class SensorUnits
{
    // Canonical unit per dimension, with each known unit's (toCanonical, fromCanonical) affine pair.
    private static readonly Dictionary<string, (string Dimension, Func<double, double> ToCanonical, Func<double, double> FromCanonical)> Map =
        new(StringComparer.OrdinalIgnoreCase)
        {
            // Temperature — canonical Celsius.
            ["degc"] = ("temperature", x => x, x => x),
            ["c"] = ("temperature", x => x, x => x),
            ["degf"] = ("temperature", f => (f - 32.0) * 5.0 / 9.0, c => (c * 9.0 / 5.0) + 32.0),
            ["f"] = ("temperature", f => (f - 32.0) * 5.0 / 9.0, c => (c * 9.0 / 5.0) + 32.0),
            ["k"] = ("temperature", k => k - 273.15, c => c + 273.15),

            // Length — canonical metre.
            ["m"] = ("length", x => x, x => x),
            ["cm"] = ("length", x => x / 100.0, x => x * 100.0),
            ["mm"] = ("length", x => x / 1000.0, x => x * 1000.0),
            ["km"] = ("length", x => x * 1000.0, x => x / 1000.0),
            ["ft"] = ("length", x => x * 0.3048, x => x / 0.3048),
            ["in"] = ("length", x => x * 0.0254, x => x / 0.0254),

            // Pressure — canonical pascal.
            ["pa"] = ("pressure", x => x, x => x),
            ["kpa"] = ("pressure", x => x * 1000.0, x => x / 1000.0),
            ["hpa"] = ("pressure", x => x * 100.0, x => x / 100.0),
            ["mbar"] = ("pressure", x => x * 100.0, x => x / 100.0),
            ["bar"] = ("pressure", x => x * 100000.0, x => x / 100000.0),
        };

    /// <summary>Determines whether a unit symbol is recognized by this converter.</summary>
    /// <param name="unit">Unit symbol (case-insensitive).</param>
    /// <returns><see langword="true"/> when <paramref name="unit"/> is known.</returns>
    public static bool IsKnown(string? unit) => unit is not null && Map.ContainsKey(Normalize(unit));

    /// <summary>
    /// Attempts to convert a value between two units of the same dimension.
    /// Treats a <see langword="null"/> or empty <paramref name="from"/> or
    /// <paramref name="to"/> as dimensionless: the value passes through unchanged.
    /// </summary>
    /// <param name="value">The value in <paramref name="from"/> units.</param>
    /// <param name="from">Source unit, or <see langword="null"/>/empty for dimensionless.</param>
    /// <param name="to">Target unit, or <see langword="null"/>/empty for dimensionless.</param>
    /// <param name="converted">The converted value when successful.</param>
    /// <returns><see langword="true"/> on success; <see langword="false"/> when the units are unknown or incompatible.</returns>
    public static bool TryConvert(double value, string? from, string? to, out double converted)
    {
        converted = value;

        // No-unit on either side, or identical units: pass through.
        if (string.IsNullOrWhiteSpace(from) || string.IsNullOrWhiteSpace(to)
            || string.Equals(Normalize(from), Normalize(to), StringComparison.Ordinal))
        {
            return true;
        }

        if (!Map.TryGetValue(Normalize(from), out var fromUnit) || !Map.TryGetValue(Normalize(to), out var toUnit))
        {
            return false;
        }

        if (!string.Equals(fromUnit.Dimension, toUnit.Dimension, StringComparison.Ordinal))
        {
            return false;
        }

        converted = toUnit.FromCanonical(fromUnit.ToCanonical(value));
        return true;
    }

    private static string Normalize(string unit)
        => unit.Trim().ToLower(CultureInfo.InvariantCulture).Replace("°", string.Empty, StringComparison.Ordinal);
}
