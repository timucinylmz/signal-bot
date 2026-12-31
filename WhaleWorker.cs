// Read-only: follows selected Hyperliquid accounts and e-mails when they open or close large positions.
using System.Globalization;
using System.Text.Json;

sealed class WhaleWorker(
    BotConfig config,
    BotStore store,
    HyperliquidClient hl,
    EmailOutboxService emailOutbox,
    ILogger<WhaleWorker> logger) : BackgroundService
{
    private const int MaxPerCoin = 5, MaxCandidates = 300;
    private readonly string[] Coins = config.Markets.Select(m => m.Coin).ToArray(); // same watch list as the signal scan
    private static readonly string StatePath = Path.Combine(AppContext.BaseDirectory, "whale-state.json");
    private static readonly string ResultsPath = Path.Combine(AppContext.BaseDirectory, "whale-results.csv");
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    private readonly object _gate = new();
    private WhaleState _state = new();
    private DateTimeOffset? _lastCheckAt;
    private string? _lastError;
    private bool _scanRunning;

    public WhaleSnapshot GetSnapshot()
    {
        lock (_gate)
        {
            var open = _state.Positions
                .Where(kv => kv.Value.Alerted)
                .Select(kv =>
                {
                    var parts = kv.Key.Split('|');
                    var p = kv.Value;
                    var coin = parts.Length > 1 ? parts[1] : "";
                    var side = p.Size > 0 ? "LONG" : "SHORT";
                    var current = PriceOf(coin);
                    double? ret = current is { } x && p.EntryPrice > 0
                        ? ((x / p.EntryPrice - 1) * (p.Size > 0 ? 1 : -1) - BotConstants.RoundTripCostPct) * 100
                        : null;
                    return new WhaleOpenPositionView(parts[0], coin, side, p.EntryPrice, current, ret, p.OpenedAt, p.Experimental);
                })
                .OrderByDescending(x => x.OpenedAt)
                .ToList();
            return new WhaleSnapshot(_state.LastScan, _lastCheckAt, _scanRunning, _lastError, _state.Accounts.ToList(), open);
        }
    }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        Load();
        if (_state.RulesVersion < 3) { _state.RulesVersion = 3; _state.LastScan = DateTimeOffset.MinValue; } // re-select with funding included
        if (_state.Outbox.Count > 0)
        {
            var migrated = emailOutbox.Migrate(_state.Outbox);
            _state.Outbox.Clear();
            Save();
            logger.LogInformation("Migrated {Count} legacy whale e-mails to shared outbox", migrated);
        }

        var seconds = int.TryParse(Environment.GetEnvironmentVariable("WHALE_POLL_SECONDS"), out var s) ? s : 60;
        Task scan = Task.CompletedTask;
        var retryScanAt = DateTimeOffset.MinValue;
        await BackfillExitsAsync(ct);
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var now = DateTimeOffset.UtcNow;
                if (scan.IsCompleted && now >= retryScanAt && now - _state.LastScan >= TimeSpan.FromDays(7))
                {
                    retryScanAt = now.AddHours(6);
                    scan = Task.Run(() => RescanAsync(ct), ct);
                }
                await CheckPositionsAsync(ct);
                _lastCheckAt = DateTimeOffset.UtcNow;
                _lastError = null;
                await Task.Delay(TimeSpan.FromSeconds(seconds), ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                _lastError = ex.Message;
                logger.LogWarning(ex, "Whale check failed");
                try { await Task.Delay(TimeSpan.FromSeconds(30), ct); }
                catch (OperationCanceledException) { break; }
            }
        }
    }

    // ---- position tracking ----
    private async Task CheckPositionsAsync(CancellationToken ct)
    {
        List<(string Address, string Coin, bool Listed, bool Experimental)> watch;
        lock (_gate)
        {
            var listed = _state.Accounts.Where(a => Coins.Contains(a.Coin, StringComparer.OrdinalIgnoreCase))
                .Select(a => (a.Address, a.Coin, true, a.Experimental)).ToList();
            // an account removed from the list is still followed until its announced position closes
            var orphaned = _state.Positions.Where(p => p.Value.Alerted).Select(p => p.Key.Split('|'))
                .Where(k => !listed.Any(a => string.Equals(a.Address, k[0], StringComparison.OrdinalIgnoreCase) && string.Equals(a.Coin, k[1], StringComparison.OrdinalIgnoreCase)))
                .Select(k => (k[0], k[1], false, false));
            watch = listed.Concat(orphaned).ToList();
            foreach (var key in _state.Positions.Keys.ToList())
                if (!watch.Any(w => string.Equals(Key(w.Address, w.Coin), key, StringComparison.OrdinalIgnoreCase)))
                    _state.Positions.Remove(key);
        }

        var refreshedDexes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var group in watch.GroupBy(w => (w.Address, Dex: DexOf(w.Coin))))
        {
            Dictionary<string, (double Size, double Value)> held;
            try { held = await GetPositionsAsync(group.Key.Address, group.Key.Dex, ct); }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or KeyNotFoundException or InvalidOperationException && !ct.IsCancellationRequested)
            { continue; } // unknown is not the same as closed

            // Reuse BotWorker's Hyperliquid mid-price cache first; only query allMids for DEXes with missing/stale coins.
            var dexCoins = watch.Where(w => string.Equals(DexOf(w.Coin), group.Key.Dex, StringComparison.OrdinalIgnoreCase)).Select(w => w.Coin).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (refreshedDexes.Add(group.Key.Dex) && dexCoins.Any(c => PriceOf(c) is null))
                await RefreshPriceAsync(group.Key.Dex, ct);

            foreach (var w in group) Apply(w.Address, w.Coin, w.Experimental, w.Listed, held.GetValueOrDefault(w.Coin));
        }
        lock (_gate) Save();
    }

    private async Task<Dictionary<string, (double, double)>> GetPositionsAsync(string address, string dex, CancellationToken ct)
    {
        using var doc = await hl.PostInfoAsync(new { type = "clearinghouseState", user = address, dex }, ct, throttle: false, timeoutSeconds: 60);
        var result = new Dictionary<string, (double, double)>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in doc.RootElement.GetProperty("assetPositions").EnumerateArray())
        {
            var p = row.GetProperty("position");
            var coin = p.GetProperty("coin").GetString()!;
            if (dex.Length > 0 && !coin.Contains(':')) coin = $"{dex}:{coin}";
            result[coin] = (JsonUtil.N(p, "szi"), Math.Abs(JsonUtil.N(p, "positionValue")));
        }
        return result;
    }

    private void Apply(string address, string coin, bool experimental, bool listed, (double Size, double Value) now)
    {
        lock (_gate)
        {
            var key = Key(address, coin);
            var size = now.Size;
            if (!_state.Positions.TryGetValue(key, out var p))
            {
                // first look at this account: an already open position is not a new opening
                _state.Positions[key] = new WhalePosition { Size = size, Peak = Math.Abs(size), Baseline = size != 0 };
                return;
            }
            var changed = false;
            var turned = p.Size != 0 && (size == 0 || Math.Sign(size) != Math.Sign(p.Size));
            if (turned)
            {
                if (p.Alerted) { AnnounceClose(address, coin, p); changed = true; }
                _state.Positions[key] = p = new WhalePosition();
                if (!listed) { _state.Positions.Remove(key); Save(); return; }
            }
            p.Size = size;
            p.Peak = Math.Max(p.Peak, Math.Abs(size));
            if (p.Alerted)
            {
                if (!p.ReduceSent && Math.Abs(size) <= p.Peak * 0.5) { p.ReduceSent = true; AnnounceReduce(address, coin, p); changed = true; }
            }
            else if (!p.Baseline && listed && now.Value >= WhaleEvaluator.MinNotional && PriceOf(coin) is { } price)
            {
                p.Alerted = true;
                p.EntryPrice = price;
                p.OpenedAt = DateTimeOffset.UtcNow;
                p.Experimental = experimental;
                changed = true;
                var side = size > 0 ? "LONG" : "SHORT";
                Queue($"[BALİNA{(experimental ? " - DENEYSEL" : "")}] {coin} {side} açtı",
                    $"Hesap: {address}\nVarlık: {coin}\nYön: {side}\nPozisyon: ${now.Value:N0}\nŞu anki fiyat: {price:G10}\n{Trend(coin)}\n{Stats(address, coin)}\nhttps://app.hyperliquid.xyz/explorer/address/{address}\n\nTeknik teyit uygulanmadı. Emir gönderilmedi; kayıp riski vardır.");
            }
            if (changed) Save();
        }
    }

    private void AnnounceReduce(string address, string coin, WhalePosition p) =>
        Queue($"[BALİNA] {coin} pozisyon yarıdan fazla azaltıldı",
            $"Hesap: {address}\nVarlık: {coin}\nYön: {(p.Size > 0 ? "LONG" : "SHORT")}\nKalan: en yüksek büyüklüğün %{Math.Abs(p.Size) / p.Peak * 100:F0}'i\nŞu anki fiyat: {PriceOf(coin):G10}\nAçılış bildirimindeki fiyat: {p.EntryPrice:G10}");

    private void AnnounceClose(string address, string coin, WhalePosition p)
    {
        var side = p.Size > 0 ? "LONG" : "SHORT";
        var exit = PriceOf(coin);
        var closedAt = DateTimeOffset.UtcNow;
        double? change = exit is { } x && p.EntryPrice > 0 ? (x / p.EntryPrice - 1) * (p.Size > 0 ? 1 : -1) - BotConstants.RoundTripCostPct : null;
        Queue($"[BALİNA] {coin} {side} kapatıldı",
            $"Hesap: {address}\nVarlık: {coin}\nKapanan yön: {side}\nŞu anki fiyat: {exit:G10}\nAçılış bildirimindeki fiyat: {p.EntryPrice:G10}\nTakip etseydin (komisyon düşülmüş, funding hariç): {(change is null ? "bilinmiyor" : (change.Value * 100).ToString("F2") + "%")}");
        WhaleResultsCsv.AppendClose(ResultsPath, p.OpenedAt, closedAt, address, coin, side, p.Experimental, p.EntryPrice, exit, BotConstants.RoundTripCostPct, logger);
    }

    private double? PriceOf(string coin) => hl.TryGetFreshPrice(coin, TimeSpan.FromMinutes(2));

    private async Task RefreshPriceAsync(string dex, CancellationToken ct)
    {
        try { await hl.GetAllMidsAsync(dex, ct, timeoutSeconds: 20); }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or InvalidOperationException && !ct.IsCancellationRequested)
        { logger.LogWarning("Whale price request failed: {Reason}", ex.Message); }
    }

    // Fill exit prices that could not be read when the close was announced, from the candle at that time.
    private async Task BackfillExitsAsync(CancellationToken ct)
    {
        if (!File.Exists(ResultsPath)) return;
        string[]? lines = null;
        var changed = false;
        try
        {
            lines = File.ReadAllLines(ResultsPath);
            for (var i = 1; i < lines.Length; i++)
            {
                var f = lines[i].Split(',');
                if (f.Length < 9 || f[7].Length > 0 || !DateTimeOffset.TryParse(f[1], Inv, DateTimeStyles.AssumeUniversal, out var closed) ||
                    !double.TryParse(f[6], NumberStyles.Float, Inv, out var entry) || entry <= 0) continue;
                var interval = DateTimeOffset.UtcNow - closed < TimeSpan.FromDays(3) ? "1m" : "15m";
                var at = closed.ToUnixTimeMilliseconds();
                using var doc = await hl.PostInfoAsync(new { type = "candleSnapshot", req = new { coin = f[3], interval, startTime = at - 900_000, endTime = at } }, ct, throttle: false, timeoutSeconds: 30);
                var exit = doc.RootElement.EnumerateArray().Select(c => JsonUtil.N(c, "c")).LastOrDefault();
                if (exit <= 0) continue;
                f[7] = exit.ToString("G10", Inv);
                f[8] = (((exit / entry - 1) * (f[4] == "LONG" ? 1 : -1) - BotConstants.RoundTripCostPct) * 100).ToString("F3", Inv);
                lines[i] = string.Join(",", f);
                changed = true;
            }
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Could not fill missing whale exit prices");
        }
        finally
        {
            if (changed && lines is not null)
            {
                try { WhaleResultsCsv.SaveLinesAtomic(ResultsPath, lines); }
                catch (IOException ex) { logger.LogWarning(ex, "Could not save backfilled whale results"); }
            }
        }
    }

    private string Trend(string coin)
    {
        var t = store.GetState().Markets.FirstOrDefault(m => string.Equals(m.Coin, coin, StringComparison.OrdinalIgnoreCase))?.Technicals;
        string Dir(string tf) => t is not null && t.TryGetValue(tf, out var v) ? (v.Ema20 > v.Ema50 ? "yukarı" : "aşağı") : "veri yok";
        return $"Bilgi: 4 saatlik trend {Dir("4h")}, günlük trend {Dir("1d")}";
    }

    private string Stats(string address, string coin) => _state.Accounts.FirstOrDefault(a => string.Equals(a.Address, address, StringComparison.OrdinalIgnoreCase) && string.Equals(a.Coin, coin, StringComparison.OrdinalIgnoreCase)) is { } a
        ? $"Hesabın bu varlıkta son 90 günü (seçim anında, funding dahil): {a.Trips} kapanmış pozisyon, net ${a.Net:N0}, ortanca tutma {a.HoldHours:F1} saat" : "";

    // ---- weekly re-selection ----
    private async Task RescanAsync(CancellationToken ct)
    {
        _scanRunning = true;
        try
        {
            logger.LogInformation("Weekly whale scan started");
            List<WhaleAccount> old;
            lock (_gate) old = _state.Accounts.ToList();
            using var board = await hl.GetJsonStreamAsync(config.TraderLeaderboardUrl, ct);
            var candidates = new List<(string Address, double Pnl)>();
            foreach (var row in board.RootElement.GetProperty("leaderboardRows").EnumerateArray())
            {
                var w = row.GetProperty("windowPerformances").EnumerateArray().ToDictionary(x => x[0].GetString()!, x => x[1]);
                if (!w.TryGetValue("month", out var month) || !w.TryGetValue("allTime", out var all)) continue;
                double account = JsonUtil.N(row, "accountValue"), pnl = JsonUtil.N(month, "pnl"), volume = JsonUtil.N(month, "vlm");
                if (account < 100_000 || pnl <= 0 || JsonUtil.N(all, "pnl") <= 0 || volume <= 0 || volume / account > 150) continue;
                candidates.Add((row.GetProperty("ethAddress").GetString()!, pnl));
            }
            var addresses = old.Select(a => a.Address).Concat(candidates.OrderByDescending(c => c.Pnl).Take(MaxCandidates).Select(c => c.Address))
                .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (candidates.Count == 0) return;

            var found = new List<WhaleCoinEval>();
            var failed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var address in addresses)
            {
                try { found.AddRange(await EvaluateAsync(address, ct)); }
                catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or KeyNotFoundException or InvalidOperationException && !ct.IsCancellationRequested)
                { failed.Add(address); }
            }
            if (failed.Count > addresses.Count / 5) { logger.LogWarning("Whale scan had too many failures; keeping the old list"); return; }

            var next = new List<WhaleAccount>();
            foreach (var coin in Coins)
            {
                // current members stay while they meet the looser rule; unreadable ones are kept
                var keep = found.Where(f => f.Account.Coin == coin && f.Stay && old.Any(o => o.Coin == coin && string.Equals(o.Address, f.Account.Address, StringComparison.OrdinalIgnoreCase) && !o.Experimental)).Select(f => f.Account)
                    .Concat(old.Where(o => o.Coin == coin && failed.Contains(o.Address))).ToList();
                var add = found.Where(f => f.Account.Coin == coin && f.Enter && !keep.Any(k => string.Equals(k.Address, f.Account.Address, StringComparison.OrdinalIgnoreCase))).Select(f => f.Account)
                    .OrderByDescending(a => a.Consistency).Take(Math.Max(0, MaxPerCoin - keep.Count));
                var main = keep.Concat(add).ToList();
                if (main.Count == 0)
                    main = found.Where(f => f.Account.Coin == coin && f.Fallback).Select(f => f.Account with { Experimental = true }).OrderByDescending(a => a.Consistency).Take(2).ToList();
                next.AddRange(main);
            }
            var added = next.Where(n => !old.Any(o => string.Equals(o.Address, n.Address, StringComparison.OrdinalIgnoreCase) && o.Coin == n.Coin)).ToList();
            var removed = old.Where(o => !next.Any(n => string.Equals(n.Address, o.Address, StringComparison.OrdinalIgnoreCase) && n.Coin == o.Coin)).ToList();
            static string Line(WhaleAccount a) => $"  {a.Coin} {a.Address}{(a.Experimental ? " (deneysel)" : "")} net ${a.Net:N0}, {a.Trips} pozisyon";
            lock (_gate)
            {
                _state.Accounts = next;
                _state.LastScan = DateTimeOffset.UtcNow;
                Queue("[BALİNA] Haftalık hesap listesi",
                    $"Listeye giren ({added.Count}):\n{string.Join("\n", added.Select(Line))}\n\nListeden çıkan ({removed.Count}):\n{string.Join("\n", removed.Select(Line))}\n\nToplam takip: {next.Count}. Çıkan hesabın bildirilmiş açık pozisyonu kapanana kadar izlenir.");
                Save();
            }
            logger.LogInformation("Weekly whale scan finished: {Count} entries, {Added} added, {Removed} removed", next.Count, added.Count, removed.Count);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex) { _lastError = ex.Message; logger.LogWarning(ex, "Weekly whale scan failed; keeping the old list"); }
        finally { _scanRunning = false; }
    }

    private async Task<List<WhaleCoinEval>> EvaluateAsync(string address, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        long from = now - 90L * 86_400_000, split = now - 30L * 86_400_000;
        var fills = new List<JsonElement>();
        var seen = new HashSet<string>();
        var result = new List<WhaleCoinEval>();
        var complete = false;
        for (var page = 0; page < 12 && !complete; page++)
        {
            using var doc = await hl.PostInfoAsync(new { type = "userFillsByTime", user = address, startTime = from, aggregateByTime = true }, ct, throttle: true, timeoutSeconds: 60);
            var batch = doc.RootElement.EnumerateArray().Select(e => e.Clone()).ToList();
            var countBefore = fills.Count;
            foreach (var f in batch)
                if (seen.Add($"{JsonUtil.Raw(f, "coin")}|{JsonUtil.Raw(f, "tid")}|{JsonUtil.Raw(f, "time")}|{JsonUtil.Raw(f, "oid")}"))
                    fills.Add(f);
            // aggregated pages can be shorter than 2000 although more fills exist
            if (fills.Count == countBefore) { complete = true; break; }
            var last = batch.Max(f => JsonUtil.L(f, "time"));
            if (page == 0 && batch.Count >= 1900 && last - batch.Min(f => JsonUtil.L(f, "time")) < 5L * 86_400_000) return result; // bot or market maker
            from = last;
        }
        if (!complete) return result; // recent fills may be missing

        // Cheap pre-filter before calling userFunding and clearinghouseState.
        var fromWindow = now - 90L * 86_400_000;
        var preCandidates = new List<string>();
        foreach (var coin in Coins)
        {
            var pre = WhaleEvaluator.EvaluateCoin(address, coin, fills, null, split, fromWindow, now);
            if (pre is not null && pre.PreStay) preCandidates.Add(coin);
        }
        if (preCandidates.Count == 0) return result;

        var fundingByCoin = await FetchFundingAsync(address, fromWindow, now, ct);
        if (fundingByCoin is null) throw new InvalidOperationException("Funding history incomplete");

        var states = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
        foreach (var coin in preCandidates)
        {
            fundingByCoin.TryGetValue(coin, out var coinFunding);
            var eval = WhaleEvaluator.EvaluateCoin(address, coin, fills, coinFunding ?? [], split, fromWindow, now);
            if (eval is null || !eval.Stay) continue;

            var dex = DexOf(coin);
            if (!states.TryGetValue(dex, out var state))
            {
                using var doc = await hl.PostInfoAsync(new { type = "clearinghouseState", user = address, dex }, ct, throttle: true, timeoutSeconds: 60);
                states[dex] = state = doc.RootElement.Clone();
            }
            var openLoss = state.GetProperty("assetPositions").EnumerateArray().Select(x => x.GetProperty("position"))
                .Where(x => string.Equals(JsonUtil.Raw(x, "coin"), coin, StringComparison.OrdinalIgnoreCase) ||
                            (dex.Length > 0 && string.Equals($"{dex}:{JsonUtil.Raw(x, "coin")}", coin, StringComparison.OrdinalIgnoreCase)))
                .Sum(x => JsonUtil.N(x, "unrealizedPnl"));
            if (openLoss < -0.5 * eval.Account.Net) continue;
            result.Add(eval);
        }
        return result;
    }

    private async Task<Dictionary<string, List<FundingEvent>>?> FetchFundingAsync(string address, long fromMs, long nowMs, CancellationToken ct)
    {
        var byCoin = new Dictionary<string, List<FundingEvent>>(StringComparer.OrdinalIgnoreCase);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var start = fromMs;
        for (var page = 0; page < 20; page++)
        {
            using var doc = await hl.PostInfoAsync(
                new { type = "userFunding", user = address, startTime = start, endTime = nowMs },
                ct, throttle: true, timeoutSeconds: 60);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return null;
            var batch = doc.RootElement.EnumerateArray().ToList();
            var added = 0;
            long maxTime = start;
            foreach (var row in batch)
            {
                if (!row.TryGetProperty("delta", out var delta)) continue;
                var coin = JsonUtil.Raw(delta, "coin");
                var time = JsonUtil.L(row, "time");
                var usdc = JsonUtil.N(delta, "usdc");
                if (time > maxTime) maxTime = time;
                if (!seen.Add($"{coin}|{time}|{JsonUtil.Raw(delta, "usdc")}|{JsonUtil.Raw(delta, "szi")}")) continue;
                if (!byCoin.TryGetValue(coin, out var list)) byCoin[coin] = list = [];
                list.Add(new FundingEvent(time, usdc));
                added++;
            }
            if (batch.Count < 500 || added == 0) return byCoin;
            start = maxTime;
        }
        return null; // hit page cap
    }

    private void Queue(string subject, string body)
    {
        emailOutbox.Enqueue(subject, body);
        logger.LogInformation("Whale alert: {Subject}", subject);
    }

    private void Load()
    {
        try
        {
            if (File.Exists(StatePath)) { _state = JsonSerializer.Deserialize<WhaleState>(File.ReadAllText(StatePath)) ?? Seed(); return; }
        }
        catch (Exception ex) when (ex is IOException or JsonException)
        {
            logger.LogWarning(ex, "Could not read whale state; starting from the initial list");
            try { File.Move(StatePath, StatePath + $".corrupt-{DateTime.UtcNow:yyyyMMddHHmmss}"); } catch (IOException) { }
        }
        _state = Seed();
    }

    // Initial list from the scan of 2026-12-27.
    private static WhaleState Seed() => new()
    {
        LastScan = new DateTimeOffset(2026, 12, 27, 0, 0, 0, TimeSpan.Zero),
        Accounts =
        [
            new("0xf220c9b7b4c0e5e785ebe4b40b17576ce24473e0", "BTC", false, 13, 907264, 29.9, 322965),
            new("0xc3602c55a23475df22818f78ac9d84c8b96dbda0", "BTC", false, 34, 442571, 28.7, 132363),
            new("0xe867fbdad3291530e41530301ecb77693850c78e", "BTC", false, 22, 421697, 1.2, 38503),
            new("0x3a7f29e8d0e3f8131670c3849ae37860512b62df", "BTC", false, 13, 236975, 38.1, 85001),
            new("0xc3602c55a23475df22818f78ac9d84c8b96dbda0", "ETH", false, 31, 130229, 32.2, 64524),
            new("0x523852be2db1a76a0e088ecbff32e849544054e5", "ETH", false, 11, 82679, 2.8, 33001),
            new("0x427070e33d630b0476bedba5d53db224913eb946", "xyz:NVDA", true, 22, 430634, 1.6, 73415),
            new("0xd6e1a6f7bb47aca69aaa511210227d40926ff256", "xyz:ANT", true, 21, 150577, 6.0, 6030),
        ]
    };

    private void Save()
    {
        try
        {
            File.WriteAllText(StatePath + ".tmp", JsonSerializer.Serialize(_state));
            File.Move(StatePath + ".tmp", StatePath, true);
        }
        catch (IOException ex) { logger.LogWarning(ex, "Could not save whale state"); }
    }

    private static string Key(string address, string coin) => $"{address}|{coin}";
    private static string DexOf(string coin) => coin.Contains(':') ? coin.Split(':')[0] : "";
}
