using System.Net;
using Honua.Mobile.Sdk.Auth;
using Honua.Sdk.Abstractions;

namespace Honua.Mobile.Sdk.Tests;

public sealed class HonuaMobileAuthExceptionTests
{
    public static TheoryData<HonuaMobileAuthException, HonuaFailureKind, bool, int?> Failures => new()
    {
        { new("No token."), HonuaFailureKind.Authentication, false, null },
        { new("Refresh was refused.", HttpStatusCode.BadRequest), HonuaFailureKind.Authentication, false, 400 },
        { new("The sign-in service is busy.", HttpStatusCode.TooManyRequests), HonuaFailureKind.Throttled, true, 429 },
        { new("The sign-in service failed.", HttpStatusCode.InternalServerError), HonuaFailureKind.Unavailable, true, 500 },
        { new("The device is offline.", new HttpRequestException("refused")), HonuaFailureKind.Unavailable, true, null },
    };

    [Theory]
    [MemberData(nameof(Failures))]
    public void Failure_HasTheContractOfEveryRequestFailure(
        HonuaMobileAuthException error, HonuaFailureKind expectedKind, bool expectedRetryable, int? expectedStatus)
    {
        HonuaException failure = error;

        Assert.Equal(expectedKind, failure.FailureKind);
        Assert.Equal(expectedRetryable, failure.Retryable);
        Assert.Equal(expectedStatus, failure.HttpStatus);
    }
}
