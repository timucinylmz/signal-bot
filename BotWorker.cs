using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

sealed class BotWorker(
    BotConfig config,
    BotStore store,
    HyperliquidClient hl,
    EmailOutboxService emailOutbox,
    ILogger<BotWorker> logger) : BackgroundService
{
    private readonly HashSet<string> _binanceFallbackMarkets = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _traderRequestSlots = new(4, 4);
    private List<LeaderAccount>? _leaderAccounts;
    private DateTimeOffset _leadersLoadedAt = DateTimeOffset.MinValue;
    private readonly Dictionary<string, (DateTimeOffset At, List<LeaderAccount> Accounts)> _whaleAccountsByMarket = new(StringComparer.OrdinalIgnoreCase);
    private DateTimeOffset _lastScan = DateTimeOffset.MinValue;
    private bool _scanFailed;
    private readonly Dictionary<string, List<Candle>> _candleCache = new();
    private DateTimeOffset _lastExitCheck = DateTimeOffset.MinValue;
    private readonly Dictionary<string, long> _checkedUntil = new();
    private DateTimeOffset _lastPricePoll = DateTimeOffset.MinValue;

    public DateTimeOffset? LastScanAt { get; private set; }
    public string? LastScanError { get; private set; }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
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
                var bucketSeconds = Math.Clamp(config.ScanEveryMinutes, 5, 1440) * 60L;
                if ((now.ToUnixTimeSeconds() - 15) / bucketSeconds != (_lastScan.ToUnixTimeSeconds() - 15) / bucketSeconds
                    || (_scanFailed && now - _lastScan >= TimeSpan.FromMinutes(2)))
                {
                    _scanFailed = false;
                    LastScanError = null;
                    foreach (var market in config.Markets)
                    {
                        await Task.Delay(TimeSpan.FromSeconds(2), stoppingToken);
                        try { await ScanMarketAsync(market, stoppingToken); }
                        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
                        catch (Exception ex)
                        {
                            _scanFailed = true;
                            LastScanError = $"{market.Coin}: {ex.Message}";
                            store.SetStatus(market, $"API tarama hatası: {ex.Message}");
                            logger.LogWarning(ex, "Scan failed for {Coin}", market.Coin);
                        }
                    }
                    _lastScan = now;
                    LastScanAt = DateTimeOffset.UtcNow;
                }
                await Task.Delay(TimeSpan.FromSeconds(2), stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                LastScanError = ex.Message;
                logger.LogError(ex, "Worker iteration failed");
                await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken);
            }
        }
    }

    private async Task UpdatePricesAsync(CancellationToken ct)
    {
        foreach (var dex in config.Markets.Select(m => m.Dex).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var dexMarkets = config.Markets.Where(m => string.Equals(m.Dex, dex, StringComparison.OrdinalIgnoreCase)).ToList();
            if (hl.IsBackingOff(DateTimeOffset.UtcNow))
            {
                foreach (var market in dexMarkets)
                {
                    if (!string.IsNullOrWhiteSpace(market.BinanceSymbol))
                    {
                        try { await UpdateBinancePriceAsync(market, ct); }
                        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
                        { store.SetStatus(market, $"Hyperliquid ve Binance fiyat verisi şu anda erişilemiyor: {ex.Message}"); }
                    }
                    else store.SetStatus(market, "Hyperliquid API geçici olarak erişilemiyor; bu market için yedek kaynak tanımlı değil.");
                }
                continue;
            }
            try
            {
                var mids = await hl.GetAllMidsAsync(dex, ct);
                foreach (var market in dexMarkets)
                {
                    if (mids.TryGetValue(market.Coin, out var value) && value > 0)
                    {
                        if (_binanceFallbackMarkets.Contains(market.Coin) && !string.IsNullOrWhiteSpace(market.BinanceSymbol))
                            await UpdateBinancePriceAsync(market, ct);
                        else
                            store.UpdatePrice(market.Coin, market.Dex, value, DateTimeOffset.UtcNow, "Hyperliquid");
                    }
                    else store.SetStatus(market, "Fiyat verisi henüz dönmedi; sembol/DEX ayarını kontrol edin.");
                }
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
            {
                hl.RecordFailure(ex);
                foreach (var market in dexMarkets)
                {
                    if (!string.IsNullOrWhiteSpace(market.BinanceSymbol))
                    {
                        try { await UpdateBinancePriceAsync(market, ct); }
                        catch (Exception fallbackEx) when (fallbackEx is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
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
        using var doc = JsonDocument.Parse(await hl.GetStringAsync(url, ct));
        var price = JsonUtil.N(doc.RootElement, "price");
        if (price > 0)
            store.UpdatePrice(market.Coin, market.Dex, price, DateTimeOffset.UtcNow, "Binance Spot");
    }

    private async Task<MarketData> GetBinanceMarketDataAsync(MarketConfig market, CancellationToken ct)
    {
        var url = $"{config.BinanceMarketDataUrl.TrimEnd('/')}/api/v3/ticker/24hr?symbol={Uri.EscapeDataString(market.BinanceSymbol)}";
        using var doc = JsonDocument.Parse(await hl.GetStringAsync(url, ct));
        var price = JsonUtil.N(doc.RootElement, "lastPrice");
        var volume = JsonUtil.N(doc.RootElement, "quoteVolume");
        return new MarketData(price, price, null, null, volume, "Binance Spot");
    }

    // Closed candles are kept in memory; only newer ones are requested (the API limits request weight).
    private async Task<List<Candle>> GetHyperliquidCandlesAsync(MarketConfig market, string interval, DateTimeOffset now, int historyDays, CancellationToken ct)
    {
        var key = $"{market.Coin}|{interval}";
        var intervalMs = interval switch { "1m" => 60_000L, "5m" => 300_000L, "15m" => 900_000L, "1h" => 3_600_000L, "4h" => 14_400_000L, "1d" => 86_400_000L, _ => 0L };
        var nowMs = now.ToUnixTimeMilliseconds();
        var oldest = now.AddDays(-historyDays).ToUnixTimeMilliseconds();
        var cached = _candleCache.GetValueOrDefault(key) ?? [];
        cached.RemoveAll(c => c.EndMs < oldest);
        // no candle can have closed since the last one we hold
        if (cached.Count > 0 && intervalMs > 0 && nowMs < cached[^1].EndMs + intervalMs) return cached.ToList();
        var start = cached.Count > 0 ? cached[^1].EndMs + 1 : oldest;
        var request = new { type = "candleSnapshot", req = new { coin = market.Coin, interval, startTime = start, endTime = nowMs } };
        using var doc = await hl.PostInfoAsync(request, ct);
        var fresh = doc.RootElement.EnumerateArray().Select(e => new Candle(JsonUtil.N(e, "o"), JsonUtil.N(e, "h"), JsonUtil.N(e, "l"), JsonUtil.N(e, "c"), JsonUtil.N(e, "v"), JsonUtil.L(e, "T")))
            .Where(c => c.Close > 0 && c.High > 0 && c.Low > 0 && c.EndMs <= nowMs - 5000); // margin in case the local clock runs ahead
        var merged = cached.Concat(fresh).DistinctBy(c => c.EndMs).OrderBy(c => c.EndMs).ToList();
        _candleCache[key] = merged;
        return merged.ToList();
    }

    private async Task<List<Candle>> GetBinanceCandlesAsync(MarketConfig market, string interval, DateTimeOffset now, int historyDays, CancellationToken ct)
    {
        var candles = new List<Candle>();
        var start = now.AddDays(-historyDays).ToUnixTimeMilliseconds();
        var end = now.ToUnixTimeMilliseconds();
        for (var page = 0; page < 10 && start < end; page++)
        {
            var url = $"{config.BinanceMarketDataUrl.TrimEnd('/')}/api/v3/klines?symbol={Uri.EscapeDataString(market.BinanceSymbol)}&interval={Uri.EscapeDataString(interval)}&startTime={start}&endTime={end}&limit=1000";
            using var doc = JsonDocument.Parse(await hl.GetStringAsync(url, ct));
            var batch = doc.RootElement.EnumerateArray().Select(row => new Candle(
                At(row, 1), At(row, 2), At(row, 3), At(row, 4), At(row, 5), row[6].GetInt64()))
                .Where(c => c.Close > 0 && c.EndMs <= end - 5000).ToList();
            if (batch.Count == 0) break;
            candles.AddRange(batch);
            start = batch[^1].EndMs + 1;
            if (batch.Count < 1000) break;
        }
        return candles.GroupBy(c => c.EndMs).Select(g => g.First()).OrderBy(c => c.EndMs).ToList();
    }

    private static double At(JsonElement row, int index) =>
        double.TryParse(row[index].ToString(), CultureInfo.InvariantCulture, out var value) ? value : 0;

    private async Task ScanMarketAsync(MarketConfig market, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        var intervals = config.ScanIntervals.Append(config.ChartInterval).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var candlesByInterval = new Dictionary<string, List<Candle>>(StringComparer.OrdinalIgnoreCase);
        var usedBinance = false;
        var shortHistory = false; // newly listed market: not enough daily candles yet
        foreach (var interval in intervals)
        {
            var historyDays = interval switch { "15m" => 30, "1h" => 35, "4h" => 100, "1d" => 420, _ => 30 };
            List<Candle> candles;
            if (hl.IsBackingOff(now) && !string.IsNullOrWhiteSpace(market.BinanceSymbol))
            {
                try { candles = await GetBinanceCandlesAsync(market, interval, now, historyDays, ct); }
                catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
                {
                    _scanFailed = true;
                    store.SetStatus(market, $"Hyperliquid ve Binance mum verisi şu anda erişilemiyor: {ex.Message}");
                    return;
                }
                usedBinance = true;
                _binanceFallbackMarkets.Add(market.Coin);
                store.SetStatus(market, "Hyperliquid API geçici olarak erişilemiyor; veri Binance Spot yedeğinden.");
            }
            else if (hl.IsBackingOff(now))
            {
                _scanFailed = true;
                store.SetStatus(market, "Hyperliquid API geçici olarak erişilemiyor; bu market için yedek kaynak tanımlı değil.");
                return;
            }
            else try { candles = await GetHyperliquidCandlesAsync(market, interval, now, historyDays, ct); }
            catch (Exception ex) when (!string.IsNullOrWhiteSpace(market.BinanceSymbol) && ex is (HttpRequestException or TaskCanceledException) && !ct.IsCancellationRequested)
            {
                hl.RecordFailure(ex);
                logger.LogWarning("Hyperliquid candles unavailable for {Coin}/{Interval}; using Binance spot {Symbol}", market.Coin, interval, market.BinanceSymbol);
                candles = await GetBinanceCandlesAsync(market, interval, now, historyDays, ct);
                usedBinance = true;
                _binanceFallbackMarkets.Add(market.Coin);
                store.SetStatus(market, "Kaynak Binance Spot; Hyperliquid API erişilemiyor.");
            }
            if (interval == "1d" && config.UseTrendStrategy && candles.Count < 210) { shortHistory = true; continue; }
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
        var chartCandles = candlesByInterval.GetValueOrDefault(config.ChartInterval, candlesByInterval["15m"]).TakeLast(900).ToList();

        MarketData marketData;
        if (usedBinance)
        {
            await UpdateBinancePriceAsync(market, ct);
            marketData = await GetBinanceMarketDataAsync(market, ct);
        }
        else try
        {
            using var contextDoc = await hl.PostInfoAsync(new { type = "metaAndAssetCtxs", dex = market.Dex }, ct);
            var universe = contextDoc.RootElement[0].GetProperty("universe").EnumerateArray().ToList();
            var index = universe.FindIndex(x => string.Equals(x.GetProperty("name").GetString(), market.Coin, StringComparison.OrdinalIgnoreCase));
            if (index < 0) { store.UpdateAnalysis(market, chartCandles, technicals, "Market bu DEX'te bulunamadı."); return; }
            var ctx = contextDoc.RootElement[1][index];
            marketData = new MarketData(JsonUtil.N(ctx, "markPx"), JsonUtil.N(ctx, "oraclePx"), JsonUtil.N(ctx, "funding"), JsonUtil.N(ctx, "premium"), JsonUtil.N(ctx, "dayNtlVlm"), "Hyperliquid");
        }
        catch (Exception ex) when (!string.IsNullOrWhiteSpace(market.BinanceSymbol) && ex is (HttpRequestException or TaskCanceledException) && !ct.IsCancellationRequested)
        {
            hl.RecordFailure(ex);
            _binanceFallbackMarkets.Add(market.Coin);
            usedBinance = true;
            marketData = await GetBinanceMarketDataAsync(market, ct);
            await UpdateBinancePriceAsync(market, ct);
            logger.LogWarning("Using Binance spot stats for {Coin}: {Reason}", market.Coin, ex.Message);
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
        if (!trend && usedBinance)
        {
            store.SetStatus(market, "Başarılı trader akışı Hyperliquid fill verisi gerektiriyor; Binance Spot yedeğiyle sinyal üretilmedi.");
            return;
        }
        var traderFlow = usedBinance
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
        var last = marketData.Mark > 0 ? marketData.Mark : trigger.Close; // price available when the signal is sent
        var rewardRatio = trend ? config.TrendRiskRewardRatio : config.RiskRewardRatio;
        var risk = trigger.Atr * (trend ? config.TrendStopAtrMultiple : config.StopAtrMultiple);
        if (risk <= 0 || risk / last > config.MaxStopDistancePct)
        {
            store.SetStatus(market, $"{direction} adayı atlandı: stop mesafesi %{risk / last * 100:F1}, sınır %{config.MaxStopDistancePct * 100:F1}.");
            return;
        }
        var stop = direction == "LONG" ? last - risk : last + risk;
        var target = direction == "LONG" ? last + risk * rewardRatio : last - risk * rewardRatio;
        var signal = new SignalRecord(Guid.NewGuid().ToString("N"), market.Coin, market.Dex, direction, last, stop, target,
            now, trigger.Rsi, trigger.Ema20, trigger.Ema50, trigger.Macd, trigger.MacdSignal,
            marketData.Mark, "ACTIVE", null, null, news.Headlines)
        { Strategy = !trend ? "classic" : shortHistory ? "trend-short" : "trend", TraderNote = traderNote, NewsScore = news.Score };
        store.AddSignal(signal, chartCandles, technicals, marketData, news, reason);
        if (EmailOutboxService.IsEmailReady(config.Email))
            QueueEmail($"[Perp sinyal{(shortHistory ? " - DENEYSEL" : "")}] {market.Coin} {direction}", signal, marketData, news, reason);
        else
            logger.LogWarning("Signal for {Coin} saved locally; email is not configured yet.", market.Coin);
        logger.LogInformation("Created {Direction} signal for {Coin} at {Entry}", direction, market.Coin, last);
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
                    using var doc = await hl.PostInfoAsync(
                        new { type = "userFillsByTime", user = leader.Address, startTime, endTime, aggregateByTime = true }, ct);
                    if (doc.RootElement.ValueKind != JsonValueKind.Array || doc.RootElement.GetArrayLength() >= 2000)
                        return (Leader: leader, NetFreshNotional: 0d, Complete: false);
                    return (Leader: leader, NetFreshNotional: GetFreshPositionFlow(doc.RootElement, market), Complete: true);
                }
                catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException && !ct.IsCancellationRequested)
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
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or InvalidOperationException && !ct.IsCancellationRequested)
        { return TraderFlow.NotReady($"liderlik tablosu/fill kaynağı okunamadı ({ex.Message})", 0, 0); }
    }

    private async Task<List<LeaderAccount>> GetLeaderAccountsAsync(CancellationToken ct)
    {
        if (_leaderAccounts is not null && DateTimeOffset.UtcNow - _leadersLoadedAt < TimeSpan.FromHours(Math.Clamp(config.TraderLeaderboardRefreshHours, 1, 168)))
            return _leaderAccounts;

        using var doc = await hl.GetJsonStreamAsync(config.TraderLeaderboardUrl, ct);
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

        var candidates = await GetLeaderAccountsAsync(ct);
        var checks = await Task.WhenAll(candidates.Select(async account =>
        {
            await _traderRequestSlots.WaitAsync(ct);
            try
            {
                using var doc = await hl.PostInfoAsync(new { type = "clearinghouseState", user = account.Address, dex = market.Dex }, ct);
                var notional = GetOpenPositionNotional(doc.RootElement, market);
                return (Account: account, Notional: notional, Complete: true);
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or InvalidOperationException && !ct.IsCancellationRequested)
            { return (Account: account, Notional: 0d, Complete: false); }
            finally { _traderRequestSlots.Release(); }
        }));

        var minimum = Math.Max(0, config.WhaleMinOpenPositionNotionalUsd);
        var whales = checks.Where(x => x.Complete && x.Notional >= minimum).Select(x => x.Account).ToList();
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
            var value = Math.Abs(JsonUtil.N(position, "positionValue"));
            if (value <= 0) value = Math.Abs(JsonUtil.N(position, "szi") * JsonUtil.N(position, "entryPx"));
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
            pnl = JsonUtil.N(value, "pnl");
            roi = JsonUtil.N(value, "roi");
            volume = JsonUtil.N(value, "vlm");
            return true;
        }
        return false;
    }

    private static double GetFreshPositionFlow(JsonElement fills, MarketConfig market)
    {
        var rows = fills.EnumerateArray()
            .Where(fill => fill.TryGetProperty("coin", out var coin) && CoinMatches(coin.GetString() ?? "", market.Coin))
            .OrderBy(fill => JsonUtil.L(fill, "time")).ToList();
        var freshLong = 0d;
        var freshShort = 0d;
        foreach (var fill in rows)
        {
            var dir = fill.TryGetProperty("dir", out var d) ? d.GetString() ?? "" : "";
            var size = JsonUtil.N(fill, "sz");
            var price = JsonUtil.N(fill, "px");
            if (size <= 0 || price <= 0) continue;
            var notional = size * price;
            if (dir.Equals("Open Long", StringComparison.OrdinalIgnoreCase)) freshLong += notional;
            else if (dir.Equals("Open Short", StringComparison.OrdinalIgnoreCase)) freshShort += notional;
            else if (dir.Equals("Close Long", StringComparison.OrdinalIgnoreCase)) freshLong = Math.Max(0, freshLong - notional);
            else if (dir.Equals("Close Short", StringComparison.OrdinalIgnoreCase)) freshShort = Math.Max(0, freshShort - notional);
            else if (dir.Equals("Long > Short", StringComparison.OrdinalIgnoreCase))
            {
                freshLong = 0;
                freshShort += Math.Max(0, size - Math.Abs(JsonUtil.N(fill, "startPosition"))) * price;
            }
            else if (dir.Equals("Short > Long", StringComparison.OrdinalIgnoreCase))
            {
                freshShort = 0;
                freshLong += Math.Max(0, size - Math.Abs(JsonUtil.N(fill, "startPosition"))) * price;
            }
        }
        return freshLong - freshShort;
    }

    private static bool CoinMatches(string fillCoin, string configuredCoin) =>
        fillCoin.Equals(configuredCoin, StringComparison.OrdinalIgnoreCase) ||
        fillCoin.EndsWith($":{configuredCoin}", StringComparison.OrdinalIgnoreCase) ||
        configuredCoin.EndsWith($":{fillCoin}", StringComparison.OrdinalIgnoreCase);

    // Stop/target are checked against Hyperliquid candle highs/lows, so wicks and downtime are not missed.
    private async Task UpdateOpenSignalsAsync(CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        if (now - _lastExitCheck < TimeSpan.FromSeconds(60) || hl.IsBackingOff(now)) return;
        _lastExitCheck = now;
        foreach (var signal in store.GetState().Markets.SelectMany(m => m.Signals).Where(s => s.Status == "ACTIVE").ToList())
        {
            var from = _checkedUntil.TryGetValue(signal.Id, out var t) ? t : signal.CreatedAt.ToUnixTimeMilliseconds();
            var interval = now.ToUnixTimeMilliseconds() - from < TimeSpan.FromDays(3).TotalMilliseconds ? "1m" : "15m";
            try
            {
                var request = new { type = "candleSnapshot", req = new { coin = signal.Coin, interval, startTime = from, endTime = now.ToUnixTimeMilliseconds() } };
                using var doc = await hl.PostInfoAsync(request, ct);
                var isLong = signal.Direction == "LONG";
                // only candles that opened after the signal
                foreach (var c in doc.RootElement.EnumerateArray().Where(e => JsonUtil.L(e, "t") >= signal.CreatedAt.ToUnixTimeMilliseconds()).OrderBy(e => JsonUtil.L(e, "t")))
                {
                    double open = JsonUtil.N(c, "o"), high = JsonUtil.N(c, "h"), low = JsonUtil.N(c, "l");
                    if (high <= 0 || low <= 0) continue;
                    var stopHit = isLong ? low <= signal.Stop : high >= signal.Stop;
                    var targetHit = isLong ? high >= signal.Target : low <= signal.Target;
                    if (!stopHit && !targetHit) { _checkedUntil[signal.Id] = JsonUtil.L(c, "t"); continue; }
                    var result = stopHit && targetHit ? "STOP (intrabar ambiguity)" : stopHit ? "STOP" : "TARGET";
                    // a candle that opens beyond the stop fills at the open (gap)
                    var exit = !stopHit ? signal.Target : open <= 0 ? signal.Stop : isLong ? Math.Min(signal.Stop, open) : Math.Max(signal.Stop, open);
                    var at = DateTimeOffset.FromUnixTimeMilliseconds(Math.Min(JsonUtil.L(c, "T"), now.ToUnixTimeMilliseconds()));
                    store.CloseSignal(signal.Id, result, exit, at);
                    _checkedUntil.Remove(signal.Id);
                    logger.LogInformation("Signal {SignalId} closed as {Result}", signal.Id, result);
                    break;
                }
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException && !ct.IsCancellationRequested)
            { logger.LogWarning("Exit check failed for {Coin}, will retry: {Reason}", signal.Coin, ex.Message); }
        }
    }

    private async Task<NewsView> ReadNewsAsync(MarketConfig market, CancellationToken ct)
    {
        try
        {
            var url = config.NewsRssUrlTemplate.Replace("{query}", Uri.EscapeDataString(market.NewsQuery));
            var doc = XDocument.Parse(await hl.GetStringAsync(url, ct));
            var rows = doc.Descendants("item").Select(x => new NewsHeadline(
                JsonUtil.Clip((string?)x.Element("title") ?? "", 512),
                JsonUtil.Clip((string?)x.Element("source") ?? "News RSS", 200),
                DateTimeOffset.TryParse((string?)x.Element("pubDate"), CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) ? date : DateTimeOffset.UtcNow))
                .Where(x => x.Date >= DateTimeOffset.UtcNow.AddHours(-config.NewsLookbackHours)).OrderByDescending(x => x.Date).Take(8).ToList();
            var text = string.Join(" ", rows.Select(x => x.Title)).ToLowerInvariant();
            var negatives = new[] { "hack", "exploit", "fraud", "bankruptcy", "lawsuit", "probe", "ban", "misses estimates", "cuts guidance", "outflows", "suspends" };
            var positives = new[] { "approved", "approval", "beats estimates", "raises guidance", "upgrade", "inflows", "record revenue" };
            var score = positives.Count(k => Regex.IsMatch(text, $@"\b{k}\b")) - negatives.Count(k => Regex.IsMatch(text, $@"\b{k}\b"));
            return new NewsView(Math.Clamp(score, -2, 2), rows, null);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or XmlException && !ct.IsCancellationRequested)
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
                   $"Data source: {market.Source}; mark: {market.Mark:G10}; oracle: {market.Oracle:G10}; funding: {market.Funding:P5}; premium: {market.Premium:P4}\n" +
                   $"News score: {news.Score}\nTimeframe confluence: {timeframeSummary}\n{headlines}\n\nStrateji: {signal.Strategy}\nEmir gönderilmedi. Bu sinyal bir hipotezdir; kayıp riski vardır.";
        emailOutbox.Enqueue(subject, body);
    }
}
