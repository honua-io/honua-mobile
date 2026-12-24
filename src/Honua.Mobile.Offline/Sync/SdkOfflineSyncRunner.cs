// Copyright (c) Honua, Inc. and contributors.
// Licensed under the Apache License, Version 2.0. See the LICENSE file in the repository root.

using Honua.Mobile.Offline.GeoPackage;
using Honua.Mobile.Sdk;
using Honua.Mobile.Sdk.Auth;
using Honua.Sdk.Abstractions;
using Honua.Sdk.Offline.Abstractions;
using SdkOfflineSyncEngine = Honua.Sdk.Offline.OfflineSyncEngine;
using SdkOfflineSyncEngineOptions = Honua.Sdk.Offline.OfflineSyncEngineOptions;

namespace Honua.Mobile.Offline.Sync;

/// <summary>
/// Exposes the SDK offline sync engine through the mobile sync runner contract used by app lifecycle and background scheduling.
/// </summary>
public sealed class SdkOfflineSyncRunner : IOfflineSyncRunner
{
    private readonly SdkOfflineSyncEngine _engine;
    private readonly OfflinePackageManifest _manifest;
    private readonly OfflineSyncCycle _cycle;

    /// <summary>
    /// Initializes a new <see cref="SdkOfflineSyncRunner"/>.
    /// </summary>
    /// <param name="engine">SDK offline sync engine. Build it with an <see cref="OfflineSyncEditClient"/>.</param>
    /// <param name="manifest">Offline package manifest to sync.</param>
    /// <param name="journal">Change journal that the engine reads.</param>
    /// <param name="options">Options that the engine uses; defaults are used when <see langword="null"/>.</param>
    public SdkOfflineSyncRunner(
        SdkOfflineSyncEngine engine,
        OfflinePackageManifest manifest,
        GeoPackageSdkOfflineStoreAdapter journal,
        SdkOfflineSyncEngineOptions? options = null)
    {
        _engine = engine ?? throw new ArgumentNullException(nameof(engine));
        _manifest = manifest ?? throw new ArgumentNullException(nameof(manifest));
        _cycle = new OfflineSyncCycle(engine, journal, manifest.PackageId, options);
    }

    /// <inheritdoc />
    public Task<SyncRunResult> SyncAsync(CancellationToken ct = default)
        => _cycle.RunAsync(DownloadAsync, ct);

    private async Task<IReadOnlyList<SyncFailure>> DownloadAsync(CancellationToken ct)
    {
        var failures = new List<SyncFailure>();
        foreach (var source in _manifest.Sources)
        {
            try
            {
                var pull = await _engine.PullAsync(_manifest with { Sources = [source] }, ct).ConfigureAwait(false);
                failures.AddRange(pull.Failures.Select(failure => new SyncFailure(source.SourceId, failure.Reason, failure.Retryable)));
            }
            catch (Exception ex) when (!ct.IsCancellationRequested
                && ex is HonuaException or OperationCanceledException)
            {
                var problem = MobileSyncProblemHelper.FromException(ex);
                failures.Add(new SyncFailure(source.SourceId, problem.Message, problem.Retryable));
            }
        }

        return failures;
    }
}
