using System.Globalization;
using System.Text.Json;

// Pure evaluation and CSV helpers for WhaleWorker (unit-testable without network/timers).
static class WhaleEvaluator
{
    public const double MinNotional = 50_000;
    public const double MinNet = 25_000;

    public static WhaleCoinEval? EvaluateCoin(
        string address,
        string coin,
        IReadOnlyList<JsonElement> addressFills,
        IReadOnlyList<FundingEvent>? coinFunding,
        long splitMs,
        long fromMs,
        long nowMs)
    {
        var trips = new List<WhaleTrip>();
        var intervals = new List<(long StartMs, long EndMs, int TripIndex)>();
        double net = 0, first = 0, recent = 0, pnl = 0, notional = 0;
        long start = 0;
        var open = false;

        var ordered = addressFills
            .Where(f => string.Equals(JsonUtil.Raw(f, "coin"), coin, StringComparison.OrdinalIgnoreCase))
            .OrderBy(f => JsonUtil.L(f, "time"))
            .ThenBy(f => JsonUtil.Raw(f, "tid"), TidComparer.Instance);

        foreach (var f in ordered)
        {
            var size = JsonUtil.N(f, "sz");
            var price = JsonUtil.N(f, "px");
            var before = JsonUtil.N(f, "startPosition");
            var time = JsonUtil.L(f, "time");
            var after = before + (JsonUtil.Raw(f, "side") == "B" ? size : -size);
            var gain = JsonUtil.N(f, "closedPnl") - JsonUtil.N(f, "fee");
            var eps = Math.Max(1e-9, size * 1e-6);

            if (Math.Abs(before) <= eps)
            {
                open = true;
                start = time;
                pnl = 0;
                notional = 0;
            }
            if (open || gain < 0)
            {
                net += gain;
                if (time < splitMs) first += gain; else recent += gain;
            }
            if (!open) continue;

            pnl += gain;
            notional = Math.Max(notional, Math.Max(Math.Abs(before), Math.Abs(after)) * price);
            var flipped = before * after < 0 && Math.Abs(after) > eps;
            if (Math.Abs(after) <= eps || flipped)
            {
                var idx = trips.Count;
                trips.Add(new WhaleTrip(start, time, pnl, (time - start) / 3_600_000d, notional));
                intervals.Add((start, time, idx));
                open = flipped;
                start = time;
                pnl = 0;
                notional = flipped ? Math.Abs(after) * price : 0;
            }
        }
        if (open)
            intervals.Add((start, long.MaxValue, -1));

        if (coinFunding is not null)
        {
            foreach (var fe in coinFunding)
            {
                if (fe.TimeMs < fromMs || fe.TimeMs > nowMs) continue;
                var idx = intervals.FindIndex(iv => fe.TimeMs >= iv.StartMs && fe.TimeMs <= iv.EndMs);
                if (idx >= 0)
                {
                    net += fe.Usdc;
                    if (fe.TimeMs < splitMs) first += fe.Usdc; else recent += fe.Usdc;
                    var tripIdx = intervals[idx].TripIndex;
                    if (tripIdx >= 0)
                        trips[tripIdx] = trips[tripIdx] with { Pnl = trips[tripIdx].Pnl + fe.Usdc };
                }
                else if (fe.Usdc < 0)
                {
                    // Conservative rule matching closedPnl: funding losses from pre-window positions still count.
                    net += fe.Usdc;
                    if (fe.TimeMs < splitMs) first += fe.Usdc; else recent += fe.Usdc;
                }
            }
        }

        if (trips.Count < 8 || net <= 0) return null;
        double equity = 0, peak = 0, drawdown = 0;
        foreach (var t in trips.OrderBy(t => t.EndMs))
        {
            equity += t.Pnl;
            peak = Math.Max(peak, equity);
            drawdown = Math.Max(drawdown, peak - equity);
        }
        var holds = trips.Select(t => t.HoldHours).Order().ToList();
        var hold = holds[holds.Count / 2];
        var biggest = trips.Max(t => t.Pnl) / net;
        var stay = biggest <= 0.75 && drawdown <= net && hold >= 0.5 && trips.Max(t => t.Notional) >= MinNotional;
        var fallback = stay && trips.Count >= 10 && net >= MinNet && first > 0 && recent > 0 && hold >= 1;
        var enter = fallback && biggest <= 0.50;
        return new WhaleCoinEval(
            new WhaleAccount(address, coin, false, trips.Count, net, hold, Math.Min(first, recent)),
            drawdown,
            biggest,
            stay,
            stay,
            fallback,
            enter);
    }

    private sealed class TidComparer : IComparer<string>
    {
        public static readonly TidComparer Instance = new();
        public int Compare(string? x, string? y)
        {
            if (long.TryParse(x, NumberStyles.Integer, CultureInfo.InvariantCulture, out var lx) &&
                long.TryParse(y, NumberStyles.Integer, CultureInfo.InvariantCulture, out var ly))
                return lx.CompareTo(ly);
            return string.CompareOrdinal(x, y);
        }
    }
}

static class WhaleResultsCsv
{
    public const string Header = "opened_utc,closed_utc,address,coin,direction,experimental,entry,exit,follower_return_pct";
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    public static bool AppendClose(
        string resultsPath,
        DateTimeOffset openedAt,
        DateTimeOffset closedAt,
        string address,
        string coin,
        string direction,
        bool experimental,
        double entryPrice,
        double? exitPrice,
        double followerCost,
        ILogger? logger = null)
    {
        var openedUtc = openedAt.ToString("u");
        var closedUtc = closedAt.ToString("u");
        double? change = exitPrice is { } x && entryPrice > 0
            ? (x / entryPrice - 1) * (direction == "LONG" ? 1 : -1) - followerCost
            : null;
        try
        {
            if (!File.Exists(resultsPath))
                File.WriteAllText(resultsPath, Header + "\n");
            else if (HasDuplicateRow(resultsPath, openedUtc, address, coin, direction))
                return false;

            var line = string.Join(",",
                openedUtc,
                closedUtc,
                address,
                coin,
                direction,
                experimental ? 1 : 0,
                entryPrice.ToString("G10", Inv),
                exitPrice?.ToString("G10", Inv) ?? "",
                change is null ? "" : (change.Value * 100).ToString("F3", Inv)) + "\n";
            File.AppendAllText(resultsPath, line);
            return true;
        }
        catch (IOException ex)
        {
            logger?.LogWarning(ex, "Could not write whale results");
            return false;
        }
    }

    private static bool HasDuplicateRow(string resultsPath, string openedUtc, string address, string coin, string direction)
    {
        foreach (var line in File.ReadLines(resultsPath).Skip(1))
        {
            var f = line.Split(',');
            if (f.Length >= 5 &&
                string.Equals(f[0], openedUtc, StringComparison.Ordinal) &&
                string.Equals(f[2], address, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(f[3], coin, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(f[4], direction, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    public static void SaveLinesAtomic(string resultsPath, string[] lines)
    {
        var tmp = resultsPath + ".tmp";
        File.WriteAllLines(tmp, lines);
        File.Move(tmp, resultsPath, true);
    }
}
