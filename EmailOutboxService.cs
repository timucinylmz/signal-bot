using System.Net;
using System.Net.Mail;
using System.Text.Json;

// Single persistent SMTP outbox and background sender shared by BotWorker and WhaleWorker.
sealed class EmailOutboxService : BackgroundService
{
    private readonly BotConfig _config;
    private readonly ILogger<EmailOutboxService> _logger;
    private readonly string _outboxPath;
    private readonly object _gate = new();
    private readonly List<PendingEmail> _outbox;

    public string? LastError { get; private set; }
    public DateTimeOffset? LastSentAt { get; private set; }
    public int PendingCount { get { lock (_gate) return _outbox.Count; } }

    public EmailOutboxService(BotConfig config, ILogger<EmailOutboxService> logger, string? outboxPath = null)
    {
        _config = config;
        _logger = logger;
        _outboxPath = outboxPath ?? Path.Combine(AppContext.BaseDirectory, "email-outbox.json");
        _outbox = LoadOutbox(_outboxPath, logger);
    }

    public static bool IsEmailReady(EmailConfig email) =>
        !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("PERP_BOT_SMTP_PASSWORD")) &&
        !string.IsNullOrWhiteSpace(email.From) && !string.IsNullOrWhiteSpace(email.To) &&
        !email.From.Contains("example.com", StringComparison.OrdinalIgnoreCase) &&
        !email.To.Contains("example.com", StringComparison.OrdinalIgnoreCase);

    public static TimeSpan RetryDelay(int attempts) => TimeSpan.FromMinutes(Math.Min(Math.Max(1, attempts) * 2, 30));

    public void Enqueue(string subject, string body, DateTimeOffset? createdAt = null)
    {
        lock (_gate)
        {
            _outbox.Add(new PendingEmail(subject, body, createdAt ?? DateTimeOffset.UtcNow, 0, DateTimeOffset.MinValue));
            SaveOutbox();
        }
    }

    public int Migrate(IEnumerable<WhaleMail> legacyMails)
    {
        var count = 0;
        lock (_gate)
        {
            foreach (var m in legacyMails)
            {
                _outbox.Add(new PendingEmail(m.Subject, m.Body, m.CreatedAt, 0, DateTimeOffset.MinValue));
                count++;
            }
            if (count > 0) SaveOutbox();
        }
        return count;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await FlushAsync(stoppingToken);
                await Task.Delay(TimeSpan.FromSeconds(2), stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                LastError = ex.Message;
                _logger.LogError(ex, "E-mail loop failed");
                try { await Task.Delay(TimeSpan.FromSeconds(30), stoppingToken); }
                catch (OperationCanceledException) { break; }
            }
        }
    }

    // Failed messages stay in the outbox and are retried for up to 6 hours with capped backoff.
    private async Task FlushAsync(CancellationToken ct)
    {
        if (!IsEmailReady(_config.Email)) return;
        var now = DateTimeOffset.UtcNow;
        List<PendingEmail> due;
        lock (_gate) due = _outbox.Where(m => now >= m.NextAttemptAt).ToList();
        foreach (var mail in due)
        {
            PendingEmail? retry = null;
            if (now - mail.CreatedAt > TimeSpan.FromHours(6))
            {
                _logger.LogError("Giving up on e-mail after 6 hours: {Subject}", mail.Subject);
            }
            else
            {
                try
                {
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    timeout.CancelAfter(TimeSpan.FromSeconds(30));
                    var password = Environment.GetEnvironmentVariable("PERP_BOT_SMTP_PASSWORD");
                    using var message = new MailMessage(_config.Email.From, _config.Email.To, mail.Subject, mail.Body);
                    using var smtp = new SmtpClient(_config.Email.Host, _config.Email.Port)
                    {
                        EnableSsl = _config.Email.EnableSsl,
                        Credentials = new NetworkCredential(_config.Email.From, password)
                    };
                    await smtp.SendMailAsync(message, timeout.Token);
                    LastSentAt = DateTimeOffset.UtcNow;
                    LastError = null;
                    _logger.LogInformation("E-mail sent: {Subject}", mail.Subject);
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    var attempts = mail.Attempts + 1;
                    LastError = ex.Message;
                    retry = mail with { Attempts = attempts, NextAttemptAt = now + RetryDelay(attempts) };
                    _logger.LogWarning(ex, "E-mail failed (attempt {Attempt}), will retry: {Subject}", attempts, mail.Subject);
                }
            }
            lock (_gate)
            {
                var i = _outbox.IndexOf(mail);
                if (i < 0) continue;
                if (retry is null) _outbox.RemoveAt(i); else _outbox[i] = retry;
                SaveOutbox();
            }
        }
    }

    internal static List<PendingEmail> LoadOutbox(string path, ILogger? logger = null)
    {
        try
        {
            return File.Exists(path) ? JsonSerializer.Deserialize<List<PendingEmail>>(File.ReadAllText(path)) ?? [] : [];
        }
        catch (Exception ex) when (ex is IOException or JsonException)
        {
            logger?.LogWarning(ex, "Could not read e-mail outbox; moving corrupt file aside");
            try { File.Move(path, path + $".corrupt-{DateTime.UtcNow:yyyyMMddHHmmss}"); } catch (IOException) { }
            return [];
        }
    }

    private void SaveOutbox()
    {
        try
        {
            File.WriteAllText(_outboxPath + ".tmp", JsonSerializer.Serialize(_outbox));
            File.Move(_outboxPath + ".tmp", _outboxPath, true);
        }
        catch (IOException ex) { _logger.LogWarning(ex, "Could not save e-mail outbox"); }
    }
}
