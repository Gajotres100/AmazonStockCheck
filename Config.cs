using System.Text.Json;
using System.Text.Json.Serialization;

namespace AmazonStockCheck;

public sealed class Config
{
    public List<string> Asins { get; set; } = new()
    {
        //"B07K6RYVHR",
        "B093QF35KZ",
        "B07K6RYVJ5",
    };

    /// <summary>Amazon host to query, e.g. www.amazon.in or www.amazon.de.</summary>
    public string Marketplace { get; set; } = "www.amazon.in";

    /// <summary>
    /// "auto" (desktop page, one retry on the mobile layout when the answer is inconclusive),
    /// "mobile", or "desktop". Payload size is not a reason to prefer one - both layouts
    /// measured 1.4-2.1 MB - but they fail independently, which is what the retry exploits.
    /// </summary>
    public string Endpoint { get; set; } = "auto";

    /// <summary>
    /// Start of the daily polling window, "HH:mm" in local time. Blank both fields to poll
    /// around the clock. A window whose end is earlier than its start wraps past midnight.
    /// </summary>
    public string ActiveFrom { get; set; } = "07:00";

    /// <summary>End of the daily polling window, "HH:mm" in local time.</summary>
    public string ActiveTo { get; set; } = "22:00";

    /// <summary>Starting seconds between full sweeps of the ASIN list.</summary>
    public int IntervalSeconds { get; set; } = 120;

    /// <summary>Floor for adaptive pacing. Below ~20s a single IP gets throttled quickly.</summary>
    public int MinIntervalSeconds { get; set; } = 45;

    /// <summary>Ceiling for adaptive back-off after repeated blocks.</summary>
    public int MaxIntervalSeconds { get; set; } = 1800;

    /// <summary>Creep the interval down while checks stay clean, back off when blocked.</summary>
    public bool AdaptivePacing { get; set; } = true;

    /// <summary>
    /// How much the interval grows on a block. 2.0 doubles it. A sweep of several products that
    /// is blocked in its entirety costs double this; a single-product sweep never does, since
    /// there "all blocked" and "one blocked" are the same event.
    /// </summary>
    public double BackOffFactor { get; set; } = 2.0;

    /// <summary>Clean sweeps required before the interval is allowed to tighten by 20% again.</summary>
    public int SpeedUpAfterCleanSweeps { get; set; } = 3;

    /// <summary>Random extra wait added to each interval so polling is not perfectly periodic.</summary>
    public int JitterSeconds { get; set; } = 30;

    /// <summary>Pause between two products inside one sweep.</summary>
    public int DelayBetweenProductsSeconds { get; set; } = 8;

    /// <summary>
    /// Visit the site root once at startup to pick up a session. Off by default: amazon.in
    /// answers the root with HTTP 202 and no cookies, so it costs a request and buys nothing.
    /// </summary>
    public bool WarmUpSession { get; set; } = false;

    /// <summary>
    /// Discord/Slack webhook, or an ntfy topic URL such as https://ntfy.sh/my-topic for a
    /// phone push. Empty disables remote notifications.
    /// </summary>
    public string WebhookUrl { get; set; } = "";

    /// <summary>
    /// Telegram bot token from @BotFather. Treat it as a password - anyone holding it can post
    /// as the bot. Empty disables Telegram.
    /// </summary>
    public string TelegramBotToken { get; set; } = "";

    /// <summary>
    /// Where the bot posts: "@channelname" for a public channel, or a numeric id for a private
    /// one. Prefer a channel over a group - channel subscribers cannot see each other.
    /// </summary>
    public string TelegramChatId { get; set; } = "";

    /// <summary>
    /// Telegram Bot API root. Only worth changing for a self-hosted Bot API server, or to point
    /// a test at a local stub.
    /// </summary>
    public string TelegramApiBase { get; set; } = "https://api.telegram.org";

    /// <summary>
    /// On a buyable result, spend one extra desktop request to record the buy-box merchant and
    /// Amazon's "Only N left" sentence. Costs nothing when nothing is in stock.
    /// </summary>
    public bool EnrichOnDetection { get; set; } = true;

    /// <summary>Repeat the alert on every sweep while the item stays buyable.</summary>
    public bool RepeatAlertWhileInStock { get; set; } = false;

    /// <summary>Open the product page in the default browser the moment it becomes buyable.</summary>
    public bool OpenBrowserWhenInStock { get; set; } = false;

    public bool Beep { get; set; } = true;

    /// <summary>CSV file that receives every check result. Empty disables logging.</summary>
    public string LogFile { get; set; } = "stock-log.csv";

    /// <summary>Accept-Language header. en-IN matches amazon.in.</summary>
    public string AcceptLanguage { get; set; } = "en-IN,en-GB;q=0.9,en;q=0.8";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
    };

    public static Config Load(string path)
    {
        if (!File.Exists(path))
        {
            var fresh = new Config();
            File.WriteAllText(path, JsonSerializer.Serialize(fresh, JsonOptions));
            Console.WriteLine($"Created default config: {Path.GetFullPath(path)}");
            return fresh;
        }

        var json = File.ReadAllText(path);
        var config = JsonSerializer.Deserialize<Config>(json, JsonOptions)
                     ?? throw new InvalidOperationException($"Config file {path} is empty or invalid.");

        config.Validate();
        return config;
    }

    private void Validate()
    {
        MinIntervalSeconds = Math.Max(15, MinIntervalSeconds);
        MaxIntervalSeconds = Math.Max(MinIntervalSeconds, MaxIntervalSeconds);
        IntervalSeconds = Math.Clamp(IntervalSeconds, MinIntervalSeconds, MaxIntervalSeconds);
        JitterSeconds = Math.Max(0, JitterSeconds);
        DelayBetweenProductsSeconds = Math.Max(0, DelayBetweenProductsSeconds);

        // A factor of 1.0 or less would never actually back off, turning a block into an
        // infinite loop of blocks.
        BackOffFactor = Math.Clamp(BackOffFactor, 1.1, 10.0);
        SpeedUpAfterCleanSweeps = Math.Max(1, SpeedUpAfterCleanSweeps);
    }
}
