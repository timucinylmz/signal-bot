static class TechnicalAnalysis
{
    public static TechnicalSnapshot Calculate(IReadOnlyList<Candle> candles)
    {
        var close = candles.Select(c => c.Close).ToArray();
        var ema20 = EmaSeries(close, 20);
        var ema50 = EmaSeries(close, 50);
        var macdLine = Ema12Minus26(close);
        var signalLine = EmaSeries(macdLine, 9);
        var rsi = RsiSeries(close, 14);
        var tr = new double[close.Length];
        for (var j = 1; j < close.Length; j++)
            tr[j] = Math.Max(candles[j].High - candles[j].Low, Math.Max(Math.Abs(candles[j].High - close[j - 1]), Math.Abs(candles[j].Low - close[j - 1])));
        // Intentionally kept as EMA-ATR(14) to stay consistent with the existing backtest baseline.
        var atr = EmaSeries(tr, 14)[^1];
        var i = close.Length - 1;
        var swing = candles.TakeLast(Math.Min(96, candles.Count)).ToList();
        var swingLow = swing.Min(c => c.Low);
        var swingHigh = swing.Max(c => c.High);
        var swingRange = Math.Max(0, swingHigh - swingLow);
        var candlePattern = DetectCandlePattern(candles[^2], candles[^1]);
        return new TechnicalSnapshot(
            ema20[i], ema50[i], rsi[i], macdLine[i], signalLine[i], macdLine[i] - signalLine[i],
            macdLine[i - 1] - signalLine[i - 1], atr, close[i], rsi[i - 1],
            swingLow + swingRange * .382, swingLow + swingRange * .5, swingLow + swingRange * .618, candlePattern)
        {
            BarsSinceCrossUp = BarsSinceCross(macdLine, signalLine, 1),
            BarsSinceCrossDown = BarsSinceCross(macdLine, signalLine, -1)
        };
    }

    private static string DetectCandlePattern(Candle previous, Candle current)
    {
        var prevBodyLow = Math.Min(previous.Open, previous.Close);
        var prevBodyHigh = Math.Max(previous.Open, previous.Close);
        var bodyLow = Math.Min(current.Open, current.Close);
        var bodyHigh = Math.Max(current.Open, current.Close);
        var body = Math.Abs(current.Close - current.Open);
        var range = Math.Max(current.High - current.Low, 1e-12);
        var upperWick = current.High - bodyHigh;
        var lowerWick = bodyLow - current.Low;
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

    public static double[] EmaSeries(double[] values, int period)
    {
        var output = new double[values.Length];
        var k = 2d / (period + 1);
        output[0] = values[0];
        for (var i = 1; i < values.Length; i++) output[i] = values[i] * k + output[i - 1] * (1 - k);
        return output;
    }

    private static double[] Ema12Minus26(double[] values)
    {
        var a = EmaSeries(values, 12);
        var b = EmaSeries(values, 26);
        return a.Zip(b, (x, y) => x - y).ToArray();
    }

    // 0 = the last candle is the cross candle. sign: 1 = upward cross, -1 = downward.
    public static int BarsSinceCross(double[] macd, double[] signal, int sign)
    {
        for (var i = macd.Length - 1; i > 0; i--)
            if ((macd[i] - signal[i]) * sign > 0 && (macd[i - 1] - signal[i - 1]) * sign <= 0) return macd.Length - 1 - i;
        return int.MaxValue;
    }

    public static double[] RsiSeries(double[] close, int period)
    {
        var result = new double[close.Length];
        var gain = 0d;
        var loss = 0d;
        for (var i = 1; i <= period; i++)
        {
            var d = close[i] - close[i - 1];
            gain += Math.Max(d, 0);
            loss += Math.Max(-d, 0);
        }
        gain /= period;
        loss /= period;
        result[period] = loss == 0 ? 100 : 100 - 100 / (1 + gain / loss);
        for (var i = period + 1; i < close.Length; i++)
        {
            var d = close[i] - close[i - 1];
            gain = (gain * (period - 1) + Math.Max(d, 0)) / period;
            loss = (loss * (period - 1) + Math.Max(-d, 0)) / period;
            result[i] = loss == 0 ? 100 : 100 - 100 / (1 + gain / loss);
        }
        for (var i = 0; i < period; i++) result[i] = result[period];
        return result;
    }
}

static class Extensions
{
    public static int FindIndex<T>(this List<T> list, Predicate<T> p)
    {
        for (var i = 0; i < list.Count; i++) if (p(list[i])) return i;
        return -1;
    }
}
