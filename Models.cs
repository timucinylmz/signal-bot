using System.Globalization;
using System.Text.Json;

static class BotConstants
{
    public const double RoundTripCostPct = 0.0011;
    public const int ScanWeightPerMinute = 400; // Hyperliquid limit is 1200/min per IP
}

static class JsonUtil
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    public static double N(JsonElement e, string key) =>
        e.TryGetProperty(key, out var v) && double.TryParse(v.ToString(), NumberStyles.Float, Inv, out var n) ? n : 0;

    public static long L(JsonElement e, string key) =>
        e.TryGetProperty(key, out var v) && long.TryParse(v.ToString(), NumberStyles.Integer, Inv, out var n) ? n : 0;

    public static string Raw(JsonElement e, string key) =>
        e.TryGetProperty(key, out var v) ? v.ToString() : "";

    public static string Clip(string value, int maxLength) =>
        value.Length <= maxLength ? value : value[..maxLength];
}

sealed class BotConfig
{
    public string HyperliquidInfoUrl { get; set; } = "https://api.hyperliquid.xyz/info";
    public string BinanceMarketDataUrl { get; set; } = "https://data-api.binance.vision";
    public string TraderLeaderboardUrl { get; set; } = "https://stats-data.hyperliquid.xyz/Mainnet/leaderboard";
    public int TraderLeaderboardRefreshHours { get; set; } = 24;
    public int TraderLeaderCountPerCategory { get; set; } = 15;
    public int TraderFillLookbackMinutes { get; set; } = 90;
    public int TraderMinActiveAccounts { get; set; } = 2;
    public double TraderMinConsensusRatio { get; set; } = 0.55;
    public double TraderMinPositionNotionalUsd { get; set; } = 10000;
    public bool AllowMomentumContinuation { get; set; } = true;
    public int WhaleAccountRefreshMinutes { get; set; } = 15;
    public double WhaleMinOpenPositionNotionalUsd { get; set; } = 250000;
    public double OversoldRsi { get; set; } = 32;
    public double OverboughtRsi { get; set; } = 68;
    public int WebPort { get; set; } = 5080;
    public int ScanEveryMinutes { get; set; } = 15;
    public int LivePricePollSeconds { get; set; } = 10;
    public string[] ScanIntervals { get; set; } = ["15m", "1h", "4h", "1d"];
    public string ChartInterval { get; set; } = "1h";
    public double Min24hNotionalUsd { get; set; } = 1_000_000;
    public double MaxStopDistancePct { get; set; } = 0.04;
    public double StopAtrMultiple { get; set; } = 1.5;
    public double RiskRewardRatio { get; set; } = 2;
    public double MaxMarkOracleSpreadPct { get; set; } = 0.01;
    public double LongRsiMin { get; set; } = 52;
    public double LongRsiMax { get; set; } = 68;
    public double ShortRsiMin { get; set; } = 32;
    public double ShortRsiMax { get; set; } = 48;
    public int NewsLookbackHours { get; set; } = 12;
    public string NewsRssUrlTemplate { get; set; } = "https://news.google.com/rss/search?q={query}%20when:1d&hl=en-US&gl=US&ceid=US:en";
    public string Strategy { get; set; } = "trend";
    public double TrendStopAtrMultiple { get; set; } = 4;
    public double TrendRiskRewardRatio { get; set; } = 3;
    public int TrendCrossWindow { get; set; } = 4;
    public double TrendCooldownHours { get; set; } = 4;
    public bool UseTrendStrategy => !string.Equals(Strategy, "classic", StringComparison.OrdinalIgnoreCase);
    public EmailConfig Email { get; set; } = new();
    public List<MarketConfig> Markets { get; set; } = [];
}

sealed class EmailConfig
{
    public string Host { get; set; } = "smtp.gmail.com";
    public int Port { get; set; } = 587;
    public bool EnableSsl { get; set; } = true;
    public string From { get; set; } = "";
    public string To { get; set; } = "";
}

sealed class MarketConfig
{
    public string Coin { get; set; } = "";
    public string Dex { get; set; } = "";
    public string NewsQuery { get; set; } = "";
    public string BinanceSymbol { get; set; } = "";
    public string TradingViewSymbol { get; set; } = "";
}

record Candle(double Open, double High, double Low, double Close, double Volume, long EndMs);
record MarketData(double Mark, double Oracle, double? Funding, double? Premium, double DayNotional, string Source);
record NewsHeadline(string Title, string Source, DateTimeOffset Date);
record NewsView(int Score, List<NewsHeadline> Headlines, string? Error);
record TechnicalSnapshot(
    double Ema20,
    double Ema50,
    double Rsi,
    double Macd,
    double MacdSignal,
    double Histogram,
    double PreviousHistogram,
    double Atr,
    double Close,
    double PreviousRsi,
    double Fib382,
    double Fib50,
    double Fib618,
    string CandlePattern)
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

record SignalRecord(
    string Id,
    string Coin,
    string Dex,
    string Direction,
    double Entry,
    double Stop,
    double Target,
    DateTimeOffset CreatedAt,
    double Rsi,
    double Ema20,
    double Ema50,
    double Macd,
    double MacdSignal,
    double MarkAtEntry,
    string Status,
    double? ExitPrice,
    DateTimeOffset? ClosedAt,
    List<NewsHeadline> Headlines)
{
    public string Strategy { get; init; } = "classic";
    public string TraderNote { get; init; } = "";
    public int NewsScore { get; init; }
}

record DashboardState(DateTimeOffset UpdatedAt, List<MarketView> Markets);
record MarketView(string Coin, string Dex)
{
    public string TradingViewSymbol { get; set; } = "";
    public double? Price { get; set; }
    public string PriceSource { get; set; } = "—";
    public DateTimeOffset? PriceUpdatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public List<Candle> Candles { get; set; } = [];
    public List<SignalRecord> Signals { get; set; } = [];
    public Dictionary<string, TechnicalSnapshot>? Technicals { get; set; }
    public MarketData? MarketData { get; set; }
    public NewsView? News { get; set; }
    public string Reason { get; set; } = "Başlangıç verisi bekleniyor.";
}

sealed record WhaleAccount(string Address, string Coin, bool Experimental, int Trips, double Net, double HoldHours, double Consistency);
sealed record WhaleMail(string Subject, string Body, DateTimeOffset CreatedAt);
sealed class WhalePosition
{
    public double Size { get; set; }
    public double Peak { get; set; }
    public double EntryPrice { get; set; }
    public DateTimeOffset OpenedAt { get; set; }
    public bool Alerted { get; set; }
    public bool Baseline { get; set; }
    public bool ReduceSent { get; set; }
    public bool Experimental { get; set; }
}

sealed class WhaleState
{
    public DateTimeOffset LastScan { get; set; }
    public int RulesVersion { get; set; }
    public List<WhaleAccount> Accounts { get; set; } = [];
    public Dictionary<string, WhalePosition> Positions { get; set; } = new();
    public List<WhaleMail> Outbox { get; set; } = [];
}

sealed record WhaleOpenPositionView(string Address, string Coin, string Direction, double EntryPrice, double? CurrentPrice, double? ReturnPct, DateTimeOffset OpenedAt, bool Experimental);
sealed record WhaleSnapshot(DateTimeOffset LastScanAt, DateTimeOffset? LastCheckAt, bool ScanRunning, string? LastError, List<WhaleAccount> Accounts, List<WhaleOpenPositionView> OpenPositions);
sealed record FundingEvent(long TimeMs, double Usdc);
sealed record WhaleTrip(long StartMs, long EndMs, double Pnl, double HoldHours, double Notional);
sealed record WhaleCoinEval(WhaleAccount Account, double Drawdown, double BiggestShare, bool PreStay, bool Stay, bool Fallback, bool Enter);
