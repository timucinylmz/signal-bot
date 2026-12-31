using System.Text.Json;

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
builder.Services.AddSingleton<HyperliquidClient>();
builder.Services.AddSingleton<EmailOutboxService>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<EmailOutboxService>());
builder.Services.AddSingleton<BotStore>();
builder.Services.AddSingleton<BotWorker>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<BotWorker>());
builder.Services.AddSingleton<WhaleWorker>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<WhaleWorker>());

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
app.MapGet("/api/whales", (WhaleWorker whales) => Results.Json(whales.GetSnapshot()));
app.MapGet("/api/health", (BotStore store, BotConfig cfg, BotWorker worker, WhaleWorker whales, EmailOutboxService mail, HyperliquidClient hl) =>
{
    var whaleSnap = whales.GetSnapshot();
    return Results.Json(new
    {
        status = "ok",
        readOnly = true,
        emailConfigured = EmailOutboxService.IsEmailReady(cfg.Email),
        pendingEmails = mail.PendingCount,
        lastEmailSentAt = mail.LastSentAt,
        lastEmailError = mail.LastError,
        lastScanAt = worker.LastScanAt,
        lastScanError = worker.LastScanError,
        hyperliquidWeightLastMin = hl.RecentWeight,
        whaleAccounts = whaleSnap.Accounts.Count,
        whaleOpenPositions = whaleSnap.OpenPositions.Count,
        whaleLastScanAt = whaleSnap.LastScanAt,
        whaleLastCheckAt = whaleSnap.LastCheckAt,
        whaleScanRunning = whaleSnap.ScanRunning,
        whaleLastError = whaleSnap.LastError,
        updatedAt = store.LastUpdate
    });
});
app.Run();
