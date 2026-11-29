# AmazonStockCheck

Console app (.NET 10) that polls Amazon product pages and pushes an alert the moment an
out-of-stock item becomes buyable again. No NuGet dependencies — `HttpClient` and a hand-rolled
HTML parser.

Built for items that come back rarely and briefly, where the usual failure is not a wrong
answer but a check that fails *silently* during the one window that mattered.

Preconfigured for three amazon.in gift cards: `B07K6RYVHR`, `B093QF35KZ`, `B07K6RYVJ5`.

## Quick start

```bash
dotnet run --project C:\Users\nikol\source\repos\AmazonStockCheck -- --once
```

That prints the current state of every configured product and exits. To watch continuously —
a sweep every ~120 s, tightening toward 45 s while Amazon stays friendly, between 07:00 and
22:00 local time:

```bash
dotnet run --project C:\Users\nikol\source\repos\AmazonStockCheck
```

The fastest safe setup, one product at the minimum interval:

```bash
dotnet run --project C:\Users\nikol\source\repos\AmazonStockCheck -- -a B093QF35KZ --fast
```

Before relying on it, do these two once:

```bash
dotnet run --project C:\Users\nikol\source\repos\AmazonStockCheck -- --test-notify
```

```bash
dotnet run --project C:\Users\nikol\source\repos\AmazonStockCheck -- --diagnose
```

The first proves the alert reaches your phone; the second proves Amazon is not already
throttling you. Both are worth knowing *before* the restock, not after.

## Documentation

**[Commands](docs/commands.md)** — every command, when to run it, why it exists, and what its
output and exit code mean.

## Notifications

Two channels, configured independently in `config.json`. Both fire if both are set, and each is
attempted separately so a broken one cannot swallow the other.

**ntfy** — the most anonymous option: no account, no phone number. Invent a topic name and put
it in `webhookUrl` (`https://ntfy.sh/some-secret-topic`), then subscribe to the same name in the
ntfy app. Anyone who knows the topic can *also post to it*, so treat it as a password.

**Telegram** — better when other people should subscribe. Create a bot with
[@BotFather](https://t.me/BotFather), create a **channel** (not a group — channel subscribers
cannot see each other), add the bot as an administrator, then set:

```json
"telegramBotToken": "123456789:AA...",
"telegramChatId": "@yourchannelname"
```

Only the bot can post, so subscribers read without being able to spoof alerts. Use a numeric
chat id instead of `@name` for a private channel. The bot token is a credential — anyone holding
it can post as the bot.

Verify either one with `--test-notify` before you need it.

## Configuration

`config.json` is created with defaults on first run; `config.example.json` shows every key.
**It is gitignored on purpose** — it holds the ntfy topic and the Telegram bot token, both of
which are credentials. Keep real values out of `Config.cs` too, since those defaults are
committed.

Every key is documented in [docs/commands.md](docs/commands.md) alongside the flag that
overrides it.

## Docker

The image carries no configuration. `docker-entrypoint.sh` writes `config.json` from
environment variables at startup, so secrets arrive at run time and never enter the image —
which is why `config.json` is also in `.dockerignore`.

| Variable | Meaning |
| --- | --- |
| `WEBHOOK_URL` | ntfy topic URL, or a Discord/Slack webhook |
| `TELEGRAM_BOT_TOKEN` / `TELEGRAM_CHAT_ID` | Telegram bot and target channel |
| `MARKETPLACE` | Amazon host (default `www.amazon.in`) |
| `INTERVAL_SECONDS`, `MIN_INTERVAL_SECONDS`, `MAX_INTERVAL_SECONDS` | Pacing bounds |
| `ACCEPT_LANGUAGE` | Accept-Language header |

ASINs are passed as arguments, not environment variables:

```bash
docker run --rm -e TELEGRAM_BOT_TOKEN=... -e TELEGRAM_CHAT_ID=@yourchannel amazonstockcheck -a B093QF35KZ --fast
```

## Statuses

| Status | Meaning | Alerts? |
| --- | --- | --- |
| `InStock` | Buy box present, stock text not negative | Yes |
| `OtherSellersOnly` | No Amazon offer, but third-party offers exist | Yes |
| `OutOfStock` | Page says currently unavailable | No |
| `Unknown` | Page loaded, markup did not match | No |
| `Blocked` | Captcha, HTTP 503/429/403, or the throttling interstitial | No |
| `NotFound` | ASIN does not resolve to a product | No |
| `Error` | Network or HTTP failure | No |

An alert fires only on a transition from a known non-buyable state to a buyable one. A
blocked or failed check is never treated as a state change, so it cannot cause a false alarm —
and cannot silently consume the real one either.

## Limits worth knowing

The binding constraint is Amazon's per-IP request rate. Below roughly 20 s between requests a
single residential IP gets throttled, and a throttled IP answers with an HTTP 200 "Continue
shopping" page rather than an error. Even at 45 s, a restock lasting under a minute can be
missed; nothing self-hosted from one IP fixes that reliably. For officially supported access,
Amazon's Product Advertising API (PA-API 5.0) reports availability directly, but needs an
Associates account with qualifying sales.
