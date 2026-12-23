// Copyright (c) Honua, Inc. and contributors.
// Licensed under the Apache License, Version 2.0. See the LICENSE file in the repository root.

using System.Net;
using System.Security.Cryptography;
using Honua.Sdk.Abstractions.Features;
using Honua.Sdk.GeoServices.FeatureServer.Exceptions;
using Honua.Sdk.Grpc;
using Honua.Sdk.Grpc.Models;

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
                using var deadline = CreateStreamingRequestDeadline(ct);
                return await _streamingFeatureServerClient.ListAttachmentsAsync(request, deadline.Token).ConfigureAwait(false);
            }
            catch (HonuaFeatureServerException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
            {
                ct.ThrowIfCancellationRequested();
                // The legacy layer query is rooted at the server origin even when the per-feature URL has a prefix.
                using var deadline = CreateStreamingRequestDeadline(ct);
                return await _streamingRootFeatureServerClient.QueryAttachmentsAsync(request, deadline.Token).ConfigureAwait(false);
            }
        }
        catch (HonuaFeatureServerException ex)
        {
            throw ToMobileApiException("FeatureServer attachments", ex);
        }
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
    public Task<FeatureAttachmentResult> AddAttachmentAsync(
        FeatureAttachmentAddRequest request,
        CancellationToken ct = default)
        => AddAttachmentAsync(request, idempotencyKey: null, ct);

    /// <summary>
    /// Adds one FeatureServer attachment with a stable key. Over gRPC the server saves a repeated
    /// upload once. Over GeoServices REST it ignores the key and would save a second attachment, so a key is refused.
    /// </summary>
    /// <param name="request">SDK attachment add request.</param>
    /// <param name="idempotencyKey">Key of 1 to 200 ASCII characters without spaces, or <see langword="null"/> for none.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Attachment edit result.</returns>
    /// <exception cref="HonuaIdempotencyNotSupportedException">The request has a key and goes over GeoServices REST.</exception>
    public async Task<FeatureAttachmentResult> AddAttachmentAsync(
        FeatureAttachmentAddRequest request,
        string? idempotencyKey,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        EnsureUsableIdempotencyKey(idempotencyKey);

        if (CanUseGrpcForEdits)
        {
            return idempotencyKey is null
                ? await GetGrpcClient().AddAttachmentAsync(request, ct).ConfigureAwait(false)
                : await UploadGrpcAttachmentAsync(
                    CreateAttachmentParent(request.Source, request.ObjectId),
                    (request.Name, request.ContentType, request.Keywords, request.Content),
                    replaceAttachmentId: null,
                    idempotencyKey,
                    ct).ConfigureAwait(false);
        }

        EnsureFeatureEditRestAllowed();
        EnsureNoIdempotencyKey(idempotencyKey, "a GeoServices REST attachment is added");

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
    public Task<FeatureAttachmentResult> UpdateAttachmentAsync(
        FeatureAttachmentUpdateRequest request,
        CancellationToken ct = default)
        => UpdateAttachmentAsync(request, idempotencyKey: null, ct);

    /// <summary>
    /// Updates one FeatureServer attachment with a stable key. The key is sent on every transport.
    /// </summary>
    /// <param name="request">SDK attachment update request.</param>
    /// <param name="idempotencyKey">Key of 1 to 200 ASCII characters without spaces, or <see langword="null"/> for none.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Attachment edit result.</returns>
    public async Task<FeatureAttachmentResult> UpdateAttachmentAsync(
        FeatureAttachmentUpdateRequest request,
        string? idempotencyKey,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        EnsureUsableIdempotencyKey(idempotencyKey);

        if (CanUseGrpcForEdits)
        {
            return idempotencyKey is null
                ? await GetGrpcClient().UpdateAttachmentAsync(request, ct).ConfigureAwait(false)
                : await UploadGrpcAttachmentAsync(
                    CreateAttachmentParent(request.Source, request.ObjectId),
                    (request.Name, request.ContentType, request.Keywords, request.Content),
                    replaceAttachmentId: request.AttachmentId,
                    idempotencyKey,
                    ct).ConfigureAwait(false);
        }

        EnsureFeatureEditRestAllowed();
        try
        {
            return await SendWithKeyAsync(
                idempotencyKey, () => _featureServerClient.UpdateAttachmentAsync(request, ct)).ConfigureAwait(false);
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
    public Task<FeatureAttachmentResult> DeleteAttachmentAsync(
        FeatureAttachmentDeleteRequest request,
        CancellationToken ct = default)
        => DeleteAttachmentAsync(request, idempotencyKey: null, ct);

    /// <summary>
    /// Deletes one FeatureServer attachment with a stable key. The key is sent on every transport.
    /// </summary>
    /// <param name="request">SDK attachment delete request.</param>
    /// <param name="idempotencyKey">Key of 1 to 200 ASCII characters without spaces, or <see langword="null"/> for none.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Attachment edit result.</returns>
    public async Task<FeatureAttachmentResult> DeleteAttachmentAsync(
        FeatureAttachmentDeleteRequest request,
        string? idempotencyKey,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        EnsureUsableIdempotencyKey(idempotencyKey);

        if (CanUseGrpcForEdits)
        {
            return idempotencyKey is null
                ? await GetGrpcClient().DeleteAttachmentAsync(request, ct).ConfigureAwait(false)
                : await DeleteGrpcAttachmentAsync(request, idempotencyKey, ct).ConfigureAwait(false);
        }

        EnsureFeatureEditRestAllowed();
        try
        {
            return await SendWithKeyAsync(
                idempotencyKey, () => _featureServerClient.DeleteAttachmentAsync(request, ct)).ConfigureAwait(false);
        }
        catch (HonuaFeatureServerException ex)
        {
            throw ToMobileApiException("FeatureServer attachments", ex);
        }
    }

    private async Task<FeatureAttachmentResult> UploadGrpcAttachmentAsync(
        AttachmentParent parent,
        (string Name, string ContentType, string? Keywords, Stream Content) file,
        long? replaceAttachmentId,
        string idempotencyKey,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(file.Content);
        using var buffer = new MemoryStream();
        await file.Content.CopyToAsync(buffer, ct).ConfigureAwait(false);
        var bytes = buffer.ToArray();
        var response = await GetGrpcClient().UploadAttachmentAsync(
            new UploadAttachmentRequest
            {
                Upload = new AttachmentUpload
                {
                    Parent = parent,
                    Name = file.Name,
                    ContentType = file.ContentType,
                    Keywords = SplitKeywords(file.Keywords),
                    SizeBytes = bytes.Length,
                    Sha256 = SHA256.HashData(bytes),
                    ReplaceAttachmentId = replaceAttachmentId,
                    IdempotencyKey = idempotencyKey,
                },
                Content = bytes,
            },
            ct).ConfigureAwait(false);
        return new FeatureAttachmentResult
        {
            AttachmentId = response.Attachment?.AttachmentId,
            GlobalId = string.IsNullOrWhiteSpace(response.Attachment?.GlobalId) ? null : response.Attachment.GlobalId,
            Succeeded = response.Attachment is not null,
        };
    }

    private async Task<FeatureAttachmentResult> DeleteGrpcAttachmentAsync(
        FeatureAttachmentDeleteRequest request, string idempotencyKey, CancellationToken ct)
    {
        var response = await GetGrpcClient().DeleteAttachmentAsync(
            new DeleteAttachmentRequest
            {
                Parent = CreateAttachmentParent(request.Source, request.ObjectId),
                AttachmentId = request.AttachmentId,
                IdempotencyKey = idempotencyKey,
            },
            ct).ConfigureAwait(false);
        return new FeatureAttachmentResult { AttachmentId = response.AttachmentId, Succeeded = true };
    }

    private static AttachmentParent CreateAttachmentParent(FeatureSource source, long objectId)
    {
        if (!HasFeatureServerSource(source))
        {
            throw new ArgumentException("Attachment edits require a service ID and a layer ID.", nameof(source));
        }

        return new AttachmentParent { ServiceId = source.ServiceId!, LayerId = source.LayerId!.Value, ObjectId = objectId };
    }

    private static string[]? SplitKeywords(string? keywords)
        => string.IsNullOrWhiteSpace(keywords)
            ? null
            : keywords.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
}
