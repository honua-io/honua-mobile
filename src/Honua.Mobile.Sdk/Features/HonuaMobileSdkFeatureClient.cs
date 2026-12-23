// Copyright (c) Honua, Inc. and contributors.
// Licensed under the Apache License, Version 2.0. See the LICENSE file in the repository root.

using System.Runtime.CompilerServices;
using Honua.Sdk.Abstractions.Features;

namespace Honua.Mobile.Sdk.Features;

/// <summary>
/// Adapts <see cref="HonuaMobileClient"/> to the SDK feature query and edit abstractions.
/// </summary>
public sealed class HonuaMobileSdkFeatureClient :
    IHonuaFeatureQueryClient,
    IHonuaIdempotentFeatureEditClient,
    IHonuaFeatureAttachmentClient
{
    private readonly HonuaMobileClient _client;

    /// <summary>
    /// Initializes a new <see cref="HonuaMobileSdkFeatureClient"/>.
    /// </summary>
    /// <param name="client">Mobile client used for server calls.</param>
    public HonuaMobileSdkFeatureClient(HonuaMobileClient client)
    {
        _client = client ?? throw new ArgumentNullException(nameof(client));
    }

    /// <inheritdoc />
    public string ProviderName => "honua-mobile";

    /// <inheritdoc />
    public FeatureEditCapabilities EditCapabilities { get; } = new()
    {
        SupportsAdds = true,
        SupportsUpdates = true,
        SupportsPatches = true,
        SupportsDeletes = true,
        SupportsRollbackOnFailure = true,
        NativeSurface = "HonuaMobileClient",
    };

    /// <inheritdoc />
    public FeatureAttachmentCapabilities AttachmentCapabilities => new()
    {
        SupportsList = true,
        SupportsDownload = _client.AllowsFeatureQueryRest,
        SupportsAdd = true,
        SupportsUpdate = true,
        SupportsDelete = true,
        NativeSurface = "HonuaMobileClient feature attachments",
    };

    /// <inheritdoc />
    public async Task<FeatureQueryResult> QueryAsync(FeatureQueryRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return await _client.QueryAsync(request, ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async IAsyncEnumerable<FeatureQueryResult> QueryPagesAsync(
        FeatureQueryRequest request,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        await foreach (var page in _client.QueryPagesAsync(request, ct).ConfigureAwait(false))
        {
            yield return page;
        }
    }

    /// <inheritdoc />
    public Task<FeatureEditResponse> ApplyEditsAsync(FeatureEditRequest request, CancellationToken ct = default)
        => SendEditsAsync(request, idempotencyKey: null, ct);

    /// <inheritdoc />
    /// <remarks>See <see cref="HonuaMobileClient.ApplyEditsAsync(FeatureEditRequest, string?, CancellationToken)"/> for the use of the key on each transport.</remarks>
    /// <exception cref="HonuaIdempotencyNotSupportedException">The edit adds OGC API Features items.</exception>
    public Task<FeatureEditResponse> ApplyIdempotentEditsAsync(
        FeatureEditRequest request, string idempotencyKey, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(idempotencyKey);
        return SendEditsAsync(request, idempotencyKey, cancellationToken);
    }

    /// <summary>Downloads one native replica page through the configured gRPC endpoint.</summary>
    public Task<Honua.Sdk.Grpc.Models.DownloadReplicaPageResponse> DownloadReplicaPageAsync(
        Honua.Sdk.Grpc.Models.DownloadReplicaPageRequest request, CancellationToken cancellationToken = default)
        => _client.DownloadNativeReplicaPageAsync(request, cancellationToken);

    /// <inheritdoc />
    public Task<IReadOnlyList<FeatureAttachmentInfo>> ListAttachmentsAsync(
        FeatureAttachmentListRequest request,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        EnsureFeatureServerAttachmentSource(request.Source);
        return _client.ListAttachmentsAsync(request, ct);
    }

    /// <inheritdoc />
    public Task<FeatureAttachmentContent> DownloadAttachmentAsync(
        FeatureAttachmentDownloadRequest request,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        EnsureFeatureServerAttachmentSource(request.Source);
        return _client.DownloadAttachmentAsync(request, ct);
    }

    /// <inheritdoc />
    public Task<FeatureAttachmentResult> AddAttachmentAsync(
        FeatureAttachmentAddRequest request,
        CancellationToken ct = default)
        => AddAttachmentAsync(request, idempotencyKey: null, ct);

    /// <inheritdoc cref="HonuaMobileClient.AddAttachmentAsync(FeatureAttachmentAddRequest, string?, CancellationToken)" />
    public Task<FeatureAttachmentResult> AddAttachmentAsync(
        FeatureAttachmentAddRequest request,
        string? idempotencyKey,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return SendAttachmentEditAsync(request.Source, () => _client.AddAttachmentAsync(request, idempotencyKey, ct));
    }

    /// <inheritdoc />
    public Task<FeatureAttachmentResult> UpdateAttachmentAsync(
        FeatureAttachmentUpdateRequest request,
        CancellationToken ct = default)
        => UpdateAttachmentAsync(request, idempotencyKey: null, ct);

    /// <inheritdoc cref="HonuaMobileClient.UpdateAttachmentAsync(FeatureAttachmentUpdateRequest, string?, CancellationToken)" />
    public Task<FeatureAttachmentResult> UpdateAttachmentAsync(
        FeatureAttachmentUpdateRequest request,
        string? idempotencyKey,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return SendAttachmentEditAsync(request.Source, () => _client.UpdateAttachmentAsync(request, idempotencyKey, ct));
    }

    /// <inheritdoc />
    public Task<FeatureAttachmentResult> DeleteAttachmentAsync(
        FeatureAttachmentDeleteRequest request,
        CancellationToken ct = default)
        => DeleteAttachmentAsync(request, idempotencyKey: null, ct);

    /// <inheritdoc cref="HonuaMobileClient.DeleteAttachmentAsync(FeatureAttachmentDeleteRequest, string?, CancellationToken)" />
    public Task<FeatureAttachmentResult> DeleteAttachmentAsync(
        FeatureAttachmentDeleteRequest request,
        string? idempotencyKey,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return SendAttachmentEditAsync(request.Source, () => _client.DeleteAttachmentAsync(request, idempotencyKey, ct));
    }

    private async Task<FeatureEditResponse> SendEditsAsync(FeatureEditRequest request, string? idempotencyKey, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        try
        {
            return await _client.ApplyEditsAsync(request, idempotencyKey, ct).ConfigureAwait(false);
        }
        catch (HonuaMobileApiException ex)
        {
            return new FeatureEditResponse { ProviderName = ProviderName, Error = ToEditError(ex) };
        }
    }

    private static async Task<FeatureAttachmentResult> SendAttachmentEditAsync(
        FeatureSource source, Func<Task<FeatureAttachmentResult>> send)
    {
        EnsureFeatureServerAttachmentSource(source);

        try
        {
            return await send().ConfigureAwait(false);
        }
        catch (HonuaMobileApiException ex)
        {
            return new FeatureAttachmentResult { Succeeded = false, Error = ToEditError(ex) };
        }
    }

    private static FeatureEditError ToEditError(HonuaMobileApiException exception)
        => new() { Code = (int)exception.StatusCode, Message = exception.Message };

    private static void EnsureFeatureServerAttachmentSource(FeatureSource source)
    {
        if (string.IsNullOrWhiteSpace(source.ServiceId) || !source.LayerId.HasValue)
        {
            throw new InvalidOperationException(
                "Mobile attachment operations currently require FeatureServer service and layer identifiers.");
        }
    }
}
