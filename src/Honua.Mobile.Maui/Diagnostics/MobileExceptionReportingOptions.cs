// Copyright (c) Honua, Inc. and contributors.
// Licensed under the Apache License, Version 2.0. See the LICENSE file in the repository root.

namespace Honua.Mobile.Maui.Diagnostics;

/// <summary>
/// Opt-in reporting modes for mobile exception capture.
/// </summary>
public enum MobileExceptionReportingMode
{
    /// <summary>Do not capture exception reports.</summary>
    Disabled,

    /// <summary>Capture sanitized reports into the local mobile queue only.</summary>
    LocalOnly,

    /// <summary>Capture sanitized reports locally and allow an upload worker to drain the queue.</summary>
    ServerUpload,
}

/// <summary>
/// Controls local mobile exception report capture, sanitization, and queue retention.
/// </summary>
public sealed record MobileExceptionReportingOptions
{
    /// <summary>Whether reports are made, and whether they leave the device. Off by default.</summary>
    public MobileExceptionReportingMode Mode { get; init; } = MobileExceptionReportingMode.Disabled;

    /// <summary>Folder of the stored reports, or <see langword="null"/> for a folder in the app's local data.</summary>
    public string? QueueDirectory { get; init; }

    /// <summary>Address that receives reports. It must use HTTPS unless it is on this device.</summary>
    public Uri? UploadEndpoint { get; init; }

    /// <summary>Largest number of stored reports. The oldest are removed first.</summary>
    public int MaxQueuedReports { get; init; } = 100;

    /// <summary>Largest number of reports sent in one upload pass.</summary>
    public int MaxUploadBatchSize { get; init; } = 10;

    /// <summary>Longest message in a report, in characters.</summary>
    public int MaxMessageLength { get; init; } = 2_000;

    /// <summary>Longest stack trace in a report, in characters.</summary>
    public int MaxStackTraceLength { get; init; } = 8_000;

    /// <summary>Time during which the same failure is reported only once.</summary>
    public TimeSpan DuplicateWindow { get; init; } = TimeSpan.FromMinutes(5);

    /// <summary>Wait after the first failed upload.</summary>
    public TimeSpan UploadInitialBackoff { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>Longest wait between uploads.</summary>
    public TimeSpan UploadMaxBackoff { get; init; } = TimeSpan.FromMinutes(15);

    /// <summary>Whether reports may contain exact positions. Off by default.</summary>
    public bool IncludePreciseLocation { get; init; }

    /// <summary>Whether reports may contain form data. Off by default.</summary>
    public bool IncludeFormPayloads { get; init; }

    /// <summary>Whether reports may contain file content. Off by default.</summary>
    public bool IncludeAttachmentContent { get; init; }

    /// <summary>Build and device details added to every report.</summary>
    public MobileExceptionReportMetadata Metadata { get; init; } = new();

    /// <summary>Throws when a limit is out of range or the upload address is not safe.</summary>
    public void Validate()
    {
        if (MaxQueuedReports <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(MaxQueuedReports), "The local exception queue size must be positive.");
        }

        if (MaxUploadBatchSize <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(MaxUploadBatchSize), "The exception upload batch size must be positive.");
        }

        if (MaxMessageLength <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(MaxMessageLength), "The exception message limit must be positive.");
        }

        if (MaxStackTraceLength <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(MaxStackTraceLength), "The exception stack trace limit must be positive.");
        }

        if (DuplicateWindow < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(DuplicateWindow), "The duplicate window cannot be negative.");
        }

        if (UploadInitialBackoff < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(UploadInitialBackoff), "The upload initial backoff cannot be negative.");
        }

        if (UploadMaxBackoff < UploadInitialBackoff)
        {
            throw new ArgumentOutOfRangeException(nameof(UploadMaxBackoff), "The upload max backoff cannot be less than the initial backoff.");
        }

        if (UploadEndpoint is not null && !IsAllowedUploadEndpoint(UploadEndpoint))
        {
            throw new InvalidOperationException("The mobile exception upload endpoint must use HTTPS unless it points to localhost.");
        }
    }

    internal static bool IsAllowedUploadEndpoint(Uri endpoint)
    {
        return endpoint.Scheme == Uri.UriSchemeHttps ||
            (endpoint.Scheme == Uri.UriSchemeHttp && endpoint.IsLoopback);
    }
}
