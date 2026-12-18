# PC Remote

Yerel Wi-Fi ağı üzerinden çalışan, ultra hafif **Windows System Tray** sunucusu ve **Android** uzaktan kontrol uygulaması.

## Özellikler
- **Touchpad (500Hz Mikro-İnterpolasyon + UDP)**: 1 parmakla akıcı imleç kontrolü, dokunarak sol tık, çift dokunup sürükleme, 2 parmakla sağ tık ve kaydırma, altta Sol/Orta/Sağ tık butonları.
- **Canlı Ekran Yansıtma & Dokunmatik Kontrol (`Ekran` sekmesi)**: PC ekranını canlı JPEG akışı olarak telefona yansıtır; doğrudan ekrana dokunarak tıklama, basılı tutarak sağ tık, sürükleyerek taşıma, 2 parmakla kaydırma ve tam ekran yatay mod sunar.
- **Canlı Ses Çubuğu & Ses Çıkışı Değiştirme**: Touchpad altında anlık Windows ana ses düzeyi kaydırıcısı ve sessize alma; **Medya** ve **Ayarlar** sekmesinden Windows ses çıkış cihazını (kulaklık, hoparlör, monitör vb.) tek dokunuşla değiştirme.
- **Ekran Parlaklığı Kontrolü**: Üst çubuktaki hızlı parlaklık rozeti (`☀`) ve **Medya** sekmesindeki parlaklık çubuğu ile DDC/CI (harici monitör) ve WMI (laptop ekranı) parlaklığını anlık ayarlama.
- **Klavye**: Android klavyesinden Türkçe karakterler dahil anlık yazım + `Esc`, `Tab`, `Win`, `Alt+Tab`, `Ctrl+C/V/Z/A`, `F11` ve yön tuşları.
- **Medya Kontrolü**: Oynat/Duraklat, Önceki/Sonraki, Sessiz, Ses +/- (telefonun fiziksel ses tuşları da desteklenir).
- **G-Helper Performans Modu**: ASUS cihazlarda kurulu G-Helper'ın aktif modunu (**Silent / Balanced / Turbo**) gösterir ve tek dokunuşla (`Ctrl+Shift+F5`) mod değiştirir.
- **PC Açılınca Başlat**: Hem Windows sistem tepsisi menüsünden hem de Android Ayarlar sekmesinden senkronize açılıp kapatılabilir.
- **Otomatik Keşif & PIN**: UDP üzerinden yerel ağdaki PC'yi otomatik bulur; isteğe bağlı PIN koruması sunar.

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
