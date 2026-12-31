// Read-only: follows selected Hyperliquid accounts and e-mails when they open or close large positions.
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Net.Mail;
using System.Text.Json;

sealed class WhaleWorker(BotConfig config, BotStore store, ILogger<WhaleWorker> logger) : BackgroundService
{
    private const double MinNotional = 50_000, MinNet = 25_000, FollowerCost = 0.0011;
    private const int MaxPerCoin = 5, MaxCandidates = 300, ScanWeightPerMinute = 400; // the API limit is 1200 per minute per IP
    private readonly string[] Coins = config.Markets.Select(m => m.Coin).ToArray(); // same watch list as the signal scan
    private static readonly string StatePath = Path.Combine(AppContext.BaseDirectory, "whale-state.json");
    private static readonly string ResultsPath = Path.Combine(AppContext.BaseDirectory, "whale-results.csv");
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(60) };
    private readonly object _gate = new();
    private readonly Queue<(DateTime At, int Weight)> _spent = new();
    private WhaleState _state = new();
    private DateTimeOffset _nextMailTry = DateTimeOffset.MinValue;
    private int _mailFailures;

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        Load();
        if (_state.RulesVersion < 2) { _state.RulesVersion = 2; _state.LastScan = DateTimeOffset.MinValue; } // re-select with corrected rules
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
                await FlushMailAsync(ct);
                await Task.Delay(TimeSpan.FromSeconds(seconds), ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (Exception ex) { logger.LogWarning(ex, "Whale check failed"); try { await Task.Delay(TimeSpan.FromSeconds(30), ct); } catch (OperationCanceledException) { break; } }
        }
    }

    // ---- position tracking ----
    private async Task CheckPositionsAsync(CancellationToken ct)
    {
        List<(string Address, string Coin, bool Listed, bool Experimental)> watch;
        lock (_gate)
        {
            var listed = _state.Accounts.Where(a => Coins.Contains(a.Coin)).Select(a => (a.Address, a.Coin, true, a.Experimental)).ToList();
            // an account removed from the list is still followed until its announced position closes
            var orphaned = _state.Positions.Where(p => p.Value.Alerted).Select(p => p.Key.Split('|'))
                .Where(k => !listed.Any(a => a.Address == k[0] && a.Coin == k[1])).Select(k => (k[0], k[1], false, false));
            watch = listed.Concat(orphaned).ToList();
            foreach (var key in _state.Positions.Keys.ToList())
                if (!watch.Any(w => Key(w.Address, w.Coin) == key)) _state.Positions.Remove(key);
        }
        var priced = new HashSet<string>(); // one price request per DEX and cycle
        foreach (var group in watch.GroupBy(w => (w.Address, Dex: DexOf(w.Coin))))
        {
            Dictionary<string, (double Size, double Value)> held;
            try { held = await GetPositionsAsync(group.Key.Address, group.Key.Dex, ct); }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or KeyNotFoundException or InvalidOperationException && !ct.IsCancellationRequested)
            { continue; } // unknown is not the same as closed
            if (priced.Add(group.Key.Dex)) await RefreshPriceAsync(group.Key.Dex, watch.Where(w => DexOf(w.Coin) == group.Key.Dex).Select(w => w.Coin).Distinct().ToList(), ct);
            foreach (var w in group) Apply(w.Address, w.Coin, w.Experimental, w.Listed, held.GetValueOrDefault(w.Coin));
        }
        lock (_gate) Save();
    }

    private async Task<Dictionary<string, (double, double)>> GetPositionsAsync(string address, string dex, CancellationToken ct)
    {
        using var doc = await PostAsync(new { type = "clearinghouseState", user = address, dex }, ct);
        var result = new Dictionary<string, (double, double)>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in doc.RootElement.GetProperty("assetPositions").EnumerateArray())
        {
            var p = row.GetProperty("position");
            var coin = p.GetProperty("coin").GetString()!;
            if (dex.Length > 0 && !coin.Contains(':')) coin = $"{dex}:{coin}";
            result[coin] = (D(p, "szi"), Math.Abs(D(p, "positionValue")));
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
            var alertsBefore = _state.Outbox.Count;
            var turned = p.Size != 0 && (size == 0 || Math.Sign(size) != Math.Sign(p.Size));
            if (turned)
            {
                if (p.Alerted) AnnounceClose(address, coin, p);
                _state.Positions[key] = p = new WhalePosition();
                if (!listed) { _state.Positions.Remove(key); Save(); return; }
            }
            p.Size = size;
            p.Peak = Math.Max(p.Peak, Math.Abs(size));
            if (p.Alerted)
            {
                if (!p.ReduceSent && Math.Abs(size) <= p.Peak * 0.5) { p.ReduceSent = true; AnnounceReduce(address, coin, p); }
            }
            else if (!p.Baseline && listed && now.Value >= MinNotional && PriceOf(coin) is { } price)
            {
                p.Alerted = true; p.EntryPrice = price; p.OpenedAt = DateTimeOffset.UtcNow; p.Experimental = experimental;
                var side = size > 0 ? "LONG" : "SHORT";
                Queue($"[BALİNA{(experimental ? " - DENEYSEL" : "")}] {coin} {side} açtı",
                    $"Hesap: {address}\nVarlık: {coin}\nYön: {side}\nPozisyon: ${now.Value:N0}\nŞu anki fiyat: {price:G10}\n{Trend(coin)}\n{Stats(address, coin)}\nhttps://app.hyperliquid.xyz/explorer/address/{address}\n\nTeknik teyit uygulanmadı. Emir gönderilmedi; kayıp riski vardır.");
            }
            if (_state.Outbox.Count != alertsBefore) Save();
        }
    }

    private void AnnounceReduce(string address, string coin, WhalePosition p) =>
        Queue($"[BALİNA] {coin} pozisyon yarıdan fazla azaltıldı", $"Hesap: {address}\nVarlık: {coin}\nYön: {(p.Size > 0 ? "LONG" : "SHORT")}\nKalan: en yüksek büyüklüğün %{Math.Abs(p.Size) / p.Peak * 100:F0}'i\nŞu anki fiyat: {PriceOf(coin):G10}\nAçılış bildirimindeki fiyat: {p.EntryPrice:G10}");

    private void AnnounceClose(string address, string coin, WhalePosition p)
    {
        var side = p.Size > 0 ? "LONG" : "SHORT";
        var exit = PriceOf(coin);
        double? change = exit is { } x && p.EntryPrice > 0 ? (x / p.EntryPrice - 1) * (p.Size > 0 ? 1 : -1) - FollowerCost : null;
        Queue($"[BALİNA] {coin} {side} kapatıldı",
            $"Hesap: {address}\nVarlık: {coin}\nKapanan yön: {side}\nŞu anki fiyat: {exit:G10}\nAçılış bildirimindeki fiyat: {p.EntryPrice:G10}\nTakip etseydin (komisyon düşülmüş, funding hariç): {(change is null ? "bilinmiyor" : (change.Value * 100).ToString("F2") + "%")}");
        try
        {
            if (!File.Exists(ResultsPath)) File.WriteAllText(ResultsPath, "opened_utc,closed_utc,address,coin,direction,experimental,entry,exit,follower_return_pct\n");
            File.AppendAllText(ResultsPath, string.Join(",", p.OpenedAt.ToString("u"), DateTimeOffset.UtcNow.ToString("u"), address, coin, side, p.Experimental ? 1 : 0,
                p.EntryPrice.ToString("G10", Inv), exit?.ToString("G10", Inv), change is null ? "" : (change.Value * 100).ToString("F3", Inv)) + "\n");
        }
        catch (IOException ex) { logger.LogWarning(ex, "Could not write whale results"); }
    }

    private readonly Dictionary<string, (double Price, DateTime At)> _mids = new(StringComparer.OrdinalIgnoreCase);
    private double? PriceOf(string coin) { lock (_gate) return _mids.TryGetValue(coin, out var m) && DateTime.UtcNow - m.At < TimeSpan.FromMinutes(2) ? m.Price : null; }

    private async Task RefreshPriceAsync(string dex, List<string> coins, CancellationToken ct)
    {
        try
        {
            using var doc = await PostAsync(new { type = "allMids", dex }, ct);
            lock (_gate)
                foreach (var coin in coins)
                    if (D(doc.RootElement, coin) is > 0 and var price) _mids[coin] = (price, DateTime.UtcNow);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or InvalidOperationException && !ct.IsCancellationRequested)
        { logger.LogWarning("Whale price request failed: {Reason}", ex.Message); }
    }

    // Fill exit prices that could not be read when the close was announced, from the candle at that time.
    private async Task BackfillExitsAsync(CancellationToken ct)
    {
        try
        {
            if (!File.Exists(ResultsPath)) return;
            var lines = File.ReadAllLines(ResultsPath); var changed = false;
            for (var i = 1; i < lines.Length; i++)
            {
                var f = lines[i].Split(',');
                if (f.Length < 9 || f[7].Length > 0 || !DateTimeOffset.TryParse(f[1], Inv, DateTimeStyles.AssumeUniversal, out var closed) ||
                    !double.TryParse(f[6], NumberStyles.Float, Inv, out var entry) || entry <= 0) continue;
                var interval = DateTimeOffset.UtcNow - closed < TimeSpan.FromDays(3) ? "1m" : "15m";
                var at = closed.ToUnixTimeMilliseconds();
                using var doc = await PostAsync(new { type = "candleSnapshot", req = new { coin = f[3], interval, startTime = at - 900_000, endTime = at } }, ct);
                var exit = doc.RootElement.EnumerateArray().Select(c => D(c, "c")).LastOrDefault();
                if (exit <= 0) continue;
                f[7] = exit.ToString("G10", Inv);
                f[8] = (((exit / entry - 1) * (f[4] == "LONG" ? 1 : -1) - FollowerCost) * 100).ToString("F3", Inv);
                lines[i] = string.Join(",", f); changed = true;
            }
            if (changed) { File.WriteAllLines(ResultsPath + ".tmp", lines); File.Move(ResultsPath + ".tmp", ResultsPath, true); }
        }
        catch (Exception ex) when (!ct.IsCancellationRequested) { logger.LogWarning(ex, "Could not fill missing whale exit prices"); }
    }

    private string Trend(string coin)
    {
        var t = store.GetState().Markets.FirstOrDefault(m => m.Coin == coin)?.Technicals;
        string Dir(string tf) => t is not null && t.TryGetValue(tf, out var v) ? (v.Ema20 > v.Ema50 ? "yukarı" : "aşağı") : "veri yok";
        return $"Bilgi: 4 saatlik trend {Dir("4h")}, günlük trend {Dir("1d")}";
    }

    private string Stats(string address, string coin) => _state.Accounts.FirstOrDefault(a => a.Address == address && a.Coin == coin) is { } a
        ? $"Hesabın bu varlıkta son 90 günü (seçim anında): {a.Trips} kapanmış pozisyon, net ${a.Net:N0}, ortanca tutma {a.HoldHours:F1} saat" : "";

    // ---- weekly re-selection ----
    private async Task RescanAsync(CancellationToken ct)
    {
        try
        {
            logger.LogInformation("Weekly whale scan started");
            List<WhaleAccount> old;
            lock (_gate) old = _state.Accounts.ToList();
            using var board = JsonDocument.Parse(await _http.GetStringAsync(config.TraderLeaderboardUrl, ct));
            var candidates = new List<(string Address, double Pnl)>();
            foreach (var row in board.RootElement.GetProperty("leaderboardRows").EnumerateArray())
            {
                var w = row.GetProperty("windowPerformances").EnumerateArray().ToDictionary(x => x[0].GetString()!, x => x[1]);
                if (!w.TryGetValue("month", out var month) || !w.TryGetValue("allTime", out var all)) continue;
                double account = D(row, "accountValue"), pnl = D(month, "pnl"), volume = D(month, "vlm");
                if (account < 100_000 || pnl <= 0 || D(all, "pnl") <= 0 || volume <= 0 || volume / account > 150) continue;
                candidates.Add((row.GetProperty("ethAddress").GetString()!, pnl));
            }
            var addresses = old.Select(a => a.Address).Concat(candidates.OrderByDescending(c => c.Pnl).Take(MaxCandidates).Select(c => c.Address)).Distinct().ToList();
            if (candidates.Count == 0) return;
            var found = new List<(WhaleAccount Account, bool Enter, bool Fallback, bool Stay)>();
            var failed = new HashSet<string>();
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
                var keep = found.Where(f => f.Account.Coin == coin && f.Stay && old.Any(o => o.Coin == coin && o.Address == f.Account.Address && !o.Experimental)).Select(f => f.Account)
                    .Concat(old.Where(o => o.Coin == coin && failed.Contains(o.Address))).ToList();
                var add = found.Where(f => f.Account.Coin == coin && f.Enter && !keep.Any(k => k.Address == f.Account.Address)).Select(f => f.Account)
                    .OrderByDescending(a => a.Consistency).Take(Math.Max(0, MaxPerCoin - keep.Count));
                var main = keep.Concat(add).ToList();
                if (main.Count == 0)
                    main = found.Where(f => f.Account.Coin == coin && f.Fallback).Select(f => f.Account with { Experimental = true }).OrderByDescending(a => a.Consistency).Take(2).ToList();
                next.AddRange(main);
            }
            var added = next.Where(n => !old.Any(o => o.Address == n.Address && o.Coin == n.Coin)).ToList();
            var removed = old.Where(o => !next.Any(n => n.Address == o.Address && n.Coin == o.Coin)).ToList();
            static string Line(WhaleAccount a) => $"  {a.Coin} {a.Address}{(a.Experimental ? " (deneysel)" : "")} net ${a.Net:N0}, {a.Trips} pozisyon";
            lock (_gate)
            {
                _state.Accounts = next; _state.LastScan = DateTimeOffset.UtcNow;
                Queue("[BALİNA] Haftalık hesap listesi", $"Listeye giren ({added.Count}):\n{string.Join("\n", added.Select(Line))}\n\nListeden çıkan ({removed.Count}):\n{string.Join("\n", removed.Select(Line))}\n\nToplam takip: {next.Count}. Çıkan hesabın bildirilmiş açık pozisyonu kapanana kadar izlenir.");
                Save();
            }
            logger.LogInformation("Weekly whale scan finished: {Count} entries, {Added} added, {Removed} removed", next.Count, added.Count, removed.Count);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex) { logger.LogWarning(ex, "Weekly whale scan failed; keeping the old list"); }
    }

    private async Task<List<(WhaleAccount, bool, bool, bool)>> EvaluateAsync(string address, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        long from = now - 90L * 86_400_000, split = now - 30L * 86_400_000;
        var fills = new List<JsonElement>(); var seen = new HashSet<string>(); var result = new List<(WhaleAccount, bool, bool, bool)>();
        var complete = false;
        for (var page = 0; page < 12 && !complete; page++)
        {
            using var doc = await PostAsync(new { type = "userFillsByTime", user = address, startTime = from, aggregateByTime = true }, ct, throttle: true);
            var batch = doc.RootElement.EnumerateArray().Select(e => e.Clone()).ToList();
            var countBefore = fills.Count;
            foreach (var f in batch) if (seen.Add($"{Raw(f, "coin")}|{Raw(f, "tid")}|{Raw(f, "time")}|{Raw(f, "oid")}")) fills.Add(f);
            // aggregated pages can be shorter than 2000 although more fills exist
            if (fills.Count == countBefore) { complete = true; break; }
            var last = (long)batch.Max(f => D(f, "time"));
            if (page == 0 && batch.Count >= 1900 && last - (long)batch.Min(f => D(f, "time")) < 5L * 86_400_000) return result; // bot or market maker
            from = last;
        }
        if (!complete) return result; // recent fills may be missing
        var states = new Dictionary<string, JsonElement>();
        foreach (var coin in Coins)
        {
            var trips = new List<(double Pnl, double Hold, double End, double Notional)>();
            double net = 0, first = 0, recent = 0, pnl = 0, start = 0, notional = 0; var open = false;
            foreach (var f in fills.Where(f => f.GetProperty("coin").GetString() == coin).OrderBy(f => D(f, "time")).ThenBy(f => D(f, "tid")))
            {
                double size = D(f, "sz"), price = D(f, "px"), before = D(f, "startPosition"), time = D(f, "time");
                var after = before + (f.GetProperty("side").GetString() == "B" ? size : -size);
                var gain = D(f, "closedPnl") - D(f, "fee");
                var eps = Math.Max(1e-9, size * 1e-6);
                if (Math.Abs(before) <= eps) { open = true; start = time; pnl = 0; notional = 0; }
                if (open || gain < 0) { net += gain; if (time < split) first += gain; else recent += gain; }
                if (!open) continue;
                pnl += gain; notional = Math.Max(notional, Math.Max(Math.Abs(before), Math.Abs(after)) * price);
                var flipped = before * after < 0 && Math.Abs(after) > eps;
                if (Math.Abs(after) <= eps || flipped)
                {
                    trips.Add((pnl, (time - start) / 3_600_000, time, notional));
                    open = flipped; start = time; pnl = 0; notional = flipped ? Math.Abs(after) * price : 0;
                }
            }
            if (trips.Count < 8 || net <= 0) continue;
            double equity = 0, peak = 0, drawdown = 0;
            foreach (var t in trips.OrderBy(t => t.End)) { equity += t.Pnl; peak = Math.Max(peak, equity); drawdown = Math.Max(drawdown, peak - equity); }
            var holds = trips.Select(t => t.Hold).Order().ToList();
            var hold = holds[holds.Count / 2];
            var biggest = trips.Max(t => t.Pnl) / net;
            var stay = biggest <= 0.75 && drawdown <= net && hold >= 0.5 && trips.Max(t => t.Notional) >= MinNotional;
            if (!stay) continue;
            var dex = DexOf(coin);
            if (!states.TryGetValue(dex, out var state))
            {
                using var doc = await PostAsync(new { type = "clearinghouseState", user = address, dex }, ct, throttle: true);
                states[dex] = state = doc.RootElement.Clone();
            }
            var open_loss = state.GetProperty("assetPositions").EnumerateArray().Select(x => x.GetProperty("position"))
                .Where(x => x.GetProperty("coin").GetString() == coin).Sum(x => D(x, "unrealizedPnl"));
            if (open_loss < -0.5 * net) continue;
            var fallback = trips.Count >= 10 && net >= MinNet && first > 0 && recent > 0 && hold >= 1;
            var enter = fallback && biggest <= 0.50;
            result.Add((new WhaleAccount(address, coin, false, trips.Count, net, hold, Math.Min(first, recent)), enter, fallback, true));
        }
        return result;
    }

    // ---- plumbing ----
    private async Task<JsonDocument> PostAsync(object body, CancellationToken ct, bool throttle = false)
    {
        while (throttle)
        {
            while (_spent.Count > 0 && DateTime.UtcNow - _spent.Peek().At > TimeSpan.FromSeconds(60)) _spent.Dequeue();
            // leave the first 90 seconds after each 15-minute close to the signal scan
            if (DateTimeOffset.UtcNow.ToUnixTimeSeconds() % 900 >= 90 && _spent.Sum(x => x.Weight) < ScanWeightPerMinute) break;
            await Task.Delay(2000, ct);
        }
        using var response = await _http.PostAsJsonAsync(config.HyperliquidInfoUrl, body, ct);
        if (throttle && !response.IsSuccessStatusCode) { _spent.Enqueue((DateTime.UtcNow, 200)); await Task.Delay(TimeSpan.FromSeconds(20), ct); }
        response.EnsureSuccessStatusCode();
        var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
        if (throttle) _spent.Enqueue((DateTime.UtcNow, 20 + (doc.RootElement.ValueKind == JsonValueKind.Array ? doc.RootElement.GetArrayLength() / 20 : 0)));
        return doc;
    }

    private void Queue(string subject, string body) { _state.Outbox.Add(new WhaleMail(subject, body, DateTimeOffset.UtcNow)); logger.LogInformation("Whale alert: {Subject}", subject); }

    private async Task FlushMailAsync(CancellationToken ct)
    {
        var password = Environment.GetEnvironmentVariable("PERP_BOT_SMTP_PASSWORD");
        var email = config.Email;
        if (string.IsNullOrWhiteSpace(password) || string.IsNullOrWhiteSpace(email.From) || string.IsNullOrWhiteSpace(email.To) || email.To.Contains("example.com", StringComparison.OrdinalIgnoreCase)) return;
        List<WhaleMail> pending;
        if (DateTimeOffset.UtcNow < _nextMailTry || email.From.Contains("example.com", StringComparison.OrdinalIgnoreCase)) return;
        lock (_gate) pending = _state.Outbox.ToList();
        foreach (var mail in pending)
        {
            var done = DateTimeOffset.UtcNow - mail.CreatedAt > TimeSpan.FromHours(6);
            if (done) logger.LogError("Giving up on whale e-mail after 6 hours: {Subject}", mail.Subject);
            else
            {
                try
                {
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    timeout.CancelAfter(TimeSpan.FromSeconds(30));
                    using var message = new MailMessage(email.From, email.To, mail.Subject, mail.Body);
                    using var smtp = new SmtpClient(email.Host, email.Port) { EnableSsl = email.EnableSsl, Credentials = new NetworkCredential(email.From, password) };
                    await smtp.SendMailAsync(message, timeout.Token);
                    done = true;
                    _mailFailures = 0;
                }
                catch (Exception ex) when (!ct.IsCancellationRequested) { logger.LogWarning(ex, "Whale e-mail failed, will retry");
                    _nextMailTry = DateTimeOffset.UtcNow.AddMinutes(Math.Min(++_mailFailures * 2, 30));
                    return;
                }
            }
            lock (_gate) { _state.Outbox.Remove(mail); Save(); }
        }
    }

    private void Load()
    {
        try
        {
            if (File.Exists(StatePath)) { _state = JsonSerializer.Deserialize<WhaleState>(File.ReadAllText(StatePath)) ?? Seed(); return; }
        }
        catch (Exception ex) when (ex is IOException or JsonException) { logger.LogWarning(ex, "Could not read whale state; starting from the initial list");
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
        try { File.WriteAllText(StatePath + ".tmp", JsonSerializer.Serialize(_state)); File.Move(StatePath + ".tmp", StatePath, true); }
        catch (IOException ex) { logger.LogWarning(ex, "Could not save whale state"); }
    }

    private static string Raw(JsonElement e, string key) => e.TryGetProperty(key, out var v) ? v.ToString() : "";
    private static string Key(string address, string coin) => $"{address}|{coin}";
    private static string DexOf(string coin) => coin.Contains(':') ? coin.Split(':')[0] : "";
    private static double D(JsonElement e, string key) => e.TryGetProperty(key, out var v) && double.TryParse(v.ToString(), NumberStyles.Float, Inv, out var n) ? n : 0;
}

sealed record WhaleAccount(string Address, string Coin, bool Experimental, int Trips, double Net, double HoldHours, double Consistency);
sealed record WhaleMail(string Subject, string Body, DateTimeOffset CreatedAt);
sealed class WhalePosition
{
    public double Size { get; set; } public double Peak { get; set; } public double EntryPrice { get; set; } public DateTimeOffset OpenedAt { get; set; }
    public bool Alerted { get; set; } public bool Baseline { get; set; } public bool ReduceSent { get; set; } public bool Experimental { get; set; }
}
sealed class WhaleState
{
    public DateTimeOffset LastScan { get; set; }
    public int RulesVersion { get; set; }
    public List<WhaleAccount> Accounts { get; set; } = [];
    public Dictionary<string, WhalePosition> Positions { get; set; } = new();
    public List<WhaleMail> Outbox { get; set; } = [];
}
