using AmazonStockCheck;

var options = CommandLineOptions.Parse(args);
if (options.ShowHelp)
{
    CommandLineOptions.PrintHelp();
    return 0;
}

var config = Config.Load(options.ConfigPath);
if (options.Asins.Count > 0) config.Asins = options.Asins;
if (options.IntervalSeconds is { } interval) config.IntervalSeconds = interval;
if (options.Endpoint is { } endpoint) config.Endpoint = endpoint;

// Fast mode starts at the floor instead of creeping down to it, which matters when the
// restock window is short. Adaptive pacing still backs off if Amazon pushes back.
if (options.Fast) config.IntervalSeconds = config.MinIntervalSeconds;

if (options.AllDay)
{
    config.ActiveFrom = "";
    config.ActiveTo = "";
}
else if (options.ActiveHours is { } hours)
{
    config.ActiveFrom = hours.From;
    config.ActiveTo = hours.To;
}

var schedule = Schedule.Parse(config.ActiveFrom, config.ActiveTo, out var scheduleWarning);
if (scheduleWarning is not null)
    Console.WriteLine($"Warning: {scheduleWarning}");

if (config.Asins.Count == 0)
{
    Console.Error.WriteLine("No ASINs configured. Add them to the config file or pass --asin <ASIN>.");
    return 2;
}

using var cts = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    Console.WriteLine();
    Console.WriteLine("Stopping...");
    cts.Cancel();
};

using var client = new AmazonClient(config);
using var notifier = new Notifier(config);
var pacing = new PacingController(config);
var random = new Random();

if (options.TestNotify)
    return await notifier.SendTestAsync(cts.Token) ? 0 : 1;

if (options.Diagnose)
    return await Diagnostics.RunAsync(config, client, cts.Token);

// Remembers the last conclusive state per ASIN so a "back in stock" alert fires on the
// transition only, and a blocked/error check never counts as a state change.
var lastKnown = new Dictionary<string, Availability>();

Console.WriteLine($"Amazon stock check - {config.Marketplace} ({config.Endpoint} endpoint)");
Console.WriteLine($"Watching {config.Asins.Count} ASIN(s): {string.Join(", ", config.Asins)}");
Console.WriteLine(options.RunOnce
    ? "Mode: single check"
    : $"Mode: watch, starting at {pacing.CurrentIntervalSeconds}s"
      + (config.AdaptivePacing ? $" (adaptive {config.MinIntervalSeconds}-{config.MaxIntervalSeconds}s)" : "")
      + ". Ctrl+C to stop.");

if (!options.RunOnce)
    Console.WriteLine($"Active hours: {schedule.Describe()}");

if (!options.RunOnce && config.Asins.Count > 1)
{
    var perProduct = pacing.CurrentIntervalSeconds + (config.Asins.Count - 1) * config.DelayBetweenProductsSeconds;
    Console.WriteLine($"Note: {config.Asins.Count} products share the request budget - each is seen "
                      + $"about every {perProduct}s. Watch one ASIN to check it {config.Asins.Count}x more often.");
}

Console.WriteLine();

var exitCode = 0;
var totalChecks = 0;
var totalBlocked = 0;
var consecutiveBlockedSweeps = 0;

try
{
    while (!cts.IsCancellationRequested)
    {
        // Checked before every sweep rather than once at startup, so a long-running watcher
        // pauses and resumes on its own each day.
        if (!options.RunOnce && !schedule.IsActive(DateTime.Now))
        {
            var resumeAt = schedule.NextStart(DateTime.Now);
            var wait = resumeAt - DateTime.Now;
            Console.WriteLine($"[{DateTime.Now:HH:mm:ss}] Outside active hours ({schedule.Describe()}) - "
                              + $"paused until {resumeAt:ddd HH:mm} ({wait.TotalHours:0.#}h).");

            await SleepUntilAsync(resumeAt, cts.Token);
            if (cts.IsCancellationRequested) break;

            Console.WriteLine($"[{DateTime.Now:HH:mm:ss}] Active hours - resuming.");
            Console.WriteLine();
        }

        var blocked = 0;

        for (var i = 0; i < config.Asins.Count; i++)
        {
            var asin = config.Asins[i];
            var status = await client.CheckAsync(asin, cts.Token);

            notifier.WriteLine(status);
            notifier.AppendCsv(status);

            if (status.Availability == Availability.Blocked) blocked++;

            if (status.IsConclusive)
            {
                var wasBuyable = lastKnown.TryGetValue(asin, out var prev)
                                 && prev is Availability.InStock or Availability.OtherSellersOnly;

                if (status.IsBuyable && (!wasBuyable || config.RepeatAlertWhileInStock))
                    await notifier.AnnounceBackInStockAsync(status, cts.Token);

                lastKnown[asin] = status.Availability;
            }

            if (i < config.Asins.Count - 1)
                await DelayAsync(TimeSpan.FromSeconds(config.DelayBetweenProductsSeconds + random.Next(4)), cts.Token);
        }

        if (options.RunOnce)
        {
            exitCode = lastKnown.Values.Any(a => a is Availability.InStock or Availability.OtherSellersOnly) ? 0 : 1;
            break;
        }

        totalChecks += config.Asins.Count;
        totalBlocked += blocked;
        consecutiveBlockedSweeps = blocked == config.Asins.Count ? consecutiveBlockedSweeps + 1 : 0;

        pacing.RecordSweep(blocked, config.Asins.Count);
        if (pacing.LastAdjustment is { } adjustment)
            Console.WriteLine($"  pacing: {adjustment}");

        // A run that is mostly blocked is not watching anything, and the console output alone
        // does not make that obvious sweep by sweep.
        if (consecutiveBlockedSweeps >= 3)
        {
            Console.WriteLine($"  WARNING: {consecutiveBlockedSweeps} fully blocked sweeps in a row - "
                              + $"Amazon is throttling this IP. {totalBlocked}/{totalChecks} checks blocked so far.");
            Console.WriteLine("  Stop for 15-60 minutes, then raise minIntervalSeconds. Run --diagnose to confirm.");
        }

        Console.WriteLine();
        await DelayAsync(pacing.NextDelay(), cts.Token);
    }
}
catch (OperationCanceledException)
{
    // Ctrl+C - normal shutdown.
}

return exitCode;

static async Task DelayAsync(TimeSpan delay, CancellationToken ct) => await Task.Delay(delay, ct);

/// <summary>
/// Waits in short hops rather than one long sleep, so the resume time stays correct across
/// machine suspend, clock changes and DST.
/// </summary>
static async Task SleepUntilAsync(DateTime resumeAt, CancellationToken ct)
{
    while (!ct.IsCancellationRequested)
    {
        var remaining = resumeAt - DateTime.Now;
        if (remaining <= TimeSpan.Zero) return;

        var hop = remaining < TimeSpan.FromMinutes(10) ? remaining : TimeSpan.FromMinutes(10);
        await Task.Delay(hop, ct);
    }
}

namespace AmazonStockCheck
{
    internal sealed class CommandLineOptions
    {
        public string ConfigPath { get; private set; } = "config.json";
        public List<string> Asins { get; } = new();
        public int? IntervalSeconds { get; private set; }
        public string? Endpoint { get; private set; }
        public bool RunOnce { get; private set; }
        public bool Fast { get; private set; }
        public bool Diagnose { get; private set; }
        public bool TestNotify { get; private set; }
        public bool AllDay { get; private set; }
        public (string From, string To)? ActiveHours { get; private set; }
        public bool ShowHelp { get; private set; }

        public static CommandLineOptions Parse(string[] args)
        {
            var options = new CommandLineOptions();

            for (var i = 0; i < args.Length; i++)
            {
                switch (args[i])
                {
                    case "--once" or "-1":
                        options.RunOnce = true;
                        break;
                    case "--fast" or "-f":
                        options.Fast = true;
                        break;
                    case "--diagnose" or "-d":
                        options.Diagnose = true;
                        break;
                    case "--test-notify" or "-t":
                        options.TestNotify = true;
                        break;
                    case "--all-day":
                        options.AllDay = true;
                        break;
                    case "--hours" when i + 1 < args.Length:
                        options.ActiveHours = SplitHours(args[++i]);
                        break;
                    case "--config" or "-c" when i + 1 < args.Length:
                        options.ConfigPath = args[++i];
                        break;
                    case "--asin" or "-a" when i + 1 < args.Length:
                        options.Asins.AddRange(ExtractAsins(args[++i]));
                        break;
                    case "--endpoint" or "-e" when i + 1 < args.Length:
                        options.Endpoint = args[++i];
                        break;
                    case "--interval" or "-i" when i + 1 < args.Length && int.TryParse(args[i + 1], out var seconds):
                        options.IntervalSeconds = seconds;
                        i++;
                        break;
                    case "--help" or "-h" or "-?":
                        options.ShowHelp = true;
                        break;
                    default:
                        // Bare arguments are treated as ASINs or full product URLs.
                        options.Asins.AddRange(ExtractAsins(args[i]));
                        break;
                }
            }

            return options;
        }

        /// <summary>Splits "07:00-22:00" into its two ends. Invalid input is left to Schedule.</summary>
        private static (string, string)? SplitHours(string value)
        {
            var parts = value.Split('-', StringSplitOptions.TrimEntries);
            return parts.Length == 2 ? (parts[0], parts[1]) : null;
        }

        /// <summary>Accepts a raw ASIN, a /dp/ URL, or a comma-separated mix of both.</summary>
        private static IEnumerable<string> ExtractAsins(string value)
        {
            foreach (var part in value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var match = System.Text.RegularExpressions.Regex.Match(part, @"(?:/dp/|/gp/product/|/gp/aw/d/)([A-Z0-9]{10})");
                if (match.Success)
                {
                    yield return match.Groups[1].Value;
                    continue;
                }

                if (System.Text.RegularExpressions.Regex.IsMatch(part, "^[A-Z0-9]{10}$"))
                    yield return part;
            }
        }

        public static void PrintHelp()
        {
            Console.WriteLine("""
                Amazon stock check - polls Amazon product pages and alerts when an item is buyable again.

                Usage:
                  AmazonStockCheck [options] [ASIN or product URL ...]

                Options:
                  -1, --once                 Check once and exit (exit code 0 = something is in stock, 1 = nothing).
                  -f, --fast                 Start at the configured minimum interval instead of easing into it.
                  -d, --diagnose             Report whether Amazon is currently throttling this IP
                                             (exit code 0 = clear, 1 = partial, 2 = blocked).
                  -t, --test-notify          Send a sample alert through the configured webhook.
                  -a, --asin <asin|url>      ASIN or product URL. Repeatable, or comma-separated.
                  -i, --interval <seconds>   Starting seconds between sweeps.
                  -e, --endpoint <name>      auto (default), mobile, or desktop.
                      --hours <from-to>      Daily active window, e.g. 07:00-22:00. Wraps past midnight.
                      --all-day              Ignore the configured window and poll around the clock.
                  -c, --config <path>        Config file path (default: config.json, created on first run).
                  -h, --help                 Show this help.

                Examples:
                  AmazonStockCheck --once
                  AmazonStockCheck -a B07K6RYVHR --fast
                  AmazonStockCheck https://www.amazon.in/dp/B07K6RYVHR?psc=1 -i 90
                """);
        }
    }
}
