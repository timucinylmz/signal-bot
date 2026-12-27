#!/usr/bin/env bash
set -euo pipefail
ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
cd "$ROOT"
mkdir -p logs "$HOME/Library/LaunchAgents"
if [[ -x "$ROOT/.tools/dotnet/dotnet" ]]; then
  export PATH="$ROOT/.tools/dotnet:$PATH"
fi
if ! command -v dotnet >/dev/null 2>&1; then
  echo "Run ./setup-macos.sh first to install .NET and build the app." >&2
  exit 1
fi
if [[ ! -f appsettings.json ]]; then cp appsettings.sample.json appsettings.json; fi
APP_HOME="$HOME/Library/Application Support/SignalBot"
mkdir -p "$APP_HOME"
dotnet publish "$ROOT/HyperliquidSignalBot.csproj" -c Release -r osx-arm64 --self-contained true -o "$ROOT/runtime/osx-arm64"
ditto "$ROOT/runtime/osx-arm64" "$APP_HOME"
install -m 755 "$ROOT/run-local-service.sh" "$APP_HOME/run-local-service.sh"
chmod 600 "$APP_HOME/appsettings.json"
mkdir -p "$APP_HOME/logs"
agent="$HOME/Library/LaunchAgents/com.signalbot.local.plist"
cat > "$agent" <<EOF
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0"><dict>
  <key>Label</key><string>com.signalbot.local</string>
  <key>ProgramArguments</key><array><string>/bin/bash</string><string>$APP_HOME/run-local-service.sh</string></array>
  <key>WorkingDirectory</key><string>$APP_HOME</string>
  <key>EnvironmentVariables</key><dict>
    <key>HOME</key><string>$HOME</string>
    <key>PATH</key><string>/usr/bin:/bin:/usr/sbin:/sbin</string>
  </dict>
  <key>RunAtLoad</key><true/>
  <key>KeepAlive</key><true/>
  <key>ThrottleInterval</key><integer>10</integer>
  <key>StandardOutPath</key><string>$APP_HOME/logs/bot-runtime.log</string>
  <key>StandardErrorPath</key><string>$APP_HOME/logs/bot-runtime.log</string>
</dict></plist>
EOF
chmod 600 "$agent"
launchctl bootout "gui/$(id -u)/com.signalbot.local" >/dev/null 2>&1 || true
launchctl bootstrap "gui/$(id -u)" "$agent"
launchctl kickstart -k "gui/$(id -u)/com.signalbot.local"
for _ in {1..20}; do
  if curl --silent --fail http://127.0.0.1:5080/api/health >/dev/null; then break; fi
  sleep 0.5
done
if ! curl --silent --fail http://127.0.0.1:5080/api/health >/dev/null; then
  echo "LaunchAgent did not become healthy. Recent log:"
  tail -40 "$ROOT/logs/bot-runtime.log"
  launchctl print "gui/$(id -u)/com.signalbot.local" || true
  exit 1
fi
echo "Installed per-user auto-start. Dashboard: http://127.0.0.1:5080"
