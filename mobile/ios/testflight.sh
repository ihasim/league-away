#!/bin/bash
# GitHub'ın Mac'inde çalışır (.github/workflows/testflight.yml).
#   deneme: imzasız derler, hiçbir şey yüklemez
#   yukle : imzalar ve TestFlight'a yükler
set -euo pipefail
cd "$(dirname "$0")"
MODE="${1:-deneme}"; T="${RUNNER_TEMP:?}"; APP=com.leagueaway.app
die() { echo "::error::$1"; exit 1; }

# Her yükleme ayrı derleme numarası ister; elle yüklenenlerle çakışmasın diye 100'den başlar.
/usr/libexec/PlistBuddy -c "Set :CFBundleVersion $((100 + GITHUB_RUN_NUMBER))" Info.plist
VER="$(/usr/libexec/PlistBuddy -c 'Print :CFBundleShortVersionString' Info.plist) ($((100 + GITHUB_RUN_NUMBER)))"
build() { xcodebuild -project LeagueAway.xcodeproj -scheme LeagueAway -configuration Release -destination 'generic/platform=iOS' -archivePath "$T/LeagueAway.xcarchive" archive "$@"; }

if [ "$MODE" = deneme ]; then
  build CODE_SIGNING_ALLOWED=NO
  test -f "$T/LeagueAway.xcarchive/Products/Applications/LeagueAway.app/LeagueAway" || die "Uygulama oluşmadı"
  echo "İmzasız derleme tamam: $VER"; exit 0
fi
[ "$MODE" = yukle ] || die "Bilinmeyen iş: $MODE"

for n in APPLE_CERT APPLE_CERT_PASS APPLE_PROFILE ASC_KEY ASC_KEY_ID ASC_ISSUER_ID; do [ -n "${!n:-}" ] || die "GitHub gizli ayarı eksik: $n"; done
KC="$T/imza.keychain-db"; KEYS="$HOME/.appstoreconnect/private_keys"; umask 077
trap 'security delete-keychain "$KC" 2>/dev/null || true; rm -rf "$T/cert.p12" "$T/app.mobileprovision" "$KEYS"' EXIT

# Profil: doğru uygulamaya ait, App Store türünde ve süresi geçmemiş olmalı.
printf %s "$APPLE_PROFILE" | tr -d '[:space:]' | base64 -d > "$T/app.mobileprovision" || die "APPLE_PROFILE okunamadı"
security cms -D -i "$T/app.mobileprovision" > "$T/profil.plist" || die "Profil dosyası geçersiz"
prof() { /usr/libexec/PlistBuddy -c "Print :$1" "$T/profil.plist" 2>/dev/null; }
UUID="$(prof UUID)"; TEAM="$(prof TeamIdentifier:0)"
[[ "$(prof Entitlements:application-identifier)" == *".$APP" ]] || die "Profil $APP için değil"
if prof ProvisionedDevices >/dev/null || prof ProvisionsAllDevices >/dev/null; then die "Profil App Store türünde değil"; fi
END="$(plutil -extract ExpirationDate raw -o - "$T/profil.plist")"
[[ "$END" > "$(date -u +%Y-%m-%dT%H:%M:%SZ)" ]] || die "Profilin süresi dolmuş: $END"
for d in "$HOME/Library/MobileDevice/Provisioning Profiles" "$HOME/Library/Developer/Xcode/UserData/Provisioning Profiles"; do mkdir -p "$d"; cp "$T/app.mobileprovision" "$d/$UUID.mobileprovision"; done

# Sertifika: yalnızca bu iş için açılan anahtarlığa girer, iş bitince silinir.
printf %s "$APPLE_CERT" | tr -d '[:space:]' | base64 -d > "$T/cert.p12" || die "APPLE_CERT okunamadı"
KP="$(openssl rand -hex 24)"
security create-keychain -p "$KP" "$KC"; security set-keychain-settings -lut 3600 "$KC"; security unlock-keychain -p "$KP" "$KC"
security import "$T/cert.p12" -P "$APPLE_CERT_PASS" -f pkcs12 -T /usr/bin/codesign -k "$KC" || die "Sertifika ya da parolası yanlış"
security set-key-partition-list -S apple-tool:,apple: -s -k "$KP" "$KC" >/dev/null
security list-keychains -d user -s "$KC"
security find-identity -v -p codesigning "$KC" | grep -q "Distribution" || die "Geçerli bir dağıtım (Distribution) sertifikası bulunamadı"

build CODE_SIGN_STYLE=Manual DEVELOPMENT_TEAM="$TEAM" PROVISIONING_PROFILE_SPECIFIER="$UUID" CODE_SIGN_IDENTITY="Apple Distribution"
cat > "$T/export.plist" <<P
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0"><dict>
<key>method</key><string>app-store-connect</string>
<key>destination</key><string>export</string>
<key>signingStyle</key><string>manual</string>
<key>teamID</key><string>$TEAM</string>
<key>manageAppVersionAndBuildNumber</key><false/>
<key>provisioningProfiles</key><dict><key>$APP</key><string>$UUID</string></dict>
</dict></plist>
P
xcodebuild -exportArchive -archivePath "$T/LeagueAway.xcarchive" -exportOptionsPlist "$T/export.plist" -exportPath "$T/cikti"

# Dosya adı uygulamanın görünen adından gelir ("League Away.ipa").
IPA="$(find "$T/cikti" -maxdepth 1 -name "*.ipa" -print -quit)"; [ -f "$IPA" ] || die "İmzalı ipa oluşmadı"
mkdir -p "$KEYS"; printf '%s\n' "$ASC_KEY" > "$KEYS/AuthKey_$ASC_KEY_ID.p8"
# altool bazı hatalarda da 0 döndürebiliyor; başarı yazısı aranır.
xcrun altool --upload-app -f "$IPA" -t ios --apiKey "$ASC_KEY_ID" --apiIssuer "$ASC_ISSUER_ID" 2>&1 | tee "$T/yukleme.txt" || die "TestFlight yüklemesi başarısız"
grep -qiE "No errors uploading|UPLOAD SUCCEEDED" "$T/yukleme.txt" || die "Yükleme sonucu doğrulanamadı, App Store Connect'e bak"
echo "TestFlight'a yüklendi: $VER. Apple'ın işlemesi biraz sürer."
