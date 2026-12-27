#!/bin/bash
# Run from the project folder. Builds the bot into ~/SignalBot and starts it at every login.
# (~/Documents is protected by macOS, so background services should not run from there.)
set -euo pipefail
[ -f HyperliquidSignalBot.csproj ] && [ -f appsettings.json ] || { echo "Once proje klasorune gecin ve mail ayarini yapin."; exit 1; }

APP="$HOME/SignalBot"
LABEL=com.signalbot
PLIST="$HOME/Library/LaunchAgents/$LABEL.plist"
DOTNET=$(command -v dotnet)

launchctl bootout "gui/$(id -u)/$LABEL" 2>/dev/null || true
dotnet publish HyperliquidSignalBot.csproj -c Release -o "$APP"
cp appsettings.json "$APP/appsettings.json"
mkdir -p "$APP/logs" "$HOME/Library/LaunchAgents"

cat > "$APP/start.sh" <<SCRIPT
#!/bin/bash
cd "$APP"
FROM=\$(plutil -extract Email.From raw appsettings.json)
export PERP_BOT_SMTP_PASSWORD=\$(security find-generic-password -s signal-bot-smtp -a "\$FROM" -w)
exec "$DOTNET" HyperliquidSignalBot.dll
SCRIPT

cat > "$PLIST" <<XML
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0">
<dict>
  <key>Label</key><string>$LABEL</string>
  <key>ProgramArguments</key><array><string>/bin/bash</string><string>$APP/start.sh</string></array>
  <key>RunAtLoad</key><true/>
  <key>KeepAlive</key><true/>
  <key>ThrottleInterval</key><integer>60</integer>
  <key>StandardOutPath</key><string>$APP/logs/launchd.log</string>
  <key>StandardErrorPath</key><string>$APP/logs/launchd.log</string>
</dict>
</plist>
XML

launchctl bootstrap "gui/$(id -u)" "$PLIST"
echo "Bot baslatiliyor..."
sleep 15
if curl --silent --fail http://127.0.0.1:5080/api/health; then
  echo; echo "Bot calisiyor."
else
  echo "Bot yanit vermiyor. Log: $APP/logs/"
fi
