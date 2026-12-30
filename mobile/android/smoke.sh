#!/usr/bin/env bash
set -eu
A=com.lolontoilet.app
# Ekrandaki öğenin ortasına dokunur; konumu uygulamanın kendisinden okunur.
tap() { # desen, bulunamazsa x y
  local b; adb shell uiautomator dump /sdcard/ui.xml >/dev/null 2>&1 || true
  b=$(adb shell cat /sdcard/ui.xml 2>/dev/null | tr '>' '\n' | grep -E "$1" | grep -oE 'bounds="[^"]+"' | head -1 | grep -oE '[0-9]+' | tr '\n' ' ') || true
  if [ -n "$b" ]; then set -- $b; echo "tap $((($1+$3)/2)) $((($2+$4)/2))"; adb shell input tap $((($1+$3)/2)) $((($2+$4)/2)); else echo "yedek $2 $3"; adb shell input tap $2 $3; fi
}
adb install -r mobile/android/out/LoLOnToilet.apk
adb shell pm grant $A android.permission.CAMERA
adb shell am start -W -n $A/.MainActivity; sleep 10
adb exec-out screencap -p > android-1-kod.png
tap 'QR okut' 540 900; sleep 5
adb exec-out screencap -p > android-2-qr.png
adb shell input keyevent BACK; sleep 2
tap 'class="android.widget.EditText"' 540 1240; sleep 2; adb shell input text 135790; sleep 22
adb exec-out screencap -p > android-3-bagli.png
adb shell am force-stop $A; echo --- >> pc.log
adb shell am start -W -n $A/.MainActivity; sleep 12
adb exec-out screencap -p > android-4-tekrar.png
adb logcat -d | grep -iE 'AndroidRuntime|chromium.*(error|console)' | tail -20 || true
grep -q 'POST /api/code 200' pc.log && grep -q 'GET / 200' pc.log && sed -n '/---/,$p' pc.log | grep -q 'POST /api/pair 204'
