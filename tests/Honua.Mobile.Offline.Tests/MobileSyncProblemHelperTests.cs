using System.Net;
using Grpc.Core;
using Honua.Mobile.Offline.Sync;
using Honua.Mobile.Sdk;
using Honua.Mobile.Sdk.Auth;
using Honua.Sdk.Abstractions;
using Honua.Sdk.GeoServices.FeatureServer.Exceptions;
using Honua.Sdk.Grpc;

namespace Honua.Mobile.Offline.Tests;

public sealed class MobileSyncProblemHelperTests
{
    // Per-feature applyEdits classification codes published by Honua Server (honua-server #12522).
    [Theory]
    [InlineData(1011)] // not found (update or delete target missing)
    [InlineData(3002)] // update-update (optimistic concurrency) conflict
    [InlineData(409)]  // transport-level conflict
    [InlineData(412)]  // precondition failed
    public void FromErrorCode_ConflictClasses_AreClassifiedAsConflict(int code)
    {
        var problem = MobileSyncProblemHelper.FromErrorCode(code, message: null);

        Assert.Equal(MobileSyncProblemCategory.Conflict, problem.Category);
        Assert.False(problem.Retryable);
    }

    [Theory]
    [InlineData(3003)] // locked
    [InlineData(1003)] // rolled back because a sibling failed under rollbackOnFailure
    public void FromErrorCode_TransientClasses_AreRetryable(int code)
    {
        var problem = MobileSyncProblemHelper.FromErrorCode(code, message: null);

        Assert.Equal(MobileSyncProblemCategory.Transport, problem.Category);
        Assert.True(problem.Retryable);
    }

    [Theory]
    [InlineData(1000)] // generic / unexpected
    [InlineData(1007)] // not permitted
    [InlineData(3001)] // invalid object id
    [InlineData(3004)] // validation failed
    [InlineData(3005)] // commit outcome unknown (do not blindly retry)
    [InlineData(1002)] // old not-found code (now published table: geometry missing m-values)
    [InlineData(1004)] // old update-conflict code (now published table: geometry update not allowed)
    [InlineData(1005)] // old locked code (now published table: true curve update not allowed)
    [InlineData(1008)] // old rollback code (now published table: adding attachment failed)
    public void FromErrorCode_RequestShapeClasses_AreFatal(int code)
    {
        var problem = MobileSyncProblemHelper.FromErrorCode(code, message: null);

        Assert.False(problem.Retryable);
        Assert.Equal(MobileSyncProblemCategory.InvalidOperation, problem.Category);
    }

    [Fact]
    public void FromException_InvalidJson_IsTransportAndRetryable()
    {
        // Malformed or truncated JSON in a success response is a garbled transport, so the edit is sent again.
        var ex = new HonuaRequestException(
            "Honua mobile request returned invalid JSON.",
            HonuaFailureReceiptFactory.FromHttpStatus((int)HttpStatusCode.BadGateway),
            innerException: new InvalidOperationException("boom"));

        var problem = MobileSyncProblemHelper.FromException(ex);

        Assert.Equal(MobileSyncProblemCategory.Transport, problem.Category);
        Assert.True(problem.Retryable);
    }

    [Theory]
    [InlineData(HttpStatusCode.OK, 1019, MobileSyncProblemCategory.InvalidOperation)]
    [InlineData(HttpStatusCode.OK, 1011, MobileSyncProblemCategory.Conflict)]
    [InlineData(HttpStatusCode.OK, 3002, MobileSyncProblemCategory.Conflict)]
    [InlineData(HttpStatusCode.OK, 3003, MobileSyncProblemCategory.Transport)]
    [InlineData(HttpStatusCode.OK, 1003, MobileSyncProblemCategory.Transport)]
    [InlineData(HttpStatusCode.OK, 3005, MobileSyncProblemCategory.InvalidOperation)]
    [InlineData(HttpStatusCode.OK, null, MobileSyncProblemCategory.InvalidOperation)]
    [InlineData(HttpStatusCode.Conflict, 409, MobileSyncProblemCategory.Conflict)]
    [InlineData(HttpStatusCode.Unauthorized, 401, MobileSyncProblemCategory.Authentication)]
    [InlineData(HttpStatusCode.Forbidden, 403, MobileSyncProblemCategory.InvalidOperation)]
    [InlineData(HttpStatusCode.ServiceUnavailable, 503, MobileSyncProblemCategory.Transport)]
    public void FromException_RefusedEditRequest_FollowsTheCodeOfTheServer(
        HttpStatusCode status, int? code, MobileSyncProblemCategory expected)
    {
        var problem = MobileSyncProblemHelper.FromException(
            new HonuaFeatureServerException(status, "refused", geoServicesErrorCode: code));

        Assert.Equal(expected, problem.Category);
    }

    [Fact]
    public void FromException_SignInFailure_PausesSync()
    {
        var problem = MobileSyncProblemHelper.FromException(new HonuaMobileAuthException("expired", HttpStatusCode.BadRequest));

        Assert.Equal(MobileSyncProblemCategory.Authentication, problem.Category);
        Assert.True(problem.PausesSync);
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
