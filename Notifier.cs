using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace AmazonStockCheck;

public sealed class Notifier : IDisposable
{
    private readonly Config _config;
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(15) };

    public Notifier(Config config) => _config = config;

    public void WriteLine(ProductStatus status)
    {
        var color = status.Availability switch
        {
            Availability.InStock or Availability.OtherSellersOnly => ConsoleColor.Green,
            Availability.OutOfStock => ConsoleColor.DarkGray,
            Availability.Blocked => ConsoleColor.Yellow,
            Availability.NotFound or Availability.Error => ConsoleColor.Red,
            _ => ConsoleColor.DarkYellow,
        };

        var title = status.Title is { Length: > 60 } t ? t[..60] + "..." : status.Title;
        var extras = new List<string>();
        if (status.Price is not null) extras.Add(status.Price);
        if (status.Source.Length > 0) extras.Add($"{status.Source} {status.Bytes / 1024} KB");
        if (status.Merchant is not null) extras.Add($"seller {status.Merchant}");
        if (status.StockHint is not null) extras.Add(status.StockHint);
        if (status.DeliverTo is not null) extras.Add(status.DeliverTo);
        if (status.Detail is not null) extras.Add(status.Detail);
        else if (status.RawAvailabilityText is { Length: > 0 } raw) extras.Add(raw.Length > 70 ? raw[..70] + "..." : raw);

        var previous = Console.ForegroundColor;
        Console.ForegroundColor = color;
        Console.WriteLine($"[{DateTime.Now:HH:mm:ss}] {status.Asin}  {status.ShortDescription,-24} {title}");
        Console.ForegroundColor = ConsoleColor.DarkGray;
        if (extras.Count > 0)
            Console.WriteLine($"{new string(' ', 22)}{string.Join(" | ", extras)}");
        Console.ForegroundColor = previous;
    }

    public async Task AnnounceBackInStockAsync(ProductStatus status, CancellationToken ct)
    {
        var previous = Console.ForegroundColor;
        Console.ForegroundColor = ConsoleColor.Black;
        Console.BackgroundColor = ConsoleColor.Green;
        Console.WriteLine($"  *** BACK IN STOCK: {status.Asin} {status.Price} -> {status.Url}  ***  ");
        Console.ResetColor();
        Console.ForegroundColor = previous;

        if (_config.Beep && OperatingSystem.IsWindows())
        {
            for (var i = 0; i < 3; i++)
            {
                Console.Beep(880, 250);
                await Task.Delay(120, ct);
            }
        }

        if (_config.OpenBrowserWhenInStock)
            TryOpenBrowser(status.Url);

        await BroadcastAsync(BuildAlertText(status), status, ct);
    }

    /// <summary>
    /// The alert carries what the page actually claimed, not merely that it claimed something.
    /// A listing showing a buy box does not always survive the cart, and the seller plus
    /// Amazon's quantity sentence are the only clues available before trying.
    /// </summary>
    private string BuildAlertText(ProductStatus status)
    {
        var lines = new List<string> { $"Back in stock: {status.Title ?? status.Asin}" };
        if (status.Price is not null) lines.Add(status.Price);
        if (status.StockHint is not null) lines.Add(status.StockHint);
        if (status.Merchant is not null) lines.Add($"seller {status.Merchant}");
        lines.Add(status.Url);
        lines.Add("Add to cart: " + CartUrlFor(status.Asin));
        return string.Join(System.Environment.NewLine, lines);
    }

    /// <summary>
    /// Adds the item straight to the cart in whatever browser opens it. When the stock is
    /// phantom this fails at once, which is a faster way to find out than going through
    /// Buy Now and into checkout.
    /// </summary>
    private string CartUrlFor(string asin) =>
        $"https://{_config.Marketplace}/gp/aws/cart/add.html?ASIN.1={asin}&Quantity.1=1";

    private bool WebhookConfigured => !string.IsNullOrWhiteSpace(_config.WebhookUrl);

    private bool TelegramConfigured =>
        !string.IsNullOrWhiteSpace(_config.TelegramBotToken) && !string.IsNullOrWhiteSpace(_config.TelegramChatId);

    /// <summary>
    /// Fans the alert out to every configured channel. Each is attempted independently so a
    /// broken webhook cannot swallow the Telegram post, or the other way round.
    /// </summary>
    private async Task<bool> BroadcastAsync(string text, ProductStatus status, CancellationToken ct)
    {
        var delivered = false;

        if (WebhookConfigured)
            delivered |= await SendWebhookAsync(text, status, ct);

        if (TelegramConfigured)
            delivered |= await SendTelegramAsync(text, ct);

        return delivered;
    }

    /// <summary>
    /// Posts to a Telegram chat or channel. Telegram answers HTTP 200 with <c>"ok": false</c>
    /// for most misconfigurations, so the body is read rather than trusting the status code.
    /// </summary>
    private async Task<bool> SendTelegramAsync(string text, CancellationToken ct)
    {
        try
        {
            var apiBase = _config.TelegramApiBase.TrimEnd('/');
            var url = $"{apiBase}/bot{_config.TelegramBotToken}/sendMessage";
            var payload = JsonSerializer.Serialize(new
            {
                chat_id = _config.TelegramChatId,
                text,
            });

            using var body = new StringContent(payload, Encoding.UTF8, "application/json");
            using var response = await _http.PostAsync(url, body, ct);
            var responseText = await response.Content.ReadAsStringAsync(ct);

            if (response.IsSuccessStatusCode && responseText.Contains("\"ok\":true", StringComparison.Ordinal))
                return true;

            Console.WriteLine($"Telegram failed: HTTP {(int)response.StatusCode} {DescribeTelegramError(responseText)}");
            return false;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Telegram failed: {ex.Message}");
            return false;
        }
    }

    /// <summary>Pulls Telegram's own explanation out of the error body - it is usually precise.</summary>
    private static string DescribeTelegramError(string responseText)
    {
        try
        {
            using var doc = JsonDocument.Parse(responseText);
            if (doc.RootElement.TryGetProperty("description", out var description))
                return description.GetString() ?? "";
        }
        catch (JsonException)
        {
            // Not JSON - fall through to the raw body.
        }

        return responseText.Length > 200 ? responseText[..200] : responseText;
    }

    private void TryOpenBrowser(string url)
    {
        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Could not open browser: {ex.Message}");
        }
    }

    /// <summary>
    /// Sends a sample alert so the phone side can be verified now, rather than discovering a
    /// broken webhook during the one short window the item is actually available.
    /// </summary>
    public async Task<bool> SendTestAsync(CancellationToken ct)
    {
        if (!WebhookConfigured && !TelegramConfigured)
        {
            Console.WriteLine("No notification channel configured - nothing to test. In config.json set either:");
            Console.WriteLine("  \"webhookUrl\": \"https://ntfy.sh/your-secret-topic\"");
            Console.WriteLine("  \"telegramBotToken\" + \"telegramChatId\": \"@yourchannel\"");
            return false;
        }

        var sample = new ProductStatus(
            _config.Asins.FirstOrDefault() ?? "B07K6RYVHR",
            Availability.InStock,
            "TEST - this is what a back-in-stock alert looks like",
            "₹1,000.00")
        {
            Url = $"https://{_config.Marketplace}/dp/{_config.Asins.FirstOrDefault() ?? "B07K6RYVHR"}",
        };

        if (WebhookConfigured) Console.WriteLine($"Webhook  -> {Redact(_config.WebhookUrl)}");
        if (TelegramConfigured) Console.WriteLine($"Telegram -> {_config.TelegramChatId} (token {Mask(_config.TelegramBotToken)})");

        var text = $"TEST alert from AmazonStockCheck.\nIf you can read this, notifications work.\n{sample.Url}";
        var delivered = await BroadcastAsync(text, sample, ct);

        Console.WriteLine(delivered
            ? "Sent. Check your phone / channel."
            : "Nothing was delivered - see the errors above.");

        return delivered;
    }

    /// <summary>A bot token is a credential; only its leading digits identify which bot it is.</summary>
    private static string Mask(string token)
    {
        var colon = token.IndexOf(':');
        var visible = colon > 0 ? token[..colon] : token[..Math.Min(4, token.Length)];
        return visible + ":***";
    }

    /// <summary>An ntfy topic is effectively a password, so it is not echoed in full.</summary>
    private static string Redact(string url)
    {
        var lastSlash = url.LastIndexOf('/');
        if (lastSlash <= 0 || lastSlash == url.Length - 1) return url;

        var topic = url[(lastSlash + 1)..];
        var visible = topic.Length <= 3 ? topic : topic[..3];
        return url[..(lastSlash + 1)] + visible + new string('*', Math.Max(0, topic.Length - visible.Length));
    }

    private async Task<bool> SendWebhookAsync(string text, ProductStatus status, CancellationToken ct)
    {
        try
        {
            using var request = BuildNotificationRequest(text, status);
            using var response = await _http.SendAsync(request, ct);
            if (response.IsSuccessStatusCode) return true;

            Console.WriteLine($"Webhook failed: HTTP {(int)response.StatusCode}");
            return false;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Webhook failed: {ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// ntfy takes a plain-text body plus header metadata and pushes it to a phone; Discord and
    /// Slack want JSON. The URL tells us which one we are talking to.
    /// </summary>
    private HttpRequestMessage BuildNotificationRequest(string text, ProductStatus status)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, _config.WebhookUrl);

        if (_config.WebhookUrl.Contains("ntfy", StringComparison.OrdinalIgnoreCase))
        {
            request.Content = new StringContent(text, Encoding.UTF8, "text/plain");
            request.Headers.TryAddWithoutValidation("Title", $"Back in stock: {status.Asin}");
            request.Headers.TryAddWithoutValidation("Priority", "urgent");
            request.Headers.TryAddWithoutValidation("Tags", "shopping_cart");
            request.Headers.TryAddWithoutValidation("Click", status.Url);
            // A tappable button that lands one step further along than the product page.
            request.Headers.TryAddWithoutValidation(
                "Actions", $"view, Add to cart, {CartUrlFor(status.Asin)}, clear=true");
            return request;
        }

        // "content" is Discord's field, "text" is Slack's - sending both keeps one payload usable for either.
        var payload = JsonSerializer.Serialize(new { content = text, text });
        request.Content = new StringContent(payload, Encoding.UTF8, "application/json");
        return request;
    }

    public void AppendCsv(ProductStatus status)
    {
        if (string.IsNullOrWhiteSpace(_config.LogFile)) return;

        try
        {
            var path = _config.LogFile;
            if (!File.Exists(path))
                File.AppendAllText(path, "timestamp,asin,availability,price,source,bytes,merchant,stockHint,deliverTo,title,detail\n");

            var line = string.Join(',',
                Csv(DateTime.Now.ToString("s", CultureInfo.InvariantCulture)),
                Csv(status.Asin),
                Csv(status.Availability.ToString()),
                Csv(status.Price),
                Csv(status.Source),
                Csv(status.Bytes.ToString(CultureInfo.InvariantCulture)),
                Csv(status.Merchant),
                Csv(status.StockHint),
                Csv(status.DeliverTo),
                Csv(status.Title),
                Csv(status.Detail ?? status.RawAvailabilityText));

            File.AppendAllText(path, line + "\n");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Could not write log: {ex.Message}");
        }
    }

    private static string Csv(string? value) =>
        value is null ? "" : "\"" + value.Replace("\"", "\"\"") + "\"";

    public void Dispose() => _http.Dispose();
}
