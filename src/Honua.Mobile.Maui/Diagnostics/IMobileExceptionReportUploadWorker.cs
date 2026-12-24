// Copyright (c) Honua, Inc. and contributors.
// Licensed under the Apache License, Version 2.0. See the LICENSE file in the repository root.

namespace Honua.Mobile.Maui.Diagnostics;

/// <summary>
/// Drains locally queued mobile exception reports without blocking app startup or foreground workflows.
/// </summary>
public interface IMobileExceptionReportUploadWorker
{
    /// <summary>Uploads the reports in the queue and removes each one that the server accepts.</summary>
    Task FlushPendingAsync(CancellationToken cancellationToken = default);
}
