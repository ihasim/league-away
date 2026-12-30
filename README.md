# LoL On Toilet

Telefondan LoL istemcisini yönet: sıra başlat, maçı kabul et, yasakla/seç, rünü tek tek diz, kostüm, renk ve büyü seç.

## Kullanım
1. Bilgisayarda `dist/LoLOnToilet.exe` dosyasını aç (LoL'den önce ya da sonra fark etmez).
2. Sorarsa "Güvenlik duvarına izin ver" düğmesine bas.
3. Telefonu aynı Wi-Fi'a bağla, telefondaki uygulamayı aç. Penceredeki QR'ı okut ya da 6 haneli kodu gir. Bir kez yapman yeterli.

Exe için .NET 11 (ASP.NET Core + Desktop Runtime) gerekir.

## Yapı
- `src/Lcu.cs`: LoL istemcisinin yerel API bağlantısı (127.0.0.1, oyun belleğine dokunmaz)
- `src/Hub.cs`: durum takibi ve telefondan gelen komutlar (yalnızca burada yazılı komutlar çalışır)
- `src/Program.cs`: telefona sayfayı sunan yerel sunucu, eşleştirme
- `src/MainForm.cs`, `src/panel/panel.html`: QR'ı ve kodu gösteren bilgisayar penceresi (WebView2)
- `src/wwwroot/`: telefon arayüzü
- `tests/MockLcu/`: maça girmeden denemek için sahte istemci (test ortam değişkenleri: `LOT_DATA`, `LOT_LOCKFILE`, `LOT_LOCAL=1`)

Ayarlar ve kayıtlı rünler `%APPDATA%\LoLOnToilet` içinde.

## Derleme
    dotnet publish src -c Release -p:PublishSingleFile=true -o dist

## Not
Riot'un onayladığı bir ürün değildir. Başkalarına dağıtmadan önce Riot Developer Portal'a kaydetmek gerekir.

## Telefon uygulamaları
- `mobile/shared/connect.html`: iki uygulamanın ortak bağlantı ekranı (QR ya da kod)
- `mobile/android/`, `mobile/ios/`: bilgisayarı ağda bulan, eşleşen ve arayüzü açan ince uygulamalar
- `.github/workflows/mobile.yml`: APK ve (imzasız) IPA üretir, emülatör ve simülatörde dener

Android imza anahtarı `mobile/android/release.p12` depoya girmez. Kaybolursa güncelleme için uygulamayı silip yeniden kurmak gerekir.
