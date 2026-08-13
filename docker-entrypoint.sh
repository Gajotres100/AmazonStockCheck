#!/bin/sh
# Generira config.json iz env varijabli pa pokrece aplikaciju.
#
# Tajne (WEBHOOK_URL, TELEGRAM_BOT_TOKEN, TELEGRAM_CHAT_ID) nikad ne ulaze u
# imidz - dolaze u runtimeu kao Container Apps secrets. Zato config.json stoji
# u .dockerignore.
set -e

# Escape za JSON string: obrnuta kosa crta i navodnik.
esc() { printf '%s' "$1" | sed -e 's/\\/\\\\/g' -e 's/"/\\"/g'; }

cat > /app/config.json <<EOF
{
  "asins": [],
  "marketplace": "$(esc "${MARKETPLACE:-www.amazon.in}")",
  "endpoint": "mobile",
  "activeFrom": "",
  "activeTo": "",
  "intervalSeconds": ${INTERVAL_SECONDS:-120},
  "minIntervalSeconds": ${MIN_INTERVAL_SECONDS:-90},
  "maxIntervalSeconds": ${MAX_INTERVAL_SECONDS:-600},
  "adaptivePacing": true,
  "backOffFactor": 2.0,
  "speedUpAfterCleanSweeps": 3,
  "jitterSeconds": 30,
  "delayBetweenProductsSeconds": 8,
  "warmUpSession": false,
  "webhookUrl": "$(esc "${WEBHOOK_URL:-}")",
  "telegramBotToken": "$(esc "${TELEGRAM_BOT_TOKEN:-}")",
  "telegramChatId": "$(esc "${TELEGRAM_CHAT_ID:-}")",
  "telegramApiBase": "https://api.telegram.org",
  "repeatAlertWhileInStock": false,
  "openBrowserWhenInStock": false,
  "beep": false,
  "logFile": "",
  "acceptLanguage": "$(esc "${ACCEPT_LANGUAGE:-en-IN,en-GB;q=0.9,en;q=0.8}")"
}
EOF

# Bez ovoga se ne vidi da su tajne uopce stigle - a vrijednosti se ne ispisuju.
echo "config.json generiran: marketplace=${MARKETPLACE:-www.amazon.in}" \
     "webhook=$([ -n "$WEBHOOK_URL" ] && echo da || echo NE)" \
     "telegram=$([ -n "$TELEGRAM_BOT_TOKEN" ] && echo da || echo NE)"

exec dotnet /app/AmazonStockCheck.dll "$@"
