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
"${adb[@]}" shell dumpsys webviewupdate | sed -n '1,12p'

package=io.honua.mobile.androidmapsmoke
runs=${HONUA_MAP_SMOKE_RUNS:-1}
if [[ ! "$runs" =~ ^[1-9][0-9]*$ ]]; then
    echo "HONUA_MAP_SMOKE_RUNS must be a positive number." >&2
    exit 1
fi
evidence=${HONUA_MAP_SMOKE_EVIDENCE_DIR:-$root/artifacts/android-map-smoke}

# Each run starts the app with empty storage, so a run never depends on the one before it.
run_once() {
    local run_id=$1 directory="$evidence/$1" outcome=TIMEOUT output deadline
    mkdir -p "$directory"
    "${adb[@]}" shell pm clear "$package" >/dev/null
    "${adb[@]}" logcat -c
    "${adb[@]}" shell am start -S -W -n "$package/.MainActivity" --es honua-run-id "$run_id"
    deadline=$((SECONDS + 150))
    while (( SECONDS < deadline )); do
        output=$("${adb[@]}" logcat -d -s HonuaMapSmoke:I)
        if [[ "$output" == *"$run_id PASS"* ]]; then
            outcome=PASS
            break
        elif [[ "$output" == *"$run_id FAIL"* ]]; then
            outcome=FAIL
            break
        fi
        sleep 1
    done

    "${adb[@]}" exec-out screencap -p >"$directory/screen.png" || true
    "${adb[@]}" logcat -d -v threadtime >"$directory/logcat.txt" || true
    "${adb[@]}" pull "/sdcard/Android/data/$package/files/frames" "$directory" >/dev/null 2>&1 || true
    "${adb[@]}" shell am force-stop "$package"
    echo "$run_id $outcome" | tee -a "$evidence/results.txt"
    [[ "$outcome" == PASS ]] && return 0
    grep -E 'HonuaMapSmoke|AndroidRuntime|chromium|ActivityManager: ANR' "$directory/logcat.txt" | tail -n 100 >&2
    return 1
}

mkdir -p "$evidence"
: >"$evidence/results.txt"
failed=0
for (( run = 1; run <= runs; run++ )); do
    run_once "map-$(date +%s)-$$-$run" || failed=$((failed + 1))
done
if (( failed )); then
    echo "Android map smoke failed in $failed of $runs runs. Evidence: $evidence" >&2
    exit 1
fi
echo "Android map smoke passed in all $runs runs."
