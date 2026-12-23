// Copyright (c) Honua, Inc. and contributors.
// Licensed under the Apache License, Version 2.0. See the LICENSE file in the repository root.

using Honua.Mobile.Offline.GeoPackage;
using Honua.Sdk.Offline.Abstractions;
using SdkOfflineSyncEngine = Honua.Sdk.Offline.OfflineSyncEngine;
using SdkOfflineSyncEngineOptions = Honua.Sdk.Offline.OfflineSyncEngineOptions;

namespace Honua.Mobile.Offline.Sync;

/// <summary>Runs one upload and download at a time for a package and summarizes the outcome.</summary>
internal sealed class OfflineSyncCycle
{
    private readonly SdkOfflineSyncEngine _engine;
    private readonly GeoPackageSdkOfflineStoreAdapter _journal;
    private readonly string _packageId;
    private readonly TimeSpan _retryDelay;
    private readonly SemaphoreSlim _runLock = new(1, 1);

    public OfflineSyncCycle(
        SdkOfflineSyncEngine engine,
        GeoPackageSdkOfflineStoreAdapter journal,
        string packageId,
        SdkOfflineSyncEngineOptions? options)
    {
        _engine = engine ?? throw new ArgumentNullException(nameof(engine));
        _journal = journal ?? throw new ArgumentNullException(nameof(journal));
        _packageId = packageId;
        _retryDelay = (options ?? new SdkOfflineSyncEngineOptions()).RetryDelay;
    }

    public async Task<SyncRunResult> RunAsync(
        Func<CancellationToken, Task<IReadOnlyList<SyncFailure>>> downloadAsync, CancellationToken ct)
    {
        await _runLock.WaitAsync(ct).ConfigureAwait(false);
        using var activity = MobileSyncTelemetry.ActivitySource.StartActivity("mobile.sync.run");
        var startedAt = DateTimeOffset.UtcNow;
        var resultLabel = "canceled";
        try
        {
            await SaveStateAsync(OfflineSyncPhase.Pushing, startedAt, null, ct).ConfigureAwait(false);
            var ledger = new OfflinePushLedger();
            var stoppedBy = await UploadAsync(ledger, ct).ConfigureAwait(false);
            var failures = ledger.Failures.ToList();
            if (stoppedBy is not null)
            {
                failures.AddRange(stoppedBy.Failures);
            }
            else
            {
                await SaveStateAsync(OfflineSyncPhase.Pulling, startedAt, null, ct).ConfigureAwait(false);
                failures.AddRange(await downloadAsync(ct).ConfigureAwait(false));
            }

            MobileSyncTelemetry.RecordPendingOperations(await _journal.CountPendingAsync(ct).ConfigureAwait(false));
            var result = new SyncRunResult
            {
                Loaded = ledger.Succeeded + ledger.Failures.Count,
                Succeeded = ledger.Succeeded,
                Failed = failures.Count,
                Failures = failures,
                PausedBy = stoppedBy?.Problem,
            };
            resultLabel = GetResultLabel(result);
            await SaveStateAsync(
                failures.Count == 0 ? OfflineSyncPhase.Completed : OfflineSyncPhase.Failed,
                startedAt,
                failures.Count == 0 ? null : failures[0].Reason,
                ct).ConfigureAwait(false);
            return result;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            resultLabel = "failed";
            await SaveStateAsync(OfflineSyncPhase.Failed, startedAt, ex.Message, ct).ConfigureAwait(false);
            throw;
        }
        finally
        {
            activity?.SetTag("result", resultLabel);
            MobileSyncTelemetry.RecordRun(resultLabel);
            _runLock.Release();
        }
    }

    private static string GetResultLabel(SyncRunResult result)
        => result switch
        {
            { PausedBy: not null } => "paused",
            { Failures.Count: 0 } => "succeeded",
            { Succeeded: > 0 } => "partial",
            _ => "failed",
        };

    private async Task<UploadStop?> UploadAsync(OfflinePushLedger ledger, CancellationToken ct)
    {
        _journal.PushLedger = ledger;
        try
        {
            OfflinePushResult round;
            do
            {
                round = await _engine.PushAsync(_packageId, ct).ConfigureAwait(false);
            }
            while (round.Loaded > round.RetryableFailures);

            return null;
        }
        catch (MobileSyncException ex) when (ex.Problem.PausesSync)
        {
            if (ledger.OpenClaims.Count > 0)
            {
                await DeferInterruptedEditAsync(ledger, ex.Problem).ConfigureAwait(false);
            }

            return new UploadStop(ex.Problem, []);
        }
        catch (Exception ex) when (ex is InvalidOperationException or NotSupportedException)
        {
            return new UploadStop(Problem: null, [new SyncFailure(_packageId, ex.Message)]);
        }
        finally
        {
            foreach (var operationId in ledger.OpenClaims.ToArray())
            {
                await _journal.MarkPendingAsync(operationId, CancellationToken.None).ConfigureAwait(false);
            }

            _journal.PushLedger = null;
        }
    }

    private async Task DeferInterruptedEditAsync(OfflinePushLedger ledger, MobileSyncProblem problem)
    {
        // Waiting lets the next run start with another edit if this one is what makes the connection fail.
        var delay = problem.Category == MobileSyncProblemCategory.Authentication ? TimeSpan.Zero : _retryDelay;
        var operationId = ledger.OpenClaims[0];
        await _journal.ReleaseClaimAsync(operationId, delay, CancellationToken.None).ConfigureAwait(false);
        ledger.RecordFailure(new SyncFailure(operationId, problem.Message, Retryable: true));
    }

    private async Task SaveStateAsync(OfflineSyncPhase phase, DateTimeOffset startedAt, string? error, CancellationToken ct)
    {
        var lastSucceededAt = phase == OfflineSyncPhase.Completed
            ? DateTimeOffset.UtcNow
            : (await _journal.GetStateAsync(_packageId, ct: ct).ConfigureAwait(false))?.LastSucceededAtUtc;
        await _journal.SaveStateAsync(
            new OfflineSyncState
            {
                PackageId = _packageId,
                Phase = phase,
                LastStartedAtUtc = startedAt,
                LastSucceededAtUtc = lastSucceededAt,
                LastError = error,
            },
            ct).ConfigureAwait(false);
    }

    private sealed record UploadStop(MobileSyncProblem? Problem, IReadOnlyList<SyncFailure> Failures);
}
