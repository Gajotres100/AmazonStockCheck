# Linux kontejner za AmazonStockCheck.
#
# Aplikacija je prenosiva bez izmjena: net10.0, InvariantGlobalization, a jedini
# Windows-ovisan poziv (Console.Beep) vec je ogradjen s OperatingSystem.IsWindows().
#
#   docker build -t <user>/amazonstockcheck:latest .
#   docker run --rm -e TELEGRAM_BOT_TOKEN=... <user>/amazonstockcheck:latest -a B07K6RYVJ5 --once

FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src

# Zaseban restore prije ostatka koda - sloj se kesira dok se csproj ne mijenja.
COPY AmazonStockCheck.csproj .
RUN dotnet restore

COPY . .
RUN dotnet publish -c Release -o /app --no-restore

FROM mcr.microsoft.com/dotnet/runtime:10.0
WORKDIR /app

COPY --from=build /app .
COPY docker-entrypoint.sh /usr/local/bin/docker-entrypoint.sh
RUN chmod +x /usr/local/bin/docker-entrypoint.sh

# Datotecni sustav kontejnera je prolazan, pa se CSV log ne pise - povijest ide
# na Telegram/ntfy. Prazan logFile kod uredno preskace (Notifier.AppendCsv).
ENV MARKETPLACE=www.amazon.in \
    ACCEPT_LANGUAGE="en-IN,en-GB;q=0.9,en;q=0.8" \
    INTERVAL_SECONDS=120 \
    MIN_INTERVAL_SECONDS=90 \
    MAX_INTERVAL_SECONDS=600

ENTRYPOINT ["/usr/local/bin/docker-entrypoint.sh"]
CMD ["-a", "B07K6RYVJ5", "--fast", "-e", "mobile"]
