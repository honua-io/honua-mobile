// Copyright (c) Honua, Inc. and contributors.
// Licensed under the Apache License, Version 2.0. See the LICENSE file in the repository root.

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Honua.Mobile.Offline.Sync;

/// <summary>
/// Runs sync cycles through <see cref="IOfflineSyncRunner"/> on a timer inside the running app, and as soon as
/// the device is online again. Nothing runs while the device is offline or the app is suspended or closed.
/// </summary>
public sealed class BackgroundSyncOrchestrator : IAsyncDisposable, IDisposable
{
    private readonly IOfflineSyncRunner _runner;
    private readonly IConnectivityStateProvider _connectivity;
    private readonly BackgroundSyncOrchestratorOptions _options;
    private readonly ILogger<BackgroundSyncOrchestrator> _logger;
    private readonly SemaphoreSlim _lifecycleLock = new(1, 1);
    private readonly SemaphoreSlim _runLock = new(1, 1);
    private readonly SemaphoreSlim _backOnline = new(0, 1);
    private readonly SharedDisposal _disposal = new();

    private CancellationTokenSource? _cts;
    private Task? _loopTask;
    private int _wasOnline;
    private int _pausedForAuthentication;
    private int _disposed;

    /// <summary>
    /// Raised once after each run, scheduled or requested, with its counts and failure reasons. Handlers can be
    /// called on a background thread. An error in a handler is logged and does not affect other handlers or later runs.
    /// A run that is canceled, or skipped because the device is offline, raises nothing.
    /// </summary>
    public event EventHandler<SyncCompletedEventArgs>? SyncCompleted;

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
    /// Starts the background sync loop. Does nothing if already running. A .NET MAUI app that registers
    /// background sync does not need to call this.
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
            _connectivity.ConnectivityChanged -= OnConnectivityChanged;
            _connectivity.ConnectivityChanged += OnConnectivityChanged;
            Volatile.Write(ref _wasOnline, _connectivity.IsOnline ? 1 : 0);
            Volatile.Write(ref _pausedForAuthentication, 0);
            Volatile.Write(ref _loopTask, Task.Run(() => RunLoopAsync(loopToken), CancellationToken.None));
            if (Volatile.Read(ref _disposed) != 0)
            {
                _connectivity.ConnectivityChanged -= OnConnectivityChanged;
                await _cts.CancelAsync().ConfigureAwait(false);
                throw new ObjectDisposedException(nameof(BackgroundSyncOrchestrator));
            }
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

        SyncRunResult? result;
        try
        {
            result = await RunExclusiveAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && Volatile.Read(ref _disposed) == 0)
        {
            RaiseSyncCompleted(new SyncCompletedEventArgs(result: null, ex));
            throw;
        }

        if (result is not null)
        {
            if (result.PausedBy?.Category == MobileSyncProblemCategory.Authentication)
            {
                if (Interlocked.Exchange(ref _pausedForAuthentication, 1) == 0)
                {
                    _logger.LogWarning("Background sync paused until sign-in succeeds: {Message}", result.PausedBy.Message);
                }
            }
            else
            {
                Volatile.Write(ref _pausedForAuthentication, 0);
            }

            RaiseSyncCompleted(new SyncCompletedEventArgs(result, error: null));
        }

        return result;
    }

    private async Task<SyncRunResult?> RunExclusiveAsync(CancellationToken ct)
    {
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

    /// <summary>
    /// Stops the background loop without waiting for a cycle in progress. Prefer <see cref="DisposeAsync"/>.
    /// </summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _connectivity.ConnectivityChanged -= OnConnectivityChanged;
        try
        {
            _cts?.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // The loop has already stopped.
        }
    }

    /// <inheritdoc />
    /// <remarks>Every call returns after the loop and a cycle in progress have ended.</remarks>
    public ValueTask DisposeAsync() => _disposal.RunAsync(StopForGoodAsync);

    private async Task StopForGoodAsync()
    {
        await _lifecycleLock.WaitAsync().ConfigureAwait(false);
        try
        {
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

        // A RunOnceIfOnlineAsync call can still be running. The locks are not disposed, because other calls can wait for them.
        await _runLock.WaitAsync().ConfigureAwait(false);
        _runLock.Release();
    }

    private async Task StopCoreAsync(CancellationToken ct)
    {
        var cts = _cts;
        var loopTask = _loopTask;
        if (cts is null || loopTask is null)
        {
            return;
        }

        _connectivity.ConnectivityChanged -= OnConnectivityChanged;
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

        while (true)
        {
            await WaitForNextCycleAsync(ct).ConfigureAwait(false);
            await ExecuteCycleAsync(ct).ConfigureAwait(false);
        }
    }

    private async Task WaitForNextCycleAsync(CancellationToken ct)
    {
        using var interval = new CancellationTokenSource(_options.SyncInterval, _options.TimeProvider);
        using var intervalOrStop = CancellationTokenSource.CreateLinkedTokenSource(ct, interval.Token);
        await _backOnline.WaitAsync(intervalOrStop.Token).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        ct.ThrowIfCancellationRequested();
    }

    private void OnConnectivityChanged(object? sender, EventArgs e)
    {
        var isOnline = _connectivity.IsOnline;
        var wasOnline = Interlocked.Exchange(ref _wasOnline, isOnline ? 1 : 0) != 0;
        if (!isOnline || wasOnline)
        {
            return;
        }

        if (Volatile.Read(ref _pausedForAuthentication) != 0)
        {
            return;
        }

        try
        {
            _backOnline.Release();
        }
        catch (SemaphoreFullException)
        {
            // A cycle is already due.
        }
    }

    private async Task ExecuteCycleAsync(CancellationToken ct)
    {
        if (Volatile.Read(ref _pausedForAuthentication) != 0)
        {
            return;
        }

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
                ReadNetworkState());
        }
    }

    private bool? ReadNetworkState()
    {
        try
        {
            return _connectivity.IsOnline;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private void RaiseSyncCompleted(SyncCompletedEventArgs outcome)
    {
        foreach (var handler in Delegate.EnumerateInvocationList(SyncCompleted))
        {
            try
            {
                handler(this, outcome);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "A handler of the sync completed event failed.");
            }
        }
    }
}
