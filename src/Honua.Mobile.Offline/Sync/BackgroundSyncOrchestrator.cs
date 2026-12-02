// Copyright (c) Honua, Inc. and contributors.
// Licensed under the Apache License, Version 2.0. See the LICENSE file in the repository root.

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Honua.Mobile.Offline.Sync;

/// <summary>
/// Runs periodic sync cycles in the background through <see cref="IOfflineSyncRunner"/>
/// whenever the device reports online connectivity.
/// </summary>
public sealed class BackgroundSyncOrchestrator : IAsyncDisposable
{
    private readonly IOfflineSyncRunner _runner;
    private readonly IConnectivityStateProvider _connectivity;
    private readonly BackgroundSyncOrchestratorOptions _options;
    private readonly ILogger<BackgroundSyncOrchestrator> _logger;
    private readonly SemaphoreSlim _lifecycleLock = new(1, 1);
    private readonly SemaphoreSlim _runLock = new(1, 1);

    private CancellationTokenSource? _cts;
    private Task? _loopTask;
    private int _disposed;

    /// <summary>
    /// Raised when a sync cycle fails with an unhandled exception. The background loop continues running.
    /// </summary>
    public event Action<Exception>? SyncFailed;

    /// <summary>
    /// Initializes a new <see cref="BackgroundSyncOrchestrator"/>.
    /// </summary>
    /// <param name="runner">The sync runner that processes pending operations.</param>
    /// <param name="connectivity">Provider that reports current network state.</param>
    /// <param name="options">Orchestrator options; defaults are used when <see langword="null"/>.</param>
    /// <param name="logger">Optional logger for diagnostic output.</param>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="runner"/> or <paramref name="connectivity"/> is <see langword="null"/>.</exception>
    public BackgroundSyncOrchestrator(
        IOfflineSyncRunner runner,
        IConnectivityStateProvider connectivity,
        BackgroundSyncOrchestratorOptions? options = null,
        ILogger<BackgroundSyncOrchestrator>? logger = null)
    {
        _runner = runner ?? throw new ArgumentNullException(nameof(runner));
        _connectivity = connectivity ?? throw new ArgumentNullException(nameof(connectivity));
        _options = options ?? new BackgroundSyncOrchestratorOptions();
        _logger = logger ?? NullLogger<BackgroundSyncOrchestrator>.Instance;
    }

    /// <summary>
    /// <see langword="true"/> when the background sync loop is actively running.
    /// </summary>
    public bool IsRunning => Volatile.Read(ref _loopTask) is { IsCompleted: false };

    /// <summary>
    /// Starts the periodic background sync loop. Does nothing if already running.
    /// </summary>
    /// <param name="ct">Cancellation token linked to the loop's lifetime.</param>
    public async Task StartAsync(CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        await _lifecycleLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            if (Volatile.Read(ref _loopTask) is { IsCompleted: false })
            {
                return;
            }

            _cts?.Dispose();
            _cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var loopToken = _cts.Token;
            Volatile.Write(ref _loopTask, Task.Run(() => RunLoopAsync(loopToken), CancellationToken.None));
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    /// <summary>
    /// Signals the background loop to stop and waits for it to complete.
    /// </summary>
    /// <param name="ct">Cancellation token to bound the wait time.</param>
    public async Task StopAsync(CancellationToken ct = default)
    {
        await _lifecycleLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await StopCoreAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    /// <summary>
    /// Runs a single sync cycle if the device is online.
    /// Returns <see langword="null"/> without doing work when offline.
    /// </summary>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The sync result, or <see langword="null"/> if offline.</returns>
    public async Task<SyncRunResult?> RunOnceIfOnlineAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (!_connectivity.IsOnline)
        {
            return null;
        }

        await _runLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ct.ThrowIfCancellationRequested();
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            if (!_connectivity.IsOnline)
            {
                return null;
            }

            return await _runner.SyncAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _runLock.Release();
        }
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        await _lifecycleLock.WaitAsync().ConfigureAwait(false);
        try
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return;
            }

            var cts = _cts;
            if (cts is not null)
            {
                await cts.CancelAsync().ConfigureAwait(false);
            }

            Volatile.Write(ref _disposed, 1);
            await StopCoreAsync(CancellationToken.None).ConfigureAwait(false);
        }
        finally
        {
            _lifecycleLock.Release();
        }

        // Wait for any in-flight external RunOnceIfOnlineAsync caller to finish before disposing _runLock.
        await _runLock.WaitAsync().ConfigureAwait(false);
        _runLock.Release();

        _lifecycleLock.Dispose();
        _runLock.Dispose();
    }

    private async Task StopCoreAsync(CancellationToken ct)
    {
        var cts = _cts;
        var loopTask = _loopTask;
        if (cts is null || loopTask is null)
        {
            return;
        }

        await cts.CancelAsync().ConfigureAwait(false);

        try
        {
            await loopTask.WaitAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // Expected on shutdown.
        }
        finally
        {
            if (loopTask.IsCompleted)
            {
                cts.Dispose();
                _cts = null;
                Volatile.Write(ref _loopTask, null);
            }
        }
    }

    private async Task RunLoopAsync(CancellationToken ct)
    {
        if (_options.RunImmediately)
        {
            await ExecuteCycleAsync(ct).ConfigureAwait(false);
        }

        using var timer = new PeriodicTimer(_options.SyncInterval);
        while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
        {
            await ExecuteCycleAsync(ct).ConfigureAwait(false);
        }
    }

    private async Task ExecuteCycleAsync(CancellationToken ct)
    {
        try
        {
            await RunOnceIfOnlineAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            // Keep the background loop alive and retry on the next interval.
            _logger.LogError(
                ex,
                "Background sync cycle failed (SyncInterval={SyncInterval}, IsOnline={IsOnline}).",
                _options.SyncInterval,
                _connectivity.IsOnline);
            SyncFailed?.Invoke(ex);
        }
    }
}

/// <summary>
/// A connectivity provider that always reports online. Useful for testing or always-connected scenarios.
/// </summary>
public sealed class AlwaysOnlineConnectivityStateProvider : IConnectivityStateProvider
{
    /// <inheritdoc />
    public bool IsOnline => true;
}
