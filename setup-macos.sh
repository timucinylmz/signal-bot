#!/usr/bin/env bash
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
DOTNET_DIR="$ROOT/.tools/dotnet"

if ! command -v dotnet >/dev/null 2>&1; then
  if [[ ! -x "$DOTNET_DIR/dotnet" ]]; then
    if ! command -v curl >/dev/null 2>&1; then
      echo "Install .NET 10 SDK from https://dotnet.microsoft.com/download/dotnet/10.0"
      exit 1
    fi
    installer="$(mktemp)"
    trap 'rm -f "$installer"' EXIT
    curl -fsSL https://dot.net/v1/dotnet-install.sh -o "$installer"
    bash "$installer" --channel 10.0 --install-dir "$DOTNET_DIR"
  fi
  export PATH="$DOTNET_DIR:$PATH"
fi

if [[ ! -f "$ROOT/appsettings.json" ]]; then
  cp "$ROOT/appsettings.sample.json" "$ROOT/appsettings.json"
  echo "Created appsettings.json from the sample. Review its Email addresses before enabling email."
fi

dotnet --version
dotnet restore "$ROOT/HyperliquidSignalBot.csproj"
dotnet build "$ROOT/HyperliquidSignalBot.csproj" -c Release --no-restore
echo "Setup complete. Start with ./start-local.sh"
