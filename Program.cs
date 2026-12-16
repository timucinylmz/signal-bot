using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Net.Mail;
using System.Text.Json;
using System.Xml;
using System.Xml.Linq;

var jsonOptions = new JsonSerializerOptions { PropertyNameCaseInsensitive = true, WriteIndented = true };
var configPath = Path.Combine(AppContext.BaseDirectory, "appsettings.json");
if (!File.Exists(configPath)) configPath = Path.Combine(Environment.CurrentDirectory, "appsettings.json");
if (!File.Exists(configPath)) configPath = Path.Combine(AppContext.BaseDirectory, "appsettings.sample.json");
var config = JsonSerializer.Deserialize<BotConfig>(await File.ReadAllTextAsync(configPath), jsonOptions)
    ?? throw new InvalidOperationException("Cannot read appsettings.json");

var builder = WebApplication.CreateBuilder(args);
builder.WebHost.UseUrls($"http://127.0.0.1:{config.WebPort}");
builder.Services.AddSingleton(config);
builder.Services.AddSingleton<BotStore>();
builder.Services.AddHostedService<BotWorker>();
var app = builder.Build();
app.UseDefaultFiles();
app.UseStaticFiles();
app.MapGet("/api/state", (BotStore store) => Results.Json(store.GetState()));
app.MapGet("/api/health", (BotStore store, BotConfig cfg) => Results.Json(new { status = "ok", readOnly = true, emailConfigured = !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("PERP_BOT_SMTP_PASSWORD")) && !string.IsNullOrWhiteSpace(cfg.Email.From) && !string.IsNullOrWhiteSpace(cfg.Email.To) && !cfg.Email.From.Contains("example.com", StringComparison.OrdinalIgnoreCase) && !cfg.Email.To.Contains("example.com", StringComparison.OrdinalIgnoreCase), updatedAt = store.LastUpdate }));
app.Run();

sealed class BotWorker(BotConfig config, BotStore store, ILogger<BotWorker> logger) : BackgroundService
{
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(20) };
    private readonly JsonSerializerOptions _json = new() { PropertyNameCaseInsensitive = true };
    private readonly HashSet<string> _binanceFallbackMarkets = new(StringComparer.OrdinalIgnoreCase);
    private DateTimeOffset _lastScan = DateTimeOffset.MinValue;
    private DateTimeOffset _lastPricePoll = DateTimeOffset.MinValue;
    private DateTimeOffset _hyperliquidRetryAfter = DateTimeOffset.MinValue;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("HyperliquidSignalBot/0.2 read-only");
        logger.LogInformation("Read-only signal bot started; dashboard http://127.0.0.1:{Port}", config.WebPort);
        foreach (var market in config.Markets) store.EnsureMarket(market);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var now = DateTimeOffset.UtcNow;
                if (now - _lastPricePoll >= TimeSpan.FromSeconds(Math.Clamp(config.LivePricePollSeconds, 5, 60)))
                {
                    await UpdatePricesAsync(stoppingToken);
                    _lastPricePoll = now;
                }
                if (now - _lastScan >= TimeSpan.FromMinutes(Math.Clamp(config.ScanEveryMinutes, 5, 1440)))
                {
                    foreach (var market in config.Markets)
                    {
                        try { await ScanMarketAsync(market, stoppingToken); }
                        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
                        catch (Exception ex) { store.SetStatus(market, $"API tarama hatası: {ex.Message}"); logger.LogWarning(ex, "Scan failed for {Coin}", market.Coin); }
                    }
                    _lastScan = now;
                }
                await Task.Delay(TimeSpan.FromSeconds(2), stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex) { logger.LogError(ex, "Worker iteration failed"); await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken); }
        }
    }

    private async Task UpdatePricesAsync(CancellationToken ct)
    {
        foreach (var dex in config.Markets.Select(m => m.Dex).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (DateTimeOffset.UtcNow < _hyperliquidRetryAfter)
            {
                foreach (var market in config.Markets.Where(m => m.Dex == dex))
                {
                    if (!string.IsNullOrWhiteSpace(market.BinanceSymbol)) await UpdateBinancePriceAsync(market, ct);
                    else store.SetStatus(market, "Hyperliquid API geçici olarak erişilemiyor; bu market için yedek kaynak tanımlı değil.");
                }
                continue;
            }
            try
            {
                using var response = await _http.PostAsJsonAsync(config.HyperliquidInfoUrl, new { type = "allMids", dex }, ct);
                response.EnsureSuccessStatusCode();
                _hyperliquidRetryAfter = DateTimeOffset.MinValue;
                using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
                foreach (var market in config.Markets.Where(m => m.Dex == dex))
                {
                    if (doc.RootElement.TryGetProperty(market.Coin, out var price) &&
                        double.TryParse(price.ToString(), CultureInfo.InvariantCulture, out var value) && value > 0)
                    {
                        if (_binanceFallbackMarkets.Contains(market.Coin) && !string.IsNullOrWhiteSpace(market.BinanceSymbol)) await UpdateBinancePriceAsync(market, ct);
                        else store.UpdatePrice(market.Coin, market.Dex, value, DateTimeOffset.UtcNow, "Hyperliquid");
                    }
                    else store.SetStatus(market, "Fiyat verisi henüz dönmedi; sembol/DEX ayarını kontrol edin.");
                }
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
            {
                _hyperliquidRetryAfter = DateTimeOffset.UtcNow.AddMinutes(5);
                foreach (var market in config.Markets.Where(m => m.Dex == dex))
                {
                    if (!string.IsNullOrWhiteSpace(market.BinanceSymbol))
                    {
                        try { await UpdateBinancePriceAsync(market, ct); }
                        catch (Exception fallbackEx) when (fallbackEx is HttpRequestException or TaskCanceledException)
                        { store.SetStatus(market, $"Hyperliquid ve Binance fiyat API'leri erişilemiyor: {fallbackEx.Message}"); }
                    }
                    else store.SetStatus(market, $"Hyperliquid API erişilemiyor; Binance marketi tanımlı değil: {ex.Message}");
                }
                logger.LogWarning(ex, "Price poll failed for DEX {Dex}; trying Binance fallback where configured", dex);
            }
        }
        await UpdateOpenSignalsAsync(ct);
    }

    private async Task UpdateBinancePriceAsync(MarketConfig market, CancellationToken ct)
    {
        var url = $"{config.BinanceMarketDataUrl.TrimEnd('/')}/api/v3/ticker/price?symbol={Uri.EscapeDataString(market.BinanceSymbol)}";
        using var response = await _http.GetAsync(url, ct); response.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
        var price = N(doc.RootElement, "price");
        if (price > 0)
            store.UpdatePrice(market.Coin, market.Dex, price, DateTimeOffset.UtcNow, "Binance Spot");
    }

    private async Task<MarketData> GetBinanceMarketDataAsync(MarketConfig market, CancellationToken ct)
    {
        var url = $"{config.BinanceMarketDataUrl.TrimEnd('/')}/api/v3/ticker/24hr?symbol={Uri.EscapeDataString(market.BinanceSymbol)}";
        using var response = await _http.GetAsync(url, ct); response.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
        var price = N(doc.RootElement, "lastPrice"); var volume = N(doc.RootElement, "quoteVolume");
        return new MarketData(price, price, null, null, volume, "Binance Spot");
    }

    private async Task<List<Candle>> GetHyperliquidCandlesAsync(MarketConfig market, string interval, DateTimeOffset now, int historyDays, CancellationToken ct)
    {
        var request = new { type = "candleSnapshot", req = new { coin = market.Coin, interval, startTime = now.AddDays(-historyDays).ToUnixTimeMilliseconds(), endTime = now.ToUnixTimeMilliseconds() } };
        using var response = await _http.PostAsJsonAsync(config.HyperliquidInfoUrl, request, ct);
        response.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
        return doc.RootElement.EnumerateArray().Select(e => new Candle(N(e, "o"), N(e, "h"), N(e, "l"), N(e, "c"), N(e, "v"), L(e, "T")))
            .Where(c => c.Close > 0 && c.EndMs <= now.ToUnixTimeMilliseconds()).OrderBy(c => c.EndMs).ToList();
    }

    private async Task<List<Candle>> GetBinanceCandlesAsync(MarketConfig market, string interval, DateTimeOffset now, int historyDays, CancellationToken ct)
    {
        var candles = new List<Candle>();
        var start = now.AddDays(-historyDays).ToUnixTimeMilliseconds();
        var end = now.ToUnixTimeMilliseconds();
        for (var page = 0; page < 10 && start < end; page++)
        {
            var url = $"{config.BinanceMarketDataUrl.TrimEnd('/')}/api/v3/klines?symbol={Uri.EscapeDataString(market.BinanceSymbol)}&interval={Uri.EscapeDataString(interval)}&startTime={start}&endTime={end}&limit=1000";
            using var response = await _http.GetAsync(url, ct); response.EnsureSuccessStatusCode();
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            var batch = doc.RootElement.EnumerateArray().Select(row => new Candle(
                At(row, 1), At(row, 2), At(row, 3), At(row, 4), At(row, 5), row[6].GetInt64()))
                .Where(c => c.Close > 0 && c.EndMs <= end).ToList();
            if (batch.Count == 0) break;
            candles.AddRange(batch);
            start = batch[^1].EndMs + 1;
            if (batch.Count < 1000) break;
        }
        return candles.GroupBy(c => c.EndMs).Select(g => g.First()).OrderBy(c => c.EndMs).ToList();
    }

    private static double At(JsonElement row, int index) => double.TryParse(row[index].ToString(), CultureInfo.InvariantCulture, out var value) ? value : 0;

    private async Task ScanMarketAsync(MarketConfig market, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        var intervals = config.ScanIntervals.Append(config.ChartInterval).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var candlesByInterval = new Dictionary<string, List<Candle>>(StringComparer.OrdinalIgnoreCase);
        var usedBinance = false;
        foreach (var interval in intervals)
        {
            var historyDays = interval switch { "15m" => 30, "1h" => 35, "4h" => 100, "1d" => 420, _ => 30 };
            List<Candle> candles;
            if (now < _hyperliquidRetryAfter && !string.IsNullOrWhiteSpace(market.BinanceSymbol))
            {
                candles = await GetBinanceCandlesAsync(market, interval, now, historyDays, ct);
                usedBinance = true;
                _binanceFallbackMarkets.Add(market.Coin);
                store.SetStatus(market, "Hyperliquid API geçici olarak erişilemiyor; veri Binance Spot yedeğinden.");
            }
            else if (now < _hyperliquidRetryAfter)
            {
                store.SetStatus(market, "Hyperliquid API geçici olarak erişilemiyor; bu market için yedek kaynak tanımlı değil.");
                return;
            }
            else try { candles = await GetHyperliquidCandlesAsync(market, interval, now, historyDays, ct); }
            catch (Exception ex) when (!string.IsNullOrWhiteSpace(market.BinanceSymbol) && ex is (HttpRequestException or TaskCanceledException))
            {
                _hyperliquidRetryAfter = DateTimeOffset.UtcNow.AddMinutes(5);
                logger.LogWarning("Hyperliquid candles unavailable for {Coin}/{Interval}; using Binance spot {Symbol}", market.Coin, interval, market.BinanceSymbol);
                candles = await GetBinanceCandlesAsync(market, interval, now, historyDays, ct);
                usedBinance = true;
                _binanceFallbackMarkets.Add(market.Coin);
                store.SetStatus(market, "Kaynak Binance Spot; Hyperliquid API erişilemiyor.");
            }
            var maxAge = interval switch { "15m" => TimeSpan.FromMinutes(30), "1h" => TimeSpan.FromHours(2), "4h" => TimeSpan.FromHours(8), "1d" => TimeSpan.FromHours(48), _ => TimeSpan.FromHours(2) };
            if (candles.Count < 210 || candles[^1].EndMs < now.Subtract(maxAge).ToUnixTimeMilliseconds())
            {
                store.UpdateAnalysis(market, candlesByInterval.GetValueOrDefault(config.ChartInterval, candles).TakeLast(900).ToList(), new(), $"Bekle: {interval} için 210 kapanmış mum ve güncel veri gerekli.");
                return;
            }
            candlesByInterval[interval] = candles;
        }
        if (!usedBinance) _binanceFallbackMarkets.Remove(market.Coin);
        var technicals = candlesByInterval.ToDictionary(kv => kv.Key, kv => TechnicalAnalysis.Calculate(kv.Value), StringComparer.OrdinalIgnoreCase);
        var chartCandles = candlesByInterval[config.ChartInterval].TakeLast(900).ToList();

        MarketData marketData;
        if (usedBinance)
        {
            await UpdateBinancePriceAsync(market, ct);
            marketData = await GetBinanceMarketDataAsync(market, ct);
        }
        else try
        {
            using var contextResponse = await _http.PostAsJsonAsync(config.HyperliquidInfoUrl, new { type = "metaAndAssetCtxs", dex = market.Dex }, ct);
            contextResponse.EnsureSuccessStatusCode();
            using var contextDoc = JsonDocument.Parse(await contextResponse.Content.ReadAsStringAsync(ct));
            var universe = contextDoc.RootElement[0].GetProperty("universe").EnumerateArray().ToList();
            var index = universe.FindIndex(x => x.GetProperty("name").GetString() == market.Coin);
            if (index < 0) { store.UpdateAnalysis(market, chartCandles, technicals, "Market bu DEX'te bulunamadı."); return; }
            var ctx = contextDoc.RootElement[1][index];
            marketData = new MarketData(N(ctx, "markPx"), N(ctx, "oraclePx"), N(ctx, "funding"), N(ctx, "premium"), N(ctx, "dayNtlVlm"), "Hyperliquid");
        }
        catch (Exception ex) when (!string.IsNullOrWhiteSpace(market.BinanceSymbol) && ex is (HttpRequestException or TaskCanceledException))
        { _hyperliquidRetryAfter = DateTimeOffset.UtcNow.AddMinutes(5); _binanceFallbackMarkets.Add(market.Coin); marketData = await GetBinanceMarketDataAsync(market, ct); await UpdateBinancePriceAsync(market, ct); logger.LogWarning("Using Binance spot stats for {Coin}: {Reason}", market.Coin, ex.Message); }
        var news = await ReadNewsAsync(market, ct);
        var open = store.GetOpenSignal(market.Coin);
        var reason = Explain(technicals, marketData, news);
        store.UpdateAnalysis(market, chartCandles, technicals, reason, marketData, news);

        if (open is not null || store.IsCoolingDown(market.Coin, now)) return;
        var direction = TechnicalAnalysis.GetConfirmedCross(technicals, config, marketData, news);
        if (direction is null) return;
        var trigger = technicals["15m"];
        var last = trigger.Close;
        var risk = trigger.Atr * config.StopAtrMultiple;
        if (risk <= 0 || risk / last > config.MaxStopDistancePct) return;
        var stop = direction == "LONG" ? last - risk : last + risk;
        var target = direction == "LONG" ? last + risk * config.RiskRewardRatio : last - risk * config.RiskRewardRatio;
        var signal = new SignalRecord(Guid.NewGuid().ToString("N"), market.Coin, market.Dex, direction, last, stop, target,
            now, trigger.Rsi, trigger.Ema20, trigger.Ema50, trigger.Macd, trigger.MacdSignal,
            marketData.Mark, "ACTIVE", null, null, news.Headlines);
        store.AddSignal(signal, chartCandles, technicals, marketData, news, reason);
        if (IsEmailReady(config.Email)) await SendEmailAsync(config.Email, $"[Perp sinyal] {market.Coin} {direction}", signal, marketData, news, reason);
        else logger.LogWarning("Signal for {Coin} saved locally; email is not configured yet.", market.Coin);
        logger.LogInformation("Created {Direction} signal for {Coin} at {Entry}", direction, market.Coin, last);
    }

    private async Task UpdateOpenSignalsAsync(CancellationToken ct)
    {
        var state = store.GetState();
        foreach (var view in state.Markets)
        {
            var price = view.Price;
            if (price is null) continue;
            foreach (var signal in view.Signals.Where(s => s.Status == "ACTIVE"))
            {
                var targetHit = signal.Direction == "LONG" ? price >= signal.Target : price <= signal.Target;
                var stopHit = signal.Direction == "LONG" ? price <= signal.Stop : price >= signal.Stop;
                if (targetHit || stopHit)
                {
                    var result = targetHit && stopHit ? "STOP (intrabar ambiguity)" : targetHit ? "TARGET" : "STOP";
                    store.CloseSignal(signal.Id, result, price.Value, DateTimeOffset.UtcNow);
                    logger.LogInformation("Signal {SignalId} closed as {Result}", signal.Id, result);
                }
            }
        }
        await Task.CompletedTask;
    }

    private async Task<NewsView> ReadNewsAsync(MarketConfig market, CancellationToken ct)
    {
        try
        {
            var url = config.NewsRssUrlTemplate.Replace("{query}", Uri.EscapeDataString(market.NewsQuery));
            using var response = await _http.GetAsync(url, ct); response.EnsureSuccessStatusCode();
            var doc = XDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            var rows = doc.Descendants("item").Select(x => new NewsHeadline((string?)x.Element("title") ?? "",
                (string?)x.Element("source") ?? "News RSS", DateTimeOffset.TryParse((string?)x.Element("pubDate"), out var date) ? date : DateTimeOffset.UtcNow))
                .Where(x => x.Date >= DateTimeOffset.UtcNow.AddHours(-config.NewsLookbackHours)).OrderByDescending(x => x.Date).Take(8).ToList();
            var text = string.Join(" ", rows.Select(x => x.Title)).ToLowerInvariant();
            var negatives = new[] { "hack", "exploit", "fraud", "bankruptcy", "lawsuit", "probe", "ban", "misses estimates", "cuts guidance", "outflows", "suspends" };
            var positives = new[] { "approved", "approval", "beats estimates", "raises guidance", "upgrade", "inflows", "record revenue" };
            var score = positives.Count(k => text.Contains(k)) - negatives.Count(k => text.Contains(k));
            return new NewsView(Math.Clamp(score, -2, 2), rows, null);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or XmlException)
        { return new NewsView(0, [], $"Haber kaynağı erişilemedi: {ex.Message}"); }
    }

    private static string Explain(Dictionary<string, TechnicalSnapshot> t, MarketData m, NewsView n) =>
        $"15dk RSI {t["15m"].Rsi:F1}; EMA/MACD 1s-4s-1g teyitli; funding {(m.Funding is null ? "n/a" : m.Funding.Value.ToString("P4", CultureInfo.InvariantCulture))}; kaynak {m.Source}; haber {n.Score:+#;-#;0}";

    private static async Task SendEmailAsync(EmailConfig email, string subject, SignalRecord signal, MarketData market, NewsView news, string timeframeSummary)
    {
        var password = Environment.GetEnvironmentVariable("PERP_BOT_SMTP_PASSWORD");
        if (string.IsNullOrWhiteSpace(password)) throw new InvalidOperationException("PERP_BOT_SMTP_PASSWORD not set; signal saved locally but email not sent.");
        var headlines = string.Join("\n", news.Headlines.Take(5).Select(h => $"• {h.Date:u} {h.Title} — {h.Source}"));
        var body = $"{signal.Coin} ({signal.Dex}) {signal.Direction}\nUTC: {signal.CreatedAt:u}\n" +
                   $"Entry: {signal.Entry:G10}\nStop: {signal.Stop:G10}\nTarget: {signal.Target:G10}\n" +
                   $"RSI: {signal.Rsi:F1}; EMA20/50: {signal.Ema20:G10}/{signal.Ema50:G10}; MACD/signal: {signal.Macd:G10}/{signal.MacdSignal:G10}\n" +
                   $"Data source: {market.Source}; mark: {market.Mark:G10}; oracle: {market.Oracle:G10}; funding: {market.Funding:P5}; premium: {market.Premium:P4}\n" +
                   $"News score: {news.Score}\nTimeframe confluence: {timeframeSummary}\n{headlines}\n\nEmir gönderilmedi. Bu sinyal bir hipotezdir; kayıp riski vardır.";
        using var message = new MailMessage(email.From, email.To, subject, body);
        using var smtp = new SmtpClient(email.Host, email.Port) { EnableSsl = email.EnableSsl, Credentials = new NetworkCredential(email.From, password) };
        await smtp.SendMailAsync(message);
    }

    private static bool IsEmailReady(EmailConfig email) =>
        !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("PERP_BOT_SMTP_PASSWORD")) &&
        !string.IsNullOrWhiteSpace(email.From) && !string.IsNullOrWhiteSpace(email.To) &&
        !email.From.Contains("example.com", StringComparison.OrdinalIgnoreCase) &&
        !email.To.Contains("example.com", StringComparison.OrdinalIgnoreCase);

    private static double N(JsonElement e, string key) => e.TryGetProperty(key, out var v) && double.TryParse(v.ToString(), CultureInfo.InvariantCulture, out var n) ? n : 0;
    private static long L(JsonElement e, string key) => e.TryGetProperty(key, out var v) && long.TryParse(v.ToString(), CultureInfo.InvariantCulture, out var n) ? n : 0;
}

static class TechnicalAnalysis
{
    public static TechnicalSnapshot Calculate(IReadOnlyList<Candle> candles)
    {
        var close = candles.Select(c => c.Close).ToArray();
        var ema20 = EmaSeries(close, 20); var ema50 = EmaSeries(close, 50);
        var macdLine = ema12Minus26(close); var signalLine = EmaSeries(macdLine, 9);
        var rsi = RsiSeries(close, 14);
        var tr = new double[close.Length];
        for (var j = 1; j < close.Length; j++) tr[j] = Math.Max(candles[j].High - candles[j].Low, Math.Max(Math.Abs(candles[j].High - close[j - 1]), Math.Abs(candles[j].Low - close[j - 1])));
        var atr = EmaSeries(tr, 14)[^1];
        var i = close.Length - 1;
        return new TechnicalSnapshot(ema20[i], ema50[i], rsi[i], macdLine[i], signalLine[i], macdLine[i] - signalLine[i],
            macdLine[i - 1] - signalLine[i - 1], atr, close[i]);
    }

    public static string? GetConfirmedCross(Dictionary<string, TechnicalSnapshot> timeframes, BotConfig c, MarketData m, NewsView news)
    {
        if (!timeframes.TryGetValue("15m", out var trigger) || !timeframes.ContainsKey("1h") || !timeframes.ContainsKey("4h") || !timeframes.ContainsKey("1d")) return null;
        if (m.DayNotional < c.Min24hNotionalUsd || Math.Abs(m.Mark / Math.Max(m.Oracle, 1e-12) - 1) > c.MaxMarkOracleSpreadPct || news.Score <= -2) return null;
        var longCross = trigger.Close > trigger.Ema50 && trigger.Ema20 > trigger.Ema50 && trigger.Rsi >= c.LongRsiMin && trigger.Rsi <= c.LongRsiMax && trigger.Macd > trigger.MacdSignal && trigger.PreviousHistogram <= 0 && trigger.Histogram > 0;
        var shortCross = trigger.Close < trigger.Ema50 && trigger.Ema20 < trigger.Ema50 && trigger.Rsi >= c.ShortRsiMin && trigger.Rsi <= c.ShortRsiMax && trigger.Macd < trigger.MacdSignal && trigger.PreviousHistogram >= 0 && trigger.Histogram < 0;
        var confirmsLong = new[] { "1h", "4h", "1d" }.All(key => { var t = timeframes[key]; return t.Close > t.Ema50 && t.Ema20 > t.Ema50 && t.Macd > t.MacdSignal && t.Rsi > 50 && t.Rsi < 80; });
        var confirmsShort = new[] { "1h", "4h", "1d" }.All(key => { var t = timeframes[key]; return t.Close < t.Ema50 && t.Ema20 < t.Ema50 && t.Macd < t.MacdSignal && t.Rsi < 50 && t.Rsi > 20; });
        if (longCross && confirmsLong && news.Score >= 0) return "LONG";
        if (shortCross && confirmsShort && news.Score <= 0) return "SHORT";
        return null;
    }

    private static double[] EmaSeries(double[] values, int period)
    {
        var output = new double[values.Length]; var k = 2d / (period + 1); output[0] = values[0];
        for (var i = 1; i < values.Length; i++) output[i] = values[i] * k + output[i - 1] * (1 - k);
        return output;
    }
    private static double[] ema12Minus26(double[] values)
    { var a = EmaSeries(values, 12); var b = EmaSeries(values, 26); return a.Zip(b, (x, y) => x - y).ToArray(); }
    private static double[] RsiSeries(double[] close, int period)
    {
        var result = new double[close.Length]; var gain = 0d; var loss = 0d;
        for (var i = 1; i <= period; i++) { var d = close[i] - close[i - 1]; gain += Math.Max(d, 0); loss += Math.Max(-d, 0); }
        gain /= period; loss /= period; result[period] = loss == 0 ? 100 : 100 - 100 / (1 + gain / loss);
        for (var i = period + 1; i < close.Length; i++)
        { var d = close[i] - close[i - 1]; gain = (gain * (period - 1) + Math.Max(d, 0)) / period; loss = (loss * (period - 1) + Math.Max(-d, 0)) / period; result[i] = loss == 0 ? 100 : 100 - 100 / (1 + gain / loss); }
        for (var i = 0; i < period; i++) result[i] = result[period];
        return result;
    }
}

sealed class BotStore
{
    private readonly object _gate = new();
    private readonly Dictionary<string, MarketView> _markets = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, DateTimeOffset> _cooldowns = new(StringComparer.OrdinalIgnoreCase);
    private readonly string _historyPath = Path.Combine(AppContext.BaseDirectory, "signal-history.json");
    public DateTimeOffset LastUpdate { get; private set; } = DateTimeOffset.UtcNow;
    public BotStore()
    {
        if (!File.Exists(_historyPath)) return;
        try
        {
            foreach (var s in JsonSerializer.Deserialize<List<SignalRecord>>(File.ReadAllText(_historyPath)) ?? [])
            {
                GetMarket(s.Coin, s.Dex).Signals.Add(s);
                if (s.ClosedAt is { } closed && closed.AddHours(24) > DateTimeOffset.UtcNow) _cooldowns[s.Coin] = closed.AddHours(24);
            }
        }
        catch { }
    }
    public void EnsureMarket(MarketConfig market) { lock (_gate) GetMarket(market.Coin, market.Dex).TradingViewSymbol = market.TradingViewSymbol; }
    public void SetStatus(MarketConfig market, string reason) { lock (_gate) { var m = GetMarket(market.Coin, market.Dex); m.Reason = reason; m.UpdatedAt = DateTimeOffset.UtcNow; LastUpdate = m.UpdatedAt; } }
    public DashboardState GetState() { lock (_gate) return new DashboardState(LastUpdate, _markets.Values.Select(Clone).ToList()); }
    public void UpdatePrice(string coin, string dex, double price, DateTimeOffset at, string source) { lock (_gate) { var m = GetMarket(coin, dex); m.Price = price; m.PriceSource = source; m.PriceUpdatedAt = at; LastUpdate = at; } }
    public void UpdateAnalysis(MarketConfig market, List<Candle> candles, Dictionary<string, TechnicalSnapshot>? technicals, string reason, MarketData? data = null, NewsView? news = null)
    { lock (_gate) { var m = GetMarket(market.Coin, market.Dex); m.Candles = candles; m.Technicals = technicals; m.Reason = reason; m.MarketData = data ?? m.MarketData; m.News = news ?? m.News; m.UpdatedAt = DateTimeOffset.UtcNow; LastUpdate = m.UpdatedAt; } }
    public SignalRecord? GetOpenSignal(string coin) { lock (_gate) return _markets.Values.SelectMany(m => m.Signals).LastOrDefault(s => s.Coin == coin && s.Status == "ACTIVE"); }
    public bool IsCoolingDown(string coin, DateTimeOffset now) { lock (_gate) return _cooldowns.TryGetValue(coin, out var until) && now < until; }
    public void AddSignal(SignalRecord signal, List<Candle> candles, Dictionary<string, TechnicalSnapshot> technicals, MarketData data, NewsView news, string reason)
    { lock (_gate) { var m = GetMarket(signal.Coin, signal.Dex); m.Signals.Add(signal); m.Candles = candles; m.Technicals = technicals; m.MarketData = data; m.News = news; m.Reason = reason; m.UpdatedAt = DateTimeOffset.UtcNow; LastUpdate = m.UpdatedAt; Save(); } }
    public void CloseSignal(string id, string result, double price, DateTimeOffset at)
    { lock (_gate) { foreach (var m in _markets.Values) { var i = m.Signals.FindIndex(s => s.Id == id && s.Status == "ACTIVE"); if (i < 0) continue; m.Signals[i] = m.Signals[i] with { Status = result, ExitPrice = price, ClosedAt = at }; _cooldowns[m.Coin] = at.AddHours(24); Save(); break; } } }
    private MarketView GetMarket(string coin, string dex) { if (!_markets.TryGetValue(coin, out var m)) _markets[coin] = m = new MarketView(coin, dex); return m; }
    private void Save() { try { File.WriteAllText(_historyPath, JsonSerializer.Serialize(_markets.Values.SelectMany(m => m.Signals).ToList())); } catch { } }
    private static MarketView Clone(MarketView m) => m with { Candles = m.Candles.ToList(), Signals = m.Signals.ToList() };
}

static class Extensions { public static int FindIndex<T>(this List<T> list, Predicate<T> p) { for (var i = 0; i < list.Count; i++) if (p(list[i])) return i; return -1; } }

sealed class BotConfig
{
    public string HyperliquidInfoUrl { get; set; } = "https://api.hyperliquid.xyz/info"; public string BinanceMarketDataUrl { get; set; } = "https://data-api.binance.vision";
    public int WebPort { get; set; } = 5080; public int ScanEveryMinutes { get; set; } = 15; public int LivePricePollSeconds { get; set; } = 10;
    public string[] ScanIntervals { get; set; } = ["15m", "1h", "4h", "1d"]; public string ChartInterval { get; set; } = "1h"; public double Min24hNotionalUsd { get; set; } = 1_000_000;
    public double MaxStopDistancePct { get; set; } = 0.04; public double StopAtrMultiple { get; set; } = 1.5; public double RiskRewardRatio { get; set; } = 2;
    public double MaxMarkOracleSpreadPct { get; set; } = 0.01; public double LongRsiMin { get; set; } = 52; public double LongRsiMax { get; set; } = 68;
    public double ShortRsiMin { get; set; } = 32; public double ShortRsiMax { get; set; } = 48; public int NewsLookbackHours { get; set; } = 12;
    public string NewsRssUrlTemplate { get; set; } = "https://news.google.com/rss/search?q={query}%20when:1d&hl=en-US&gl=US&ceid=US:en";
    public EmailConfig Email { get; set; } = new(); public List<MarketConfig> Markets { get; set; } = [];
}
sealed class EmailConfig { public string Host { get; set; } = "smtp.gmail.com"; public int Port { get; set; } = 587; public bool EnableSsl { get; set; } = true; public string From { get; set; } = ""; public string To { get; set; } = ""; }
sealed class MarketConfig { public string Coin { get; set; } = ""; public string Dex { get; set; } = ""; public string NewsQuery { get; set; } = ""; public string BinanceSymbol { get; set; } = ""; public string TradingViewSymbol { get; set; } = ""; }
record Candle(double Open, double High, double Low, double Close, double Volume, long EndMs);
record MarketData(double Mark, double Oracle, double? Funding, double? Premium, double DayNotional, string Source);
record NewsHeadline(string Title, string Source, DateTimeOffset Date);
record NewsView(int Score, List<NewsHeadline> Headlines, string? Error);
record TechnicalSnapshot(double Ema20, double Ema50, double Rsi, double Macd, double MacdSignal, double Histogram, double PreviousHistogram, double Atr, double Close);
record SignalRecord(string Id, string Coin, string Dex, string Direction, double Entry, double Stop, double Target, DateTimeOffset CreatedAt, double Rsi, double Ema20, double Ema50, double Macd, double MacdSignal, double MarkAtEntry, string Status, double? ExitPrice, DateTimeOffset? ClosedAt, List<NewsHeadline> Headlines);
record DashboardState(DateTimeOffset UpdatedAt, List<MarketView> Markets);
record MarketView(string Coin, string Dex)
{
    public string TradingViewSymbol { get; set; } = "";
    public double? Price { get; set; } public string PriceSource { get; set; } = "—"; public DateTimeOffset? PriceUpdatedAt { get; set; } public DateTimeOffset UpdatedAt { get; set; }
    public List<Candle> Candles { get; set; } = []; public List<SignalRecord> Signals { get; set; } = [];
    public Dictionary<string, TechnicalSnapshot>? Technicals { get; set; } public MarketData? MarketData { get; set; } public NewsView? News { get; set; } public string Reason { get; set; } = "Başlangıç verisi bekleniyor.";
}
