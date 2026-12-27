# Hyperliquid Signal Bot

Read-only market signal bot and local dashboard for macOS (Apple Silicon or Intel) and .NET 10. It reads public market/news data and can send signal emails when SMTP is configured. It does not sign or place trades.

## macOS setup

From the repository folder:

```bash
./setup-macos.sh
./configure-gmail.sh
./start-local.sh
```

The setup script installs the .NET 10 SDK locally in `.tools/dotnet` if needed, creates local `appsettings.json`, and builds the app. Review the settings before starting. `configure-gmail.sh` prompts for sender and recipient, then asks for a Gmail app password without displaying it and saves that password in macOS Keychain. It does not store the password in the settings file. The configured sender and recipient are `tim.osanmaz@gmail.com` and `timucin.ylmz@gmail.com`.

`start-local.sh` installs a per-user LaunchAgent and starts it immediately. It starts again when you log in and restarts the bot if it exits. The local dashboard is at [http://127.0.0.1:5080](http://127.0.0.1:5080). `./stop-local.sh` stops the service for the current session; starting it again requires `./start-local.sh`. To remove automatic startup, remove `~/Library/LaunchAgents/com.signalbot.local.plist` and run `launchctl bootout gui/$(id -u)/com.signalbot.local`.

App logs are written to `logs/bot-runtime.log`, rotated at 5 MB with up to 3 old files. Signal history keeps the newest 2,000 records. Responses from external APIs are limited to 8 MB. `appsettings.json`, credentials, logs and signal history are excluded from Git.

The bot needs internet access to read Hyperliquid, Binance fallback data, Google News RSS, and TradingView embeds. Only BTC and ETH have Binance Spot fallback. NVDA, MSFT, and GOLD require their configured Hyperliquid HIP-3 markets.

## Signal logic and limitations

Every 15 minutes the bot analyzes closed 15m, 1h, 4h and 1d candles. A 15m MACD(12,26,9) crossover must align with RSI, EMA20/50 and MACD direction on the other timeframes. Liquidity, mark/oracle spread, news headline and ATR stop-distance filters also apply. It cross-checks recent activity for accounts selected from monthly Hyperliquid leaderboards; if this public feed is unavailable, it blocks new signals. Signals are hypothetical and do not model fills, fees, slippage, funding, or gaps. Binance fallback data is Spot and can differ from perp execution prices. News scoring is a basic keyword count. No signal filter guarantees a profit or prevents losses.

TradingView is used for the embedded chart; local candles are shown as fallback when available.
