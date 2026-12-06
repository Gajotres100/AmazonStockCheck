using System.Net;
using System.Net.Http.Headers;

namespace AmazonStockCheck;

public enum Endpoint
{
    /// <summary>Desktop page, retried on the mobile layout when the answer is inconclusive.</summary>
    Auto,
    Mobile,
    Desktop,
}

public sealed record RawFetch(int? StatusCode, string? Html, TimeSpan Elapsed, string? Error, string Url);

public sealed class AmazonClient : IDisposable
{
    private static readonly string[] DesktopUserAgents =
    {
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36",
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/130.0.0.0 Safari/537.36 Edg/130.0.0.0",
        "Mozilla/5.0 (Macintosh; Intel Mac OS X 10_15_7) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36",
    };

    private static readonly string[] MobileUserAgents =
    {
        "Mozilla/5.0 (Linux; Android 13; SM-G991B) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Mobile Safari/537.36",
        "Mozilla/5.0 (Linux; Android 14; Pixel 7) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/130.0.0.0 Mobile Safari/537.36",
        "Mozilla/5.0 (iPhone; CPU iPhone OS 17_5 like Mac OS X) AppleWebKit/605.1.15 (KHTML, like Gecko) Version/17.5 Mobile/15E148 Safari/604.1",
    };

    private readonly HttpClient _http;
    private readonly Config _config;
    private readonly Endpoint _endpoint;
    private readonly CookieContainer _cookies = new();
    private readonly Random _random = new();
    private bool _sessionWarm;
    private bool _warmUpAttempted;

    /// <summary>How many cookies the session holds. Zero after a warm-up is a bad sign.</summary>
    public int CookieCount => _cookies.GetAllCookies().Count;

    public bool SessionWarm => _sessionWarm;

    public AmazonClient(Config config)
    {
        _config = config;
        _endpoint = Enum.TryParse<Endpoint>(config.Endpoint, ignoreCase: true, out var parsed) ? parsed : Endpoint.Auto;

        // A pooled, long-lived connection keeps TLS handshakes out of the polling loop and makes
        // repeat visits look like one browser session rather than a stream of cold clients.
        var handler = new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.All,
            CookieContainer = _cookies,
            UseCookies = true,
            AllowAutoRedirect = true,
            PooledConnectionLifetime = TimeSpan.FromMinutes(10),
            PooledConnectionIdleTimeout = TimeSpan.FromMinutes(5),
            MaxConnectionsPerServer = 4,
            EnableMultipleHttp2Connections = true,
        };

        _http = new HttpClient(handler)
        {
            Timeout = TimeSpan.FromSeconds(30),
            DefaultRequestVersion = HttpVersion.Version20,
            DefaultVersionPolicy = HttpVersionPolicy.RequestVersionOrLower,
        };
    }

    /// <summary>Canonical product URL, used for alerts and for opening the browser.</summary>
    public string UrlFor(string asin) => $"https://{_config.Marketplace}/dp/{asin}?psc=1";

    private string MobileUrlFor(string asin) => $"https://{_config.Marketplace}/gp/aw/d/{asin}";

    /// <summary>
    /// Optional visit to the site root before the first product request.
    ///
    /// Measured on amazon.in this rarely pays off: the bare root answers HTTP 202 with an empty
    /// body and sets no cookies at all, so the "warm" session is identical to a cold one and the
    /// request only adds to the rate budget. It stays available because other marketplaces do
    /// hand out a session here, but it is off by default.
    /// </summary>
    public async Task WarmUpAsync(CancellationToken ct)
    {
        if (_warmUpAttempted || !_config.WarmUpSession) return;
        _warmUpAttempted = true;

        try
        {
            using var request = BuildRequest($"https://{_config.Marketplace}/", mobile: _endpoint == Endpoint.Mobile);
            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);

            // HTTP 202 with nothing behind it is a brush-off, not a session. Only real cookies count.
            _sessionWarm = (int)response.StatusCode == 200 && CookieCount > 0;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            // A failed warm-up is not fatal - the product request will just start cold.
        }
    }

    public async Task<ProductStatus> CheckAsync(string asin, CancellationToken ct)
    {
        await WarmUpAsync(ct);

        if (_endpoint == Endpoint.Mobile)
            return await EnrichAsync(await FetchAsync(asin, mobile: true, ct), asin, ct);

        var status = await FetchAsync(asin, mobile: false, ct);

        // A sweep that ends in a block or a non-answer is how a restock gets missed, so the
        // other layout is worth exactly one retry - it has been observed to answer while the
        // desktop page was serving the throttling interstitial.
        if (_endpoint == Endpoint.Auto && !status.IsConclusive)
        {
            await Task.Delay(TimeSpan.FromSeconds(2 + _random.NextDouble() * 2), ct);
            var fallback = await FetchAsync(asin, mobile: true, ct);
            if (fallback.IsConclusive) return await EnrichAsync(fallback, asin, ct);
        }

        return await EnrichAsync(status, asin, ct);
    }

    /// <summary>
    /// Fills in the buy-box merchant and Amazon's quantity sentence for a result that says the
    /// item is buyable.
    ///
    /// Only the desktop layout carries these; the mobile page we normally poll leaves the
    /// availability block empty. They are worth one extra request because a listing that shows
    /// a buy box yet fails at the cart is the main way an alert wastes the person's time - and
    /// without recording what the page said, there is no way to tell the two apart later.
    /// Nothing here can change the verdict: a failed or blocked enrichment just leaves the
    /// fields empty.
    /// </summary>
    private async Task<ProductStatus> EnrichAsync(ProductStatus status, string asin, CancellationToken ct)
    {
        if (!_config.EnrichOnDetection || !status.IsBuyable) return status;
        if (status.Merchant is not null && status.StockHint is not null) return status;

        await Task.Delay(TimeSpan.FromSeconds(1 + _random.NextDouble()), ct);
        var raw = await FetchRawAsync(asin, mobile: false, ct);
        if (raw.Error is not null || raw.StatusCode is not (>= 200 and < 300) || raw.Html is null)
            return status;

        var desktop = ProductParser.Parse(asin, raw.Html);
        if (desktop.Availability == Availability.Blocked) return status;

        return status with
        {
            Merchant = status.Merchant ?? desktop.Merchant,
            StockHint = status.StockHint ?? desktop.StockHint,
        };
    }

    /// <summary>One HTTP request, with no interpretation of the body. Used by diagnostics.</summary>
    public async Task<RawFetch> FetchRawAsync(string asin, bool mobile, CancellationToken ct)
    {
        var fetchUrl = mobile ? MobileUrlFor(asin) : UrlFor(asin);
        var started = System.Diagnostics.Stopwatch.StartNew();

        try
        {
            using var request = BuildRequest(fetchUrl, mobile);
            using var response = await _http.SendAsync(request, ct);
            var html = await response.Content.ReadAsStringAsync(ct);
            started.Stop();
            return new RawFetch((int)response.StatusCode, html, started.Elapsed, null, fetchUrl);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            started.Stop();
            return new RawFetch(null, null, started.Elapsed, ex.Message, fetchUrl);
        }
    }

    private async Task<ProductStatus> FetchAsync(string asin, bool mobile, CancellationToken ct)
    {
        var source = mobile ? "mobile" : "desktop";
        var url = UrlFor(asin);
        var raw = await FetchRawAsync(asin, mobile, ct);

        if (raw.Error is not null)
            return new ProductStatus(asin, Availability.Error, Detail: raw.Error) { Url = url, Source = source };

        return raw.StatusCode switch
        {
            404 => new ProductStatus(asin, Availability.NotFound, Detail: "HTTP 404") { Url = url, Source = source },
            503 or 429 or 403 => new ProductStatus(asin, Availability.Blocked, Detail: $"HTTP {raw.StatusCode}") { Url = url, Source = source },
            >= 200 and < 300 => ProductParser.Parse(asin, raw.Html ?? "") with { Url = url, Source = source, Bytes = raw.Html?.Length ?? 0 },
            _ => new ProductStatus(asin, Availability.Error, Detail: $"HTTP {raw.StatusCode}") { Url = url, Source = source },
        };
    }

    private HttpRequestMessage BuildRequest(string url, bool mobile)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, url);
        var headers = request.Headers;
        var pool = mobile ? MobileUserAgents : DesktopUserAgents;

        headers.UserAgent.ParseAdd(pool[_random.Next(pool.Length)]);
        headers.Accept.ParseAdd("text/html,application/xhtml+xml,application/xml;q=0.9,image/avif,image/webp,*/*;q=0.8");
        headers.AcceptLanguage.ParseAdd(_config.AcceptLanguage);
        headers.AcceptEncoding.ParseAdd("gzip, deflate, br");
        headers.Add("Upgrade-Insecure-Requests", "1");
        headers.Add("Sec-Fetch-Dest", "document");
        headers.Add("Sec-Fetch-Mode", "navigate");
        headers.Add("Sec-Fetch-Site", _sessionWarm ? "same-origin" : "none");
        headers.Add("Sec-Fetch-User", "?1");
        if (mobile) headers.Add("Sec-CH-UA-Mobile", "?1");
        headers.CacheControl = new CacheControlHeaderValue { NoCache = true };

        if (_sessionWarm)
            headers.Referrer = new Uri($"https://{_config.Marketplace}/");

        return request;
    }

    public void Dispose() => _http.Dispose();
}
