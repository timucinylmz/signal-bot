# Hyperliquid Signal Bot

Halka açık piyasa ve haber verisini okuyup sinyal e-postası gönderen bot ve yerel izleme paneli (.NET 10). Emir imzalamaz ve göndermez.

## Marketler

BTC, ETH, `xyz:NVDA`, `xyz:MSFT`, `xyz:GOLD`, `xyz:ANT` (örnek ayar dosyasındaki liste). `appsettings.json` içindeki `Markets` bölümünden değiştirilir.

## macOS kurulumu

[.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0) kurulu olmalı. Gmail için bir uygulama parolası gerekir. Proje klasöründe:

```bash
bash setup-email-mac.sh        # adresleri sorar, parolayı Anahtar Zinciri'ne kaydeder, test maili gönderir
bash install-mac-autostart.sh  # derler, ~/SignalBot klasörüne kurar, oturum açılışında başlatır
```

Panel: `http://127.0.0.1:5080`. Proje klasöründeki kod veya `appsettings.json` değişince `install-mac-autostart.sh` tekrar çalıştırılır.

```bash
tail -n 30 ~/SignalBot/logs/bot-runtime.log     # kayıtlar
launchctl bootout gui/$(id -u)/com.signalbot    # durdur (sonraki oturumda yine başlar)
rm ~/Library/LaunchAgents/com.signalbot.plist   # otomatik başlatmayı kaldır
```

## Windows

`setup-email.cmd` mail ayarını kaydeder, `run-bot.ps1` botu başlatır, `install-startup-shortcut.ps1` oturum açılışında başlatır. Son değişiklikler Windows üzerinde denenmemiştir.

## Çalışma şekli

- Her 15 dakikalık mum kapanışından kısa süre sonra tarama yapılır (`ScanEveryMinutes`).
- Tarama ve teknik indikatör hesaplarında yalnızca kapanış zamanı en az 2 saniye geçmiş mumlar kullanılır; açık mumlar analize dahil edilmez.
- Her zaman diliminde en az 210 kapanmış mum gerekir (günlük mum istisnası aşağıda).
- Sinyal kaydına girişte kullanılan veri kaynağı yazılır (`Hyperliquid` veya `Binance Spot`).
- Teknik mumlar, sinyal giriş fiyatı ve stop/hedef takibi aynı kaynak ailesinden alınır. Hyperliquid erişilemez ve Binance Spot yedeği kullanılabilirse taramanın tüm zaman dilimleri Spot'tan yeniden yüklenir.
- Açık sinyaller yaklaşık dakikada bir, girişte kaydedilmiş kaynağın mumlarıyla izlenir. İlgili kaynak erişilemiyorsa sinyal açık kalır; başka kaynağın fiyatıyla kapatılmaz.
- Sonuç kontrolünde yalnızca tamamen kapanmış mumlar kullanılır. Sinyalin oluşturulmasından önce açılmış mumlar değerlendirmeye alınmaz.
- Üç günden eski sinyallerde izleme aralığı 15 dakikaya çıkar; aradaki kapanmış mumlar tekrar taranır.
- Aynı mumda hem stop hem hedef görülürse STOP sayılır. Stop seviyesinin ötesinde açılan mumda çıkış fiyatı daha kötü açılış fiyatıdır.
- Kaynağı geçmiş kayıtlarda saklanmamış eski sinyaller `Unknown` olarak değerlendirilir ve otomatik kapatma takibine alınmaz; kaynakları kesin olarak belirlenmeden sonuç yazılmaz.
- Mac uyurken yeni sinyal taraması yapılmaz ve mail gönderilmez.

## Strateji

`appsettings.json` içindeki `"Strategy"` ile seçilir.

**`trend` (varsayılan, deneme aşamasında):** 4 saat ve 1 gün EMA20/50 aynı yönde; 15 dk MACD kesişimi son 4 kapanmış mum içinde; 15 dk fiyat/EMA ve RSI filtresi; stop 4 ATR, hedef 3R, bekleme 4 saat. Haber ve balina hesap akışı sinyali engellemez, yalnızca mailde ve kayıtta görünür.

**Yeni listelenen marketler:** 210 günlük mum yoksa (ör. `xyz:ANT`) `trend` modu günlük teyidi atlar ve sinyali "DENEYSEL" olarak işaretler (`trend-short`). Yaklaşık 7 haftalık veriyle denendi; kanıt sayılmaz.

**`classic`:** 15 dk MACD kesişimi veya momentum devamı ya da aşırı alım/satım dönüşü (mum formasyonu, Fibonacci); en az bir üst zaman diliminden teyit; haber filtresi ve balina hesap akışı teyidi zorunlu. Stop 1,5 ATR, hedef 2R, bekleme 24 saat.

İki modda da hacim, mark-oracle farkı ve en fazla %4 stop mesafesi filtreleri uygulanır.

## Kayıtlar

Dosyalar `~/SignalBot` klasöründedir.

- `signal-results.csv`: kapanan sinyaller. `r_before_costs` maliyetsiz, `r_after_costs` %0,11 komisyon ve kayma varsayımı düşülmüş sonuçtur (funding hariç).
- `signal-history.json`: son 2.000 sinyal.
- `logs/bot-runtime.log`: 5 MB'da döndürülür.
- Gönderilemeyen e-postalar 6 saat boyunca tekrar denenir.

`appsettings.json`, parola, kayıtlar ve sinyal geçmişi Git'e eklenmez.

## Sınırlar

- `trend` stratejisinin kanıtlanmış bir üstünlüğü yoktur; sinyaller birer varsayımdır ve kayıp riski vardır.
- CSV sonuçları gerçek emir gerçekleşmesini göstermez; maili görüp işlem açana kadar fiyat değişebilir.
- Hyperliquid erişilemezse BTC ve ETH için Binance Spot yedeği kullanılabilir; bu taramada tüm mumlar ve sinyal giriş fiyatı Spot kaynağından alınır. Perp fiyatından sapabilir.
- Yeni sinyaller sonuç takibinde kayıtlı giriş kaynağını kullanır. Geçmiş kayıtların kaynağı bilinmiyorsa otomatik sonuçlandırma yapılmaz.
- Haber puanı basit bir kelime sayımıdır.

## Balina takibi

`WhaleWorker.cs`, altı varlıkta seçilmiş Hyperliquid hesaplarını dakikada bir izler ve `[BALİNA]` başlıklı mail gönderir: 50.000 $ üzeri pozisyon açılışı, yarıdan fazla azaltma, kapanış. İlk bakışta zaten açık olan pozisyonlar bildirilmez. Teknik teyit yoktur; 4 saatlik ve günlük trend yalnızca bilgi olarak yazılır.

- **Seçim (90 gün, varlık başına):** en az 10 kapanmış pozisyon, en az 25.000 $ net kâr, ilk 60 ve son 30 gün kârlı, en büyük işlemin payı en fazla %50, ortanca tutma en az 1 saat. Varlık başına en fazla 5 hesap. Uygun hesap yoksa gevşek ölçütle en fazla 2 "DENEYSEL" hesap.
- **Yenileme:** 7 günde bir; listeye giren ve çıkanlar mail ile bildirilir.
- **Sonuçlar:** `~/SignalBot/whale-results.csv` (bildirim anındaki fiyatla takip getirisi). Durum: `~/SignalBot/whale-state.json`.
- Geçmiş başarı geleceği göstermez. Adaylar yalnızca liderlik tablosunun ilk 300 hesabından gelir.
- 90 günden önceden açılmış pozisyon kârları seçimde sayılmaz (zararlar sayılır). İşlem geçmişi tam okunamayan hesap alınmaz.
