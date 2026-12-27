#!/usr/bin/env bash
set -euo pipefail
APP_HOME="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
cd "$APP_HOME"
email_from="$(python3 -c 'import json; print(json.load(open("appsettings.json"))["Email"]["From"])')"
if [[ -n "$email_from" && "$email_from" != *example.com* ]]; then
  if smtp_password="$(security find-generic-password -s com.signalbot.smtp -a "$email_from" -w 2>/dev/null)"; then
    export PERP_BOT_SMTP_PASSWORD="$smtp_password"
    unset smtp_password
  fi
fi
exec "$APP_HOME/HyperliquidSignalBot"
