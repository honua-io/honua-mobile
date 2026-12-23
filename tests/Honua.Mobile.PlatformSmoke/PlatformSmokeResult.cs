namespace Honua.Mobile.PlatformSmoke;

internal sealed record PlatformSmokeReplicaFeature
{
    public required long ObjectId { get; init; }

    public string? GlobalId { get; init; }

    public string? Name { get; init; }

    public string? Status { get; init; }

    public double? Amount { get; init; }

    public required bool HasGeometry { get; init; }
}

internal sealed record PlatformSmokeResult
{
    public required bool Success { get; init; }

    public required DateTimeOffset CompletedAt { get; init; }

    public required string Platform { get; init; }

    public required long ElapsedMilliseconds { get; init; }

    public string? Mode { get; init; }

    public int? QueriedFeatureCount { get; init; }

    public int? FeatureCount { get; init; }

    public string? ProviderName { get; init; }

    public int? SyncFailed { get; init; }

    public string? Checkpoint { get; init; }

    public string? PageToken { get; init; }

    public int? StagingRowCount { get; init; }

    public IReadOnlyList<PlatformSmokeReplicaFeature>? Features { get; init; }

    public string? ErrorMessage { get; init; }

    public string? ErrorType { get; init; }

    public static PlatformSmokeResult Passed(
        string mode,
        string platform,
        long elapsedMilliseconds,
        string? checkpoint,
        string? pageToken,
        int stagingRowCount,
        IReadOnlyList<PlatformSmokeReplicaFeature> features)
        => new()
        {
            Success = true,
            CompletedAt = DateTimeOffset.UtcNow,
            Platform = platform,
            ElapsedMilliseconds = elapsedMilliseconds,
            Mode = mode,
            FeatureCount = features.Count,
            ProviderName = "geospatial-grpc-replica",
            SyncFailed = 0,
            Checkpoint = checkpoint,
            PageToken = pageToken,
            StagingRowCount = stagingRowCount,
            Features = features,
        };

    public static PlatformSmokeResult Failed(
        string platform,
        long elapsedMilliseconds,
        string errorMessage,
        string errorType,
        string? mode = null)
        => new()
        {
            Success = false,
            CompletedAt = DateTimeOffset.UtcNow,
            Platform = platform,
            ElapsedMilliseconds = elapsedMilliseconds,
            Mode = mode,
            ErrorMessage = errorMessage,
            ErrorType = errorType,
        };
}
