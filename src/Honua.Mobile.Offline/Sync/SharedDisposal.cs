// Copyright (c) Honua, Inc. and contributors.
// Licensed under the Apache License, Version 2.0. See the LICENSE file in the repository root.

namespace Honua.Mobile.Offline.Sync;

/// <summary>Runs the cleanup of a component once. Every other caller waits for that one to end.</summary>
internal sealed class SharedDisposal
{
    private TaskCompletionSource? _cleanup;

    public async ValueTask RunAsync(Func<Task> cleanUp)
    {
        var cleanup = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (Interlocked.CompareExchange(ref _cleanup, cleanup, null) is { } runningCleanup)
        {
            await runningCleanup.Task.ConfigureAwait(false);
            return;
        }

        try
        {
            await cleanUp().ConfigureAwait(false);
        }
        finally
        {
            cleanup.SetResult();
        }
    }
}
