using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

// Shared HTTP client, Hyperliquid rate-limit/retry-after coordination, and in-memory mid-price cache.
sealed class HyperliquidClient : IDisposable
{
    private readonly BotConfig _config;
    private readonly HttpClient _http;
    private readonly object _gate = new();
    private readonly Queue<(DateTimeOffset At, int Weight)> _spent = new();
    private readonly Dictionary<string, (double Price, DateTimeOffset At)> _prices = new(StringComparer.OrdinalIgnoreCase);
    private DateTimeOffset _retryAfter = DateTimeOffset.MinValue;

    public HyperliquidClient(BotConfig config)
    {
        _config = config;
        _http = new HttpClient
        {
            Timeout = TimeSpan.FromSeconds(60),
            MaxResponseContentBufferSize = 8 * 1024 * 1024
        };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("HyperliquidSignalBot/0.2 read-only");
    }

    public DateTimeOffset RetryAfter { get { lock (_gate) return _retryAfter; } }
    public bool IsBackingOff(DateTimeOffset now) { lock (_gate) return now < _retryAfter; }

    public void RecordFailure(Exception ex)
    {
        var delay = RetryDelay(ex);
        lock (_gate)
        {
            var until = DateTimeOffset.UtcNow + delay;
            if (until > _retryAfter) _retryAfter = until;
        }
    }

    public void ClearFailure() { lock (_gate) _retryAfter = DateTimeOffset.MinValue; }

    // No HTTP status means the network was down (e.g. right after sleep): try again soon.
    public static TimeSpan RetryDelay(Exception ex) =>
        ex is HttpRequestException { StatusCode: HttpStatusCode.TooManyRequests } ? TimeSpan.FromSeconds(90) : TimeSpan.FromSeconds(30);

    public void SetPrices(IEnumerable<(string Coin, double Price)> entries, DateTimeOffset at)
    {
        lock (_gate)
            foreach (var (coin, price) in entries)
                if (price > 0) _prices[coin] = (price, at);
    }

    public double? TryGetFreshPrice(string coin, TimeSpan maxAge)
    {
        lock (_gate)
            return _prices.TryGetValue(coin, out var p) && p.Price > 0 && DateTimeOffset.UtcNow - p.At < maxAge ? p.Price : null;
    }

    public int RecentWeight
    {
        get
        {
            lock (_gate)
            {
                PruneWeight(DateTimeOffset.UtcNow);
                return _spent.Sum(x => x.Weight);
            }
        }
    }

    public async Task<JsonDocument> PostInfoAsync(object body, CancellationToken ct, bool throttle = false, int timeoutSeconds = 20)
    {
        while (throttle)
        {
            var now = DateTimeOffset.UtcNow;
            var wait = false;
            lock (_gate)
            {
                PruneWeight(now);
                // Yield to backoff and leave the first 90 seconds after each 15-minute close to the signal scan.
                wait = now < _retryAfter || now.ToUnixTimeSeconds() % 900 < 90 || _spent.Sum(x => x.Weight) >= BotConstants.ScanWeightPerMinute;
            }
            if (!wait) break;
            await Task.Delay(2000, ct);
        }

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));
        using var response = await _http.PostAsJsonAsync(_config.HyperliquidInfoUrl, body, cts.Token);
        if (!response.IsSuccessStatusCode)
        {
            if (throttle) AddWeight(200);
            if (response.StatusCode == HttpStatusCode.TooManyRequests)
                RecordFailure(new HttpRequestException("429 Too Many Requests", null, HttpStatusCode.TooManyRequests));
            if (throttle) await Task.Delay(TimeSpan.FromSeconds(20), ct);
        }
        response.EnsureSuccessStatusCode();
        ClearFailure();
        var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cts.Token));
        AddWeight(20 + (doc.RootElement.ValueKind == JsonValueKind.Array ? doc.RootElement.GetArrayLength() / 20 : 0));
        return doc;
    }

    public async Task<Dictionary<string, double>> GetAllMidsAsync(string dex, CancellationToken ct, int timeoutSeconds = 20)
    {
        using var doc = await PostInfoAsync(new { type = "allMids", dex }, ct, throttle: false, timeoutSeconds: timeoutSeconds);
        var result = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        var now = DateTimeOffset.UtcNow;
        var entries = new List<(string Coin, double Price)>();
        foreach (var prop in doc.RootElement.EnumerateObject())
        {
            var value = JsonUtil.N(doc.RootElement, prop.Name);
            if (value > 0)
            {
                result[prop.Name] = value;
                entries.Add((prop.Name, value));
            }
        }
        SetPrices(entries, now);
        return result;
    }

    public async Task<string> GetStringAsync(string url, CancellationToken ct, int timeoutSeconds = 20)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));
        using var response = await _http.GetAsync(url, cts.Token);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadAsStringAsync(cts.Token);
    }

    public async Task<JsonDocument> GetJsonStreamAsync(string url, CancellationToken ct, int timeoutSeconds = 60)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));
        using var response = await _http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cts.Token);
        response.EnsureSuccessStatusCode();
        return await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(cts.Token), cancellationToken: cts.Token);
    }

    private void AddWeight(int weight)
    {
        lock (_gate)
        {
            var now = DateTimeOffset.UtcNow;
            PruneWeight(now);
            _spent.Enqueue((now, weight));
        }
    }

    private void PruneWeight(DateTimeOffset now)
    {
        while (_spent.Count > 0 && now - _spent.Peek().At > TimeSpan.FromSeconds(60))
            _spent.Dequeue();
    }

    public void Dispose() => _http.Dispose();
}
