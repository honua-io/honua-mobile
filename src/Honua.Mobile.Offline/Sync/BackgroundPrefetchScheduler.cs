// Copyright (c) Honua, Inc. and contributors.
// Licensed under the Apache License, Version 2.0. See the LICENSE file in the repository root.

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Honua.Mobile.Offline.Sync;

/// <summary>
/// Runs bounded background prefetch work and cooperatively cancels it on mobile lifecycle events.
/// </summary>
public sealed class BackgroundPrefetchScheduler : IAsyncDisposable
{
    private readonly BackgroundPrefetchSchedulerOptions _options;
    private readonly ILogger<BackgroundPrefetchScheduler> _logger;
    private readonly SemaphoreSlim _concurrency;
    private readonly object _sync = new();
    private readonly List<Task> _runningTasks = [];
    private readonly SharedDisposal _disposal = new();
    private CancellationTokenSource _lifetimeCts = new();
    private bool _isDisposed;

    /// <summary>
    /// Initializes a new <see cref="BackgroundPrefetchScheduler"/>.
    /// </summary>
    /// <param name="options">Scheduler options. Defaults are used when omitted.</param>
    /// <param name="logger">Optional logger.</param>
    public BackgroundPrefetchScheduler(
        BackgroundPrefetchSchedulerOptions? options = null,
        ILogger<BackgroundPrefetchScheduler>? logger = null)
    {
        _options = options ?? new BackgroundPrefetchSchedulerOptions();
        _logger = logger ?? NullLogger<BackgroundPrefetchScheduler>.Instance;
        _concurrency = new SemaphoreSlim(Math.Max(1, _options.MaxConcurrency));
    }

    /// <summary>
    /// Number of prefetch tasks currently tracked by the scheduler.
    /// </summary>
    /// <remarks>
    /// This property is pure: it does not prune the internal task list. Callers
    /// that need accounting without completed tasks should invoke
    /// <see cref="PruneCompletedTasks"/> explicitly.
    /// </remarks>
    public int RunningCount
    {
        get
        {
            lock (_sync)
            {
                return _runningTasks.Count;
            }
        }
    }

    /// <summary>
    /// Removes completed tasks from the internal tracking list. Safe to call from any thread.
    /// </summary>
    public void PruneCompletedTasksSnapshot()
    {
        lock (_sync)
        {
            PruneCompletedTasks();
        }
    }

    /// <summary>
    /// Starts a background prefetch item.
    /// </summary>
    /// <param name="workItem">Work item to run.</param>
    /// <param name="ct">Cancellation token linked to this specific item.</param>
    /// <returns>The scheduled task.</returns>
    public Task ScheduleAsync(IBackgroundPrefetchWorkItem workItem, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(workItem);

        Task task;
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_isDisposed, this);
            PruneCompletedTasks();
            var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeCts.Token, ct);
            task = Task.Run(async () =>
            {
                using (linkedCts)
                {
                    await RunWorkItemAsync(workItem, linkedCts.Token).ConfigureAwait(false);
                }
            }, CancellationToken.None);
            _runningTasks.Add(task);
        }

        return task;
    }

    /// <summary>
    /// Cancels in-flight prefetch work because the host app received a lifecycle pressure event.
    /// </summary>
    /// <param name="reason">Lifecycle reason for cancellation.</param>
    /// <param name="ct">Cancellation token used while waiting for work to observe cancellation.</param>
    public Task CancelForLifecycleEventAsync(PrefetchLifecycleEvent reason, CancellationToken ct = default)
        => CancelRunningTasksAsync(reason, isFinal: false, ct);

    /// <inheritdoc />
    /// <remarks>Every call returns after the running work has ended.</remarks>
    public ValueTask DisposeAsync()
        => _disposal.RunAsync(() => CancelRunningTasksAsync(PrefetchLifecycleEvent.Shutdown, isFinal: true, CancellationToken.None));

    private async Task CancelRunningTasksAsync(PrefetchLifecycleEvent reason, bool isFinal, CancellationToken ct)
    {
        Task[] tasks;
        CancellationTokenSource cancelledCts;
        lock (_sync)
        {
            if (_isDisposed)
            {
                return;
            }

            _isDisposed = isFinal;
            _logger.LogInformation("Cancelling mobile prefetch work because of lifecycle event {LifecycleEvent}.", reason);
            cancelledCts = _lifetimeCts;
            if (!isFinal)
            {
                _lifetimeCts = new CancellationTokenSource();
            }

            tasks = _runningTasks.ToArray();
        }

        try
        {
            try
            {
                cancelledCts.Cancel();
            }
            catch (AggregateException)
            {
                // A throwing CancellationToken callback must not prevent waiting for active work items to finish.
            }

            await Task.WhenAll(tasks).WaitAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            // Individual task errors are logged in RunWorkItemAsync; cancellation should not fail lifecycle handling.
        }
        finally
        {
            cancelledCts.Dispose();
            lock (_sync)
            {
                PruneCompletedTasks();
            }
        }
    }

    private async Task RunWorkItemAsync(IBackgroundPrefetchWorkItem workItem, CancellationToken ct)
    {
        try
        {
            await _concurrency.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                await workItem.ExecuteAsync(ct).ConfigureAwait(false);
            }
            finally
            {
                _concurrency.Release();
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Cooperative lifecycle cancellation.
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Background prefetch item {PrefetchItemId} failed.", workItem.ItemId);
        }
    }

    private void PruneCompletedTasks()
        => _runningTasks.RemoveAll(static task => task.IsCompleted);
}
