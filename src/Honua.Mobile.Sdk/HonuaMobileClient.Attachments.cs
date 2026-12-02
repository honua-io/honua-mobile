// Copyright (c) Honua, Inc. and contributors.
// Licensed under the Apache License, Version 2.0. See the LICENSE file in the repository root.

using System.Net;
using Honua.Sdk.Abstractions.Features;
using Honua.Sdk.GeoServices.FeatureServer;
using Honua.Sdk.GeoServices.FeatureServer.Exceptions;
using Honua.Sdk.Grpc;

namespace Honua.Mobile.Sdk;

public sealed partial class HonuaMobileClient
{
    /// <summary>
    /// Lists FeatureServer attachments using the shared SDK attachment contract.
    /// </summary>
    /// <param name="request">SDK attachment list request.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Attachment metadata for the requested feature.</returns>
    public async Task<IReadOnlyList<FeatureAttachmentInfo>> ListAttachmentsAsync(
        FeatureAttachmentListRequest request,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (CanUseGrpcForQueries)
        {
            try
            {
                return await GetGrpcClient().ListAttachmentsAsync(request, ct).ConfigureAwait(false);
            }
            catch (HonuaGrpcException) when (_options.AllowRestFallbackOnGrpcFailure && !ct.IsCancellationRequested)
            {
                // Continue with the configured read fallback.
            }
        }

        EnsureFeatureQueryRestAllowed();

        try
        {
            try
            {
                using var deadline = CreateAttachmentMetadataDeadline(ct);
                var featureClient = new HonuaFeatureServerClient(_attachmentMetadataHttp);
                return await featureClient.ListAttachmentsAsync(request, deadline.Token).ConfigureAwait(false);
            }
            catch (HonuaFeatureServerException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
            {
                ct.ThrowIfCancellationRequested();
                // The legacy layer query is rooted at the server origin even when the per-feature URL has a prefix.
                using var deadline = CreateAttachmentMetadataDeadline(ct);
                var layerClient = new HonuaFeatureServerClient(_attachmentMetadataHttp, new HonuaFeatureServerClientOptions
                {
                    RootAddress = new Uri(_baseUri, "/"),
                });
                return await layerClient.QueryAttachmentsAsync(request, deadline.Token).ConfigureAwait(false);
            }
        }
        catch (HonuaFeatureServerException ex)
        {
            throw ToMobileApiException("FeatureServer attachments", ex);
        }
    }

    private CancellationTokenSource CreateAttachmentMetadataDeadline(CancellationToken ct)
    {
        // HttpClient.Timeout ends at headers for streamed responses. Keep the shorter
        // configured deadline active through the SDK's bounded read of this response.
        var timeout = _requestTimeout;
        var transportTimeout = _http.Timeout;
        if (transportTimeout != Timeout.InfiniteTimeSpan && (timeout == Timeout.InfiniteTimeSpan || transportTimeout < timeout))
        {
            timeout = transportTimeout;
        }

        var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(timeout);
        return deadline;
    }

    /// <summary>
    /// Downloads one FeatureServer attachment when GeoServices query compatibility is enabled.
    /// </summary>
    /// <param name="request">SDK attachment download request.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Downloaded attachment content. Dispose the returned content stream when finished.</returns>
    public async Task<FeatureAttachmentContent> DownloadAttachmentAsync(
        FeatureAttachmentDownloadRequest request,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        EnsureFeatureQueryRestAllowed();

        try
        {
            return await _featureServerClient.DownloadAttachmentAsync(request, ct).ConfigureAwait(false);
        }
        catch (HonuaFeatureServerException ex)
        {
            throw ToMobileApiException("FeatureServer attachments", ex);
        }
    }

    /// <summary>
    /// Adds one FeatureServer attachment using the shared SDK attachment contract.
    /// </summary>
    /// <param name="request">SDK attachment add request.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Attachment edit result.</returns>
    public async Task<FeatureAttachmentResult> AddAttachmentAsync(
        FeatureAttachmentAddRequest request,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (CanUseGrpcForEdits)
        {
            return await GetGrpcClient().AddAttachmentAsync(request, ct).ConfigureAwait(false);
        }

        EnsureFeatureEditRestAllowed();

        try
        {
            return await _featureServerClient.AddAttachmentAsync(request, ct).ConfigureAwait(false);
        }
        catch (HonuaFeatureServerException ex)
        {
            throw ToMobileApiException("FeatureServer attachments", ex);
        }
    }

    /// <summary>
    /// Updates one FeatureServer attachment using the shared SDK attachment contract.
    /// </summary>
    /// <param name="request">SDK attachment update request.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Attachment edit result.</returns>
    public async Task<FeatureAttachmentResult> UpdateAttachmentAsync(
        FeatureAttachmentUpdateRequest request,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (CanUseGrpcForEdits)
        {
            return await GetGrpcClient().UpdateAttachmentAsync(request, ct).ConfigureAwait(false);
        }

        EnsureFeatureEditRestAllowed();

        try
        {
            return await _featureServerClient.UpdateAttachmentAsync(request, ct).ConfigureAwait(false);
        }
        catch (HonuaFeatureServerException ex)
        {
            throw ToMobileApiException("FeatureServer attachments", ex);
        }
    }

    /// <summary>
    /// Deletes one FeatureServer attachment using the shared SDK attachment contract.
    /// </summary>
    /// <param name="request">SDK attachment delete request.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Attachment edit result.</returns>
    public async Task<FeatureAttachmentResult> DeleteAttachmentAsync(
        FeatureAttachmentDeleteRequest request,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (CanUseGrpcForEdits)
        {
            return await GetGrpcClient().DeleteAttachmentAsync(request, ct).ConfigureAwait(false);
        }

        EnsureFeatureEditRestAllowed();

        try
        {
            return await _featureServerClient.DeleteAttachmentAsync(request, ct).ConfigureAwait(false);
        }
        catch (HonuaFeatureServerException ex)
        {
            throw ToMobileApiException("FeatureServer attachments", ex);
        }
    }
}
