# Mobile DevOps Builds

The maintained MAUI reference app is `apps/Honua.Mobile.App`. Use the
[Android internal distribution](mobile-android-internal-distribution.md) and
[iOS TestFlight](mobile-testflight-builds.md) workflows with `app_target=mobile-app`.
Their run summaries record the source commit, version, artifact and digest.
The duplicate field app and its dedicated debug APK workflow have been retired.

Honua Field owns its installable field app builds. The
[field SDK consolidation journey](field-sdk-consolidation.md#paired-build-test-script)
records paired SDK/package versions and physical Android/iOS results. A reference
app build or simulator result does not satisfy that phone journey.

## PR Platform Smoke

The Android and iOS jobs of CI install the app in
`tests/Honua.Mobile.PlatformSmoke/Honua.Mobile.PlatformSmoke.csproj` on an
emulator or a simulator. The app queries a layer of 2500 features and downloads
it for offline use, both over native gRPC and with REST fallback turned off. It
writes `honua-mobile-platform-smoke-result.json` in its data folder. The job
fails when the app writes no result, or when a count differs from the server's.

- Android needs several pages for the layer. It uses the Honua Server and PostGIS images that the SDK conformance
  action of `honua-io/honua-server` pins. The script compares every downloaded
  row with a separate read of the server, and reads the request log of the
  action's proxy to prove that the app used gRPC.
- iOS runs on macOS, which has no containers. It uses the loopback server in
  `tests/Honua.Mobile.ScenarioServer` instead of a Honua Server.

On Linux, with an emulator booted, `adb` on the path and the environment file of
the conformance action:

```bash
scripts/run-android-platform-smoke.py \
  --environment <environment.json> \
  --apk <io.honua.mobile.platformsmoke-Signed.apk> \
  --report-dir artifacts/android-platform-smoke
```

On macOS, after the iOS MAUI workload and Xcode are selected:

```bash
scripts/with-scenario-server.sh scripts/run-ios-platform-smoke.sh
```

Set `IOS_SIMULATOR_UDID` to force a specific booted simulator; when
unset, the iOS script uses a booted simulator or creates an available iPhone
simulator. Set `RUNTIME_IDENTIFIER=iossimulator-arm64` on Apple Silicon runners
when the selected .NET iOS workload and simulator require it.

The broader live Honua server integration suite remains in
`tests/Honua.Mobile.ServerIntegration.Tests` and is enabled with
`HONUA_MOBILE_LIVE_SERVER_TESTS=true`. Use that Testcontainers-backed harness
for the server interactions that the app on the emulator or simulator does not cover.

## Build traceability

Record the workflow URL, exact commit, package versions, application version,
platform and artifact digest with each device test. Signing assets and store
access remain in protected environments; see [store prerequisites](mobile-store-prereqs.md).
Choose and verify the intended test endpoint in the installed application before
capturing data. The retired field app's runtime endpoint guard is no longer a
reference-app capability.
