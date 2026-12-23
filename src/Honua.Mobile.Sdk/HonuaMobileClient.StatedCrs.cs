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

    private readonly AsyncLocal<StrongBox<string?>?> _statedCrs = new();

    private async Task<FeatureQueryResult> QueryOgcAsync(FeatureQueryRequest request, CancellationToken ct)
    {
        var (result, statedCrs) = await ReadWithStatedCrsAsync(() => _ogcFeaturesClient.QueryAsync(request, ct)).ConfigureAwait(false);
        return WithUnrequestedCrs(result, request.OutputCrs, statedCrs);
    }

    private async IAsyncEnumerable<FeatureQueryResult> QueryOgcPagesAsync(
        FeatureQueryRequest request,
        [EnumeratorCancellation] CancellationToken ct)
    {
        await using var pages = _ogcFeaturesClient.QueryPagesAsync(request, ct).GetAsyncEnumerator(ct);
        while (true)
        {
            var (hasPage, statedCrs) = await ReadWithStatedCrsAsync(() => pages.MoveNextAsync().AsTask()).ConfigureAwait(false);
            if (!hasPage)
            {
                yield break;
            }

            yield return WithUnrequestedCrs(pages.Current, request.OutputCrs, statedCrs);
        }
    }

    /// <summary>
    /// Runs one read of the shared OGC client, which does not return the coordinate system that the response header
    /// states.
    /// </summary>
    private async Task<(T Result, string? StatedCrs)> ReadWithStatedCrsAsync<T>(Func<Task<T>> read)
    {
        var statedCrs = new StrongBox<string?>();
        _statedCrs.Value = statedCrs;
        var result = await read().ConfigureAwait(false);
        return (result, statedCrs.Value);
    }

    private void KeepStatedCrs(HttpResponseMessage response)
    {
        if (_statedCrs.Value is { } statedCrs && response.Headers.TryGetValues(ContentCrsHeader, out var values))
        {
            statedCrs.Value = values.FirstOrDefault()?.Trim().TrimStart('<').TrimEnd('>');
        }
    }

    /// <summary>States the coordinate system on every geometry when it is not the one that the caller asked for.</summary>
    private static FeatureQueryResult WithUnrequestedCrs(FeatureQueryResult result, string? requestedCrs, string? statedCrs)
    {
        var expectedCrs = string.IsNullOrWhiteSpace(requestedCrs) ? DefaultOgcCrs : requestedCrs.Trim();
        return string.IsNullOrEmpty(statedCrs) || string.Equals(statedCrs, expectedCrs, StringComparison.OrdinalIgnoreCase)
            ? result
            : result with { Features = [.. result.Features.Select(feature => WithCrs(feature, statedCrs))] };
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
}
