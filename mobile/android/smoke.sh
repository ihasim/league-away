#!/usr/bin/env bash
set -eu
A=com.leagueaway.app
# Ekrandaki öğenin ortasına dokunur; konumu uygulamanın kendisinden okunur.
tap() { # desen, bulunamazsa x y
  local b; adb shell uiautomator dump /sdcard/ui.xml >/dev/null 2>&1 || true
  b=$(adb shell cat /sdcard/ui.xml 2>/dev/null | tr '>' '\n' | grep -E "$1" | grep -oE 'bounds="[^"]+"' | head -1 | grep -oE '[0-9]+' | tr '\n' ' ') || true
  if [ -n "$b" ]; then set -- $b; echo "tap $((($1+$3)/2)) $((($2+$4)/2))"; adb shell input tap $((($1+$3)/2)) $((($2+$4)/2)); else echo "yedek $2 $3"; adb shell input tap $2 $3; fi
}
# Emülatör açılışını bitirsin: işlemci yükü düşmeden denemek donma uyarısı çıkarıyor.
adb shell settings put global hide_error_dialogs 1
for i in $(seq 1 24); do l=$(adb shell cat /proc/loadavg | cut -d. -f1); echo "yük $l"; [ "${l:-9}" -lt 3 ] && break; sleep 5; done
adb logcat -c || true
var() { for i in $(seq 1 "$2"); do grep -q "$1" pc.log && return 0; sleep 1; done; return 1; }
adb install -r mobile/android/out/LeagueAway.apk
adb shell pm grant $A android.permission.CAMERA
adb shell am start -W -n $A/.MainActivity; sleep 10
adb exec-out screencap -p > android-1-kod.png
tap 'QR okut' 540 925; sleep 5
adb exec-out screencap -p > android-2-qr.png
adb shell input keyevent BACK; sleep 2
for t in 1 2 3; do
  tap 'class="android.widget.EditText"' 540 1269; sleep 3; adb shell input text 135790
  var 'POST /api/code 200' 40 && break
  echo "kod denemesi $t olmadı"; adb exec-out screencap -p > android-hata-$t.png
  adb shell am force-stop $A; adb shell am start -W -n $A/.MainActivity; sleep 12
done
sleep 12
adb exec-out screencap -p > android-3-bagli.png
adb shell am force-stop $A; echo --- >> pc.log
adb shell am start -W -n $A/.MainActivity; sleep 12
adb exec-out screencap -p > android-4-tekrar.png
adb logcat -d | grep -E 'ANR in|FATAL EXCEPTION|Reason:' || echo 'donma ya da çökme yok'
adb logcat -d | grep -iE 'AndroidRuntime|chromium.*(error|console)' | tail -20 || true
grep -q 'POST /api/code 200' pc.log && grep -q 'GET / 200' pc.log && sed -n '/---/,$p' pc.log | grep -q 'POST /api/pair 204'
