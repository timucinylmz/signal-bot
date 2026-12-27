#!/usr/bin/env bash
set -euo pipefail
ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
cd "$ROOT"
if [[ ! -f appsettings.json ]]; then cp appsettings.sample.json appsettings.json; fi

read -r -p "Gmail sender address: " email_from
read -r -p "Recipient address: " email_to
if [[ ! "$email_from" =~ ^[^[:space:]@]+@gmail\.com$ ]]; then
  echo "Enter a valid @gmail.com sender address." >&2
  exit 1
fi
if [[ ! "$email_to" =~ ^[^[:space:]@]+@[^[:space:]@]+\.[^[:space:]@]+$ ]]; then
  echo "Enter a valid recipient email address." >&2
  exit 1
fi
read -r -s -p "Gmail app password (input hidden): " smtp_password
printf '\n'
smtp_password="${smtp_password//[[:space:]]/}"
if [[ ${#smtp_password} -ne 16 ]]; then
  echo "Gmail app passwords contain 16 characters. Remove any grouping spaces and try again; nothing was saved." >&2
  unset smtp_password
  exit 1
fi

security add-generic-password -U -s com.signalbot.smtp -a "$email_from" -w "$smtp_password"
unset smtp_password
EMAIL_FROM="$email_from" EMAIL_TO="$email_to" python3 - <<'PY'
import json, os
path = "appsettings.json"
with open(path, encoding="utf-8") as f:
    settings = json.load(f)
settings.setdefault("Email", {})
settings["Email"].update({
    "Host": "smtp.gmail.com",
    "Port": 587,
    "EnableSsl": True,
    "From": os.environ["EMAIL_FROM"],
    "To": os.environ["EMAIL_TO"],
})
with open(path, "w", encoding="utf-8") as f:
    json.dump(settings, f, ensure_ascii=False, indent=2)
    f.write("\n")
PY
echo "Gmail SMTP settings saved locally; password stored in macOS Keychain."
echo "Restart the bot with ./start-local.sh to apply the settings."
