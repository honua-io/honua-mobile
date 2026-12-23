using Honua.Mobile.Offline.GeoPackage;

namespace Honua.Mobile.Offline.Tests;

public sealed class OfflineEditFeatureKeysTests
{
    [Theory]
    [InlineData("""{"feature":{"attributes":{"OBJECTID":7,"name":"8"}}}""", "7")]
    [InlineData("""{"featureId":"site-7","feature":{"id":"site-7","properties":{}}}""", "site-7")]
    [InlineData("""{"patchObjectId":7,"patch":{"id":9}}""", "7")]
    [InlineData("""{"deleteObjectIds":[7,8],"deletesCsv":"7, 8"}""", "7,8")]
    [InlineData("""{"updatesJson":"[{\"attributes\":{\"objectid\":7}},{\"attributes\":{\"objectid\":8}}]"}""", "7,8")]
    [InlineData("""{"feature":{"attributes":{"objectid":7,"GlobalID":"{ABC}"}}}""", "7,ABC")]
    [InlineData("""{"attributes":{"OBJECTID":7}}""", "7")]
    [InlineData("""{"feature":{"attributes":{"objectid":0,"name":"new"}}}""", "")]
    [InlineData("""{"edit":{"feature":{"id":"site-7","objectId":7,"attributes":{"objectid":7}}}}""", "7,site-7")]
    [InlineData("""{"edit":{"patch":{"id":"site-7","objectId":7,"patch":{"id":9}}}}""", "7,site-7")]
    [InlineData("""{"edit":{"deleteIds":["site-7","site-8"],"deleteObjectIds":[7,8]}}""", "7,8,site-7,site-8")]
    [InlineData("""{"feature":{"attributes":{"objectid":-1,"name":"new"}}}""", "-1")]
    [InlineData("""{"feature":{"attributes":{"FID":7}}}""", "7")]
    [InlineData("{}", "")]
    [InlineData("not json", "")]
    public void Read_FindsEveryFeatureTheEditChanges(string payloadJson, string expectedKeys)
        => Assert.Equal(expectedKeys, string.Join(',', OfflineEditFeatureKeys.Read(payloadJson).Order(StringComparer.Ordinal)));

    [Theory]
    [InlineData("""{"edit":{"feature":{"id":"-1","objectId":-1,"attributes":{"objectid":-1,"size":-1}}}}""",
        """{"edit":{"feature":{"id":"41","objectId":41,"attributes":{"objectid":41,"size":-1}}}}""")]
    [InlineData("""{"edit":{"feature":{"objectId":-1,"attributes":{"FID":-1}}}}""", """{"edit":{"feature":{"objectId":41,"attributes":{"FID":41}}}}""")]
    [InlineData("""{"feature":{"attributes":{"objectid":-1,"FID":-1}}}""", """{"feature":{"attributes":{"objectid":41,"FID":-1}}}""")]
    [InlineData("""{"edit":{"patch":{"id":"-1","patch":{"id":-1}}}}""", """{"edit":{"patch":{"id":"41","patch":{"id":-1}}}}""")]
    [InlineData("""{"edit":{"deleteIds":["-1","7"],"deleteObjectIds":[-1,7]}}""", """{"edit":{"deleteIds":["41","7"],"deleteObjectIds":[41,7]}}""")]
    [InlineData("""{"featureId":"-1","deletesCsv":"-1,7"}""", """{"featureId":"41","deletesCsv":"41,7"}""")]
    [InlineData("""{"updatesJson":"[{\"attributes\":{\"OBJECTID\":-1}}]"}""", """{"updatesJson":"[{\u0022attributes\u0022:{\u0022OBJECTID\u0022:41}}]"}""")]
    [InlineData("""{"feature":{"attributes":{"objectid":-1,"globalid":"-1"}}}""", """{"feature":{"attributes":{"objectid":41,"globalid":"-1"}}}""")]
    [InlineData("not json", "not json")]
    public void ReplaceObjectId_ChangesOnlyTheIdentifiersOfTheFeature(string payloadJson, string expected)
        => Assert.Equal(expected, OfflineEditFeatureKeys.ReplaceObjectId(payloadJson, -1, 41));

    [Theory]
    [InlineData("""{"feature":{"id":"9001","attributes":{"objectid":-1}}}""", -1L)]
    [InlineData("""{"edit":{"feature":{"id":"9001","objectId":-1}}}""", -1L)]
    [InlineData("""{"feature":{"id":"-1"}}""", -1L)]
    [InlineData("""{"feature":{"id":"site-7"}}""", null)]
    [InlineData("""{"feature":{"attributes":{"FID":7,"note":"new"}}}""", null)]
    [InlineData("""{"feature":{"attributes":{"objectid":0,"globalid":"9001"}}}""", null)]
    public void ReadObjectId_PrefersTheObjectId(string payloadJson, long? expected)
        => Assert.Equal(expected, OfflineEditFeatureKeys.ReadObjectId(payloadJson));

    [Theory]
    [InlineData("""{"attributes":{"FID":-1}}""", """{"attributes":{"FID":41}}""")]
    [InlineData("""{"attributes":{"FID":-1,"OBJECTID":0}}""", """{"attributes":{"FID":-1,"OBJECTID":0}}""")]
    [InlineData("""{"attributes":{"FID":-1,"OBJECTID":-1}}""", """{"attributes":{"FID":-1,"OBJECTID":41}}""")]
    public void ReplaceObjectIdInCachedFeature_ChangesFidOnlyWhenItIsTheObjectId(string featureJson, string expected)
        => Assert.Equal(expected, OfflineEditFeatureKeys.ReplaceObjectIdInCachedFeature(featureJson, -1, 41));
}
