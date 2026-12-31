using System.Globalization;
using System.Text.Json;

sealed class BotStore
{
    private const int MaxHistoryRecords = 2_000;
    private const long MaxHistoryBytes = 16 * 1024 * 1024;
    private readonly object _gate = new();
    private readonly TimeSpan _cooldown;
    private readonly string _resultsPath;
    private readonly string _historyPath;
    private readonly ILogger<BotStore> _logger;
    private readonly Dictionary<string, MarketView> _markets = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, DateTimeOffset> _cooldowns = new(StringComparer.OrdinalIgnoreCase);

    public DateTimeOffset LastUpdate { get; private set; } = DateTimeOffset.UtcNow;

    public BotStore(ILogger<BotStore> logger, BotConfig config, string? historyPath = null, string? resultsPath = null)
    {
        _logger = logger;
        _historyPath = historyPath ?? Path.Combine(AppContext.BaseDirectory, "signal-history.json");
        _resultsPath = resultsPath ?? Path.Combine(AppContext.BaseDirectory, "signal-results.csv");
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
                if (s.ClosedAt is { } closed && closed + _cooldown > DateTimeOffset.UtcNow)
                    _cooldowns[s.Coin] = closed + _cooldown;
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
    {
        lock (_gate)
        {
            var m = GetMarket(signal.Coin, signal.Dex);
            m.Signals.Add(signal);
            m.Candles = candles;
            m.Technicals = technicals;
            m.MarketData = data;
            m.News = news;
            m.Reason = reason;
            m.UpdatedAt = DateTimeOffset.UtcNow;
            LastUpdate = m.UpdatedAt;
            PruneHistory();
            Save();
        }
    }

    public void CloseSignal(string id, string result, double price, DateTimeOffset at)
    {
        lock (_gate)
        {
            foreach (var m in _markets.Values)
            {
                var i = m.Signals.FindIndex(s => s.Id == id && s.Status == "ACTIVE");
                if (i < 0) continue;
                m.Signals[i] = m.Signals[i] with { Status = result, ExitPrice = price, ClosedAt = at };
                _cooldowns[m.Coin] = at + _cooldown;
                AppendResult(m.Signals[i]);
                PruneHistory();
                Save();
                break;
            }
        }
    }

    internal static void AppendResultToFile(string resultsPath, SignalRecord s, ILogger? logger = null)
    {
        static string F(double v) => v.ToString("G10", CultureInfo.InvariantCulture);
        static string Q(string v) => "\"" + v.Replace("\r", " ").Replace("\n", " ").Replace("\"", "\"\"") + "\"";
        var risk = Math.Abs(s.Entry - s.Stop);
        var r = risk > 0 && s.ExitPrice is { } exit ? (exit - s.Entry) * (s.Direction == "LONG" ? 1 : -1) / risk : 0;
        try
        {
            const string header = "opened_utc,closed_utc,coin,direction,strategy,entry,stop,target,exit,result,r_before_costs,news_score,trader_flow,r_after_costs,signal_id";
            if (File.Exists(resultsPath) && File.ReadLines(resultsPath).FirstOrDefault() != header)
                File.Move(resultsPath, resultsPath + $".old-{DateTime.UtcNow:yyyyMMddHHmmss}");
            if (!File.Exists(resultsPath)) File.WriteAllText(resultsPath, header + "\n");
            if (File.ReadLines(resultsPath).Any(line => line.EndsWith("," + s.Id, StringComparison.Ordinal))) return;
            var rAfter = risk > 0 ? r - BotConstants.RoundTripCostPct * s.Entry / risk : 0;
            File.AppendAllText(resultsPath, string.Join(",",
                s.CreatedAt.ToString("u"), s.ClosedAt?.ToString("u"), s.Coin, s.Direction, s.Strategy,
                F(s.Entry), F(s.Stop), F(s.Target), F(s.ExitPrice ?? 0), Q(s.Status),
                r.ToString("F3", CultureInfo.InvariantCulture), s.NewsScore, Q(s.TraderNote),
                rAfter.ToString("F3", CultureInfo.InvariantCulture), s.Id) + "\n");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger?.LogWarning(ex, "Could not write signal results");
        }
    }

    private void AppendResult(SignalRecord s) => AppendResultToFile(_resultsPath, s, _logger);

    private MarketView GetMarket(string coin, string dex)
    {
        if (!_markets.TryGetValue(coin, out var m)) _markets[coin] = m = new MarketView(coin, dex);
        return m;
    }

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
