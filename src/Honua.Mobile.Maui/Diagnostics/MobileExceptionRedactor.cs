// Copyright (c) Honua, Inc. and contributors.
// Licensed under the Apache License, Version 2.0. See the LICENSE file in the repository root.

using System.Globalization;
using System.Text.RegularExpressions;

namespace Honua.Mobile.Maui.Diagnostics;

/// <summary>
/// Applies mobile privacy redaction before exception details are stored or uploaded.
/// </summary>
public static partial class MobileExceptionRedactor
{
    /// <summary>Text that replaces a secret or personal value.</summary>
    public const string RedactedValue = "[redacted]";
    /// <summary>
    /// Text that replaces a position while <see cref="MobileExceptionReportingOptions.IncludePreciseLocation"/> is off.
    /// </summary>
    public const string PreciseLocationRedactedValue = "[redacted: precise location disabled]";
    /// <summary>
    /// Text that replaces form data while <see cref="MobileExceptionReportingOptions.IncludeFormPayloads"/> is off.
    /// </summary>
    public const string FormPayloadRedactedValue = "[redacted: form payload disabled]";
    /// <summary>
    /// Text that replaces file content while <see cref="MobileExceptionReportingOptions.IncludeAttachmentContent"/> is off.
    /// </summary>
    public const string AttachmentContentRedactedValue = "[redacted: attachment content disabled]";

    /// <summary>
    /// Removes credentials and other private values from text, then shortens it to <paramref name="maxLength"/>.
    /// </summary>
    public static string? RedactText(string? value, MobileExceptionReportingOptions options, int? maxLength = null)
    {
        ArgumentNullException.ThrowIfNull(options);

        if (string.IsNullOrEmpty(value))
        {
            return value;
        }

        string redacted;
        try
        {
            redacted = UrlUserInfoRegex().Replace(value, "${scheme}[redacted]@");
            redacted = AuthorizationHeaderRegex().Replace(redacted, static match =>
            {
                var prefix = match.Groups["prefix"].Value;
                var valQuote = match.Groups["valQuote"].Value;
                var scheme = match.Groups["scheme"].Value;
                return string.IsNullOrEmpty(scheme)
                    ? $"{prefix}{valQuote}[redacted]{valQuote}"
                    : $"{prefix}{valQuote}{scheme} [redacted]{valQuote}";
            });
            redacted = BearerOrBasicRegex().Replace(redacted, "${scheme} [redacted]");
            redacted = CookieHeaderRegex().Replace(redacted, "${keyQuote}${key}${keyQuote}${sep}${quote}[redacted]${quote}");
            redacted = SensitiveKeyValueRegex().Replace(redacted, "${keyQuote}${key}${keyQuote}${sep}${quote}[redacted]${quote}");
            redacted = SensitiveQueryStringRegex().Replace(redacted, "${prefix}[redacted]");
            redacted = BareJwtRegex().Replace(redacted, RedactedValue);

            if (!options.IncludePreciseLocation)
            {
                redacted = PreciseLocationTextRegex().Replace(
                    redacted,
                    "${keyQuote}${key}${keyQuote}${sep}${valQuote}[redacted]${valQuote}");
            }
        }
        catch (RegexMatchTimeoutException)
        {
            // Fail closed so a pathological payload cannot leak unredacted text or crash diagnostics.
            return Truncate(RedactedValue, maxLength);
        }

        return Truncate(redacted, maxLength);
    }

    /// <summary>Turns context values into text without private values.</summary>
    public static IReadOnlyDictionary<string, string?> RedactProperties(
        IReadOnlyDictionary<string, object?>? properties,
        MobileExceptionReportingOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        if (properties is null || properties.Count == 0)
        {
            return new Dictionary<string, string?>();
        }

        var redacted = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var (key, value) in properties)
        {
            if (string.IsNullOrWhiteSpace(key))
            {
                continue;
            }

            if (LooksLikeSensitiveKey(key))
            {
                redacted[key] = RedactedValue;
                continue;
            }

            if (!options.IncludePreciseLocation && LooksLikePreciseLocationKey(key))
            {
                redacted[key] = PreciseLocationRedactedValue;
                continue;
            }

            if (!options.IncludeFormPayloads && LooksLikeFormPayloadKey(key))
            {
                redacted[key] = FormPayloadRedactedValue;
                continue;
            }

            if (!options.IncludeAttachmentContent && LooksLikeAttachmentContentKey(key))
            {
                redacted[key] = AttachmentContentRedactedValue;
                continue;
            }

            redacted[key] = RedactText(ConvertToString(value), options, options.MaxMessageLength);
        }

        return redacted;
    }

    /// <summary>Removes private values from build and device details.</summary>
    public static IReadOnlyDictionary<string, string?> RedactMetadata(
        IReadOnlyDictionary<string, string?>? properties,
        MobileExceptionReportingOptions options)
    {
        if (properties is null || properties.Count == 0)
        {
            return new Dictionary<string, string?>();
        }

        return RedactProperties(
            properties.ToDictionary(item => item.Key, item => (object?)item.Value, StringComparer.Ordinal),
            options);
    }

    private static string? ConvertToString(object? value)
    {
        return value switch
        {
            null => null,
            string text => text,
            IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture),
            _ => value.ToString(),
        };
    }

    private static string? Truncate(string? value, int? maxLength)
    {
        if (string.IsNullOrEmpty(value) || maxLength is null)
        {
            return value;
        }

        if (maxLength.Value <= 0)
        {
            return string.Empty;
        }

        if (value.Length <= maxLength.Value)
        {
            return value;
        }

        return value[..maxLength.Value];
    }

    private static bool LooksLikeSensitiveKey(string key)
    {
        var normalized = NormalizeKey(key);
        return normalized.Contains("token", StringComparison.Ordinal) ||
            normalized.Contains("apikey", StringComparison.Ordinal) ||
            normalized.Contains("accesskey", StringComparison.Ordinal) ||
            normalized.Contains("authorization", StringComparison.Ordinal) ||
            normalized.Contains("cookie", StringComparison.Ordinal) ||
            normalized.Contains("credential", StringComparison.Ordinal) ||
            normalized.Contains("password", StringComparison.Ordinal) ||
            normalized.Contains("passwd", StringComparison.Ordinal) ||
            normalized.Contains("secret", StringComparison.Ordinal);
    }

    private static bool LooksLikePreciseLocationKey(string key)
    {
        var normalized = NormalizeKey(key);
        return normalized is "lat" or "latitude" or "lon" or "lng" or "long" or "longitude" ||
            normalized.Contains("gps", StringComparison.Ordinal) ||
            normalized.Contains("coordinate", StringComparison.Ordinal) ||
            normalized.Contains("geolocation", StringComparison.Ordinal) ||
            normalized.Contains("location", StringComparison.Ordinal);
    }

    private static bool LooksLikeFormPayloadKey(string key)
    {
        var normalized = NormalizeKey(key);
        return normalized.Contains("formpayload", StringComparison.Ordinal) ||
            normalized.Contains("formdata", StringComparison.Ordinal) ||
            normalized.Contains("fieldvalues", StringComparison.Ordinal) ||
            normalized.Contains("userinput", StringComparison.Ordinal) ||
            normalized.Contains("surveyresponse", StringComparison.Ordinal) ||
            normalized.Contains("recordattributes", StringComparison.Ordinal);
    }

    private static bool LooksLikeAttachmentContentKey(string key)
    {
        var normalized = NormalizeKey(key);
        return normalized.Contains("attachmentcontent", StringComparison.Ordinal) ||
            normalized.Contains("attachmentbytes", StringComparison.Ordinal) ||
            normalized.Contains("filebytes", StringComparison.Ordinal) ||
            normalized.Contains("imagebytes", StringComparison.Ordinal) ||
            normalized.Contains("photobytes", StringComparison.Ordinal) ||
            normalized.Contains("mediabytes", StringComparison.Ordinal);
    }

    private static string NormalizeKey(string key)
    {
        return new string(key.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray());
    }

    [GeneratedRegex(@"(?<scheme>[a-z][a-z0-9+.-]*://)(?<userinfo>[^/?#\s""'<>]+@)", RegexOptions.IgnoreCase, matchTimeoutMilliseconds: 250)]
    private static partial Regex UrlUserInfoRegex();

    [GeneratedRegex(@"(?<prefix>(?<keyQuote>\\?[""']?)\bauthorization\b\k<keyQuote>\s*[:=]\s*)(?:(?<valQuote>\\[""'])(?:(?<scheme>bearer|basic)\s+)?[^""'\\]*(?:\\(?![""'])[^""'\\]*)*\k<valQuote>|(?<valQuote>[""'])(?:(?<scheme>bearer|basic)\s+)?(?:\\.|[^""'\\])*\k<valQuote>|(?:(?<scheme>bearer|basic)\s+)?[A-Za-z0-9._~+/=:-]+)", RegexOptions.IgnoreCase, matchTimeoutMilliseconds: 250)]
    private static partial Regex AuthorizationHeaderRegex();

    [GeneratedRegex(@"\b(?<scheme>bearer|basic)\s+[A-Za-z0-9._~+/=:-]+", RegexOptions.IgnoreCase, matchTimeoutMilliseconds: 250)]
    private static partial Regex BearerOrBasicRegex();

    [GeneratedRegex(@"(?<keyQuote>\\?[""']?)\b(?<key>(?:set[_-])?cookie)\b\k<keyQuote>(?<sep>\s*[:=]\s*)(?:(?<quote>\\[""'])[^""'\\]*(?:\\(?![""'])[^""'\\]*)*\k<quote>|(?<quote>[""'])(?:\\.|[^""'\\])*\k<quote>|[^\r\n]+)", RegexOptions.IgnoreCase, matchTimeoutMilliseconds: 250)]
    private static partial Regex CookieHeaderRegex();

    [GeneratedRegex(@"(?<keyQuote>\\?[""']?)\b(?<key>access[_-]?token|refresh[_-]?token|id[_-]?token|token|x[_-]?api[_-]?key|api[_-]?key|apikey|access[_-]?key|accesskey|password|passwd|secret|client[_-]?secret|credential)\b\k<keyQuote>(?<sep>\s*[:=]\s*)(?:(?<quote>\\[""'])[^""'\\]*(?:\\(?![""'])[^""'\\]*)*\k<quote>|(?<quote>[""'])(?:\\.|[^""'\\])*\k<quote>|[^\s,;&""'}\]]+)", RegexOptions.IgnoreCase, matchTimeoutMilliseconds: 250)]
    private static partial Regex SensitiveKeyValueRegex();

    [GeneratedRegex(@"(?<prefix>[?&;](?:access[_-]?token|refresh[_-]?token|token|x[_-]?api[_-]?key|api[_-]?key|apikey|access[_-]?key|accesskey|password|secret|client[_-]?secret|sig|signature|code|key)=)[^&#\s]+", RegexOptions.IgnoreCase, matchTimeoutMilliseconds: 250)]
    private static partial Regex SensitiveQueryStringRegex();

    [GeneratedRegex(@"\beyJ[A-Za-z0-9_-]{4,}\.[A-Za-z0-9_-]{4,}\.[A-Za-z0-9_-]*", RegexOptions.None, matchTimeoutMilliseconds: 250)]
    private static partial Regex BareJwtRegex();

    [GeneratedRegex(@"(?<keyQuote>\\?[""']?)\b(?<key>lat(?:itude)?|lon(?:gitude)?|lng)\b\k<keyQuote>(?<sep>\s*[:=]\s*)(?<valQuote>\\?[""']?)[+-]?\d{1,3}(?:\.\d+)?\k<valQuote>(?!\d)", RegexOptions.IgnoreCase, matchTimeoutMilliseconds: 250)]
    private static partial Regex PreciseLocationTextRegex();
}
