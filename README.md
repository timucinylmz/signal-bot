# Hyperliquid Signal Bot

.NET 10 üzerinde çalışan, halka açık piyasa ve haber verisi okuyup sinyal e-postası gönderen bot ve yerel izleme paneli. Emir imzalamaz ve göndermez.

## macOS kurulumu

[.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0) kurulu olmalı. Gmail için bir uygulama parolası gerekir. Proje klasöründe:

```bash
bash setup-email-mac.sh        # adresleri sorar, parolayı Anahtar Zinciri'ne kaydeder, test maili gönderir
bash install-mac-autostart.sh  # derler, ~/SignalBot klasörüne kurar, oturum açılışında başlatır
```

Panel: `http://127.0.0.1:5080`. Kod veya ayar değişince `install-mac-autostart.sh` tekrar çalıştırılır. Mac uyurken tarama ve stop/hedef takibi yapılmaz.

```bash
tail -n 30 ~/SignalBot/logs/bot-runtime.log                 # kayıtlar
launchctl bootout gui/$(id -u)/com.signalbot                # durdur (sonraki oturumda yine başlar)
rm ~/Library/LaunchAgents/com.signalbot.plist               # otomatik başlatmayı kaldır
```

## Windows

`setup-email.cmd`, `run-bot.ps1` ve `install-startup-shortcut.ps1` Windows içindir.

## Strateji

`appsettings.json` içindeki `"Strategy"` ile seçilir.

**`trend` (varsayılan, deneme aşamasında):** 4 saat ve 1 gün EMA20/50 aynı yönde; 15 dk MACD kesişimi son 4 kapanmış mum içinde; 15 dk fiyat/EMA ve RSI filtresi; stop 4 ATR, hedef 3R, bekleme 4 saat. Haber ve balina hesap akışı sinyali engellemez, yalnızca mailde ve kayıtta görünür.

**`classic`:** 15 dk MACD kesişimi veya momentum devamı ya da aşırı alım/satım dönüşü (mum formasyonu, Fibonacci); en az bir üst zaman diliminden teyit; haber filtresi ve balina hesap akışı teyidi zorunlu.

İki modda da hacim, mark-oracle farkı ve ATR stop mesafesi filtreleri uygulanır.

## Kayıtlar ve sınırlar

- Kapanan sinyaller `~/SignalBot/signal-results.csv` dosyasına yazılır (komisyon hariç).
- Gönderilemeyen e-postalar 6 saat boyunca tekrar denenir.
- `trend` stratejisinin geçmiş veride kanıtlanmış bir üstünlüğü yoktur. Sinyaller varsayımsaldır; ücret, kayma, funding ve fiyat boşlukları modellenmez.
- Binance Spot yedeği yalnızca BTC ve ETH içindir; perp fiyatından sapabilir.
- `appsettings.json`, parola, kayıtlar ve sinyal geçmişi Git dışında tutulur.

## Yeni listelenen marketler

210 gunluk mum yoksa (or. `xyz:ANT`) `trend` modu gunluk teyidi atlar ve sinyali "DENEYSEL" olarak isaretler (`trend-short`). Yaklasik 7 haftalik veriyle denendi; kanit sayilmaz.
