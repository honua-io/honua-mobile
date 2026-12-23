// Copyright (c) Honua, Inc. and contributors.
// Licensed under the Apache License, Version 2.0. See the LICENSE file in the repository root.

using System.Buffers;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Honua.Sdk.Abstractions.Features;

namespace Honua.Mobile.Sdk;

public sealed partial class HonuaMobileClient
{
    private const string ContentCrsHeader = "Content-Crs";
    private const string DefaultOgcCrs = "http://www.opengis.net/def/crs/OGC/1.3/CRS84";

    private readonly AsyncLocal<RestRead?> _restRead = new();

    private async Task<FeatureQueryResult> QueryOgcAsync(FeatureQueryRequest request, CancellationToken ct)
    {
        var read = new RestRead();
        _restRead.Value = read;
        var result = await _ogcFeaturesClient.QueryAsync(request, ct).ConfigureAwait(false);
        return WithUnrequestedCrs(result, request.OutputCrs, read.StatedCrs);
    }

    private async IAsyncEnumerable<FeatureQueryResult> QueryOgcPagesAsync(
        FeatureQueryRequest request,
        [EnumeratorCancellation] CancellationToken ct)
    {
        await foreach (var (page, statedCrs) in ReadRestPagesAsync(_ogcFeaturesClient.QueryPagesAsync(request, ct), ct).ConfigureAwait(false))
        {
            yield return WithUnrequestedCrs(page, request.OutputCrs, statedCrs);
        }
    }

    private async IAsyncEnumerable<FeatureQueryResult> QueryFeatureServerSdkRestPagesAsync(
        FeatureQueryRequest request,
        [EnumeratorCancellation] CancellationToken ct)
    {
        EnsureFeatureQueryRestAllowed();
        await foreach (var (page, _) in ReadRestPagesAsync(_featureServerClient.QueryPagesAsync(request, ct), ct).ConfigureAwait(false))
        {
            yield return page;
        }
    }

    /// <summary>Reads the pages of a shared REST client, with the coordinate system that each answer states.</summary>
    /// <exception cref="HonuaIncompletePagesException">The server has more features, and paging cannot reach them.</exception>
    private async IAsyncEnumerable<(FeatureQueryResult Page, string? StatedCrs)> ReadRestPagesAsync(
        IAsyncEnumerable<FeatureQueryResult> source,
        [EnumeratorCancellation] CancellationToken ct)
    {
        await using var pages = source.GetAsyncEnumerator(ct);
        for (var isFirstPage = true; ; isFirstPage = false)
        {
            var (hasPage, statedCrs) = await ReadNextRestPageAsync(pages, isFirstPage).ConfigureAwait(false);
            if (!hasPage)
            {
                yield break;
            }

            yield return (pages.Current, statedCrs);
        }
    }

    /// <summary>
    /// The shared clients report a repeated page and too many pages with the same exception type as a sign-in that
    /// cannot run. Only the sign-in fails while a request waits for its answer.
    /// </summary>
    private async Task<(bool HasPage, string? StatedCrs)> ReadNextRestPageAsync(IAsyncEnumerator<FeatureQueryResult> pages, bool isFirstPage)
    {
        var read = new RestRead();
        _restRead.Value = read;
        try
        {
            return (await pages.MoveNextAsync().ConfigureAwait(false), read.StatedCrs);
        }
        catch (InvalidOperationException ex) when (!isFirstPage && !read.IsAwaitingAnswer && ex is not ObjectDisposedException)
        {
            throw new HonuaIncompletePagesException(ex.Message, ex);
        }
    }

    private void StartRestRead()
    {
        if (_restRead.Value is { } read)
        {
            read.IsAwaitingAnswer = true;
        }
    }

    private void KeepRestAnswer(HttpResponseMessage response)
    {
        if (_restRead.Value is { } read)
        {
            read.IsAwaitingAnswer = false;
            read.StatedCrs = response.Headers.TryGetValues(ContentCrsHeader, out var values)
                ? values.FirstOrDefault()?.Trim().TrimStart('<').TrimEnd('>')
                : null;
        }
    }

    /// <summary>States the coordinate system on every geometry when it is not the one that the caller asked for.</summary>
    private static FeatureQueryResult WithUnrequestedCrs(FeatureQueryResult result, string? requestedCrs, string? statedCrs)
    {
        var expectedCrs = string.IsNullOrWhiteSpace(requestedCrs) ? DefaultOgcCrs : requestedCrs.Trim();
        return string.IsNullOrEmpty(statedCrs) || IsSameCrs(statedCrs, expectedCrs)
            ? result
            : result with { Features = [.. result.Features.Select(feature => WithCrs(feature, statedCrs))] };
    }

    private static bool IsSameCrs(string first, string second)
        => string.Equals(ToComparableCrs(first), ToComparableCrs(second), StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// CRS84 and Web Mercator have the same axis order in every form. For another code, the short form (EPSG:4326) can
    /// mean another axis order than the registry form (a URI or a URN), so only registry forms are compared by code.
    /// </summary>
    private static string ToComparableCrs(string crs)
    {
        var parts = crs.Split(['/', ':'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var registryIndex = Array.FindIndex(parts, part => part.Equals("crs", StringComparison.OrdinalIgnoreCase));
        return parts switch
        {
            [.., var code] when code.ToUpperInvariant() is "CRS84" or "3857" => code,
            [.., var code] when registryIndex >= 0 && registryIndex < parts.Length - 2 => $"crs/{parts[registryIndex + 1]}/{code}",
            _ => crs.Trim(),
        };
    }

    private static FeatureRecord WithCrs(FeatureRecord feature, string crs)
    {
        if (feature.Geometry is not { ValueKind: JsonValueKind.Object } geometry || geometry.TryGetProperty("crs", out _))
        {
            return feature;
        }

        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            foreach (var property in geometry.EnumerateObject())
            {
                property.WriteTo(writer);
            }

            writer.WriteString("crs", crs);
            writer.WriteEndObject();
        }

        using var stated = JsonDocument.Parse(buffer.WrittenMemory);
        return feature with { Geometry = stated.RootElement.Clone() };
    }

    /// <summary>What the shared REST clients do not return about the request that they are reading.</summary>
    private sealed class RestRead
    {
        public bool IsAwaitingAnswer { get; set; }

        public string? StatedCrs { get; set; }
    }
}
