using System.Text.Json;
using Xunit;

public class CoreTests
{
    private static List<Candle> MakeTrendingCandles(int count, double start = 100, double step = 0.5)
    {
        var list = new List<Candle>(count);
        var price = start;
        var baseMs = DateTimeOffset.UtcNow.AddMinutes(-count * 15).ToUnixTimeMilliseconds();
        for (var i = 0; i < count; i++)
        {
            var open = price;
            var close = price + step;
            list.Add(new Candle(open, Math.Max(open, close) + 0.4, Math.Min(open, close) - 0.4, close, 1000, baseMs + i * 900_000L));
            price = close;
        }
        return list;
    }

    private static JsonElement Fill(string coin, long time, string tid, string side, double sz, double px, double startPos, double closedPnl, double fee)
    {
        var json = JsonSerializer.Serialize(new
        {
            coin,
            time,
            tid,
            oid = tid,
            side,
            sz = sz.ToString(System.Globalization.CultureInfo.InvariantCulture),
            px = px.ToString(System.Globalization.CultureInfo.InvariantCulture),
            startPosition = startPos.ToString(System.Globalization.CultureInfo.InvariantCulture),
            closedPnl = closedPnl.ToString(System.Globalization.CultureInfo.InvariantCulture),
            fee = fee.ToString(System.Globalization.CultureInfo.InvariantCulture)
        });
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.Clone();
    }

    [Fact]
    public void TechnicalAnalysis_BarsSinceCross_ReturnsZeroOnCrossCandle()
    {
        var macd = new[] { -2.0, -1.0, -0.2, 0.5 };
        var signal = new[] { -1.0, -0.8, 0.0, 0.1 };
        Assert.Equal(0, TechnicalAnalysis.BarsSinceCross(macd, signal, 1));
        Assert.Equal(int.MaxValue, TechnicalAnalysis.BarsSinceCross(macd, signal, -1));
    }

    [Fact]
    public void TechnicalAnalysis_Calculate_ProducesPositiveAtrAndValidRsi()
    {
        var candles = MakeTrendingCandles(220, 100, 0.25);
        var snap = TechnicalAnalysis.Calculate(candles);
        Assert.True(snap.Atr > 0);
        Assert.True(snap.Ema20 > snap.Ema50);
        Assert.InRange(snap.Rsi, 0, 100);
    }

    [Fact]
    public void GetTrendSignal_AllowsMissingDailyForShortHistory()
    {
        var up = TechnicalAnalysis.Calculate(MakeTrendingCandles(220, 100, 0.5));
        var trigger = up with { BarsSinceCrossUp = 1, Histogram = 0.2, Rsi = 60 };
        var frames = new Dictionary<string, TechnicalSnapshot>(StringComparer.OrdinalIgnoreCase)
        {
            ["15m"] = trigger,
            ["4h"] = up
        };
        var cfg = new BotConfig { Min24hNotionalUsd = 1_000_000, MaxMarkOracleSpreadPct = 0.01 };
        var market = new MarketData(200, 200, 0.0001, 0, 5_000_000, "Hyperliquid");
        Assert.Equal("LONG", TechnicalAnalysis.GetTrendSignal(frames, cfg, market));

        var down = TechnicalAnalysis.Calculate(MakeTrendingCandles(220, 200, -0.5));
        frames["1d"] = down;
        Assert.Null(TechnicalAnalysis.GetTrendSignal(frames, cfg, market));
    }

    [Fact]
    public void WhaleEvaluator_ExcludesPreWindowProfit_IncludesPreWindowLoss()
    {
        long now = 100_000_000_000;
        long from = now - 90L * 86_400_000;
        long split = now - 30L * 86_400_000;
        var fills = new List<JsonElement>
        {
            // Pre-window position closing with huge profit -> must be ignored
            Fill("BTC", from + 1_000_000, "1", "A", 1, 100_000, 1, 500_000, 100),
            // Pre-window position closing with loss -> must reduce net
            Fill("BTC", from + 2_000_000, "2", "A", 1, 100_000, 1, -2_000, 0)
        };
        var t = from + 10_000_000;
        long tid = 10;
        for (var i = 0; i < 10; i++)
        {
            var ts = i < 5 ? t + i * 7_200_000L : split + i * 7_200_000L;
            fills.Add(Fill("BTC", ts, (tid++).ToString(), "B", 1, 100_000, 0, 0, 10));
            fills.Add(Fill("BTC", ts + 3_600_000L, (tid++).ToString(), "A", 1, 104_000, 1, 4_000, 10));
        }
        var eval = WhaleEvaluator.EvaluateCoin("0xabc", "BTC", fills, [], split, from, now);
        Assert.NotNull(eval);
        // 10 * (4000 - 20) - 2000 pre-window loss = 37,800 (the +500,000 pre-window profit is excluded)
        Assert.Equal(37_800, eval!.Account.Net, precision: 3);
        Assert.True(eval.Enter);
    }

    [Fact]
    public void WhaleEvaluator_IncludesInWindowFundingAndNegativePreWindowFunding()
    {
        long now = 100_000_000_000;
        long from = now - 90L * 86_400_000;
        long split = now - 30L * 86_400_000;
        var fills = new List<JsonElement>();
        var funding = new List<FundingEvent>();
        long tid = 1;
        for (var i = 0; i < 10; i++)
        {
            var ts = i < 5 ? from + (i + 1) * 10_000_000L : split + (i + 1) * 10_000_000L;
            fills.Add(Fill("BTC", ts, (tid++).ToString(), "B", 1, 100_000, 0, 0, 10));
            fills.Add(Fill("BTC", ts + 4_000_000L, (tid++).ToString(), "A", 1, 104_000, 1, 4_000, 10));
            funding.Add(new FundingEvent(ts + 2_000_000L, -500));
        }
        // Pre-window funding: positive ignored, negative counted
        funding.Add(new FundingEvent(from + 1_000, 999));
        funding.Add(new FundingEvent(from + 2_000, -1_000));

        var eval = WhaleEvaluator.EvaluateCoin("0xabc", "BTC", fills, funding, split, from, now);
        Assert.NotNull(eval);
        // 10 * (4000 - 20 - 500) - 1000 = 33,800
        Assert.Equal(33_800, eval!.Account.Net, precision: 3);
        Assert.True(eval.Account.Consistency > 0);
    }

    [Fact]
    public void WhaleResultsCsv_DeduplicatesAndHandlesZeroEntry()
    {
        var path = Path.Combine(Path.GetTempPath(), $"whale-test-{Guid.NewGuid():N}.csv");
        try
        {
            var opened = new DateTimeOffset(2026, 12, 27, 12, 0, 0, TimeSpan.Zero);
            var closed = opened.AddHours(2);
            Assert.True(WhaleResultsCsv.AppendClose(path, opened, closed, "0xAbC", "BTC", "LONG", false, 100_000, 102_000, BotConstants.RoundTripCostPct));
            Assert.False(WhaleResultsCsv.AppendClose(path, opened, closed, "0xabc", "BTC", "LONG", false, 100_000, 103_000, BotConstants.RoundTripCostPct));
            Assert.True(WhaleResultsCsv.AppendClose(path, opened.AddMinutes(5), closed, "0xabc", "ETH", "SHORT", true, 0, 3_000, BotConstants.RoundTripCostPct));

            var lines = File.ReadAllLines(path);
            Assert.Equal(3, lines.Length); // header + 2 unique rows
            Assert.DoesNotContain("Infinity", lines[2]);
            Assert.DoesNotContain("NaN", lines[2]);
        }
        finally { if (File.Exists(path)) File.Delete(path); }
    }

    [Fact]
    public void BotStore_AppendResultToFile_SanitizesNewlinesAndDeduplicatesById()
    {
        var path = Path.Combine(Path.GetTempPath(), $"signal-test-{Guid.NewGuid():N}.csv");
        try
        {
            var now = new DateTimeOffset(2026, 12, 31, 10, 0, 0, TimeSpan.Zero);
            var sig = new SignalRecord(
                "abc123", "BTC", "", "LONG", 100_000, 98_000, 106_000, now,
                60, 99_500, 99_000, 10, 5, 100_000, "TARGET", 106_000, now.AddHours(1), [])
            {
                Strategy = "trend",
                TraderNote = "line1\nline2\r\"quoted\"",
                NewsScore = 1
            };
            BotStore.AppendResultToFile(path, sig);
            BotStore.AppendResultToFile(path, sig);

            var lines = File.ReadAllLines(path);
            Assert.Equal(2, lines.Length); // header + 1 deduplicated row
            Assert.Contains("\"line1 line2 \"\"quoted\"\"\"", lines[1]);
            Assert.EndsWith(",abc123", lines[1]);
        }
        finally { if (File.Exists(path)) File.Delete(path); }
    }

    [Fact]
    public void EmailOutboxService_IsEmailReady_RejectsExampleCom()
    {
        var old = Environment.GetEnvironmentVariable("PERP_BOT_SMTP_PASSWORD");
        try
        {
            Environment.SetEnvironmentVariable("PERP_BOT_SMTP_PASSWORD", "dummy");
            Assert.False(EmailOutboxService.IsEmailReady(new EmailConfig { From = "bot@example.com", To = "me@gmail.com" }));
            Assert.False(EmailOutboxService.IsEmailReady(new EmailConfig { From = "bot@gmail.com", To = "me@example.com" }));
            Assert.True(EmailOutboxService.IsEmailReady(new EmailConfig { From = "bot@gmail.com", To = "me@gmail.com" }));
            Assert.Equal(TimeSpan.FromMinutes(2), EmailOutboxService.RetryDelay(1));
            Assert.Equal(TimeSpan.FromMinutes(30), EmailOutboxService.RetryDelay(20));
        }
        finally { Environment.SetEnvironmentVariable("PERP_BOT_SMTP_PASSWORD", old); }
    }

    [Fact]
    public void EmailOutboxService_LoadOutbox_MovesCorruptFileAside()
    {
        var path = Path.Combine(Path.GetTempPath(), $"outbox-test-{Guid.NewGuid():N}.json");
        try
        {
            File.WriteAllText(path, "{ broken json");
            var loaded = EmailOutboxService.LoadOutbox(path);
            Assert.Empty(loaded);
            Assert.False(File.Exists(path));
            var backups = Directory.GetFiles(Path.GetDirectoryName(path)!, Path.GetFileName(path) + ".corrupt-*");
            Assert.Single(backups);
            File.Delete(backups[0]);
        }
        finally { if (File.Exists(path)) File.Delete(path); }
    }

    [Fact]
    public void HyperliquidClient_PriceCache_RespectsMaxAge()
    {
        using var client = new HyperliquidClient(new BotConfig());
        client.SetPrices([("BTC", 95_000)], DateTimeOffset.UtcNow.AddSeconds(-30));
        Assert.Equal(95_000, client.TryGetFreshPrice("btc", TimeSpan.FromMinutes(2)));
        Assert.Null(client.TryGetFreshPrice("BTC", TimeSpan.FromSeconds(10)));
    }
}
