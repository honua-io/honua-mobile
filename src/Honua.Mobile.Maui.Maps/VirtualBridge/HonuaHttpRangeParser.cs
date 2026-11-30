// Copyright (c) Honua, Inc. and contributors.
// Licensed under the Apache License, Version 2.0. See the LICENSE file in the repository root.

using System.Globalization;

namespace Honua.Mobile.Maui.Maps.VirtualBridge;

/// <summary>
/// Outcome of parsing an RFC 9110 HTTP <c>Range</c> header against a resource of known byte length.
/// </summary>
public enum HonuaHttpRangeParseStatus
{
    /// <summary>No <c>Range</c> header was present.</summary>
    Missing,

    /// <summary>A single valid, satisfiable byte range was resolved.</summary>
    Satisfiable,

    /// <summary>The requested range cannot be satisfied by the resource length (HTTP 416).</summary>
    Unsatisfiable,

    /// <summary>The <c>Range</c> header syntax is unsupported or malformed (HTTP 416).</summary>
    Malformed,
}

/// <summary>
/// Parsed RFC 9110 single byte range (<c>[Start, End]</c> inclusive).
/// </summary>
public readonly record struct HonuaHttpRangeParseResult(
    HonuaHttpRangeParseStatus Status,
    long Start,
    long End)
{
    /// <summary>Inclusive byte count (<c>End - Start + 1</c>) when <see cref="Status"/> is <see cref="HonuaHttpRangeParseStatus.Satisfiable"/>.</summary>
    public long Length => Status == HonuaHttpRangeParseStatus.Satisfiable ? (End - Start + 1) : 0;
}

/// <summary>
/// RFC 9110 §14.1.2 single byte-range parser supporting <c>bytes=start-end</c>, <c>bytes=start-</c>, and <c>bytes=-suffix</c>.
/// </summary>
public static class HonuaHttpRangeParser
{
    /// <summary>
    /// Parses <paramref name="rangeHeader"/> against a resource of <paramref name="totalLength"/> bytes.
    /// </summary>
    public static HonuaHttpRangeParseResult Parse(string? rangeHeader, long totalLength)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(totalLength);

        if (string.IsNullOrWhiteSpace(rangeHeader))
        {
            return new HonuaHttpRangeParseResult(HonuaHttpRangeParseStatus.Missing, 0, 0);
        }

        var trimmed = rangeHeader.Trim();
        if (!trimmed.StartsWith("bytes=", StringComparison.OrdinalIgnoreCase))
        {
            return new HonuaHttpRangeParseResult(HonuaHttpRangeParseStatus.Malformed, 0, 0);
        }

        var rangeSpec = trimmed["bytes=".Length..].Trim();
        if (string.IsNullOrEmpty(rangeSpec) || rangeSpec.Contains(',', StringComparison.Ordinal))
        {
            return new HonuaHttpRangeParseResult(HonuaHttpRangeParseStatus.Malformed, 0, 0);
        }

        var dashIndex = rangeSpec.IndexOf('-');
        if (dashIndex < 0 || rangeSpec.IndexOf('-', dashIndex + 1) >= 0)
        {
            return new HonuaHttpRangeParseResult(HonuaHttpRangeParseStatus.Malformed, 0, 0);
        }

        var startPart = rangeSpec[..dashIndex].Trim();
        var endPart = rangeSpec[(dashIndex + 1)..].Trim();

        if (startPart.Length == 0 && endPart.Length == 0)
        {
            return new HonuaHttpRangeParseResult(HonuaHttpRangeParseStatus.Malformed, 0, 0);
        }

        if (totalLength == 0)
        {
            return new HonuaHttpRangeParseResult(HonuaHttpRangeParseStatus.Unsatisfiable, 0, 0);
        }

        // Suffix-byte-range-spec: bytes=-500
        if (startPart.Length == 0)
        {
            if (!long.TryParse(endPart, NumberStyles.None, CultureInfo.InvariantCulture, out var suffixLength))
            {
                return new HonuaHttpRangeParseResult(HonuaHttpRangeParseStatus.Malformed, 0, 0);
            }

            if (suffixLength <= 0)
            {
                return new HonuaHttpRangeParseResult(HonuaHttpRangeParseStatus.Unsatisfiable, 0, 0);
            }

            var start = Math.Max(0, totalLength - suffixLength);
            return new HonuaHttpRangeParseResult(HonuaHttpRangeParseStatus.Satisfiable, start, totalLength - 1);
        }

        if (!long.TryParse(startPart, NumberStyles.None, CultureInfo.InvariantCulture, out var rangeStart))
        {
            return new HonuaHttpRangeParseResult(HonuaHttpRangeParseStatus.Malformed, 0, 0);
        }

        if (rangeStart >= totalLength)
        {
            return new HonuaHttpRangeParseResult(HonuaHttpRangeParseStatus.Unsatisfiable, 0, 0);
        }

        // Open-ended byte-range-spec: bytes=500-
        if (endPart.Length == 0)
        {
            return new HonuaHttpRangeParseResult(HonuaHttpRangeParseStatus.Satisfiable, rangeStart, totalLength - 1);
        }

        // Explicit byte-range-spec: bytes=0-499
        if (!long.TryParse(endPart, NumberStyles.None, CultureInfo.InvariantCulture, out var rangeEnd))
        {
            return new HonuaHttpRangeParseResult(HonuaHttpRangeParseStatus.Malformed, 0, 0);
        }

        if (rangeEnd < rangeStart)
        {
            return new HonuaHttpRangeParseResult(HonuaHttpRangeParseStatus.Malformed, 0, 0);
        }

        var clampedEnd = Math.Min(rangeEnd, totalLength - 1);
        return new HonuaHttpRangeParseResult(HonuaHttpRangeParseStatus.Satisfiable, rangeStart, clampedEnd);
    }

    /// <summary>Checks whether an <c>If-None-Match</c> header matches <paramref name="currentETag"/>.</summary>
    public static bool IsIfNoneMatchSatisfied(string? ifNoneMatchHeader, string currentETag)
    {
        if (string.IsNullOrWhiteSpace(ifNoneMatchHeader) || string.IsNullOrWhiteSpace(currentETag))
        {
            return false;
        }

        var trimmed = ifNoneMatchHeader.Trim();
        if (string.Equals(trimmed, "*", StringComparison.Ordinal))
        {
            return true;
        }

        var normalizedCurrent = StripWeakPrefix(currentETag);
        foreach (var candidate in trimmed.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (string.Equals(StripWeakPrefix(candidate), normalizedCurrent, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static string StripWeakPrefix(string etag)
    {
        var trimmed = etag.Trim();
        return trimmed.StartsWith("W/", StringComparison.Ordinal) ? trimmed[2..] : trimmed;
    }
}
