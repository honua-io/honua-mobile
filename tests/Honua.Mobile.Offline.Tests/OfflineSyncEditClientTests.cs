using Honua.Mobile.Offline.Sync;
using Honua.Sdk.Abstractions.Features;

namespace Honua.Mobile.Offline.Tests;

public sealed class OfflineSyncEditClientTests
{
    [Theory]
    [InlineData(1004, 409)]
    [InlineData(1005, 503)]
    [InlineData(425, 503)]
    [InlineData(403, 400)]
    public async Task ApplyEditsAsync_ErrorOfOneFeature_GetsACodeTheEngineUnderstands(int serverCode, int engineCode)
    {
        var client = CreateClient(new FeatureEditError { Code = serverCode, Message = "refused" });

        var response = await client.ApplyEditsAsync(new FeatureEditRequest());

        var error = Assert.Single(response.UpdateResults).Error;
        Assert.Equal(engineCode, error?.Code);
        Assert.Equal("refused", error?.Message);
    }

    [Fact]
    public async Task ApplyEditsAsync_FeatureErrorAboutSignIn_PausesSync()
    {
        var client = CreateClient(new FeatureEditError { Code = 498, Message = "token expired" });

        var error = await Assert.ThrowsAsync<MobileSyncException>(() => client.ApplyEditsAsync(new FeatureEditRequest()));

        Assert.Equal(MobileSyncProblemCategory.Authentication, error.Problem.Category);
    }

    [Theory]
    [InlineData(400)]
    [InlineData(null)]
    public async Task ApplyEditsAsync_RejectionThatMentionsAConflict_IsNotAnEditConflict(int? serverCode)
    {
        var client = CreateClient(new FeatureEditError { Code = serverCode, Message = "Attribute rule conflict" });

        var response = await client.ApplyEditsAsync(new FeatureEditRequest());

        var error = Assert.Single(response.UpdateResults).Error!;
        Assert.Equal(400, error.Code);
        Assert.DoesNotContain("conflict", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    private static OfflineSyncEditClient CreateClient(FeatureEditError featureError)
        => new(new FixedResponseClient(new FeatureEditResponse
        {
            ProviderName = "stub",
            UpdateResults = [new FeatureEditResult { ObjectId = 1, Succeeded = false, Error = featureError }],
        }));

    private sealed class FixedResponseClient(FeatureEditResponse response) : IHonuaFeatureEditClient
    {
        public string ProviderName => "stub";

        public FeatureEditCapabilities EditCapabilities => new();

        public Task<FeatureEditResponse> ApplyEditsAsync(FeatureEditRequest request, CancellationToken cancellationToken = default)
            => Task.FromResult(response);
    }
}
