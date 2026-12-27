# PC Remote

Yerel Wi-Fi ağı üzerinden çalışan, ultra hafif **Windows System Tray** sunucusu ve **Android** uzaktan kontrol uygulaması.

## Özellikler
- **Touchpad & Hızlı Klavye Barı (500Hz Mikro-İnterpolasyon + UDP)**: 1 parmakla akıcı imleç kontrolü, dokunarak sol tık, çift dokunup sürükleme, 2 parmakla sağ tık ve kaydırma, altta Sol/Orta/Sağ tık butonları. `Pad` içindeki `⌨ Klavye` butonu ile açılıp kapanan canlı yazım barından ne yazdığınızı görerek anlık PC'ye yazabilirsiniz.
- **Canlı Ekran Yansıtma & Dokunmatik Kontrol (`Ekran` sekmesi)**: PC ekranını canlı JPEG akışı olarak telefona yansıtır; doğrudan ekrana dokunarak tıklama, basılı tutarak sağ tık, sürükleyerek taşıma, 2 parmakla kaydırma ve tam ekran yatay mod sunar.
- **Canlı Ses Çubuğu & Ses Çıkışı Değiştirme**: Touchpad altında anlık Windows ana ses düzeyi kaydırıcısı ve sessize alma; **Medya** ve **Ayarlar** sekmesinden Windows ses çıkış cihazını (kulaklık, hoparlör, monitör vb.) tek dokunuşla değiştirme.
- **Ekran Parlaklığı Kontrolü**: Üst çubuktaki hızlı parlaklık rozeti (`☀`) ve **Medya** sekmesindeki parlaklık çubuğu ile DDC/CI (harici monitör) ve WMI (laptop ekranı) parlaklığını anlık ayarlama.
- **Klavye & Pano Senkronizasyonu (v1.8.0)**: Android klavyesinden Türkçe karakterler dahil anlık yazım + `Esc`, `Tab`, `Win`, `Alt+Tab`, `Ctrl+C/V/Z/A`, `F11`, yön tuşları ve çift yönlü **Pano Senkronizasyonu** (`PC'ye Yapıştır`, `PC'ye Kopyala`, `PC'den Al`, `Pad` üstünde tek dokunuşla yapıştır).
- **Kontrol Merkezi — Canlı Durum, Medya, Hızlı Başlatıcı & Güç (v1.8.0)**:
  - **Canlı Sistem & Şu An Çalan**: Anlık `CPU`, `RAM`, pil yüzdesi ve Spotify/VLC/tarayıcı üzerinde çalan medya başlığını yalnızca `Kontrol` sekmesi açıkken gösterir (boşta %0 CPU).
  - **Medya Kontrolü**: Oynat/Duraklat, Önceki/Sonraki, Sessiz, Ses +/- (telefonun fiziksel ses tuşları da desteklenir).
  - **Hızlı Başlatıcı (Mini Stream Deck)**: Steam, Discord, YouTube Music (açılamazsa tarayıcıda açıp son çalandan devam eder), Tarayıcı, YouTube, Netflix, Görev Yöneticisi, G-Helper ve pencere makroları (`Win+D`, `Win+Shift+S`, Monitör Değiştir, `Alt+F4`).
  - **Güç & Oturum Menüsü**: Kilitle, Ekran Kapat, Uyku, Yeniden Başlat, Kapat ve iptal edilebilir zamanlı kapatma (`15–120 dk`).
- **G-Helper Performans Modu**: ASUS cihazlarda kurulu G-Helper'ın aktif modunu (**Silent / Balanced / Turbo**) gösterir ve tek dokunuşla (`Ctrl+Shift+F5`) mod değiştirir.
- **PC Açılınca Başlat & Wake-on-LAN**: Hem Windows sistem tepsisinden hem de Android Ayarlar sekmesinden senkronize açılıp kapatılabilen otomatik başlatma; ayrıca Ayarlar'da açılıp kapatılabilen, PC MAC/broadcast bilgisini otomatik algılayan (bağlantı yokken üst çubukta hızlı **⚡ Uyandır** butonu çıkaran) yerel ağ **Wake-on-LAN** desteği.
- **Otomatik Keşif & LAN OTA Güncelleme**: UDP üzerinden yerel ağdaki PC'yi otomatik bulur. Masaüstüne veya `PcRemote.exe` yanına yeni `PcRemote.apk` konduğunda bağlı telefona otomatik güncelleme bildirimi düşer (sistem tepsisinden **"Telefona Güncelleme Gönder"** ile manuel de itilebilir); telefon SHA-256 doğrulamalı tek kullanımlık IP-bağlı token ile APK'yı indirip kurulumu başlatır.
- **Antigravity Köprüsü (v2.0.0)**: Resmi Antigravity Lifecycle Hooks (`hooks/hooks.json` & `hooks/pc-remote-hook.py`) üzerinden görev bitişi (`Stop`), komut onayları (`run_command`) ve sorular (`ask_question`) anlık olarak telefona bildirim + titreşimle yansıtılır. `POST /hook` yalnızca `127.0.0.1` loopback ve `X-Hook-Secret` ile kabul edilir; telefondan **Onayla / Reddet / PC'de Sor** veya **Sadece Bildirim** modu seçilebilir.

## Güvenlik (v1.6.0)
- **Yalnızca Yerel Ağ (LAN-Only)**: Hem PC sunucusu hem Android istemcisi yalnızca RFC1918 özel ağ (`10.0.0.0/8`, `172.16.0.0/12`, `192.168.0.0/16`), link-local (`169.254.0.0/16`, `fe80::/10`), ULA (`fc00::/7`) ve loopback (`127.0.0.1` / `::1`) bağlantıları kabul eder; dış ağ/internet isteklerini anında reddeder.
- **CSWSH (Tarayıcı) Koruması**: `Origin` başlığı içeren tüm WebSocket yükseltme istekleri `403 Forbidden` ile engellenir; PC tarayıcısındaki kötü amaçlı siteler yerel sunucuya bağlanamaz.
- **HMAC-SHA256 Challenge-Response PIN**: İlk kurulumda otomatik 6 haneli rastgele PIN üretilir. PIN hiçbir zaman düz metin olarak ağa gönderilmez; rastgele `nonce` üzerinden `HMAC-SHA256` + sabit zamanlı (`FixedTimeEquals`) doğrulama yapılır.
- **Brute-Force Kilidi**: Aynı IP'den 5 hatalı PIN denemesinde o IP 60 saniye boyunca kilitlenir.
- **IP'ye Bağlı UDP Hızlı Yol & Oturum Kontrolü**: UDP token'ları yalnızca doğrulanan istemcinin IP'sinden kabul edilir, eşzamanlı bağlantı sayısı sınırlandırılır (maks. 4), sistem tepsisinden `"Tüm Bağlantıları Kes"` yapılabilir ve Android'de `allowBackup="false"` uygulanır.

## Kurulum
Hazır derlenmiş dosyaları [GitHub Releases](https://github.com/CanOruckahya/pc-remote/releases) sayfasından indirebilirsiniz:
1. PC'de `PcRemote.exe` dosyasını çalıştırın (saat yanında simgesi görünür; ilk açılışta Windows Güvenlik Duvarı sorarsa özel ağ izni verin).
2. Android telefona `PcRemote.apk` dosyasını kurun.
3. Aynı Wi-Fi ağındayken uygulamayı açtığınızda PC otomatik bulunup bağlanır.

## Kaynaktan Derleme
- **Windows (.exe)**:
  ```powershell
  dotnet publish pc-app/PcRemote.csproj -c Release -o dist
  ```
- **Android (.apk)**:
  `android-app/local.properties` içinde `sdk.dir` tanımlı olacak şekilde:
  ```powershell
  cd android-app
  gradle assembleRelease
  ```
