namespace AmazonStockCheck;

/// <summary>
/// Answers "am I being blocked right now?" - a question the normal watch output cannot settle,
/// because a throttled Amazon replies with HTTP 200 and a page that merely looks unhelpful.
/// </summary>
public static class Diagnostics
{
    public static async Task<int> RunAsync(Config config, AmazonClient client, CancellationToken ct)
    {
        var asin = config.Asins[0];
        Console.WriteLine($"Diagnostics - {config.Marketplace}, ASIN {asin}");
        Console.WriteLine();

        await client.WarmUpAsync(ct);
        Report("session warm-up", client.SessionWarm
            ? $"ok, {client.CookieCount} cookie(s)"
            : config.WarmUpSession ? "FAILED - could not reach the site root" : "disabled in config");

        var blockedLayouts = 0;
        var layouts = 0;

        foreach (var mobile in new[] { false, true })
        {
            var label = mobile ? "mobile" : "desktop";
            if (mobile) await Task.Delay(TimeSpan.FromSeconds(4), ct);

            var raw = await client.FetchRawAsync(asin, mobile, ct);
            layouts++;

            if (raw.Error is not null)
            {
                Report($"{label} request", $"FAILED - {raw.Error}");
                continue;
            }

            var size = (raw.Html?.Length ?? 0) / 1024;
            Report($"{label} request", $"HTTP {raw.StatusCode}, {size} KB, {raw.Elapsed.TotalSeconds:0.0}s");

            var kind = ProductParser.DescribePage(raw.Html ?? "");
            var throttled = raw.StatusCode is 503 or 429 or 403
                            || kind.Contains("interstitial") || kind.Contains("CAPTCHA") || kind.Contains("bot wall");
            if (throttled) blockedLayouts++;

            Report($"{label} page", kind);

            if (!throttled)
            {
                var status = ProductParser.Parse(asin, raw.Html ?? "");
                Report($"{label} parsed", $"{status.Availability} - {status.Title ?? "(no title)"}");
                Report($"{label} ships to", status.DeliverTo ?? "(not stated on page)");
            }
        }

        Console.WriteLine();

        if (blockedLayouts == 0)
        {
            Console.WriteLine("Verdict: not blocked. Amazon is answering normally at this rate.");
            return 0;
        }

        if (blockedLayouts < layouts)
        {
            Console.WriteLine("Verdict: partially blocked - one layout is being throttled, the other still answers.");
            Console.WriteLine("The watcher will fall back automatically, but consider raising minIntervalSeconds.");
            return 1;
        }

        Console.WriteLine("Verdict: BLOCKED. Every layout returned a throttling page.");
        Console.WriteLine("Wait 15-60 minutes without polling, then raise minIntervalSeconds before starting again.");
        return 2;
    }

    private static void Report(string label, string value)
    {
        var dots = new string('.', Math.Max(2, 22 - label.Length));
        Console.WriteLine($"  {label} {dots} {value}");
    }
}
