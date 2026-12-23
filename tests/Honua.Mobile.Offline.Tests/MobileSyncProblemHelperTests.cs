using System.Net;
using Grpc.Core;
using Honua.Mobile.Offline.Sync;
using Honua.Mobile.Sdk;
using Honua.Sdk.Grpc;

namespace Honua.Mobile.Offline.Tests;

public sealed class MobileSyncProblemHelperTests
{
    // The stable per-feature applyEdits classification codes published by Honua Server (#2251).
    [Theory]
    [InlineData(1002)] // not found (update target gone)
    [InlineData(1003)] // delete-delete conflict
    [InlineData(1004)] // update-update (optimistic concurrency) conflict
    [InlineData(409)]  // transport-level conflict
    [InlineData(412)]  // precondition failed
    public void FromErrorCode_ConflictClasses_AreClassifiedAsConflict(int code)
    {
        var problem = MobileSyncProblemHelper.FromErrorCode(code, message: null);

        Assert.Equal(MobileSyncProblemCategory.Conflict, problem.Category);
        Assert.False(problem.Retryable);
    }

    [Theory]
    [InlineData(1005)] // locked
    [InlineData(1008)] // rolled back because a sibling failed under rollbackOnFailure
    public void FromErrorCode_TransientClasses_AreRetryable(int code)
    {
        var problem = MobileSyncProblemHelper.FromErrorCode(code, message: null);

        Assert.Equal(MobileSyncProblemCategory.Transport, problem.Category);
        Assert.True(problem.Retryable);
    }

    [Theory]
    [InlineData(1000)] // generic / unexpected
    [InlineData(1001)] // invalid object id
    [InlineData(1006)] // validation failed
    [InlineData(1007)] // not permitted
    public void FromErrorCode_RequestShapeClasses_AreFatal(int code)
    {
        var problem = MobileSyncProblemHelper.FromErrorCode(code, message: null);

        Assert.False(problem.Retryable);
        Assert.Equal(MobileSyncProblemCategory.InvalidOperation, problem.Category);
    }

    [Fact]
    public void FromException_InvalidJsonApiException_IsTransportAndRetryable()
    {
        // A success response with malformed/truncated JSON now carries a 502
        // (transport garble) rather than the default StatusCode 0. It must classify
        // as a retryable Transport problem, not a non-retryable InvalidOperation /
        // meaningless Code 0.
        var ex = new HonuaMobileApiException(
            HttpStatusCode.BadGateway,
            "Honua mobile request returned invalid JSON.",
            responseBody: null,
            innerException: new InvalidOperationException("boom"));

        var problem = MobileSyncProblemHelper.FromException(ex);

        Assert.Equal(MobileSyncProblemCategory.Transport, problem.Category);
        Assert.True(problem.Retryable);
    }

    [Fact]
    public void FromStatusCode_ClientError_RemainsNonRetryableInvalidOperation()
    {
        // Genuine client errors (4xx other than conflict/timeout/429) stay fatal so the
        // 502 transport treatment above is scoped to the garbled-body case only.
        var problem = MobileSyncProblemHelper.FromStatusCode(HttpStatusCode.BadRequest, "bad");

        Assert.Equal(MobileSyncProblemCategory.InvalidOperation, problem.Category);
        Assert.False(problem.Retryable);
    }

    [Fact]
    public void FromStatusCode_TooEarly_IsRetryableWithoutPausingSync()
    {
        var problem = MobileSyncProblemHelper.FromStatusCode((HttpStatusCode)425, message: null);

        Assert.Equal(MobileSyncProblemCategory.Transport, problem.Category);
        Assert.True(problem.Retryable);
        Assert.False(problem.PausesSync);
    }

    [Fact]
    public void FromStatusCode_Unauthorized_PausesSyncAndStaysRetryable()
    {
        var problem = MobileSyncProblemHelper.FromStatusCode(HttpStatusCode.Unauthorized, message: null);

        Assert.Equal(MobileSyncProblemCategory.Authentication, problem.Category);
        Assert.True(problem.Retryable);
        Assert.True(problem.PausesSync);
    }

    [Theory]
    [InlineData(StatusCode.Unavailable, MobileSyncProblemCategory.Unreachable, true)]
    [InlineData(StatusCode.DeadlineExceeded, MobileSyncProblemCategory.Unreachable, true)]
    [InlineData(StatusCode.Unauthenticated, MobileSyncProblemCategory.Authentication, true)]
    [InlineData(StatusCode.ResourceExhausted, MobileSyncProblemCategory.Transport, true)]
    [InlineData(StatusCode.Internal, MobileSyncProblemCategory.Transport, true)]
    [InlineData(StatusCode.AlreadyExists, MobileSyncProblemCategory.Conflict, false)]
    [InlineData(StatusCode.InvalidArgument, MobileSyncProblemCategory.InvalidOperation, false)]
    [InlineData(StatusCode.PermissionDenied, MobileSyncProblemCategory.InvalidOperation, false)]
    [InlineData(StatusCode.FailedPrecondition, MobileSyncProblemCategory.InvalidOperation, false)]
    [InlineData(StatusCode.Unimplemented, MobileSyncProblemCategory.InvalidOperation, false)]
    public void FromException_GrpcStatus_IsClassifiedLikeItsHttpCounterpart(
        StatusCode status, MobileSyncProblemCategory category, bool retryable)
    {
        var problem = MobileSyncProblemHelper.FromException(new HonuaGrpcException(status, "detail"));

        Assert.Equal(category, problem.Category);
        Assert.Equal(retryable, problem.Retryable);
    }

    [Fact]
    public void FromStatusCode_Forbidden_StaysFatal()
    {
        // 403 is a genuine authorization denial that will not succeed on a blind retry.
        var problem = MobileSyncProblemHelper.FromStatusCode(HttpStatusCode.Forbidden, message: null);

        Assert.Equal(MobileSyncProblemCategory.InvalidOperation, problem.Category);
        Assert.False(problem.Retryable);
    }
}
