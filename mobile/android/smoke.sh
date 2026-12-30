#!/usr/bin/env bash
set -eu
A=com.lolontoilet.app
adb install -r mobile/android/out/LoLOnToilet.apk
adb shell am start -W -n $A/.MainActivity; sleep 10
adb exec-out screencap -p > android-1-kod.png
adb shell input tap 540 1080; sleep 2; adb shell input text 135790; sleep 22
adb exec-out screencap -p > android-2-bagli.png
adb shell am force-stop $A; echo --- >> pc.log
adb shell am start -W -n $A/.MainActivity; sleep 12
adb exec-out screencap -p > android-3-tekrar.png
adb logcat -d | grep -iE 'AndroidRuntime|chromium.*(error|console)' | tail -20 || true
grep -q 'POST /api/code 200' pc.log && grep -q 'GET / 200' pc.log && sed -n '/---/,$p' pc.log | grep -q 'POST /api/pair 204'
