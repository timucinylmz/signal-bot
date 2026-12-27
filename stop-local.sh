#!/usr/bin/env bash
set -euo pipefail
launchctl bootout "gui/$(id -u)/com.signalbot.local" >/dev/null 2>&1 || true
pid="$(lsof -tiTCP:5080 -sTCP:LISTEN 2>/dev/null || true)"
if [[ -n "$pid" ]]; then kill "$pid"; fi
echo "Bot stopped. Automatic startup remains installed for the next login."
