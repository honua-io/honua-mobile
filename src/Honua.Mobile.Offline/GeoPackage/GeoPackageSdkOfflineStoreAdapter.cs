// Copyright (c) Honua, Inc. and contributors.
// Licensed under the Apache License, Version 2.0. See the LICENSE file in the repository root.

using System.Globalization;
using System.Text;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Honua.Mobile.Offline;
using Honua.Mobile.Offline.Sync;
using Honua.Sdk.Abstractions.Features;
using Honua.Sdk.Offline.Abstractions;

namespace Honua.Mobile.Offline.GeoPackage;

/// <summary>
/// Adapts the mobile GeoPackage sync store to the platform-neutral Honua SDK offline storage contracts.
/// </summary>
public sealed class GeoPackageSdkOfflineStoreAdapter :
    IOfflineFeatureStore,
    IOfflineChangeJournal,
    IOfflineSyncCheckpointStore,
    IOfflineSyncStateStore,
    IOfflineConflictStore
{
    private const string NativeJournalProtocol = "grpc-feature-edit-v1";
    private readonly IGeoPackageSyncStore _store;
    private readonly GeoPackageSyncStore? _queue;
    private readonly string? _nativeJournalProtocol;

    /// <summary>The download that wrote to each layer last, until its checkpoint is saved.</summary>
    private readonly Dictionary<string, OfflineDownload> _downloads = new(StringComparer.Ordinal);

    /// <summary>Keeps the pages of overlapping downloads apart, so that <see cref="_downloads"/> names the writer of the last page.</summary>
    private readonly SemaphoreSlim _downloadGate = new(1, 1);

    /// <summary>The download that each page from <see cref="OfflineSyncQueryClient"/> belongs to.</summary>
    private readonly ConditionalWeakTable<FeatureQueryResult, OfflineDownload> _downloadsByPage = new();

    /// <summary>
    /// The operation ID of each claimed add and delete, by its feature or its list of IDs. The sync engine sends the
    /// objects that it got from the claim.
    /// </summary>
    private readonly ConditionalWeakTable<object, string> _claimedEdits = new();

    /// <summary>
    /// Initializes a new <see cref="GeoPackageSdkOfflineStoreAdapter"/>.
    /// </summary>
    /// <param name="store">Mobile GeoPackage sync store.</param>
    public GeoPackageSdkOfflineStoreAdapter(IGeoPackageSyncStore store)
        : this(store, nativeJournalScope: null)
    {
    }

    /// <summary>Creates a journal for the selected feature edit transport.</summary>
    /// <param name="store">Mobile GeoPackage sync store.</param>
    /// <param name="nativeJournalScope">Key of the server and account of a native replica, or null for the other transports.</param>
    /// <param name="queue">The store that has the queue, when <paramref name="store"/> decorates it.</param>
    public GeoPackageSdkOfflineStoreAdapter(
        IGeoPackageSyncStore store, string? nativeJournalScope, GeoPackageSyncStore? queue = null)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _queue = queue ?? store as GeoPackageSyncStore;
        _nativeJournalProtocol = nativeJournalScope is null ? null :
            NativeJournalProtocol + ":" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
                System.Text.Encoding.UTF8.GetBytes(nativeJournalScope)));
    }

    /// <summary>
    /// Records which download a page belongs to. Only a download whose last page is recorded can be whole. A page that the
    /// sync engine shortens is a new object, so a download with a feature limit does not count as whole.
    /// </summary>
    internal void RecordPage(FeatureQueryResult page, OfflineDownload download) => _downloadsByPage.AddOrUpdate(page, download);

    /// <summary>The time on the clock of the queue.</summary>
    internal DateTimeOffset Now => _queue?.SyncQueue.Now ?? DateTimeOffset.UtcNow;

    /// <summary>Records claims and outcomes for the sync run in progress.</summary>
    internal OfflinePushLedger? PushLedger { get; set; }

    /// <inheritdoc />
    public async Task SaveFeaturesAsync(OfflineFeaturePage page, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(page);
        ArgumentException.ThrowIfNullOrWhiteSpace(page.PackageId);
        ArgumentException.ThrowIfNullOrWhiteSpace(page.SourceId);

        await _store.InitializeAsync(ct).ConfigureAwait(false);
        var layerKey = GetPackageSourceKey(page.PackageId, page.SourceId);
        var sourceCrs = ResolveSourceCrs(page);
        var featureJsons = page.Result.Features
            .Take(999)
            .Select(feature => SerializeFeatureRecord(feature, page.Result.ObjectIdFieldName, sourceCrs))
            .ToList();
        var download = _downloadsByPage.TryGetValue(page.Result, out var recorded) ? recorded : new OfflineDownload();
        await _downloadGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var previous = _downloads.GetValueOrDefault(layerKey);
            if (download.HasSavedPages && previous != download)
            {
                download.HasOverlap = true;
                previous?.HasOverlap = true;
            }

            download.HasSavedPages = true;
            _downloads[layerKey] = download;
            await _store.SaveDownloadedFeaturesAsync(layerKey, download.Id, featureJsons, ct).ConfigureAwait(false);
            download.HasSavedLastPage = page.Result == download.LastPage;
        }
        finally
        {
            _downloadGate.Release();
        }
    }

    /// <inheritdoc />
    public async Task DeleteFeaturesAsync(
        string packageId,
        string sourceId,
        IReadOnlyList<string> featureIds,
        IReadOnlyList<long> objectIds,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(packageId);
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceId);

        await _store.InitializeAsync(ct).ConfigureAwait(false);
        var layerKey = GetPackageSourceKey(packageId, sourceId);
        foreach (var objectId in objectIds)
        {
            await _store.DeleteFeatureAsync(layerKey, objectId, ct).ConfigureAwait(false);
        }

        foreach (var featureId in featureIds)
        {
            if (long.TryParse(featureId, NumberStyles.Integer, CultureInfo.InvariantCulture, out var objectId))
            {
                await _store.DeleteFeatureAsync(layerKey, objectId, ct).ConfigureAwait(false);
            }
        }
    }

    /// <inheritdoc />
    public async Task EnqueueAsync(OfflineChangeJournalEntry entry, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(entry);

        await _store.InitializeAsync(ct).ConfigureAwait(false);
        await _store.EnqueueAsync(ToMobileOperation(entry), ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<OfflineChangeJournalEntry>> GetPendingAsync(
        string packageId,
        int maxCount,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(packageId);

        await _store.InitializeAsync(ct).ConfigureAwait(false);
        var queue = _queue ?? throw new InvalidOperationException(
            $"Queued edits can only be sent from a {nameof(GeoPackageSyncStore)}. Pass the one that the store decorates.");
        while (true)
        {
            var damagedEdits = new List<DamagedEdit>();
            var claimed = await queue.ClaimEditsAsync(maxCount, GetPackageKeyPrefix(packageId), damagedEdits, ct).ConfigureAwait(false);
            var openClaims = claimed.Select(operation => operation.OperationId)
                .Concat(damagedEdits.Select(damaged => damaged.OperationId))
                .ToHashSet(StringComparer.Ordinal);
            try
            {
                var entries = ReadEntries(packageId, claimed, damagedEdits);
                foreach (var damaged in damagedEdits)
                {
                    await MarkFailedAsync(damaged.OperationId, damaged.Reason, ct).ConfigureAwait(false);
                    openClaims.Remove(damaged.OperationId);
                }

                if (entries.Count == 0 && damagedEdits.Count > 0)
                {
                    continue;
                }

                foreach (var entry in entries)
                {
                    var added = entry.OperationKind == OfflineEditOperationKind.Add ? entry.Feature : null;
                    if (FindSentObject(added, entry.DeleteIds, entry.DeleteObjectIds) is { } sentObject)
                    {
                        _claimedEdits.AddOrUpdate(sentObject, entry.OperationId);
                    }
                }

                PushLedger?.RecordClaims(entries.Select(entry => entry.OperationId));
                return entries;
            }
            catch
            {
                foreach (var operationId in openClaims)
                {
                    await _store.ReleaseClaimAsync(operationId, TimeSpan.Zero, CancellationToken.None).ConfigureAwait(false);
                }

                throw;
            }
        }
    }

    /// <summary>Reads the claimed edits and adds each one that cannot be read to <paramref name="damagedEdits"/>.</summary>
    private List<OfflineChangeJournalEntry> ReadEntries(
        string packageId, IReadOnlyList<OfflineEditOperation> claimed, List<DamagedEdit> damagedEdits)
    {
        var entries = new List<OfflineChangeJournalEntry>(claimed.Count);
        var isFromOtherTransport = false;
        foreach (var operation in claimed)
        {
            try
            {
                var entry = ToSdkEntry(packageId, operation);
                if (!CanReplay(DeserializePayload(operation.PayloadJson).Protocol))
                {
                    if (entry is { Feature: null, Patch: null, DeleteIds.Count: 0, DeleteObjectIds.Count: 0 })
                    {
                        throw new InvalidOperationException("It has no feature to send.");
                    }

                    isFromOtherTransport = true;
                }

                entries.Add(entry);
            }
            catch (Exception ex) when (DamagedEdit.IsDamage(ex))
            {
                damagedEdits.Add(new DamagedEdit(operation.OperationId, ex));
            }
        }

        return isFromOtherTransport
            ? throw new InvalidOperationException("The queue contains edits from a different sync transport. Verify their server outcomes before changing transports.")
            : entries;
    }

    /// <inheritdoc />
    /// <remarks>The sync engine calls this when the server's version wins a conflict and the queued edit is dropped.</remarks>
    public async Task MarkSucceededAsync(string operationId, CancellationToken ct = default)
    {
        await _store.ReleaseClaimAsync(operationId, TimeSpan.Zero, ct).ConfigureAwait(false);
        try
        {
            if (!await _store.DiscardEditAsync(operationId, ct: ct).ConfigureAwait(false))
            {
                PushLedger?.RecordRelease(operationId);
                return;
            }
        }
        catch (InvalidOperationException ex)
        {
            await MarkFailedAsync(operationId, ex.Message, ct).ConfigureAwait(false);
            return;
        }

        MobileSyncTelemetry.RecordConflict("server_wins");
        PushLedger?.RecordSuccess(operationId);
    }

    /// <summary>
    /// Stores provider-assigned feature identifiers before clearing a successful upload from the queue.
    /// </summary>
    public async Task MarkUploadedAsync(string operationId, FeatureEditResponse response, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(response);
        if (!response.Succeeded)
        {
            throw new ArgumentException("An upload acknowledgement requires a successful edit response.", nameof(response));
        }

        var serverFeatureIds = response.AddResults.Concat(response.UpdateResults)
            .Concat(response.PatchResults).Concat(response.DeleteResults)
            .Select(result => string.IsNullOrWhiteSpace(result.Id)
                ? result.ObjectId?.ToString(CultureInfo.InvariantCulture)
                : result.Id)
            .OfType<string>()
            .ToArray();
        await _store.MarkUploadedAsync(operationId, serverFeatureIds, ct).ConfigureAwait(false);
        PushLedger?.RecordSuccess(operationId);
    }

    /// <inheritdoc />
    /// <remarks>The edit keeps its attempt count. Use the store's own method for a manual retry.</remarks>
    public Task MarkPendingAsync(string operationId, CancellationToken ct = default)
        => ReleaseClaimAsync(operationId, TimeSpan.Zero, ct);

    internal async Task ReleaseClaimAsync(string operationId, TimeSpan delay, CancellationToken ct)
    {
        await _store.ReleaseClaimAsync(operationId, delay, ct).ConfigureAwait(false);
        PushLedger?.RecordRelease(operationId);
    }

    /// <inheritdoc />
    public async Task MarkRetryAsync(OfflineRetryCheckpoint checkpoint, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(checkpoint);
        var reason = checkpoint.Reason ?? "retryable sync failure";
        // The sync engine adds its delay to the time of the system, which is not always the time of the queue.
        var retryAfterUtc = Now + (checkpoint.RetryAfterUtc - DateTimeOffset.UtcNow ?? TimeSpan.Zero);
        await _store.MarkRetryAsync(
            checkpoint.OperationId,
            reason,
            retryAfterUtc,
            ct).ConfigureAwait(false);
        PushLedger?.RecordFailure(new SyncFailure(checkpoint.OperationId, reason, Retryable: true));
    }

    /// <inheritdoc />
    public async Task MarkFailedAsync(string operationId, string reason, CancellationToken ct = default)
    {
        await _store.MarkFailedAsync(operationId, reason, retryable: false, ct).ConfigureAwait(false);
        PushLedger?.RecordFailure(new SyncFailure(operationId, reason));
    }

    /// <inheritdoc />
    public async Task MarkConflictAsync(OfflineConflictEnvelope conflict, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(conflict);
        var reason = conflict.Reason ?? "conflict requires manual review";
        await _store.MarkConflictAsync(conflict.OperationId, reason, conflict.Error?.Code, ct).ConfigureAwait(false);
        PushLedger?.RecordFailure(new SyncFailure(conflict.OperationId, reason));
        MobileSyncTelemetry.RecordConflict("manual_review");
    }

    /// <inheritdoc />
    /// <remarks>The queue keeps the conflict with the edit, so an edit that is already in conflict stays as it is.</remarks>
    public async Task SaveConflictAsync(OfflineConflictEnvelope conflict, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(conflict);
        if (!await IsConflictedAsync(conflict.OperationId, cancellationToken).ConfigureAwait(false))
        {
            await MarkConflictAsync(conflict, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<OfflineConflictEnvelope>> ListConflictsAsync(
        string packageId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(packageId);
        await _store.InitializeAsync(cancellationToken).ConfigureAwait(false);
        var conflicts = await _store.ListEditsAsync(OfflineEditState.Conflicted, cancellationToken).ConfigureAwait(false);
        return conflicts
            .Where(edit => edit.LayerKey.StartsWith(GetPackageKeyPrefix(packageId), StringComparison.Ordinal))
            .Select(edit => ToConflict(packageId, edit))
            .ToArray();
    }

    /// <inheritdoc />
    /// <remarks>
    /// Takes the server's version and discards the edit. To send the edit again instead, call
    /// <see cref="IGeoPackageSyncStore.RetryEditAsync"/>. An edit that is no longer in conflict stays as it is.
    /// </remarks>
    public async Task ResolveConflictAsync(string operationId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(operationId);
        await _store.InitializeAsync(cancellationToken).ConfigureAwait(false);
        await _store.DiscardEditAsync(operationId, OfflineEditState.Conflicted, cancellationToken).ConfigureAwait(false);
    }

    private async Task<bool> IsConflictedAsync(string operationId, CancellationToken ct)
    {
        await _store.InitializeAsync(ct).ConfigureAwait(false);
        var conflicts = await _store.ListEditsAsync(OfflineEditState.Conflicted, ct).ConfigureAwait(false);
        return conflicts.Any(edit => edit.OperationId == operationId);
    }

    private static OfflineConflictEnvelope ToConflict(string packageId, QueuedOfflineEdit edit)
        => new()
        {
            OperationId = edit.OperationId,
            PackageId = packageId,
            SourceId = GetSourceIdFromLayerKey(packageId, edit.LayerKey),
            LocalOperation = ToSdkEntry(packageId, new OfflineEditOperation
            {
                OperationId = edit.OperationId,
                LayerKey = edit.LayerKey,
                TargetCollection = edit.TargetCollection,
                OperationType = edit.OperationType
                    ?? throw new InvalidOperationException($"The queued edit '{edit.OperationId}' has no known operation type."),
                PayloadJson = edit.PayloadJson,
                CreatedAtUtc = edit.CreatedAtUtc ?? default,
                AttemptCount = edit.AttemptCount,
            }),
            ServerFeature = edit.ServerFeatureJson is { } json ? ReadFeatureRecord(json) : null,
            Error = new FeatureEditError { Code = edit.ErrorCode, Message = edit.Reason ?? string.Empty },
            Reason = edit.Reason,
            DetectedAtUtc = edit.RefusedAtUtc ?? default,
        };

    private static FeatureRecord ReadFeatureRecord(string featureJson)
    {
        using var document = JsonDocument.Parse(featureJson);
        var feature = ToFeatureEditFeature(document.RootElement, fallbackId: null);
        return new FeatureRecord
        {
            Id = feature.Id ?? feature.ObjectId?.ToString(CultureInfo.InvariantCulture),
            Attributes = feature.Attributes,
            Geometry = feature.Geometry,
        };
    }

    /// <summary>Finds the queued add or delete that a request sends.</summary>
    internal string? FindClaimedOperation(FeatureEditRequest request)
        => FindSentObject(request.Adds.FirstOrDefault(), request.DeleteIds, request.DeleteObjectIds) is { } sentObject &&
           _claimedEdits.TryGetValue(sentObject, out var operationId)
            ? operationId
            : null;

    private static object? FindSentObject(FeatureEditFeature? added, IReadOnlyList<string> deleteIds, IReadOnlyList<long> deleteObjectIds)
        => added ?? (deleteIds.Count > 0 ? deleteIds : deleteObjectIds.Count > 0 ? deleteObjectIds : (object?)null);

    /// <summary>Records that a claimed edit is about to go to a server that cannot recognise a repeat of it.</summary>
    /// <returns><see langword="false"/> when an earlier send has no known outcome.</returns>
    internal Task<bool> TryBeginUnrepeatableSendAsync(string operationId, CancellationToken ct)
        => _store.TryBeginUnrepeatableSendAsync(operationId, ct);

    internal Task EndUnrepeatableSendAsync(string operationId) => _store.EndUnrepeatableSendAsync(operationId, CancellationToken.None);

    internal Task<int> CountPendingAsync(CancellationToken ct) => _store.CountPendingAsync(ct);

    /// <inheritdoc />
    public async Task<OfflineSyncCheckpoint?> GetCheckpointAsync(string packageId, string sourceId, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(packageId);
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceId);

        await _store.InitializeAsync(ct).ConfigureAwait(false);
        var value = await _store.GetSyncCursorAsync(GetCheckpointKey(packageId, sourceId), ct).ConfigureAwait(false);
        return string.IsNullOrWhiteSpace(value)
            ? null
            : HonuaMobileOfflineJson.Deserialize<OfflineSyncCheckpoint>(value);
    }

    /// <inheritdoc />
    /// <remarks>
    /// Ends a download. When the sync engine has an <see cref="OfflineSyncQueryClient"/>, the features that the download
    /// did not bring and that the server no longer has are removed from the cache first.
    /// </remarks>
    public async Task SaveCheckpointAsync(OfflineSyncCheckpoint checkpoint, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(checkpoint);

        await _store.InitializeAsync(ct).ConfigureAwait(false);
        var layerKey = GetPackageSourceKey(checkpoint.PackageId, checkpoint.SourceId);
        await _downloadGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_downloads.GetValueOrDefault(layerKey) is { HasSavedLastPage: true, HasOverlap: false, FindOnServer: { } findOnServer } download)
            {
                await _store.CompleteDownloadAsync(
                    layerKey,
                    download.Id,
                    async (features, token) => (await findOnServer(features, token).ConfigureAwait(false))
                        .SelectMany(page => page.Features.Select(
                            feature => SerializeFeatureRecord(feature, page.ObjectIdFieldName, sourceCrs: null)))
                        .ToArray(),
                    ct).ConfigureAwait(false);
                _downloads.Remove(layerKey);
            }
        }
        finally
        {
            _downloadGate.Release();
        }

        await _store.SetSyncCursorAsync(
            GetCheckpointKey(checkpoint.PackageId, checkpoint.SourceId),
            HonuaMobileOfflineJson.Serialize(checkpoint),
            ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<OfflineSyncState?> GetStateAsync(string packageId, string? sourceId = null, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(packageId);

        await _store.InitializeAsync(ct).ConfigureAwait(false);
        var value = await _store.GetSyncCursorAsync(GetStateKey(packageId, sourceId), ct).ConfigureAwait(false);
        return string.IsNullOrWhiteSpace(value)
            ? null
            : HonuaMobileOfflineJson.Deserialize<OfflineSyncState>(value);
    }

    /// <inheritdoc />
    public async Task SaveStateAsync(OfflineSyncState state, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(state);

        await _store.InitializeAsync(ct).ConfigureAwait(false);
        await _store.SetSyncCursorAsync(
            GetStateKey(state.PackageId, state.SourceId),
            HonuaMobileOfflineJson.Serialize(state),
            ct).ConfigureAwait(false);
    }

    private OfflineEditOperation ToMobileOperation(OfflineChangeJournalEntry entry)
    {
        return new OfflineEditOperation
        {
            OperationId = entry.OperationId,
            LayerKey = GetPackageSourceKey(entry.PackageId, entry.SourceId),
            TargetCollection = entry.Source.CollectionId ?? entry.Source.ServiceId ?? entry.SourceId,
            OperationType = entry.OperationKind switch
            {
                OfflineEditOperationKind.Add => OfflineOperationType.Add,
                OfflineEditOperationKind.Update => OfflineOperationType.Update,
                OfflineEditOperationKind.Patch => OfflineOperationType.Patch,
                OfflineEditOperationKind.Delete => OfflineOperationType.Delete,
                _ => throw new InvalidOperationException($"Unsupported SDK offline operation kind '{entry.OperationKind}'."),
            },
            PayloadJson = HonuaMobileOfflineJson.Serialize(ToPayload(entry)),
            CreatedAtUtc = entry.CreatedAtUtc,
            AttemptCount = entry.AttemptCount,
        };
    }

    private bool CanReplay(string? protocol)
        => _nativeJournalProtocol is null
            ? protocol?.StartsWith(NativeJournalProtocol, StringComparison.Ordinal) != true
            : string.Equals(protocol, _nativeJournalProtocol, StringComparison.Ordinal);

    private OfflineOperationPayload ToPayload(OfflineChangeJournalEntry entry)
    {
        var isOgc = !string.IsNullOrWhiteSpace(entry.Source.CollectionId);
        if (_nativeJournalProtocol is not null && (isOgc || string.IsNullOrWhiteSpace(entry.Source.ServiceId) || entry.Source.LayerId is null))
        {
            throw new InvalidOperationException("Native edit journals require a gRPC service and layer.");
        }

        if (entry.OperationKind == OfflineEditOperationKind.Patch &&
            (!isOgc || entry.Patch is not { } patch || patch.Patch.ValueKind == JsonValueKind.Undefined ||
             (string.IsNullOrWhiteSpace(patch.Id) && !patch.ObjectId.HasValue)))
        {
            throw new InvalidOperationException("An offline merge patch requires an OGC collection, a feature identifier and a document.");
        }

        return new OfflineOperationPayload
        {
            Protocol = _nativeJournalProtocol ?? (isOgc ? "ogcfeatures" : "FeatureServer"),
            Edit = QueuedEditJson.Serialize(entry),
        };
    }

    private static OfflineChangeJournalEntry ToSdkEntry(string fallbackPackageId, OfflineEditOperation operation)
    {
        var payload = DeserializePayload(operation.PayloadJson);
        return payload.Edit is { } edit
            ? QueuedEditJson.Deserialize(edit) with { OperationId = operation.OperationId, AttemptCount = operation.AttemptCount }
            : ToSdkEntry(fallbackPackageId, operation, payload);
    }

    /// <summary>Reads an edit that an app wrote as an <see cref="OfflineOperationPayload"/>.</summary>
    private static OfflineChangeJournalEntry ToSdkEntry(
        string fallbackPackageId, OfflineEditOperation operation, OfflineOperationPayload payload)
    {
        var source = new FeatureSource
        {
            ServiceId = payload.ServiceId,
            LayerId = payload.LayerId,
            CollectionId = payload.CollectionId,
        };

        var patch = ReadPatch(operation, payload);
        return new OfflineChangeJournalEntry
        {
            OperationId = operation.OperationId,
            PackageId = payload.PackageId ?? fallbackPackageId,
            SourceId = payload.SourceId ?? GetSourceIdFromLayerKey(fallbackPackageId, operation.LayerKey),
            Source = source,
            OperationKind = operation.OperationType switch
            {
                OfflineOperationType.Add => OfflineEditOperationKind.Add,
                OfflineOperationType.Patch => OfflineEditOperationKind.Patch,
                OfflineOperationType.Update => patch is null ? OfflineEditOperationKind.Update : OfflineEditOperationKind.Patch,
                OfflineOperationType.Delete => OfflineEditOperationKind.Delete,
                _ => throw new InvalidOperationException($"Unsupported mobile offline operation type '{operation.OperationType}'."),
            },
            Patch = patch,
            Feature = patch is null ? ToFeatureEditFeature(payload, operation.OperationType) : null,
            DeleteIds = patch is null && payload.FeatureId is not null ? [payload.FeatureId] : [],
            DeleteObjectIds = payload.DeleteObjectIds ?? ParseDeleteCsv(payload.DeletesCsv),
            BaseSyncToken = payload.BaseSyncToken,
            CreatedAtUtc = operation.CreatedAtUtc,
            AttemptCount = operation.AttemptCount,
            Metadata = payload.Metadata ?? new Dictionary<string, string>(),
        };
    }

    private static FeatureEditPatch? ReadPatch(OfflineEditOperation operation, OfflineOperationPayload payload)
    {
        if (operation.OperationType is not (OfflineOperationType.Patch or OfflineOperationType.Update))
        {
            return null;
        }

        var isOgc = string.Equals(payload.Protocol, "ogcfeatures", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(payload.Protocol, "ogc", StringComparison.OrdinalIgnoreCase);
        if (operation.OperationType == OfflineOperationType.Update &&
            (!isOgc || string.IsNullOrWhiteSpace(payload.FeatureId) || !payload.Patch.HasValue))
        {
            return null;
        }

        JsonElement document;
        if (payload.Patch is { } saved)
        {
            document = saved;
        }
        else
        {
            // A JSON null is a valid merge document and deserializes as a nullable element.
            using var raw = JsonDocument.Parse(operation.PayloadJson);
            var value = raw.RootElement.EnumerateObject()
                .Where(p => string.Equals(p.Name, "patch", StringComparison.OrdinalIgnoreCase))
                .Select(p => p.Value)
                .LastOrDefault();
            if (value.ValueKind == JsonValueKind.Undefined)
            {
                throw new InvalidOperationException("A queued merge patch requires a document.");
            }

            document = value.Clone();
        }

        if (!isOgc || string.IsNullOrWhiteSpace(payload.CollectionId) ||
            (string.IsNullOrWhiteSpace(payload.FeatureId) && !payload.PatchObjectId.HasValue))
        {
            throw new InvalidOperationException("A queued merge patch requires an OGC collection and a feature identifier.");
        }

        return new FeatureEditPatch { Id = payload.FeatureId, ObjectId = payload.PatchObjectId, Patch = document };
    }

    private static OfflineOperationPayload DeserializePayload(string payloadJson)
        => HonuaMobileOfflineJson.Deserialize<OfflineOperationPayload>(payloadJson)
           ?? throw new InvalidOperationException("Offline operation payload cannot be null.");

    private static FeatureEditFeature? ToFeatureEditFeature(OfflineOperationPayload payload, OfflineOperationType operationType)
    {
        if (operationType == OfflineOperationType.Delete)
        {
            return null;
        }

        var feature = payload.Feature;
        if (feature is null && !string.IsNullOrWhiteSpace(payload.AddsJson))
        {
            feature = ReadFirstFeature(payload.AddsJson);
        }

        if (feature is null && !string.IsNullOrWhiteSpace(payload.UpdatesJson))
        {
            feature = ReadFirstFeature(payload.UpdatesJson);
        }

        return feature is null ? null : ToFeatureEditFeature(feature.Value, payload.FeatureId);
    }

    private static JsonElement? ReadFirstFeature(string json)
    {
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind == JsonValueKind.Array && doc.RootElement.GetArrayLength() > 0)
        {
            return doc.RootElement[0].Clone();
        }

        return doc.RootElement.Clone();
    }

    private static FeatureEditFeature ToFeatureEditFeature(JsonElement feature, string? fallbackId)
    {
        IReadOnlyDictionary<string, JsonElement> attributes = new Dictionary<string, JsonElement>();
        JsonElement? geometry = null;
        var id = fallbackId;
        long? objectId = null;

        if (feature.TryGetProperty("id", out var idElement) && idElement.ValueKind != JsonValueKind.Null)
        {
            id = idElement.ValueKind == JsonValueKind.String ? idElement.GetString() : idElement.GetRawText();
        }

        if (feature.TryGetProperty("properties", out var properties))
        {
            attributes = ReadJsonObject(properties);
        }
        else if (feature.TryGetProperty("attributes", out var featureAttributes))
        {
            attributes = ReadJsonObject(featureAttributes);
        }

        if (feature.TryGetProperty("geometry", out var geometryElement) && geometryElement.ValueKind != JsonValueKind.Null)
        {
            geometry = geometryElement.Clone();
        }

        if (attributes.TryGetValue("objectid", out var objectIdElement) && objectIdElement.TryGetInt64(out var parsedObjectId))
        {
            objectId = parsedObjectId;
        }
        else if (attributes.TryGetValue("OBJECTID", out objectIdElement) && objectIdElement.TryGetInt64(out parsedObjectId))
        {
            objectId = parsedObjectId;
        }

        return new FeatureEditFeature
        {
            Id = id,
            ObjectId = objectId,
            Attributes = attributes,
            Geometry = geometry,
        };
    }

    private static IReadOnlyDictionary<string, JsonElement> ReadJsonObject(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Object)
        {
            return new Dictionary<string, JsonElement>();
        }

        return element.EnumerateObject().ToDictionary(property => property.Name, property => property.Value.Clone());
    }

    private static IReadOnlyList<long> ParseDeleteCsv(string? deletesCsv)
    {
        if (string.IsNullOrWhiteSpace(deletesCsv))
        {
            return [];
        }

        return deletesCsv.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(value => long.Parse(value, CultureInfo.InvariantCulture))
            .ToArray();
    }

    private static string SerializeFeatureRecord(FeatureRecord feature, string? objectIdFieldName, string? sourceCrs)
    {
        var attributes = new Dictionary<string, JsonElement>(feature.Attributes, StringComparer.Ordinal);
        var objectIdField = string.IsNullOrWhiteSpace(objectIdFieldName) ? "objectid" : objectIdFieldName;
        var declaredKey = attributes.ContainsKey(objectIdField) ? objectIdField :
            attributes.Keys.FirstOrDefault(key => string.Equals(key, objectIdField, StringComparison.OrdinalIgnoreCase));
        var value = declaredKey is null ? default : attributes[declaredKey];
        long? cacheId = null;
        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var declaredId))
        {
            cacheId = declaredId;
        }
        else if (long.TryParse(feature.Id, NumberStyles.Integer, CultureInfo.InvariantCulture, out var featureId))
        {
            cacheId = featureId;
            if (declaredKey is null)
            {
                attributes[objectIdField] = ToJsonElement(featureId);
            }
        }

        // Edits and queries can name the feature by this ID, so the cached row has to keep it.
        var serverId = feature.Id == cacheId?.ToString(CultureInfo.InvariantCulture) ? null : feature.Id;
        return SerializeCachedFeature(attributes, feature.Geometry, sourceCrs, cacheId, globalId: null, serverId);
    }

    internal static string SerializeCachedFeature(
        IReadOnlyDictionary<string, JsonElement> attributes, JsonElement? geometry, string? sourceCrs,
        long? objectId, string? globalId, string? serverId = null)
    {
        return SerializeJson(writer =>
        {
            writer.WriteStartObject();
            if (objectId.HasValue)
            {
                writer.WriteNumber("objectId", objectId.Value);
            }
            if (!string.IsNullOrEmpty(globalId))
            {
                writer.WriteString("globalId", globalId);
            }
            if (!string.IsNullOrEmpty(serverId))
            {
                writer.WriteString("id", serverId);
            }
            writer.WritePropertyName("attributes");
            WriteJsonObject(writer, attributes);

            if (geometry is { } featureGeometry)
            {
                writer.WritePropertyName("geometry");
                featureGeometry.WriteTo(writer);
            }

            if (TryReadEpsgCode(sourceCrs, out var epsgCode))
            {
                writer.WritePropertyName("spatialReference");
                writer.WriteStartObject();
                writer.WriteNumber("wkid", epsgCode);
                writer.WriteEndObject();
            }

            writer.WriteEndObject();
        });
    }

    private static string? ResolveSourceCrs(OfflineFeaturePage page)
        => page.Source.Schema?.SpatialReference ?? page.Result.Extent?.Crs;

    private static bool TryReadEpsgCode(string? crs, out int epsgCode)
    {
        if (string.IsNullOrWhiteSpace(crs))
        {
            epsgCode = 0;
            return false;
        }

        var trimmed = crs.Trim();
        const string epsgPrefix = "EPSG:";
        var epsgIndex = trimmed.LastIndexOf(epsgPrefix, StringComparison.OrdinalIgnoreCase);
        if (epsgIndex >= 0 &&
            int.TryParse(trimmed.AsSpan(epsgIndex + epsgPrefix.Length), NumberStyles.Integer, CultureInfo.InvariantCulture, out epsgCode))
        {
            return true;
        }

        const string ogcCrsPrefix = "http://www.opengis.net/def/crs/EPSG/0/";
        if (trimmed.StartsWith(ogcCrsPrefix, StringComparison.OrdinalIgnoreCase) &&
            int.TryParse(trimmed.AsSpan(ogcCrsPrefix.Length), NumberStyles.Integer, CultureInfo.InvariantCulture, out epsgCode))
        {
            return true;
        }

        epsgCode = 0;
        return false;
    }

    private static string SerializeJson(Action<Utf8JsonWriter> writeJson)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writeJson(writer);
        }

        return Encoding.UTF8.GetString(stream.ToArray());
    }

    private static JsonElement ToJsonElement(long value)
    {
        using var document = JsonDocument.Parse(value.ToString(CultureInfo.InvariantCulture));
        return document.RootElement.Clone();
    }

    private static void WriteJsonObject(Utf8JsonWriter writer, IReadOnlyDictionary<string, JsonElement>? values)
    {
        writer.WriteStartObject();
        if (values is not null)
        {
            foreach (var (key, value) in values)
            {
                writer.WritePropertyName(key);
                value.WriteTo(writer);
            }
        }

        writer.WriteEndObject();
    }

    private static string GetCheckpointKey(string packageId, string sourceId)
        => $"sdk-checkpoint:{packageId}:{sourceId}";

    private static string GetStateKey(string packageId, string? sourceId)
        => string.IsNullOrWhiteSpace(sourceId)
            ? $"sdk-state:{packageId}"
            : $"sdk-state:{packageId}:{sourceId}";

    internal static string GetPackageSourceKey(string packageId, string sourceId)
        => $"{GetPackageKeyPrefix(packageId)}{sourceId}";

    private static string GetPackageKeyPrefix(string packageId)
        => $"sdk-package:{packageId}:";

    private static string GetSourceIdFromLayerKey(string packageId, string layerKey)
    {
        var prefix = GetPackageKeyPrefix(packageId);
        return layerKey.StartsWith(prefix, StringComparison.Ordinal)
            ? layerKey[prefix.Length..]
            : layerKey;
    }
}
