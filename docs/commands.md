# Commands

Every command, when to run it, and why it exists.

All examples use the full project path so they work from any directory:

```bash
dotnet run --project C:\Users\nikol\source\repos\AmazonStockCheck -- <options>
```

Everything after `--` goes to the app; everything before it goes to the .NET CLI. Forgetting
the `--` makes `dotnet` swallow the flags and is the most common mistake.

From inside the project directory the short form works too:

```bash
dotnet run -- --once
```

---

## `--once` (`-1`) — check now and exit

```bash
dotnet run --project C:\Users\nikol\source\repos\AmazonStockCheck -- --once
```

**When:** you just want today's answer, or you are calling the app from a script or Task
Scheduler that supplies its own timing.

**Why it exists:** the watch loop is stateful — it only alerts on a *change* — so it needs to
keep running to be useful. `--once` is the stateless counterpart: one sweep of every
configured product, printed, then exit.

**Ignores the active-hours window**, because you asked for it explicitly.

**Exit code:** `0` if at least one product is buyable, `1` if none is, `2` if no ASINs are
configured. That makes it scriptable:

```bash
dotnet run --project C:\Users\nikol\source\repos\AmazonStockCheck -- --once && echo "SOMETHING IS IN STOCK"
```

---

## No flags — watch continuously

```bash
dotnet run --project C:\Users\nikol\source\repos\AmazonStockCheck
```

**When:** the normal mode. Leave it running in a terminal for days.

**Why it exists:** rare, short restocks are missed by checking manually. The loop sweeps every
product, waits, and repeats, alerting only when something flips from non-buyable to buyable.

What it does on its own while running:

- **Paces itself.** Starts at `intervalSeconds` (120), tightens by 20% after three clean
  sweeps toward `minIntervalSeconds` (45), doubles on a block, quadruples if an entire sweep
  was blocked, capped at `maxIntervalSeconds` (30 min). Amazon publishes no rate limit, so the
  only way to sit just under it is to probe it.
- **Sleeps outside active hours** (07:00–22:00 by default) and resumes by itself each morning.
- **Warns when throttled.** Three fully blocked sweeps in a row print a warning with the
  running blocked/total count.

Stop it with **Ctrl+C** — it shuts down cleanly rather than dying mid-request.

---

## `--fast` (`-f`) — start at the minimum interval

```bash
dotnet run --project C:\Users\nikol\source\repos\AmazonStockCheck -- -a B07K6RYVHR --fast
```

**When:** you expect a restock soon, or you are watching a single product.

**Why it exists:** normally the interval *creeps* down from 120 s to 45 s over several clean
sweeps, which is polite but slow to get going. `--fast` starts at `minIntervalSeconds`
immediately. Adaptive pacing still backs off if Amazon pushes back, so this raises the
starting speed, not the risk ceiling.

Pair it with a single `-a` ASIN. The request budget is shared across the product list, so
three products means each is seen a third as often — one product is the single biggest
speed-up available.

---

## `--diagnose` (`-d`) — am I blocked right now?

```bash
dotnet run --project C:\Users\nikol\source\repos\AmazonStockCheck -- --diagnose
```

**When:** before trusting a long watch run, and any time results look suspiciously
uneventful.

**Why it exists — this is the important one.** A throttled Amazon does **not** return an
error. It returns HTTP 200 with a ~3 KB "Continue shopping" page. That looks like a successful
fetch, so without explicit detection a blocked watcher reports "nothing new" forever and you
never learn the restock happened. This command answers the question the normal output cannot.

It fetches both page layouts for the first configured ASIN and reports what came back:

```
  session warm-up ....... disabled in config
  desktop request ....... HTTP 200, 3 KB, 0.2s
  desktop page .......... throttling interstitial ("Continue shopping")
  mobile request ........ HTTP 200, 390 KB, 0.6s
  mobile page ........... product page
  mobile parsed ......... OutOfStock - Rs.1000 Sony PlayStation Store Gift Card
Verdict: partially blocked - one layout is being throttled, the other still answers.
```

**Exit code:** `0` not blocked, `1` partially blocked, `2` fully blocked.

If the verdict is BLOCKED, stop polling for 15–60 minutes and raise `minIntervalSeconds`
before restarting. Polling harder during a block extends it.

**Ignores active hours** — a diagnostic you asked for should run when you ask.

---

## `--test-notify` (`-t`) — prove the alert reaches you

```bash
dotnet run --project C:\Users\nikol\source\repos\AmazonStockCheck -- --test-notify
```

**When:** immediately after setting `webhookUrl`, and after changing phone or topic.

**Why it exists:** a broken notification channel is invisible until the exact moment it
matters, and by then the item is gone again. This sends a sample alert through the real
notification path — same code, same headers — so a silent failure surfaces now instead of then.

Tests **every configured channel** and reports each one:

```
Webhook  -> https://ntfy.sh/psn***********
Telegram -> @mychannel (token 123456789:***)
Sent. Check your phone / channel.
```

Secrets are masked: only the first three characters of an ntfy topic and the bot id half of a
Telegram token are shown, since both are effectively passwords.

Telegram answers HTTP 200 with `"ok": false` for most misconfigurations, so the response body
is read rather than the status code trusted. A bot that is not an administrator of the target
channel reports exactly that:

```
Telegram failed: HTTP 200 Bad Request: chat not found
```

Sends nothing if no channel is configured; it says so and lists what to set.

**Exit code:** `0` if at least one channel accepted the message, `1` if none did.

---

## `--asin` (`-a`) — pick the products

```bash
dotnet run --project C:\Users\nikol\source\repos\AmazonStockCheck -- -a B07K6RYVHR
dotnet run --project C:\Users\nikol\source\repos\AmazonStockCheck -- -a B07K6RYVHR,B093QF35KZ
dotnet run --project C:\Users\nikol\source\repos\AmazonStockCheck -- https://www.amazon.in/dp/B07K6RYVHR?psc=1
```

**When:** to watch something other than the configured list, without editing `config.json`.

**Why it exists:** narrowing to one product is the main performance lever, so it needs to be a
one-word change rather than a config edit.

Accepts a bare ASIN, a full product URL (`/dp/`, `/gp/product/`, `/gp/aw/d/`), or a
comma-separated mix. Repeatable. Bare arguments with no flag are treated the same way, which
is why pasting a URL directly works. Anything that is not a recognisable ASIN is ignored
rather than treated as a product.

Overrides the `asins` list for that run only.

---

## `--hours` and `--all-day` — when it is allowed to poll

```bash
dotnet run --project C:\Users\nikol\source\repos\AmazonStockCheck -- --hours 09:00-18:00
dotnet run --project C:\Users\nikol\source\repos\AmazonStockCheck -- --all-day
```

**When:** to change the window for one run without editing config.

**Why it exists:** requests spent at 04:00 are requests not available at 14:00, and an alert
nobody can act on is wasted budget. The default window is 07:00–22:00 local time.

Details that matter:

- Start inclusive, end exclusive — 07:00 polls, 22:00 does not.
- An end earlier than the start wraps past midnight, so `--hours 22:00-07:00` is overnight only.
- Checked before every sweep, so a watcher left running pauses and resumes daily by itself.
- Waits in 10-minute hops rather than one long sleep, so the resume time survives the machine
  being suspended or a DST change.
- A blank, unreadable, or zero-length window falls back to round-the-clock **with a warning** —
  a typo in the schedule should not silently stop the watcher forever.

`--all-day` ignores the configured window entirely.

---

## `--interval` (`-i`) — starting interval in seconds

```bash
dotnet run --project C:\Users\nikol\source\repos\AmazonStockCheck -- -i 600
```

**When:** to be deliberately gentler than the default, e.g. after being blocked.

**Why it exists:** sets only the *starting* interval; adaptive pacing then moves it within
`minIntervalSeconds`–`maxIntervalSeconds`. To genuinely slow things down permanently, raise
`minIntervalSeconds` in config — this flag alone will let pacing tighten back down.

Values are clamped into the configured bounds, so `-i 5` will not produce a 5-second poll.

---

## `--endpoint` (`-e`) — force a page layout

```bash
dotnet run --project C:\Users\nikol\source\repos\AmazonStockCheck -- -e mobile
```

**When:** rarely — mainly to test behaviour when one layout is throttled.

**Why it exists:** `auto` (the default) fetches the desktop page and retries once on the
mobile layout when the answer is inconclusive or blocked. The two are throttled independently,
which has been observed live: the desktop page returned the interstitial while the mobile page
returned real stock data in the same run.

`desktop` and `mobile` disable the retry and use one layout only. Payload size is *not* a
reason to choose — both measured 1.4–2.1 MB.

---

## `--config` (`-c`) — use a different config file

```bash
dotnet run --project C:\Users\nikol\source\repos\AmazonStockCheck -- -c night-config.json
```

**When:** running two watchers with different settings, or keeping a gentler profile to switch
to after a block.

**Why it exists:** everything except ASINs and timing lives in config, so separate profiles are
easier than repeated flags. The file is created with defaults if missing.

---

## `--help` (`-h`)

```bash
dotnet run --project C:\Users\nikol\source\repos\AmazonStockCheck -- --help
```

Prints the same option list without running anything.

---

## Reading the watch output

```
[11:39:50] B07K6RYVHR  out of stock             Rs.1000 Sony PlayStation Store Gift Card...
                       desktop 1472 KB | Currently unavailable. We don't know when or if...
```

Time, ASIN, status, product title; then the layout that answered, the payload size, and either
the price or Amazon's own availability sentence. The layout and size are shown because they
are how you spot a throttled run at a glance — a 3 KB response is the interstitial, not a
product page.

Every check is also appended to `stock-log.csv`
(`timestamp,asin,availability,price,source,bytes,title,detail`), which is the record to check
after the fact when you want to know whether a restock was seen and missed, or never seen.
