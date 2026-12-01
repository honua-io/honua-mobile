#!/usr/bin/env bash
set -euo pipefail

root=$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)
project="$root/tests/Honua.Mobile.AndroidMap.Smoke"
configuration=${CONFIGURATION:-Release}
adb=(adb)
if [[ -n "${ANDROID_SERIAL:-}" ]]; then
    adb+=(-s "$ANDROID_SERIAL")
fi
case "$("${adb[@]}" shell getprop ro.product.cpu.abi | tr -d '\r')" in
    x86_64) rid=android-x64 ;;
    arm64-v8a) rid=android-arm64 ;;
    *) echo "Android map smoke requires a connected arm64 or x86_64 device." >&2; exit 1 ;;
esac

dotnet build "$project/Honua.Mobile.AndroidMap.Smoke.csproj" -t:SignAndroidPackage \
    -c "$configuration" -r "$rid" -p:HonuaMapsBuildAndroid=true -p:AndroidPackageFormats=apk

apk="$project/bin/$configuration/net11.0-android/$rid/io.honua.mobile.androidmapsmoke-Signed.apk"
"${adb[@]}" install -r "$apk"
run_id="map-$(date +%s)-$$"
"${adb[@]}" shell dumpsys webviewupdate | sed -n '1,12p'
"${adb[@]}" shell am start -S -W -n io.honua.mobile.androidmapsmoke/.MainActivity --es honua-run-id "$run_id"
deadline=$((SECONDS + 150))
while (( SECONDS < deadline )); do
    output=$("${adb[@]}" logcat -d -s HonuaMapSmoke:I)
    if [[ "$output" == *"$run_id PASS"* ]]; then
        echo 'Android map smoke passed.'
        exit 0
    elif [[ "$output" == *"$run_id FAIL"* ]]; then
        echo "$output" >&2
        "${adb[@]}" logcat -d -s chromium:I AndroidRuntime:E | tail -n 100 >&2
        exit 1
    fi
    sleep 2
done
"${adb[@]}" logcat -d -t 300 -s HonuaMapSmoke:I AndroidRuntime:E chromium:E >&2
echo 'Timed out waiting for Android map smoke.' >&2
exit 1
