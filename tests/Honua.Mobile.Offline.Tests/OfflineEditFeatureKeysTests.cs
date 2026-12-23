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
    [InlineData("{}", "")]
    [InlineData("not json", "")]
    public void Read_FindsEveryFeatureTheEditChanges(string payloadJson, string expectedKeys)
        => Assert.Equal(expectedKeys, string.Join(',', OfflineEditFeatureKeys.Read(payloadJson).Order(StringComparer.Ordinal)));
}
