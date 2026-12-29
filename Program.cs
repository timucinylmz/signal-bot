using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Net.Mail;
using System.Text.Json;
using System.Text.RegularExpressions;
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
builder.Logging.ClearProviders();
builder.Logging.AddProvider(new RollingFileLoggerProvider(Path.Combine(Environment.CurrentDirectory, "logs", "bot-runtime.log")));
builder.Services.AddSingleton(config);
builder.Services.AddSingleton<BotStore>();
builder.Services.AddHostedService<BotWorker>();
builder.Services.AddHostedService<WhaleWorker>();
var app = builder.Build();
app.Use(async (context, next) =>
{
    if (context.Request.Path.StartsWithSegments("/api"))
    {
        var requestHost = context.Request.Host;
        var isLocalHost = (requestHost.Host.Equals("127.0.0.1", StringComparison.OrdinalIgnoreCase) ||
                           requestHost.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase)) &&
                          requestHost.Port == config.WebPort;
        var origin = context.Request.Headers.Origin.ToString();
        var isLocalOrigin = string.IsNullOrEmpty(origin) ||
                            Uri.TryCreate(origin, UriKind.Absolute, out var originUri) &&
                            originUri.Scheme == Uri.UriSchemeHttp &&
                            (originUri.Host.Equals("127.0.0.1", StringComparison.OrdinalIgnoreCase) ||
                             originUri.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase)) &&
                            originUri.Port == config.WebPort;

        if (!isLocalHost || !isLocalOrigin)
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }
    }

    await next();
});
app.UseDefaultFiles();
app.UseStaticFiles();
app.MapGet("/api/state", (BotStore store) => Results.Json(store.GetState()));
app.MapGet("/api/health", (BotStore store, BotConfig cfg) => Results.Json(new { status = "ok", readOnly = true, emailConfigured = !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("PERP_BOT_SMTP_PASSWORD")) && !string.IsNullOrWhiteSpace(cfg.Email.From) && !string.IsNullOrWhiteSpace(cfg.Email.To) && !cfg.Email.From.Contains("example.com", StringComparison.OrdinalIgnoreCase) && !cfg.Email.To.Contains("example.com", StringComparison.OrdinalIgnoreCase), updatedAt = store.LastUpdate }));
app.Run();

sealed class BotWorker(BotConfig config, BotStore store, ILogger<BotWorker> logger) : BackgroundService
{
    private readonly HttpClient _http = new()
    {
        Timeout = TimeSpan.FromSeconds(20),
        MaxResponseContentBufferSize = 8 * 1024 * 1024
    };
    private readonly JsonSerializerOptions _json = new() { PropertyNameCaseInsensitive = true };
    private readonly HashSet<string> _binanceFallbackMarkets = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _traderRequestSlots = new(4, 4);
    private List<LeaderAccount>? _leaderAccounts;
    private DateTimeOffset _leadersLoadedAt = DateTimeOffset.MinValue;
    private readonly Dictionary<string, (DateTimeOffset At, List<LeaderAccount> Accounts)> _whaleAccountsByMarket = new(StringComparer.OrdinalIgnoreCase);
    private DateTimeOffset _lastScan = DateTimeOffset.MinValue;
    private DateTimeOffset _lastExitCheck = DateTimeOffset.MinValue;
    private readonly Dictionary<string, long> _checkedUntil = new();
    private DateTimeOffset _lastPricePoll = DateTimeOffset.MinValue;
    private DateTimeOffset _hyperliquidRetryAfter = DateTimeOffset.MinValue;
    private readonly List<PendingEmail> _outbox = LoadOutbox();

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("HyperliquidSignalBot/0.2 read-only");
        logger.LogInformation("Read-only signal bot started; dashboard http://127.0.0.1:{Port}", config.WebPort);
        foreach (var market in config.Markets) store.EnsureMarket(market);
        var mailLoop = EmailLoopAsync(stoppingToken);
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
                var bucketSeconds = Math.Clamp(config.ScanEveryMinutes, 5, 1440) * 60L;
                if ((now.ToUnixTimeSeconds() - 15) / bucketSeconds != (_lastScan.ToUnixTimeSeconds() - 15) / bucketSeconds)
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
        await mailLoop;
    }

    private async Task EmailLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try { await FlushEmailOutboxAsync(ct); await Task.Delay(TimeSpan.FromSeconds(2), ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (Exception ex) { logger.LogError(ex, "E-mail loop failed"); try { await Task.Delay(TimeSpan.FromSeconds(30), ct); } catch (OperationCanceledException) { break; } }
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
                    if (!string.IsNullOrWhiteSpace(market.BinanceSymbol))
                    {
                        try { await UpdateBinancePriceAsync(market, ct); }
                        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
                        { store.SetStatus(market, $"Hyperliquid ve Binance fiyat verisi şu anda erişilemiyor: {ex.Message}"); }
                    }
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

    // Keep a small safety margin so the exchange cannot return a candle that is still closing.
    private static long ClosedCandleCutoffMs(DateTimeOffset now) => now.AddSeconds(-2).ToUnixTimeMilliseconds();

    private async Task<List<Candle>> GetHyperliquidCandlesAsync(MarketConfig market, string interval, DateTimeOffset now, int historyDays, CancellationToken ct) =>
        await GetHyperliquidCandlesRangeAsync(market.Coin, interval,
            now.AddDays(-historyDays).ToUnixTimeMilliseconds(), ClosedCandleCutoffMs(now), ct);

    private async Task<List<Candle>> GetHyperliquidCandlesRangeAsync(string coin, string interval, long startTime, long endTime, CancellationToken ct)
    {
        var request = new { type = "candleSnapshot", req = new { coin, interval, startTime, endTime } };
        using var response = await _http.PostAsJsonAsync(config.HyperliquidInfoUrl, request, ct);
        response.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
        return doc.RootElement.EnumerateArray()
            .Select(e => new Candle(N(e, "o"), N(e, "h"), N(e, "l"), N(e, "c"), N(e, "v"), L(e, "t"), L(e, "T")))
            .Where(c => c.Close > 0 && c.High > 0 && c.Low > 0 && c.StartMs > 0 && c.EndMs >= c.StartMs && c.EndMs <= endTime)
            .DistinctBy(c => c.StartMs).OrderBy(c => c.StartMs).ToList();
    }

    private Task<List<Candle>> GetBinanceCandlesAsync(MarketConfig market, string interval, DateTimeOffset now, int historyDays, CancellationToken ct) =>
        GetBinanceCandlesRangeAsync(market, interval, now.AddDays(-historyDays).ToUnixTimeMilliseconds(), ClosedCandleCutoffMs(now), ct);

    private async Task<List<Candle>> GetBinanceCandlesRangeAsync(MarketConfig market, string interval, long startTime, long endTime, CancellationToken ct)
    {
        var candles = new List<Candle>();
        var pageStart = startTime;
        for (var page = 0; page < 10 && pageStart < endTime; page++)
        {
            var url = $"{config.BinanceMarketDataUrl.TrimEnd('/')}/api/v3/klines?symbol={Uri.EscapeDataString(market.BinanceSymbol)}&interval={Uri.EscapeDataString(interval)}&startTime={pageStart}&endTime={endTime}&limit=1000";
            using var response = await _http.GetAsync(url, ct); response.EnsureSuccessStatusCode();
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            var batch = doc.RootElement.EnumerateArray().Select(row => new Candle(
                At(row, 1), At(row, 2), At(row, 3), At(row, 4), At(row, 5), row[0].GetInt64(), row[6].GetInt64()))
                .Where(c => c.Close > 0 && c.High > 0 && c.Low > 0 && c.StartMs >= startTime && c.EndMs >= c.StartMs && c.EndMs <= endTime).ToList();
            if (batch.Count == 0) break;
            candles.AddRange(batch);
            pageStart = batch[^1].EndMs + 1;
            if (batch.Count < 1000) break;
        }
        return candles.GroupBy(c => c.StartMs).Select(g => g.First()).OrderBy(c => c.StartMs).ToList();
    }

    private static double At(JsonElement row, int index) => double.TryParse(row[index].ToString(), CultureInfo.InvariantCulture, out var value) ? value : 0;

    private async Task<(Dictionary<string, List<Candle>> Candles, bool ShortHistory, string? Problem)> LoadCandlesForSourceAsync(
        MarketConfig market, IReadOnlyList<string> intervals, DateTimeOffset now, bool useBinance, CancellationToken ct)
    {
        var candlesByInterval = new Dictionary<string, List<Candle>>(StringComparer.OrdinalIgnoreCase);
        var shortHistory = false;
        foreach (var interval in intervals)
        {
            var historyDays = interval switch { "15m" => 30, "1h" => 35, "4h" => 100, "1d" => 420, _ => 30 };
            var candles = useBinance
                ? await GetBinanceCandlesAsync(market, interval, now, historyDays, ct)
                : await GetHyperliquidCandlesAsync(market, interval, now, historyDays, ct);

            if (interval == "1d" && config.UseTrendStrategy && candles.Count < 210)
            {
                shortHistory = true;
                continue;
            }

            var maxAge = interval switch { "15m" => TimeSpan.FromMinutes(30), "1h" => TimeSpan.FromHours(2), "4h" => TimeSpan.FromHours(8), "1d" => TimeSpan.FromHours(48), _ => TimeSpan.FromHours(2) };
            if (candles.Count < 210 || candles[^1].EndMs < now.Subtract(maxAge).ToUnixTimeMilliseconds())
                return (candlesByInterval, shortHistory, $"Bekle: {interval} için 210 kapanmış mum ve güncel veri gerekli.");

            candlesByInterval[interval] = candles;
        }

        return (candlesByInterval, shortHistory, null);
    }

    private async Task<MarketData?> GetHyperliquidMarketDataAsync(MarketConfig market, CancellationToken ct)
    {
        using var response = await _http.PostAsJsonAsync(config.HyperliquidInfoUrl, new { type = "metaAndAssetCtxs", dex = market.Dex }, ct);
        response.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
        if (doc.RootElement.ValueKind != JsonValueKind.Array || doc.RootElement.GetArrayLength() < 2) return null;

        var universe = doc.RootElement[0].GetProperty("universe").EnumerateArray().ToList();
        var index = universe.FindIndex(x => x.GetProperty("name").GetString() == market.Coin);
        if (index < 0 || doc.RootElement[1].GetArrayLength() <= index) return null;
        var ctx = doc.RootElement[1][index];
        return new MarketData(N(ctx, "markPx"), N(ctx, "oraclePx"), N(ctx, "funding"), N(ctx, "premium"), N(ctx, "dayNtlVlm"), "Hyperliquid");
    }

    private async Task<(double Price, DateTimeOffset At)?> GetSignalEntryPriceAsync(
        MarketConfig market, bool useBinance, DateTimeOffset now, CancellationToken ct)
    {
        var endTime = ClosedCandleCutoffMs(now);
        var startTime = FloorToInterval(now.AddMinutes(-5).ToUnixTimeMilliseconds(), "1m");
        var candles = useBinance
            ? await GetBinanceCandlesRangeAsync(market, "1m", startTime, endTime, ct)
            : await GetHyperliquidCandlesRangeAsync(market.Coin, "1m", startTime, endTime, ct);
        var latest = candles.OrderBy(c => c.EndMs).LastOrDefault();
        if (latest is null || latest.Close <= 0 ||
            now - DateTimeOffset.FromUnixTimeMilliseconds(latest.EndMs) > TimeSpan.FromMinutes(2))
            return null;

        return (latest.Close, DateTimeOffset.FromUnixTimeMilliseconds(latest.EndMs));
    }

    private async Task ScanMarketAsync(MarketConfig market, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        var intervals = config.ScanIntervals.Append(config.ChartInterval).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var candlesByInterval = new Dictionary<string, List<Candle>>(StringComparer.OrdinalIgnoreCase);
        var shortHistory = false;
        var useBinance = now < _hyperliquidRetryAfter;
        MarketData? marketData = null;

        if (!useBinance)
        {
            try
            {
                var loaded = await LoadCandlesForSourceAsync(market, intervals, now, useBinance: false, ct);
                if (loaded.Problem is not null)
                {
                    var partial = loaded.Candles.GetValueOrDefault(config.ChartInterval)
                        ?? loaded.Candles.GetValueOrDefault("15m")
                        ?? loaded.Candles.Values.FirstOrDefault()
                        ?? [];
                    store.UpdateAnalysis(market, partial.TakeLast(900).ToList(), new(), loaded.Problem);
                    return;
                }

                candlesByInterval = loaded.Candles;
                shortHistory = loaded.ShortHistory;
                marketData = await GetHyperliquidMarketDataAsync(market, ct);
                if (marketData is null)
                {
                    var chart = candlesByInterval.GetValueOrDefault(config.ChartInterval)
                        ?? candlesByInterval.GetValueOrDefault("15m")
                        ?? candlesByInterval.Values.FirstOrDefault()
                        ?? [];
                    var unavailableMarketTechnicals = candlesByInterval.ToDictionary(kv => kv.Key, kv => TechnicalAnalysis.Calculate(kv.Value), StringComparer.OrdinalIgnoreCase);
                    store.UpdateAnalysis(market, chart.TakeLast(900).ToList(), unavailableMarketTechnicals, "Market bu DEX'te bulunamadı.");
                    return;
                }
            }
            catch (Exception ex) when ((ex is HttpRequestException or TaskCanceledException or JsonException) && !ct.IsCancellationRequested)
            {
                if (string.IsNullOrWhiteSpace(market.BinanceSymbol))
                {
                    store.SetStatus(market, $"Hyperliquid veri kaynağı erişilemiyor; bu market için yedek kaynak tanımlı değil: {ex.Message}");
                    logger.LogWarning(ex, "Hyperliquid data unavailable for {Coin}; no fallback is configured", market.Coin);
                    return;
                }

                _hyperliquidRetryAfter = DateTimeOffset.UtcNow.AddMinutes(5);
                useBinance = true;
                logger.LogWarning(ex, "Hyperliquid data unavailable for {Coin}; restarting the entire scan with Binance Spot {Symbol}", market.Coin, market.BinanceSymbol);
            }
        }

        if (useBinance)
        {
            if (string.IsNullOrWhiteSpace(market.BinanceSymbol))
            {
                store.SetStatus(market, "Hyperliquid API geçici olarak erişilemiyor; bu market için yedek kaynak tanımlı değil.");
                return;
            }

            try
            {
                var loaded = await LoadCandlesForSourceAsync(market, intervals, now, useBinance: true, ct);
                if (loaded.Problem is not null)
                {
                    var partial = loaded.Candles.GetValueOrDefault(config.ChartInterval)
                        ?? loaded.Candles.GetValueOrDefault("15m")
                        ?? loaded.Candles.Values.FirstOrDefault()
                        ?? [];
                    store.UpdateAnalysis(market, partial.TakeLast(900).ToList(), new(), loaded.Problem);
                    return;
                }

                candlesByInterval = loaded.Candles;
                shortHistory = loaded.ShortHistory;
                marketData = await GetBinanceMarketDataAsync(market, ct);
                await UpdateBinancePriceAsync(market, ct);
            }
            catch (Exception ex) when ((ex is HttpRequestException or TaskCanceledException or JsonException) && !ct.IsCancellationRequested)
            {
                store.SetStatus(market, $"Hyperliquid ve Binance Spot veri kaynakları şu anda erişilemiyor: {ex.Message}");
                logger.LogWarning(ex, "Both Hyperliquid and Binance Spot data failed for {Coin}", market.Coin);
                return;
            }

            _binanceFallbackMarkets.Add(market.Coin);
            store.SetStatus(market, "Kaynak Binance Spot; tüm zaman dilimleri ve sinyal fiyatı aynı yedek kaynaktan alındı.");
        }
        else
        {
            _binanceFallbackMarkets.Remove(market.Coin);
        }

        if (marketData is null || candlesByInterval.Count == 0)
        {
            store.SetStatus(market, "Sinyal üretimi için tutarlı piyasa verisi henüz hazır değil.");
            return;
        }

        var technicals = candlesByInterval.ToDictionary(kv => kv.Key, kv => TechnicalAnalysis.Calculate(kv.Value), StringComparer.OrdinalIgnoreCase);
        var chartCandles = (candlesByInterval.GetValueOrDefault(config.ChartInterval)
            ?? candlesByInterval.GetValueOrDefault("15m")
            ?? candlesByInterval.Values.First()).TakeLast(900).ToList();
        if (!technicals.ContainsKey("15m"))
        {
            store.UpdateAnalysis(market, chartCandles, technicals, "Sinyal üretimi için 15 dakikalık mum verisi gerekli.", marketData);
            return;
        }

        var news = await ReadNewsAsync(market, ct);
        var open = store.GetOpenSignal(market.Coin);
        var reason = Explain(technicals, marketData, news);
        store.UpdateAnalysis(market, chartCandles, technicals, reason, marketData, news);

        if (open is not null || store.IsCoolingDown(market.Coin, now)) return;
        var trend = config.UseTrendStrategy;
        var direction = trend
            ? TechnicalAnalysis.GetTrendSignal(technicals, config, marketData)
            : TechnicalAnalysis.GetConfirmedCross(technicals, config, marketData, news);
        if (direction is null) return;
        // "classic" blocks on the trader filter; "trend" only records it.
        if (!trend && useBinance)
        {
            store.SetStatus(market, "Başarılı trader akışı Hyperliquid fill verisi gerektiriyor; Binance Spot yedeğiyle sinyal üretilmedi.");
            return;
        }
        var traderFlow = useBinance
            ? TraderFlow.NotReady("Binance Spot yedeği kullanıldığı için bakılmadı", 0, 0)
            : await GetTraderFlowAsync(market, now, ct);
        if (!trend && !traderFlow.Ready)
        {
            store.SetStatus(market, $"Teknik {direction} adayı var; başarılı trader teyidi yok: {traderFlow.Message}");
            return;
        }
        if (!trend && !string.Equals(direction, traderFlow.Direction, StringComparison.Ordinal))
        {
            store.SetStatus(market, $"Teknik {direction} adayı engellendi; son {config.TraderFillLookbackMinutes} dk başarılı trader akışı {traderFlow.Direction} yönünde ({traderFlow.LongAccounts} long / {traderFlow.ShortAccounts} short).");
            return;
        }
        var traderNote = traderFlow.Ready
            ? $"{traderFlow.Direction} ({traderFlow.LongAccounts} long / {traderFlow.ShortAccounts} short)"
            : $"teyit yok: {traderFlow.Message}";
        reason = trend
            ? $"{(shortHistory ? "DENEYSEL, kısa geçmiş (4s EMA20/50 + 15dk MACD)" : "Trend stratejisi (4s-1g EMA20/50 + 15dk MACD)")}; 15dk RSI {technicals["15m"].Rsi:F1}; kaynak {marketData.Source}; bilgi amaçlı: haber {news.Score}, trader {traderNote}"
            : $"{reason}; son {config.TraderFillLookbackMinutes} dk trader açılışları {traderNote}";
        store.SetStatus(market, reason);
        var trigger = technicals["15m"];
        var entry = await GetSignalEntryPriceAsync(market, useBinance, DateTimeOffset.UtcNow, ct);
        if (entry is null)
        {
            store.SetStatus(market, $"Sinyal adayı {direction}; aynı veri kaynağından güncel kapanmış 1 dakikalık giriş fiyatı alınamadı.");
            return;
        }
        var last = entry.Value.Price;
        var rewardRatio = trend ? config.TrendRiskRewardRatio : config.RiskRewardRatio;
        var risk = trigger.Atr * (trend ? config.TrendStopAtrMultiple : config.StopAtrMultiple);
        if (risk <= 0 || last <= 0 || risk / last > config.MaxStopDistancePct)
        {
            store.SetStatus(market, $"{direction} adayı atlandı: stop mesafesi %{(last > 0 ? risk / last * 100 : 0):F1}, sınır %{config.MaxStopDistancePct * 100:F1}.");
            return;
        }
        var stop = direction == "LONG" ? last - risk : last + risk;
        var target = direction == "LONG" ? last + risk * rewardRatio : last - risk * rewardRatio;
        var signal = new SignalRecord(Guid.NewGuid().ToString("N"), market.Coin, market.Dex, direction, last, stop, target,
            entry.Value.At, trigger.Rsi, trigger.Ema20, trigger.Ema50, trigger.Macd, trigger.MacdSignal,
            marketData.Mark, "ACTIVE", null, null, news.Headlines)
        {
            Strategy = !trend ? "classic" : shortHistory ? "trend-short" : "trend",
            TraderNote = traderNote,
            NewsScore = news.Score,
            PriceSource = marketData.Source
        };
        store.AddSignal(signal, chartCandles, technicals, marketData, news, reason);
        if (IsEmailReady(config.Email)) QueueEmail($"[Perp sinyal{(shortHistory ? " - DENEYSEL" : "")}] {market.Coin} {direction}", signal, marketData, news, reason);
        else logger.LogWarning("Signal for {Coin} saved locally; email is not configured yet.", market.Coin);
        logger.LogInformation("Created {Direction} signal for {Coin} at {Entry} from {Source}", direction, market.Coin, last, marketData.Source);
    }

    private async Task<TraderFlow> GetTraderFlowAsync(MarketConfig market, DateTimeOffset now, CancellationToken ct)
    {
        try
        {
            var leaders = await GetWhaleAccountsAsync(market, ct);
            var startTime = now.AddMinutes(-Math.Clamp(config.TraderFillLookbackMinutes, 15, 360)).ToUnixTimeMilliseconds();
            var endTime = now.ToUnixTimeMilliseconds();
            var results = await Task.WhenAll(leaders.Select(async leader =>
            {
                await _traderRequestSlots.WaitAsync(ct);
                try
                {
                    using var response = await _http.PostAsJsonAsync(config.HyperliquidInfoUrl,
                        new { type = "userFillsByTime", user = leader.Address, startTime, endTime, aggregateByTime = true }, ct);
                    response.EnsureSuccessStatusCode();
                    using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
                    if (doc.RootElement.ValueKind != JsonValueKind.Array || doc.RootElement.GetArrayLength() >= 2000)
                        return (Leader: leader, NetFreshNotional: 0d, Complete: false);
                    return (Leader: leader, NetFreshNotional: GetFreshPositionFlow(doc.RootElement, market), Complete: true);
                }
                catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
                { return (Leader: leader, NetFreshNotional: 0d, Complete: false); }
                finally { _traderRequestSlots.Release(); }
            }));

            var complete = results.Where(x => x.Complete).ToList();
            var minNotional = Math.Max(0, config.TraderMinPositionNotionalUsd);
            var active = complete.Where(x => Math.Abs(x.NetFreshNotional) >= minNotional).ToList();
            var longCount = active.Count(x => x.NetFreshNotional > 0);
            var shortCount = active.Count(x => x.NetFreshNotional < 0);
            var activeCount = longCount + shortCount;
            if (activeCount < config.TraderMinActiveAccounts)
                return TraderFlow.NotReady($"yalnızca {activeCount} hesap son pencerede anlamlı yeni pozisyon açmış (gerekli: {config.TraderMinActiveAccounts}; veri alınan: {complete.Count}/{leaders.Count})", longCount, shortCount);

            var longPct = (double)longCount / activeCount;
            var shortPct = (double)shortCount / activeCount;
            var threshold = Math.Clamp(config.TraderMinConsensusRatio, 0.5, 1.0);
            if (longPct >= threshold) return new TraderFlow(true, "LONG", longCount, shortCount, activeCount, longPct * 100, "");
            if (shortPct >= threshold) return new TraderFlow(true, "SHORT", longCount, shortCount, activeCount, shortPct * 100, "");
            return TraderFlow.NotReady($"yeni pozisyonlarda yön birliği yetersiz ({longCount} long / {shortCount} short; gereken %{threshold * 100:F0})", longCount, shortCount);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or InvalidOperationException)
        { return TraderFlow.NotReady($"liderlik tablosu/fill kaynağı okunamadı ({ex.Message})", 0, 0); }
    }

    private async Task<List<LeaderAccount>> GetLeaderAccountsAsync(CancellationToken ct)
    {
        if (_leaderAccounts is not null && DateTimeOffset.UtcNow - _leadersLoadedAt < TimeSpan.FromHours(Math.Clamp(config.TraderLeaderboardRefreshHours, 1, 168)))
            return _leaderAccounts;

        using var response = await _http.GetAsync(config.TraderLeaderboardUrl, ct);
        response.EnsureSuccessStatusCode();
        using var doc = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
        if (!doc.RootElement.TryGetProperty("leaderboardRows", out var rows) || rows.ValueKind != JsonValueKind.Array)
            throw new JsonException("leaderboardRows bulunamadı");

        var stats = new List<LeaderAccount>();
        foreach (var row in rows.EnumerateArray())
        {
            if (!row.TryGetProperty("ethAddress", out var addressElement)) continue;
            var address = addressElement.GetString();
            if (string.IsNullOrWhiteSpace(address)) continue;
            if (!TryGetMonthlyStats(row, "perpMonth", out var pnl, out var roi, out var volume) &&
                !TryGetMonthlyStats(row, "month", out pnl, out roi, out volume)) continue;
            if (pnl > 0 && roi > 0 && volume > 0) stats.Add(new LeaderAccount(address, pnl, roi, volume));
        }
        if (stats.Count == 0) throw new JsonException("Aylık kârlı trader kaydı bulunamadı");

        var count = Math.Clamp(config.TraderLeaderCountPerCategory, 1, 50);
        var selected = stats.OrderByDescending(x => x.MonthPnl).Take(count)
            .Concat(stats.OrderByDescending(x => x.MonthVolume).Take(count))
            .DistinctBy(x => x.Address, StringComparer.OrdinalIgnoreCase).ToList();
        if (selected.Count == 0) throw new JsonException("İzlenecek trader bulunamadı");
        _leaderAccounts = selected;
        _leadersLoadedAt = DateTimeOffset.UtcNow;
        logger.LogInformation("Loaded {Count} profitable high-volume Hyperliquid accounts for trade-flow confirmation", selected.Count);
        return selected;
    }

    private async Task<List<LeaderAccount>> GetWhaleAccountsAsync(MarketConfig market, CancellationToken ct)
    {
        var cacheMinutes = Math.Clamp(config.WhaleAccountRefreshMinutes, 5, 60);
        if (_whaleAccountsByMarket.TryGetValue(market.Coin, out var cached) && DateTimeOffset.UtcNow - cached.At < TimeSpan.FromMinutes(cacheMinutes))
            return cached.Accounts;

        // Leader candidates already have positive monthly PnL/ROI and rank highly by PnL or volume.
        // Keep that track record requirement, then require a currently large position in this market.
        var candidates = await GetLeaderAccountsAsync(ct);
        var checks = await Task.WhenAll(candidates.Select(async account =>
        {
            await _traderRequestSlots.WaitAsync(ct);
            try
            {
                using var response = await _http.PostAsJsonAsync(config.HyperliquidInfoUrl,
                    new { type = "clearinghouseState", user = account.Address, dex = market.Dex }, ct);
                response.EnsureSuccessStatusCode();
                using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
                var notional = GetOpenPositionNotional(doc.RootElement, market);
                return (Account: account, Notional: notional, Complete: true);
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or InvalidOperationException)
            { return (Account: account, Notional: 0d, Complete: false); }
            finally { _traderRequestSlots.Release(); }
        }));

        var minimum = Math.Max(0, config.WhaleMinOpenPositionNotionalUsd);
        var whales = checks.Where(x => x.Complete && x.Notional >= minimum)
            .Select(x => x.Account).ToList();
        if (whales.Count == 0)
            throw new JsonException($"Pozitif aylık performanslı lider adaylar içinde {market.Coin} için ${minimum:N0} üzeri açık pozisyonlu balina bulunamadı ({checks.Count(x => x.Complete)}/{candidates.Count} hesap okundu)");
        _whaleAccountsByMarket[market.Coin] = (DateTimeOffset.UtcNow, whales);
        logger.LogInformation("Selected {Count} profitable Hyperliquid whale wallets for {Coin}; minimum current position ${Minimum:N0}", whales.Count, market.Coin, minimum);
        return whales;
    }

    private static double GetOpenPositionNotional(JsonElement state, MarketConfig market)
    {
        if (!state.TryGetProperty("assetPositions", out var positions) || positions.ValueKind != JsonValueKind.Array) return 0;
        var total = 0d;
        foreach (var row in positions.EnumerateArray())
        {
            if (!row.TryGetProperty("position", out var position) ||
                !position.TryGetProperty("coin", out var coin) ||
                !CoinMatches(coin.GetString() ?? "", market.Coin)) continue;
            var value = Math.Abs(N(position, "positionValue"));
            if (value <= 0) value = Math.Abs(N(position, "szi") * N(position, "entryPx"));
            total += value;
        }
        return total;
    }

    private static bool TryGetMonthlyStats(JsonElement row, string period, out double pnl, out double roi, out double volume)
    {
        pnl = roi = volume = 0;
        if (!row.TryGetProperty("windowPerformances", out var windows) || windows.ValueKind != JsonValueKind.Array) return false;
        foreach (var item in windows.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Array || item.GetArrayLength() < 2 || !string.Equals(item[0].GetString(), period, StringComparison.OrdinalIgnoreCase)) continue;
            var value = item[1];
            pnl = N(value, "pnl"); roi = N(value, "roi"); volume = N(value, "vlm");
            return true;
        }
        return false;
    }

    private static double GetFreshPositionFlow(JsonElement fills, MarketConfig market)
    {
        var rows = fills.EnumerateArray()
            .Where(fill => fill.TryGetProperty("coin", out var coin) && CoinMatches(coin.GetString() ?? "", market.Coin))
            .OrderBy(fill => L(fill, "time")).ToList();
        var freshLong = 0d; var freshShort = 0d;
        foreach (var fill in rows)
        {
            var dir = fill.TryGetProperty("dir", out var d) ? d.GetString() ?? "" : "";
            var size = N(fill, "sz"); var price = N(fill, "px");
            if (size <= 0 || price <= 0) continue;
            var notional = size * price;
            if (dir.Equals("Open Long", StringComparison.OrdinalIgnoreCase)) freshLong += notional;
            else if (dir.Equals("Open Short", StringComparison.OrdinalIgnoreCase)) freshShort += notional;
            else if (dir.Equals("Close Long", StringComparison.OrdinalIgnoreCase)) freshLong = Math.Max(0, freshLong - notional);
            else if (dir.Equals("Close Short", StringComparison.OrdinalIgnoreCase)) freshShort = Math.Max(0, freshShort - notional);
            else if (dir.Equals("Long > Short", StringComparison.OrdinalIgnoreCase))
            {
                freshLong = 0;
                freshShort += Math.Max(0, size - Math.Abs(N(fill, "startPosition"))) * price;
            }
            else if (dir.Equals("Short > Long", StringComparison.OrdinalIgnoreCase))
            {
                freshShort = 0;
                freshLong += Math.Max(0, size - Math.Abs(N(fill, "startPosition"))) * price;
            }
        }
        return freshLong - freshShort;
    }

    private static bool CoinMatches(string fillCoin, string configuredCoin) =>
        fillCoin.Equals(configuredCoin, StringComparison.OrdinalIgnoreCase) ||
        fillCoin.EndsWith($":{configuredCoin}", StringComparison.OrdinalIgnoreCase) ||
        configuredCoin.EndsWith($":{fillCoin}", StringComparison.OrdinalIgnoreCase);

    private static long IntervalMilliseconds(string interval) => interval switch
    {
        "1m" => 60_000,
        "15m" => 15 * 60_000,
        "1h" => 60 * 60_000,
        "4h" => 4 * 60 * 60_000,
        "1d" => 24 * 60 * 60_000,
        _ => 15 * 60_000
    };

    private static long FloorToInterval(long timestampMs, string interval)
    {
        var size = IntervalMilliseconds(interval);
        return timestampMs / size * size;
    }

    private async Task UpdateOpenSignalsAsync(CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        if (now - _lastExitCheck < TimeSpan.FromSeconds(60)) return;
        _lastExitCheck = now;
        var endTime = ClosedCandleCutoffMs(now);

        foreach (var signal in store.GetState().Markets.SelectMany(m => m.Signals).Where(s => s.Status == "ACTIVE").ToList())
        {
            var market = config.Markets.FirstOrDefault(m =>
                string.Equals(m.Coin, signal.Coin, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(m.Dex, signal.Dex, StringComparison.OrdinalIgnoreCase));
            if (market is null)
            {
                logger.LogWarning("Cannot track signal {SignalId}: market configuration for {Coin}/{Dex} was not found", signal.Id, signal.Coin, signal.Dex);
                continue;
            }

            var isBinanceSpot = string.Equals(signal.PriceSource, "Binance Spot", StringComparison.OrdinalIgnoreCase);
            if (!isBinanceSpot && !string.Equals(signal.PriceSource, "Hyperliquid", StringComparison.OrdinalIgnoreCase))
            {
                logger.LogWarning("Cannot track signal {SignalId}: unsupported entry data source {Source}", signal.Id, signal.PriceSource);
                continue;
            }
            if (isBinanceSpot && string.IsNullOrWhiteSpace(market.BinanceSymbol))
            {
                logger.LogError("Cannot track Binance Spot signal {SignalId}: BinanceSymbol is missing for {Coin}", signal.Id, signal.Coin);
                continue;
            }
            if (!isBinanceSpot && now < _hyperliquidRetryAfter) continue;

            var createdMs = signal.CreatedAt.ToUnixTimeMilliseconds();
            var cursor = _checkedUntil.TryGetValue(signal.Id, out var checkedUntil) ? checkedUntil : createdMs;
            var interval = now - signal.CreatedAt < TimeSpan.FromDays(3) ? "1m" : "15m";
            var queryFrom = FloorToInterval(Math.Max(createdMs, cursor), interval);

            try
            {
                var candles = isBinanceSpot
                    ? await GetBinanceCandlesRangeAsync(market, interval, queryFrom, endTime, ct)
                    : await GetHyperliquidCandlesRangeAsync(signal.Coin, interval, queryFrom, endTime, ct);

                var isLong = signal.Direction == "LONG";
                foreach (var candle in candles
                    // Do not count an aggregate candle that began before the last checked cursor.
                    // Its high/low can include a level touch that happened before this tracking window.
                    .Where(c => c.StartMs >= Math.Max(createdMs, cursor) && c.EndMs <= endTime)
                    .OrderBy(c => c.StartMs))
                {
                    if (candle.High <= 0 || candle.Low <= 0) continue;
                    var stopHit = isLong ? candle.Low <= signal.Stop : candle.High >= signal.Stop;
                    var targetHit = isLong ? candle.High >= signal.Target : candle.Low <= signal.Target;
                    if (!stopHit && !targetHit)
                    {
                        _checkedUntil[signal.Id] = candle.EndMs + 1;
                        continue;
                    }

                    var result = stopHit && targetHit ? "STOP (intrabar ambiguity)" : stopHit ? "STOP" : "TARGET";
                    var exit = !stopHit
                        ? signal.Target
                        : candle.Open <= 0
                            ? signal.Stop
                            : isLong ? Math.Min(signal.Stop, candle.Open) : Math.Max(signal.Stop, candle.Open);
                    var at = DateTimeOffset.FromUnixTimeMilliseconds(candle.EndMs);
                    store.CloseSignal(signal.Id, result, exit, at);
                    logger.LogInformation("Signal {SignalId} closed as {Result} using {Source} {Interval} candles", signal.Id, result, signal.PriceSource, interval);
                    break;
                }
            }
            catch (Exception ex) when ((ex is HttpRequestException or TaskCanceledException or JsonException) && !ct.IsCancellationRequested)
            {
                logger.LogWarning("Exit check failed for {Coin} from {Source}; signal remains active and will retry: {Reason}", signal.Coin, signal.PriceSource, ex.Message);
            }
        }
    }

    private async Task<NewsView> ReadNewsAsync(MarketConfig market, CancellationToken ct)
    {
        try
        {
            var url = config.NewsRssUrlTemplate.Replace("{query}", Uri.EscapeDataString(market.NewsQuery));
            using var response = await _http.GetAsync(url, ct); response.EnsureSuccessStatusCode();
            var doc = XDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            var rows = doc.Descendants("item").Select(x => new NewsHeadline(Clip((string?)x.Element("title") ?? "", 512),
                Clip((string?)x.Element("source") ?? "News RSS", 200), DateTimeOffset.TryParse((string?)x.Element("pubDate"), CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) ? date : DateTimeOffset.UtcNow))
                .Where(x => x.Date >= DateTimeOffset.UtcNow.AddHours(-config.NewsLookbackHours)).OrderByDescending(x => x.Date).Take(8).ToList();
            var text = string.Join(" ", rows.Select(x => x.Title)).ToLowerInvariant();
            var negatives = new[] { "hack", "exploit", "fraud", "bankruptcy", "lawsuit", "probe", "ban", "misses estimates", "cuts guidance", "outflows", "suspends" };
            var positives = new[] { "approved", "approval", "beats estimates", "raises guidance", "upgrade", "inflows", "record revenue" };
            var score = positives.Count(k => Regex.IsMatch(text, $@"\b{k}\b")) - negatives.Count(k => Regex.IsMatch(text, $@"\b{k}\b"));
            return new NewsView(Math.Clamp(score, -2, 2), rows, null);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or XmlException)
        { return new NewsView(0, [], $"Haber kaynağı erişilemedi: {ex.Message}"); }
    }

    private static string Explain(Dictionary<string, TechnicalSnapshot> t, MarketData m, NewsView n) =>
        $"15dk RSI {t["15m"].Rsi:F1}; EMA/MACD 1s-4s-1g teyitli; mum {t["15m"].CandlePattern}; Fib 0.382/0.5/0.618={t["15m"].Fib382:F4}/{t["15m"].Fib50:F4}/{t["15m"].Fib618:F4}; funding {(m.Funding is null ? "n/a" : m.Funding.Value.ToString("P4", CultureInfo.InvariantCulture))}; kaynak {m.Source}; haber {n.Score:+#;-#;0}";

    private void QueueEmail(string subject, SignalRecord signal, MarketData market, NewsView news, string timeframeSummary)
    {
        var headlines = string.Join("\n", news.Headlines.Take(5).Select(h => $"• {h.Date:u} {h.Title} — {h.Source}"));
        var body = $"{signal.Coin} ({signal.Dex}) {signal.Direction}\nUTC: {signal.CreatedAt:u}\n" +
                   $"Entry: {signal.Entry:G10}\nStop: {signal.Stop:G10}\nTarget: {signal.Target:G10}\n" +
                   $"RSI: {signal.Rsi:F1}; EMA20/50: {signal.Ema20:G10}/{signal.Ema50:G10}; MACD/signal: {signal.Macd:G10}/{signal.MacdSignal:G10}\n" +
                   $"Entry source: {signal.PriceSource}; entry is the latest closed 1m candle. Reference mark: {market.Mark:G10}; oracle: {market.Oracle:G10}; funding: {market.Funding:P5}; premium: {market.Premium:P4}\\n" +
                   $"News score: {news.Score}\nTimeframe confluence: {timeframeSummary}\n{headlines}\n\nStrateji: {signal.Strategy}\nEmir gönderilmedi. Bu sinyal bir hipotezdir; kayıp riski vardır.";
        lock (_outbox) { _outbox.Add(new PendingEmail(subject, body, DateTimeOffset.UtcNow, 0, DateTimeOffset.MinValue)); SaveOutbox(); }
    }

    // Failed messages stay in the outbox and are retried for up to 6 hours.
    private async Task FlushEmailOutboxAsync(CancellationToken ct)
    {
        if (!IsEmailReady(config.Email)) return;
        var now = DateTimeOffset.UtcNow;
        List<PendingEmail> due;
        lock (_outbox) due = _outbox.Where(m => now >= m.NextAttemptAt).ToList();
        foreach (var mail in due)
        {
            PendingEmail? retry = null;
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeSpan.FromSeconds(30));
                var password = Environment.GetEnvironmentVariable("PERP_BOT_SMTP_PASSWORD");
                using var message = new MailMessage(config.Email.From, config.Email.To, mail.Subject, mail.Body);
                using var smtp = new SmtpClient(config.Email.Host, config.Email.Port) { EnableSsl = config.Email.EnableSsl, Credentials = new NetworkCredential(config.Email.From, password) };
                await smtp.SendMailAsync(message, timeout.Token);
                logger.LogInformation("E-mail sent: {Subject}", mail.Subject);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                if (now - mail.CreatedAt > TimeSpan.FromHours(6))
                {
                    logger.LogError(ex, "Giving up on e-mail after 6 hours: {Subject}", mail.Subject);
                }
                else
                {
                    var attempts = mail.Attempts + 1;
                    retry = mail with { Attempts = attempts, NextAttemptAt = now.AddMinutes(Math.Min(attempts, 15)) };
                    logger.LogWarning(ex, "E-mail failed (attempt {Attempt}), will retry: {Subject}", attempts, mail.Subject);
                }
            }
            lock (_outbox)
            {
                var i = _outbox.IndexOf(mail);
                if (i < 0) continue;
                if (retry is null) _outbox.RemoveAt(i); else _outbox[i] = retry;
                SaveOutbox();
            }
        }
    }

    private static readonly string OutboxPath = Path.Combine(AppContext.BaseDirectory, "email-outbox.json");

    private static List<PendingEmail> LoadOutbox()
    {
        try { return File.Exists(OutboxPath) ? JsonSerializer.Deserialize<List<PendingEmail>>(File.ReadAllText(OutboxPath)) ?? [] : []; }
        catch (Exception ex) when (ex is IOException or JsonException)
        {
            try { File.Move(OutboxPath, OutboxPath + $".corrupt-{DateTime.UtcNow:yyyyMMddHHmmss}"); } catch (IOException) { }
            return [];
        }
    }

    private void SaveOutbox()
    {
        try { File.WriteAllText(OutboxPath + ".tmp", JsonSerializer.Serialize(_outbox)); File.Move(OutboxPath + ".tmp", OutboxPath, true); }
        catch (IOException ex) { logger.LogWarning(ex, "Could not save e-mail outbox"); }
    }

    private static bool IsEmailReady(EmailConfig email) =>
        !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("PERP_BOT_SMTP_PASSWORD")) &&
        !string.IsNullOrWhiteSpace(email.From) && !string.IsNullOrWhiteSpace(email.To) &&
        !email.From.Contains("example.com", StringComparison.OrdinalIgnoreCase) &&
        !email.To.Contains("example.com", StringComparison.OrdinalIgnoreCase);

    private static double N(JsonElement e, string key) => e.TryGetProperty(key, out var v) && double.TryParse(v.ToString(), CultureInfo.InvariantCulture, out var n) ? n : 0;
    private static long L(JsonElement e, string key) => e.TryGetProperty(key, out var v) && long.TryParse(v.ToString(), CultureInfo.InvariantCulture, out var n) ? n : 0;
    private static string Clip(string value, int maxLength) => value.Length <= maxLength ? value : value[..maxLength];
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
        var swing = candles.TakeLast(Math.Min(96, candles.Count)).ToList();
        var swingLow = swing.Min(c => c.Low); var swingHigh = swing.Max(c => c.High); var swingRange = Math.Max(0, swingHigh - swingLow);
        var candlePattern = DetectCandlePattern(candles[^2], candles[^1]);
        return new TechnicalSnapshot(ema20[i], ema50[i], rsi[i], macdLine[i], signalLine[i], macdLine[i] - signalLine[i],
            macdLine[i - 1] - signalLine[i - 1], atr, close[i], rsi[i - 1],
            swingLow + swingRange * .382, swingLow + swingRange * .5, swingLow + swingRange * .618, candlePattern)
        { BarsSinceCrossUp = BarsSinceCross(macdLine, signalLine, 1), BarsSinceCrossDown = BarsSinceCross(macdLine, signalLine, -1) };
    }

    private static string DetectCandlePattern(Candle previous, Candle current)
    {
        var prevBodyLow = Math.Min(previous.Open, previous.Close); var prevBodyHigh = Math.Max(previous.Open, previous.Close);
        var bodyLow = Math.Min(current.Open, current.Close); var bodyHigh = Math.Max(current.Open, current.Close);
        var body = Math.Abs(current.Close - current.Open);
        var range = Math.Max(current.High - current.Low, 1e-12);
        var upperWick = current.High - bodyHigh; var lowerWick = bodyLow - current.Low;
        if (current.Close > current.Open && previous.Close < previous.Open && bodyLow <= prevBodyLow && bodyHigh >= prevBodyHigh) return "Bullish engulfing";
        if (current.Close < current.Open && previous.Close > previous.Open && bodyLow <= prevBodyLow && bodyHigh >= prevBodyHigh) return "Bearish engulfing";
        if (lowerWick >= body * 2 && lowerWick / range >= .55 && upperWick / range <= .2) return "Hammer";
        if (upperWick >= body * 2 && upperWick / range >= .55 && lowerWick / range <= .2) return "Shooting star";
        return "—";
    }

    public static string? GetConfirmedCross(Dictionary<string, TechnicalSnapshot> timeframes, BotConfig c, MarketData m, NewsView news)
    {
        if (!timeframes.TryGetValue("15m", out var trigger) || !timeframes.ContainsKey("1h") || !timeframes.ContainsKey("4h") || !timeframes.ContainsKey("1d")) return null;
        if (m.DayNotional < c.Min24hNotionalUsd || Math.Abs(m.Mark / Math.Max(m.Oracle, 1e-12) - 1) > c.MaxMarkOracleSpreadPct) return null;
        var longSetup = trigger.Close > trigger.Ema50 && trigger.Ema20 > trigger.Ema50 && trigger.Rsi >= c.LongRsiMin && trigger.Rsi <= c.LongRsiMax && trigger.Macd > trigger.MacdSignal && trigger.Histogram > 0;
        var shortSetup = trigger.Close < trigger.Ema50 && trigger.Ema20 < trigger.Ema50 && trigger.Rsi >= c.ShortRsiMin && trigger.Rsi <= c.ShortRsiMax && trigger.Macd < trigger.MacdSignal && trigger.Histogram < 0;
        var longCross = longSetup && trigger.PreviousHistogram <= 0;
        var shortCross = shortSetup && trigger.PreviousHistogram >= 0;
        var longContinuation = c.AllowMomentumContinuation && longSetup && trigger.Histogram >= trigger.PreviousHistogram;
        var shortContinuation = c.AllowMomentumContinuation && shortSetup && trigger.Histogram <= trigger.PreviousHistogram;
        var higher = new[] { "1h", "4h", "1d" }.Select(key => timeframes[key]).ToList();
        var longConfirmCount = higher.Count(t => t.Close > t.Ema50 && t.Ema20 > t.Ema50 && t.Macd > t.MacdSignal);
        var shortConfirmCount = higher.Count(t => t.Close < t.Ema50 && t.Ema20 < t.Ema50 && t.Macd < t.MacdSignal);
        // One higher timeframe can support the setup; requiring every timeframe caused excessive lag.
        var longTrend = (longCross || longContinuation) && longConfirmCount >= 1;
        var shortTrend = (shortCross || shortContinuation) && shortConfirmCount >= 1;
        var fibTolerance = Math.Max(trigger.Atr * .4, trigger.Close * .001);
        var nearFib = new[] { trigger.Fib382, trigger.Fib50, trigger.Fib618 }.Any(level => Math.Abs(trigger.Close - level) <= fibTolerance);
        var bullishPattern = trigger.CandlePattern is "Bullish engulfing" or "Hammer";
        var bearishPattern = trigger.CandlePattern is "Bearish engulfing" or "Shooting star";
        var oversoldTurn = trigger.Rsi <= c.OversoldRsi && trigger.Rsi > trigger.PreviousRsi &&
            (trigger.Histogram > trigger.PreviousHistogram || bullishPattern || nearFib) && longConfirmCount >= 1;
        var overboughtTurn = trigger.Rsi >= c.OverboughtRsi && trigger.Rsi < trigger.PreviousRsi &&
            (trigger.Histogram < trigger.PreviousHistogram || bearishPattern || nearFib) && shortConfirmCount >= 1;
        if ((longTrend || oversoldTurn) && news.Score >= 0) return "LONG";
        if ((shortTrend || overboughtTurn) && news.Score <= 0) return "SHORT";
        return null;
    }

    // Trend: 4h and 1d EMA20/50 agree; 15m MACD crossed within the last few closed candles.
    public static string? GetTrendSignal(Dictionary<string, TechnicalSnapshot> timeframes, BotConfig c, MarketData m)
    {
        if (!timeframes.TryGetValue("15m", out var trigger) || !timeframes.TryGetValue("4h", out var h4)) return null;
        timeframes.TryGetValue("1d", out var d1); // missing for newly listed markets
        if (m.DayNotional < c.Min24hNotionalUsd || Math.Abs(m.Mark / Math.Max(m.Oracle, 1e-12) - 1) > c.MaxMarkOracleSpreadPct) return null;
        var window = Math.Clamp(c.TrendCrossWindow, 1, 20);
        var longCross = trigger.BarsSinceCrossUp < window && trigger.Histogram > 0 && trigger.Close > trigger.Ema50 && trigger.Ema20 > trigger.Ema50 && trigger.Rsi >= c.LongRsiMin && trigger.Rsi <= c.LongRsiMax;
        var shortCross = trigger.BarsSinceCrossDown < window && trigger.Histogram < 0 && trigger.Close < trigger.Ema50 && trigger.Ema20 < trigger.Ema50 && trigger.Rsi >= c.ShortRsiMin && trigger.Rsi <= c.ShortRsiMax;
        if (longCross && h4.Ema20 > h4.Ema50 && (d1 is null || d1.Ema20 > d1.Ema50)) return "LONG";
        if (shortCross && h4.Ema20 < h4.Ema50 && (d1 is null || d1.Ema20 < d1.Ema50)) return "SHORT";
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
    // 0 = the last candle is the cross candle. sign: 1 = upward cross, -1 = downward.
    private static int BarsSinceCross(double[] macd, double[] signal, int sign)
    {
        for (var i = macd.Length - 1; i > 0; i--)
            if ((macd[i] - signal[i]) * sign > 0 && (macd[i - 1] - signal[i - 1]) * sign <= 0) return macd.Length - 1 - i;
        return int.MaxValue;
    }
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
    private const int MaxHistoryRecords = 2_000;
    private const long MaxHistoryBytes = 16 * 1024 * 1024;
    private readonly object _gate = new();
    private readonly TimeSpan _cooldown;
    private readonly string _resultsPath = Path.Combine(AppContext.BaseDirectory, "signal-results.csv");
    private readonly ILogger<BotStore> _logger;
    private readonly Dictionary<string, MarketView> _markets = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, DateTimeOffset> _cooldowns = new(StringComparer.OrdinalIgnoreCase);
    private readonly string _historyPath = Path.Combine(AppContext.BaseDirectory, "signal-history.json");
    public DateTimeOffset LastUpdate { get; private set; } = DateTimeOffset.UtcNow;
    public BotStore(ILogger<BotStore> logger, BotConfig config)
    {
        _logger = logger;
        _cooldown = TimeSpan.FromHours(Math.Clamp(config.UseTrendStrategy ? config.TrendCooldownHours : 24, 0, 168));
        if (!File.Exists(_historyPath)) return;
        try
        {
            var file = new FileInfo(_historyPath);
            if (file.Length > MaxHistoryBytes)
            {
                _logger.LogWarning("Signal history exceeds {MaxBytes} bytes; it was set aside, not loaded", MaxHistoryBytes);
                File.Move(_historyPath, _historyPath + $".oversize-{DateTime.UtcNow:yyyyMMddHHmmss}");
                return;
            }
            var history = JsonSerializer.Deserialize<List<SignalRecord>>(File.ReadAllText(_historyPath)) ?? [];
            foreach (var s in history.OrderBy(s => s.CreatedAt).TakeLast(MaxHistoryRecords))
            {
                GetMarket(s.Coin, s.Dex).Signals.Add(s);
                if (s.ClosedAt is { } closed && closed + _cooldown > DateTimeOffset.UtcNow) _cooldowns[s.Coin] = closed + _cooldown;
            }
        }
        catch (Exception ex) { _logger.LogWarning(ex, "Could not load signal history"); }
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
    { lock (_gate) { var m = GetMarket(signal.Coin, signal.Dex); m.Signals.Add(signal); m.Candles = candles; m.Technicals = technicals; m.MarketData = data; m.News = news; m.Reason = reason; m.UpdatedAt = DateTimeOffset.UtcNow; LastUpdate = m.UpdatedAt; PruneHistory(); Save(); } }
    public void CloseSignal(string id, string result, double price, DateTimeOffset at)
    { lock (_gate) { foreach (var m in _markets.Values) { var i = m.Signals.FindIndex(s => s.Id == id && s.Status == "ACTIVE"); if (i < 0) continue; m.Signals[i] = m.Signals[i] with { Status = result, ExitPrice = price, ClosedAt = at }; _cooldowns[m.Coin] = at + _cooldown; AppendResult(m.Signals[i]); PruneHistory(); Save(); break; } } }
    private void AppendResult(SignalRecord s)
    {
        static string F(double v) => v.ToString("G10", CultureInfo.InvariantCulture);
        static string Q(string v) => "\"" + v.Replace("\r", " ").Replace("\n", " ").Replace("\"", "\"\"") + "\"";
        var risk = Math.Abs(s.Entry - s.Stop);
        var r = risk > 0 && s.ExitPrice is { } exit ? (exit - s.Entry) * (s.Direction == "LONG" ? 1 : -1) / risk : 0;
        try
        {
            const string header = "opened_utc,closed_utc,coin,price_source,direction,strategy,entry,stop,target,exit,result,r_before_costs,news_score,trader_flow,r_after_costs,signal_id";
            if (File.Exists(_resultsPath) && File.ReadLines(_resultsPath).FirstOrDefault() != header)
                File.Move(_resultsPath, _resultsPath + $".old-{DateTime.UtcNow:yyyyMMddHHmmss}");
            if (!File.Exists(_resultsPath)) File.WriteAllText(_resultsPath, header + "\n");
            if (File.ReadLines(_resultsPath).Any(line => line.EndsWith("," + s.Id, StringComparison.Ordinal))) return;
            File.AppendAllText(_resultsPath, string.Join(",", s.CreatedAt.ToString("u"), s.ClosedAt?.ToString("u"), s.Coin, Q(s.PriceSource), s.Direction, s.Strategy,
                F(s.Entry), F(s.Stop), F(s.Target), F(s.ExitPrice ?? 0), Q(s.Status), r.ToString("F3", CultureInfo.InvariantCulture), s.NewsScore, Q(s.TraderNote), (risk > 0 ? r - 0.0011 * s.Entry / risk : 0).ToString("F3", CultureInfo.InvariantCulture), s.Id) + "\n");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { _logger.LogWarning(ex, "Could not write signal results"); }
    }
    private MarketView GetMarket(string coin, string dex) { if (!_markets.TryGetValue(coin, out var m)) _markets[coin] = m = new MarketView(coin, dex); return m; }
    private void PruneHistory()
    {
        var keep = _markets.Values.SelectMany(m => m.Signals).OrderByDescending(s => s.CreatedAt)
            .Take(MaxHistoryRecords).Select(s => s.Id).ToHashSet(StringComparer.Ordinal);
        foreach (var market in _markets.Values) market.Signals.RemoveAll(s => !keep.Contains(s.Id));
    }
    private void Save()
    {
        try
        {
            var history = _markets.Values.SelectMany(m => m.Signals).OrderBy(s => s.CreatedAt).ToList();
            var json = JsonSerializer.Serialize(history);
            while (System.Text.Encoding.UTF8.GetByteCount(json) > MaxHistoryBytes && history.Count > 1)
            {
                var keepCount = Math.Max(1, history.Count * 3 / 4);
                history = history.TakeLast(keepCount).ToList();
                json = JsonSerializer.Serialize(history);
            }
            var bytes = System.Text.Encoding.UTF8.GetBytes(json);
            if (bytes.LongLength > MaxHistoryBytes)
                throw new InvalidDataException("A single signal record exceeds the signal history size limit");

            var retainedIds = history.Select(s => s.Id).ToHashSet(StringComparer.Ordinal);
            foreach (var market in _markets.Values) market.Signals.RemoveAll(s => !retainedIds.Contains(s.Id));

            var tempPath = _historyPath + ".tmp";
            File.WriteAllBytes(tempPath, bytes);
            File.Move(tempPath, _historyPath, true);
        }
        catch (Exception ex) { _logger.LogError(ex, "Could not save signal history"); }
    }
    private static MarketView Clone(MarketView m) => m with { Candles = m.Candles.ToList(), Signals = m.Signals.ToList() };
}

static class Extensions { public static int FindIndex<T>(this List<T> list, Predicate<T> p) { for (var i = 0; i < list.Count; i++) if (p(list[i])) return i; return -1; } }

sealed class BotConfig
{
    public string HyperliquidInfoUrl { get; set; } = "https://api.hyperliquid.xyz/info"; public string BinanceMarketDataUrl { get; set; } = "https://data-api.binance.vision";
    public string TraderLeaderboardUrl { get; set; } = "https://stats-data.hyperliquid.xyz/Mainnet/leaderboard";
    public int TraderLeaderboardRefreshHours { get; set; } = 24; public int TraderLeaderCountPerCategory { get; set; } = 15;
    public int TraderFillLookbackMinutes { get; set; } = 90; public int TraderMinActiveAccounts { get; set; } = 2;
    public double TraderMinConsensusRatio { get; set; } = 0.55; public double TraderMinPositionNotionalUsd { get; set; } = 10000;
    public bool AllowMomentumContinuation { get; set; } = true;
    public int WhaleAccountRefreshMinutes { get; set; } = 15; public double WhaleMinOpenPositionNotionalUsd { get; set; } = 250000;
    public double OversoldRsi { get; set; } = 32; public double OverboughtRsi { get; set; } = 68;
    public int WebPort { get; set; } = 5080; public int ScanEveryMinutes { get; set; } = 15; public int LivePricePollSeconds { get; set; } = 10;
    public string[] ScanIntervals { get; set; } = ["15m", "1h", "4h", "1d"]; public string ChartInterval { get; set; } = "1h"; public double Min24hNotionalUsd { get; set; } = 1_000_000;
    public double MaxStopDistancePct { get; set; } = 0.04; public double StopAtrMultiple { get; set; } = 1.5; public double RiskRewardRatio { get; set; } = 2;
    public double MaxMarkOracleSpreadPct { get; set; } = 0.01; public double LongRsiMin { get; set; } = 52; public double LongRsiMax { get; set; } = 68;
    public double ShortRsiMin { get; set; } = 32; public double ShortRsiMax { get; set; } = 48; public int NewsLookbackHours { get; set; } = 12;
    public string NewsRssUrlTemplate { get; set; } = "https://news.google.com/rss/search?q={query}%20when:1d&hl=en-US&gl=US&ceid=US:en";
    public string Strategy { get; set; } = "trend"; public double TrendStopAtrMultiple { get; set; } = 4; public double TrendRiskRewardRatio { get; set; } = 3;
    public int TrendCrossWindow { get; set; } = 4; public double TrendCooldownHours { get; set; } = 4;
    public bool UseTrendStrategy => !string.Equals(Strategy, "classic", StringComparison.OrdinalIgnoreCase);
    public EmailConfig Email { get; set; } = new(); public List<MarketConfig> Markets { get; set; } = [];
}
sealed class EmailConfig { public string Host { get; set; } = "smtp.gmail.com"; public int Port { get; set; } = 587; public bool EnableSsl { get; set; } = true; public string From { get; set; } = ""; public string To { get; set; } = ""; }
sealed class MarketConfig { public string Coin { get; set; } = ""; public string Dex { get; set; } = ""; public string NewsQuery { get; set; } = ""; public string BinanceSymbol { get; set; } = ""; public string TradingViewSymbol { get; set; } = ""; }
record Candle(double Open, double High, double Low, double Close, double Volume, long StartMs, long EndMs);
record MarketData(double Mark, double Oracle, double? Funding, double? Premium, double DayNotional, string Source);
record NewsHeadline(string Title, string Source, DateTimeOffset Date);
record NewsView(int Score, List<NewsHeadline> Headlines, string? Error);
record TechnicalSnapshot(double Ema20, double Ema50, double Rsi, double Macd, double MacdSignal, double Histogram, double PreviousHistogram, double Atr, double Close, double PreviousRsi,
    double Fib382, double Fib50, double Fib618, string CandlePattern)
{
    public int BarsSinceCrossUp { get; init; }
    public int BarsSinceCrossDown { get; init; }
}
record PendingEmail(string Subject, string Body, DateTimeOffset CreatedAt, int Attempts, DateTimeOffset NextAttemptAt);
record LeaderAccount(string Address, double MonthPnl, double MonthRoi, double MonthVolume);
record TraderFlow(bool Ready, string Direction, int LongAccounts, int ShortAccounts, int ActiveAccounts, double ConsensusPercent, string Message)
{
    public static TraderFlow NotReady(string message, int longs, int shorts) => new(false, "", longs, shorts, longs + shorts, 0, message);
}
record SignalRecord(string Id, string Coin, string Dex, string Direction, double Entry, double Stop, double Target, DateTimeOffset CreatedAt, double Rsi, double Ema20, double Ema50, double Macd, double MacdSignal, double MarkAtEntry, string Status, double? ExitPrice, DateTimeOffset? ClosedAt, List<NewsHeadline> Headlines)
{
    public string Strategy { get; init; } = "classic";
    public string TraderNote { get; init; } = "";
    public int NewsScore { get; init; }
    // Historical signals did not persist their source; never guess it during automatic exit tracking.
    public string PriceSource { get; init; } = "Unknown";
}
record DashboardState(DateTimeOffset UpdatedAt, List<MarketView> Markets);
record MarketView(string Coin, string Dex)
{
    public string TradingViewSymbol { get; set; } = "";
    public double? Price { get; set; } public string PriceSource { get; set; } = "—"; public DateTimeOffset? PriceUpdatedAt { get; set; } public DateTimeOffset UpdatedAt { get; set; }
    public List<Candle> Candles { get; set; } = []; public List<SignalRecord> Signals { get; set; } = [];
    public Dictionary<string, TechnicalSnapshot>? Technicals { get; set; } public MarketData? MarketData { get; set; } public NewsView? News { get; set; } public string Reason { get; set; } = "Başlangıç verisi bekleniyor.";
}
