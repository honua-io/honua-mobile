// Copyright (c) Honua, Inc. and contributors.
// Licensed under the Apache License, Version 2.0. See the LICENSE file in the repository root.

namespace Honua.Mobile.Maui.Diagnostics;

/// <summary>
/// Offline queue boundary used by local exception reporting and future retry/upload workers.
/// </summary>
public interface IMobileExceptionReportQueue
{
    /// <summary>Stores a report.</summary>
    Task EnqueueAsync(MobileExceptionReport report, CancellationToken cancellationToken = default);

    /// <summary>Reads the stored reports without removing them.</summary>
    IAsyncEnumerable<QueuedMobileExceptionReport> ReadPendingAsync(CancellationToken cancellationToken = default);

    /// <summary>Removes a report, for example after its upload.</summary>
    Task DeleteAsync(QueuedMobileExceptionReport report, CancellationToken cancellationToken = default);
}

/// <summary>A stored report and the identifier that the queue gave it.</summary>
public sealed record QueuedMobileExceptionReport(string QueueId, MobileExceptionReport Report);
