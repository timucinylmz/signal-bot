# Hyperliquid Signal Bot

Halka açık piyasa ve haber verisini okuyup sinyal e-postası gönderen bot ve yerel izleme paneli (.NET 10). Emir imzalamaz ve göndermez.

## Marketler

BTC, ETH, `xyz:NVDA`, `xyz:GOLD`, `xyz:ANT` (örnek ayar dosyasındaki liste). `appsettings.json` içindeki `Markets` bölümünden değiştirilir.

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

- Her 15 dakikalık mum kapanışından kısa süre sonra kapanmış mumlar taranır (`ScanEveryMinutes`).
- Her zaman diliminde en az 210 kapanmış mum gerekir (günlük mum istisnası aşağıda).
- Giriş fiyatı, tarama anındaki güncel mark fiyatıdır.
- Açık sinyallerin stop/hedefi yaklaşık dakikada bir Hyperliquid mumlarının en yüksek/en düşük değerinden kontrol edilir. Bot veya Mac kapalı kaldıysa açılınca aradaki mumlar da taranır (3 günden uzun aralıkta 15 dk mumlarla).
- Aynı mumda hem stop hem hedef görülürse STOP sayılır. Mum stop seviyesinin ötesinde açılırsa çıkış fiyatı açılış fiyatıdır.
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
- Hyperliquid erişilemezse BTC ve ETH için Binance Spot yedeği kullanılır; perp fiyatından sapabilir. Stop/hedef kontrolü Hyperliquid dönene kadar bekler.
- Haber puanı basit bir kelime sayımıdır.

## Balina takibi

`WhaleWorker.cs`, beş varlıkta seçilmiş Hyperliquid hesaplarını dakikada bir izler ve `[BALİNA]` başlıklı mail gönderir: 50.000 $ üzeri pozisyon açılışı, yarıdan fazla azaltma, kapanış. İlk bakışta zaten açık olan pozisyonlar bildirilmez. Teknik teyit yoktur; 4 saatlik ve günlük trend yalnızca bilgi olarak yazılır.

- **Seçim (90 gün, varlık başına):** en az 10 kapanmış pozisyon, en az 25.000 $ net kâr, ilk 60 ve son 30 gün kârlı, en büyük işlemin payı en fazla %50, ortanca tutma en az 1 saat. Varlık başına en fazla 5 hesap. Uygun hesap yoksa gevşek ölçütle en fazla 2 "DENEYSEL" hesap.
- **Yenileme:** 7 günde bir; listeye giren ve çıkanlar mail ile bildirilir.
- **Sonuçlar:** `~/SignalBot/whale-results.csv` (bildirim anındaki fiyatla takip getirisi). Durum: `~/SignalBot/whale-state.json`.
- Geçmiş başarı geleceği göstermez. Adaylar yalnızca liderlik tablosunun ilk 300 hesabından gelir.
- 90 günden önceden açılmış pozisyon kârları (ve pozitif funding) seçimde sayılmaz; zararlar ve ödenen funding sayılır. İşlem veya funding geçmişi tam okunamayan hesap alınmaz.
- Balina listesi ve açık bildirilmiş pozisyonlar yerel panelde ve `/api/whales` uç noktasında görünür. `/api/health` mail kuyruğu ve tarama durumunu döndürür.
- `BotWorker` ve `WhaleWorker` tek `HyperliquidClient` (ortak hız limiti, retry-after ve fiyat önbelleği) ile tek `EmailOutboxService` kullanır.

## Testler

```bash
dotnet test tests/HyperliquidSignalBot.Tests/HyperliquidSignalBot.Tests.csproj
```
