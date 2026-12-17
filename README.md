# Hyperliquid Signal Bot

Windows 11 için .NET 10 LTS üzerinde çalışan, Hyperliquid'den halka açık piyasa verisi okuyan ve sinyal e-postası gönderen bot. Yerel izleme paneli `http://127.0.0.1:5080` adresindedir. Emir imzalama/gönderme yoktur.

## SDK ve derleme

Microsoft .NET SDK 10.0.405 bu çalışma alanında `.tools/dotnet` içine kuruldu. Proje kökünden derleyin:

```powershell
& .\.tools\dotnet\dotnet.exe --version
& .\.tools\dotnet\dotnet.exe build .\outputs\HyperliquidSignalBot\HyperliquidSignalBot.csproj -c Release
```

## E-posta ve bot

E-posta kurulum penceresini açmak için `setup-email.cmd` dosyasına çift tıklayın. Gönderen (`From`), alıcı (`To`) ve Gmail uygulama parolası ayrı ayrı istenir. E-posta adresleri yerel `appsettings.json` dosyasına yazılır; parola DPAPI ile şifrelenerek `smtp-password.dpapi` dosyasına kaydedilir ve yalnızca aynı Windows hesabında açılır. Normal Gmail hesap parolanızı kullanmayın. Gerçek `appsettings.json` ve parola dosyası Git dışında tutulur; GitHub'a yalnızca örnek ayar dosyası yüklenir.

`run-bot.ps1` botu başlatır. Uygulama günlükleri `logs/bot-runtime.log` dosyasına yazılır; günlük dosyası 5 MB sınırında döndürülür ve en fazla 3 eski kopya tutulur. Sinyal geçmişinde en yeni 2.000 kayıt saklanır. Uzak API yanıtları 8 MB ile sınırlandırılmıştır. Panel aynı bilgisayardaki tarayıcıdan `http://127.0.0.1:5080` adresinde açılır.

## Otomatik başlatma ve uyku

`install-startup-shortcut.ps1` kullanıcı Başlangıç klasörüne kısayol koyar. Bot Windows açıldıktan ve kullanıcı oturum açtıktan sonra başlar; oturum açıkken uykuya girip uyanınca çalışmaya devam eder. Uyku sırasında tarama yapılmaz. Bot süreci kapanırsa `run-bot.ps1` 60 saniye sonra yeniden başlatır. Oturum kapatılırsa veya Windows kapanırsa bot durur ve sonraki oturum açılışında yeniden başlar. Kısayol aynı Windows hesabında çalışır ki DPAPI parola dosyasını çözebilsin. `run-bot.ps1` öncelikle güncel `runtime` klasöründeki DLL'i başlatır.

## Zaman dilimleri ve sinyal filtresi

Her 15 dakikada bir 15 dakika, 1 saat, 4 saat ve 1 günlük **kapanmış** mumlar incelenir. 15 dakikalık MACD(12,26,9) kesişimi gerekir; RSI(14), EMA20/50 ve MACD yönü diğer üç zaman diliminde aynı trendi teyit etmelidir. Ek olarak asgari hacim, mark-oracle farkı, negatif haber başlığı ve ATR stop mesafesi filtreleri uygulanır. Açık sinyal varken yenisi üretilmez; kapanıştan sonra 24 saat beklenir. Stop 1.5 ATR, hedef varsayılan 2R'dir.

Teknik sinyal adayı oluştuğunda ayrıca Hyperliquid aylık liderlik tablosundan kârlı hesaplar seçilir: aylık PnL sıralamasındaki ilk 15 ve aylık hacim sıralamasındaki ilk 15 hesap (aynı adresler tekilleştirilir). Bu hesapların son 60 dakikadaki fill'leri okunur; yalnızca yeni açılışlar sayılır, pencere içinde kapatılan kısım düşülür. En az 3 hesapta en az 25.000 USD net yeni pozisyon ve en az %67 yön birliği aranır. Trader yönü teknik sinyalle çelişirse veya veri alınamazsa sinyal üretilmez. Bu ayarlar `appsettings.json` içinde değiştirilebilir.

Liderlik tablosu, Hyperliquid'in `/info` için belgelenmiş bir isteği değil, ayrı bir herkese açık JSON kaynağıdır. Kaynak biçimi değişebilir; bot bu veri yokken risk önceliği nedeniyle sinyali durdurur. Fills için `/info` `userFillsByTime` kullanılır. Bu akış trader'ları kopyalamaz; geçmiş aylık performans gelecek performans garantisi değildir.

Fiyat grafiği TradingView'in gömülü grafiğini kullanır; seçili marketin perpetual sözleşmesini varsayılan olarak 1 saatlik ve son 1 aylık görünümde açar. 15 dk, 1 sa, 4 sa ve 1 gün aralıkları grafiğin üst araç çubuğundan seçilebilir. TradingView'e erişilemediğinde API'den gelen mumlarla yerel mum grafiği gösterilir; hisse/altın için bu yedek mum verisi yoksa TradingView'de açma bağlantısı görünür. Gösterge değerleri Türkçe sayı biçiminde iki ondalık basamakla görüntülenir.

TradingView sembolleri BTC/ETH için Hyperliquid perpetual feed'ini, NVDA/MSFT/GOLD için Trade[XYZ] HIP-3 perpetual feed'ini kullanır. TradingView grafiği görsel veri kaynağıdır; botun RSI/EMA/MACD hesapları ve e-posta sinyalleri aşağıdaki backend piyasa API'sinden hesaplanır.

## Veri kaynağı yedeği

`BTC` ve `ETH` için Hyperliquid veri isteği başarısız olursa kod Binance'in herkese açık **Spot** piyasa verisine geçer (`data-api.binance.vision`). Kaynak panelde ve sinyal e-postasında belirtilir; bu durumda Binance verisinde funding/mark bilgisi yoktur ve Spot fiyatı Hyperliquid perp giriş fiyatından sapabilir. Bu nedenle yedek kaynakla hesaplanan seviyeleri perp için bire bir emir fiyatı saymayın. Hisse ve altın HIP-3 marketlerinde Binance karşılığı ayarlı değildir; onlar Hyperliquid verisi gerektirir.

Sinyal sonuç takibi fiyatın sanal stop/hedefe ulaşmasına göre yapılır; gerçek fill değildir. Ücret, kayma, funding, büyüklük ve fiyat boşlukları tam modellenmez. Haber puanı Google News RSS başlıklarında basit anahtar kelime sayımıdır; finansallar, token ekonomisi ve zincir üstü veri analizi henüz yoktur. Hiçbir filtre kayıp engelleme garantisi vermez.
