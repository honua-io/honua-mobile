// Copyright (c) Honua, Inc. and contributors.
// Licensed under the Apache License, Version 2.0. See the LICENSE file in the repository root.

namespace Honua.Mobile.Maui.Diagnostics;

/// <summary>
/// Severity label for locally captured exception reports.
/// </summary>
public enum MobileExceptionSeverity
{
    /// <summary>An operation failed.</summary>
    Error,
    /// <summary>The app recovered.</summary>
    Warning,
    /// <summary>The app cannot continue.</summary>
    Critical,
}

/// <summary>
/// Build, runtime, and device metadata attached to a mobile exception report.
/// </summary>
public sealed record MobileExceptionReportMetadata
{
    /// <summary>Identifier of the app.</summary>
    public string? AppId { get; init; }

    /// <summary>Version of the app that users see.</summary>
    public string? AppVersion { get; init; }

    /// <summary>Build number of the app.</summary>
    public string? BuildNumber { get; init; }

    /// <summary>Source commit of the build.</summary>
    public string? CommitSha { get; init; }

    /// <summary>Source branch of the build.</summary>
    public string? Branch { get; init; }

    /// <summary>Environment that the app runs against, such as staging.</summary>
    public string? EnvironmentName { get; init; }

    /// <summary>Operating system of the device.</summary>
    public string? Platform { get; init; }

    /// <summary>Version of the operating system.</summary>
    public string? OsVersion { get; init; }

    /// <summary>Kind of device, such as phone or tablet.</summary>
    public string? DeviceClass { get; init; }

    /// <summary>More details about the build or device.</summary>
    public IReadOnlyDictionary<string, string?> Properties { get; init; } = new Dictionary<string, string?>();
}

/// <summary>
/// Caller-supplied context for handled or unhandled mobile exception reporting.
/// </summary>
public sealed record MobileExceptionReportContext
{
    /// <summary>Part of the app that caught the exception.</summary>
    public string Source { get; init; } = "Unknown";

    /// <summary>What the app was doing.</summary>
    public string? Operation { get; init; }

    /// <summary>Identifier that links the report to other logs of the same operation.</summary>
    public string? CorrelationId { get; init; }

    /// <summary>Identifier of the server request that failed.</summary>
    public string? RequestId { get; init; }

    /// <summary>How serious the failure is.</summary>
    public MobileExceptionSeverity Severity { get; init; } = MobileExceptionSeverity.Error;

    /// <summary>More details. They are redacted before the report is stored.</summary>
    public IReadOnlyDictionary<string, object?> Properties { get; init; } = new Dictionary<string, object?>();
}

/// <summary>
/// Sanitized mobile exception report stored on device and posted to configured ingestion endpoints.
/// </summary>
public sealed record MobileExceptionReport
{
    /// <summary>Identifier of the report.</summary>
    public required string Id { get; init; }

    /// <summary>Value shared by reports of the same failure.</summary>
    public required string Fingerprint { get; init; }

    /// <summary>Time of the exception, in UTC.</summary>
    public required DateTimeOffset OccurredAtUtc { get; init; }

    /// <summary>Part of the app that caught the exception.</summary>
    public required string Source { get; init; }

    /// <summary>What the app was doing.</summary>
    public string? Operation { get; init; }

    /// <summary>Identifier that links the report to other logs of the same operation.</summary>
    public string? CorrelationId { get; init; }

    /// <summary>Identifier of the server request that failed.</summary>
    public string? RequestId { get; init; }

    /// <summary>How serious the failure is.</summary>
    public MobileExceptionSeverity Severity { get; init; } = MobileExceptionSeverity.Error;

    /// <summary>Type name of the exception.</summary>
    public required string ExceptionType { get; init; }

    /// <summary>Redacted message of the exception.</summary>
    public string? Message { get; init; }

    /// <summary>Redacted stack trace.</summary>
    public string? StackTrace { get; init; }

    /// <summary>Type name of the inner exception.</summary>
    public string? InnerExceptionType { get; init; }

    /// <summary>Redacted message of the inner exception.</summary>
    public string? InnerExceptionMessage { get; init; }

    /// <summary>Build and device details.</summary>
    public MobileExceptionReportMetadata Metadata { get; init; } = new();

    /// <summary>Redacted details from the place that caught the exception.</summary>
    public IReadOnlyDictionary<string, string?> Context { get; init; } = new Dictionary<string, string?>();
}
