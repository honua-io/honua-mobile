using Honua.Mobile.ServerIntegration.Tests;

// Serves a layer of the given size on loopback until the process ends, for app tests on hosts without containers.
// Writes the settings that the app tests read to the given file once the server answers.
var featureCount = int.Parse(args[0]);
var settingsPath = args[1];

await using var server = new EditScenarioServer();
for (var objectId = 1; objectId <= featureCount; objectId++)
{
    server.Seed(objectId, $"feature {objectId}");
}

await server.StartAsync();
var pendingPath = settingsPath + ".pending";
await File.WriteAllLinesAsync(pendingPath,
[
    $"HONUA_MOBILE_SMOKE_BASE_URL={server.RestUri}",
    $"HONUA_MOBILE_SMOKE_GRPC_URL={server.GrpcUri}",
    "HONUA_MOBILE_SMOKE_SERVICE_ID=scenario",
    "HONUA_MOBILE_SMOKE_LAYER_ID=1",
    $"HONUA_MOBILE_SMOKE_FEATURE_COUNT={featureCount}",
]);
File.Move(pendingPath, settingsPath, overwrite: true);
await Task.Delay(Timeout.Infinite);
