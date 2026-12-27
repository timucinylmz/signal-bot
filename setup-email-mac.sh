#!/bin/bash
# Run from the project folder. Saves the e-mail settings and sends a test mail.
set -euo pipefail
[ -f appsettings.sample.json ] || { echo "Once proje klasorune gecin (cd)."; exit 1; }
[ -f appsettings.json ] || cp appsettings.sample.json appsettings.json

read -r -p "Gonderen Gmail adresi: " FROM
read -r -p "Alici adresi: " TO
plutil -replace Email.From -string "$FROM" appsettings.json
plutil -replace Email.To -string "$TO" appsettings.json

echo "16 haneli uygulama parolasi (bosluksuz). Iki kez sorulacak, ekranda gorunmez."
security add-generic-password -U -s signal-bot-smtp -a "$FROM" -w

PASS=$(security find-generic-password -s signal-bot-smtp -a "$FROM" -w)
echo "Test maili gonderiliyor..."
if printf 'From: %s\r\nTo: %s\r\nSubject: Signal bot test\r\n\r\nE-mail settings work.\r\n' "$FROM" "$TO" |
  curl --silent --show-error --ssl-reqd --url smtp://smtp.gmail.com:587 \
    --mail-from "$FROM" --mail-rcpt "$TO" --upload-file - \
    --config <(printf 'user = "%s:%s"\n' "$FROM" "$PASS"); then
  echo "Test maili gonderildi. Botu yeniden kurmak icin: bash install-mac-autostart.sh"
else
  echo "Gonderilemedi. Yukaridaki hata mesajina bakin."
  exit 1
fi
