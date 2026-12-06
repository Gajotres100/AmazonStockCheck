using System.Net;
using System.Text.RegularExpressions;

namespace AmazonStockCheck;

/// <summary>
/// Pulls title / price / availability out of an Amazon product page.
/// Amazon changes its markup regularly, so every extraction has a fallback and an
/// unmatched page degrades to <see cref="Availability.Unknown"/> instead of a wrong answer.
/// </summary>
public static partial class ProductParser
{
    /// <summary>Where the stock sentence lives, most specific container first.</summary>
    private static readonly string[] AvailabilityContainers =
    {
        "outOfStock",
        "availabilityInsideBuyBox_feature_div",
        "availability",
        "outOfStockBuyBox_feature_div",
    };

    /// <summary>
    /// Buy-box price containers, desktop and mobile. Prices found anywhere else on the page
    /// belong to carousels of other products.
    /// </summary>
    private static readonly string[] PriceContainers =
    {
        "corePriceDisplay_desktop_feature_div",
        "corePriceDisplay_mobile_feature_div",
        "corePrice_desktop",
        "corePrice_feature_div",
        "apex_offerDisplay_single_mobile",
        "apex_desktop",
        "apex_mobile",
    };

    /// <summary>
    /// What Amazon actually served, independent of stock. Lets diagnostics distinguish
    /// "throttled" from "product is simply unavailable" - they look alike from the outside.
    /// </summary>
    public static string DescribePage(string html)
    {
        if (string.IsNullOrWhiteSpace(html)) return "empty response";
        if (html.Contains("Enter the characters you see below", StringComparison.OrdinalIgnoreCase)
            || html.Contains("/errors/validateCaptcha", StringComparison.OrdinalIgnoreCase))
            return "CAPTCHA wall";
        if (html.Contains("Click the button below to continue shopping", StringComparison.OrdinalIgnoreCase))
            return "throttling interstitial (\"Continue shopping\")";
        if (LooksLikeBotWall(html)) return "bot wall";
        if (LooksLikeDeadPage(html)) return "no such product";
        if (html.Contains("productTitle", StringComparison.Ordinal) || html.Contains("id=\"title\"", StringComparison.Ordinal))
            return "product page";
        return "unrecognised page";
    }

    public static ProductStatus Parse(string asin, string html)
    {
        // Report which wall it was, not just that there was one. A real captcha and the soft
        // "Continue shopping" interstitial call for different responses, and the log is where
        // that gets diagnosed after the fact.
        if (LooksLikeBotWall(html))
            return new ProductStatus(asin, Availability.Blocked, Detail: DescribePage(html));

        if (LooksLikeDeadPage(html))
            return new ProductStatus(asin, Availability.NotFound, Detail: "no product page for this ASIN");

        // Desktop names the title span productTitle; the mobile layout just calls it title.
        var title = Clean(FirstGroup(TitleRegex(), html))
                    ?? Clean(FirstGroup(MobileTitleRegex(), html))
                    ?? DocumentTitle(html);
        var price = ExtractPrice(html);
        var availabilityText = ExtractAvailabilityText(html);

        var hasAddToCart = HasElementId(html, "add-to-cart-button")
                           || html.Contains("name=\"submit.add-to-cart\"", StringComparison.Ordinal);
        var hasBuyNow = HasElementId(html, "buy-now-button");
        var hasOtherSellers = HasElementId(html, "buybox-see-all-buying-options")
                              || html.Contains("buybox-see-all-buying-options-announce", StringComparison.Ordinal);
        var hasOutOfStockBox = HasElementId(html, "outOfStock") || HasElementId(html, "outOfStockBuyBox_feature_div");

        var availability = Decide(availabilityText, hasAddToCart, hasBuyNow, hasOtherSellers, hasOutOfStockBox);

        return new ProductStatus(asin, availability, title, price, availabilityText)
        {
            DeliverTo = ExtractDeliverTo(html),
            Merchant = Clean(FirstGroup(MerchantRegex(), html)),
            StockHint = Clean(FirstGroup(StockHintRegex(), html)),
        };
    }

    private static Availability Decide(
        string? availabilityText,
        bool hasAddToCart,
        bool hasBuyNow,
        bool hasOtherSellers,
        bool hasOutOfStockBox)
    {
        var text = availabilityText?.ToLowerInvariant() ?? "";

        var saysUnavailable =
            text.Contains("currently unavailable")
            || text.Contains("out of stock")
            || text.Contains("we don't know when or if this item will be back");

        // Explicit unavailability wins over a cart button: Amazon keeps hidden cart forms on
        // out-of-stock pages, and a false "in stock" alert is worse than a missed one.
        if (saysUnavailable || hasOutOfStockBox)
            return hasOtherSellers ? Availability.OtherSellersOnly : Availability.OutOfStock;

        var saysAvailable =
            text.Contains("in stock")
            || text.Contains("usually dispatched")
            || text.Contains("usually ships")
            || text.Contains("available to ship")
            || (text.Contains("only") && text.Contains("left"));

        if (hasAddToCart || hasBuyNow)
            return saysAvailable || text.Length == 0 ? Availability.InStock : Availability.Unknown;

        if (hasOtherSellers)
            return Availability.OtherSellersOnly;

        return saysAvailable ? Availability.InStock : Availability.Unknown;
    }

    private static readonly string[] StockPhrases =
    {
        "currently unavailable", "out of stock", "in stock", "usually dispatched",
        "usually ships", "available to ship", "left in stock",
    };

    /// <summary>
    /// The containers nest differently per layout, so several are read and the one that actually
    /// mentions stock wins. Without that preference the mobile page reports neighbouring
    /// wish-list markup instead of the stock sentence.
    /// </summary>
    private static string? ExtractAvailabilityText(string html)
    {
        string? firstNonEmpty = null;

        foreach (var id in AvailabilityContainers)
        {
            var text = SectionText(html, id, 1500);
            if (string.IsNullOrWhiteSpace(text)) continue;

            var trimmed = text.Length > 200 ? text[..200] : text;
            firstNonEmpty ??= trimmed;

            var lower = trimmed.ToLowerInvariant();
            if (StockPhrases.Any(phrase => lower.Contains(phrase)))
                return trimmed;
        }

        return firstNonEmpty;
    }

    /// <summary>
    /// The location Amazon decided this request is shipping to, from the "glow" header block.
    /// Anonymous requests get a default region; a signed-in session shows the account address.
    /// Line 1 carries the location when signed out ("Delivering to Mumbai 400001") and the
    /// recipient when signed in ("Deliver to Nikola"), with the place moving to line 2.
    /// </summary>
    private static string? ExtractDeliverTo(string html)
    {
        // The mobile layout packs the whole thing into one span; desktop splits it across two.
        var single = Clean(FirstGroup(GlowSingleLineRegex(), html));
        if (single is not null)
            return StripLocationChrome(single);

        var line1 = StripLocationChrome(Clean(FirstGroup(GlowLine1Regex(), html)));
        var line2 = StripLocationChrome(Clean(FirstGroup(GlowLine2Regex(), html)));

        return (line1, line2) switch
        {
            (null, null) => null,
            (not null, null) => line1,
            (null, not null) => line2,
            _ => $"{line1} - {line2}",
        };
    }

    /// <summary>Drops the "Update location" button label, which is chrome rather than a place.</summary>
    private static string? StripLocationChrome(string? value)
    {
        if (value is null) return null;

        var cut = value.IndexOf("Update location", StringComparison.OrdinalIgnoreCase);
        var trimmed = cut >= 0 ? value[..cut] : value;
        return Clean(trimmed.Trim(' ', '-', '⌵'));
    }

    private static string? ExtractPrice(string html)
    {
        foreach (var id in PriceContainers)
        {
            var start = SectionContentStart(html, id);
            if (start < 0) continue;

            var window = html.Substring(start, Math.Min(6000, html.Length - start));
            var price = PriceFromWindow(window);
            if (price is not null)
                return price;
        }

        return Clean(FirstGroup(LegacyPriceRegex(), html));
    }

    /// <summary>
    /// Desktop hides a ready-made price string in an a-offscreen span for screen readers.
    /// Mobile leaves that span blank and splits the price across symbol/whole/fraction spans,
    /// so it has to be reassembled.
    /// </summary>
    private static string? PriceFromWindow(string window)
    {
        var offscreen = Clean(FirstGroup(OffscreenPriceRegex(), window));
        if (offscreen is not null && offscreen.Any(char.IsDigit))
            return offscreen;

        var match = ComposedPriceRegex().Match(window);
        if (!match.Success) return null;

        var whole = Clean(match.Groups["whole"].Value);
        if (whole is null) return null;

        var symbol = Clean(match.Groups["sym"].Value) ?? "";
        var fraction = Clean(match.Groups["frac"].Value);

        return fraction is null ? symbol + whole : $"{symbol}{whole}.{fraction}";
    }

    /// <summary>
    /// Visible text inside the element carrying <paramref name="id"/>. A fixed window is read
    /// rather than matching balanced tags - the buy box nests too deeply for that to be worth it.
    /// </summary>
    private static string? SectionText(string html, string id, int windowSize)
    {
        var start = SectionContentStart(html, id);
        if (start < 0) return null;

        var window = html.Substring(start, Math.Min(windowSize, html.Length - start));
        var text = StripTags(window);
        return string.IsNullOrWhiteSpace(text) ? null : text;
    }

    /// <summary>
    /// Index just past the opening tag that declares <c>id="{id}"</c>, or -1.
    /// The id must be a real attribute - a bare substring search also hits
    /// <c>data-csa-c-content-id="availability"</c>, which is a different element entirely.
    /// </summary>
    private static int SectionContentStart(string html, string id)
    {
        var match = Regex.Match(html, $"""<[a-zA-Z]+[^>]*\sid="{Regex.Escape(id)}"[^>]*>""", RegexOptions.None, TimeSpan.FromSeconds(5));
        return match.Success ? match.Index + match.Length : -1;
    }

    private static bool HasElementId(string html, string id) => SectionContentStart(html, id) >= 0;

    /// <summary>
    /// Amazon throttles with a captcha, or with a tiny HTTP 200 "Continue shopping" interstitial.
    /// The interstitial is the dangerous one: it looks like a successful fetch, so it must be
    /// reported as a block rather than silently degrading to <see cref="Availability.Unknown"/>.
    /// </summary>
    private static bool LooksLikeBotWall(string html) =>
        html.Contains("Enter the characters you see below", StringComparison.OrdinalIgnoreCase)
        || html.Contains("To discuss automated access to Amazon data", StringComparison.OrdinalIgnoreCase)
        || html.Contains("/errors/validateCaptcha", StringComparison.OrdinalIgnoreCase)
        || html.Contains("Click the button below to continue shopping", StringComparison.OrdinalIgnoreCase)
        || (html.Length < 12000 && html.Contains("Continue shopping", StringComparison.OrdinalIgnoreCase)
                                && !html.Contains("productTitle", StringComparison.Ordinal));

    private static bool LooksLikeDeadPage(string html) =>
        !html.Contains("productTitle", StringComparison.Ordinal)
        && (html.Contains("Sorry! We couldn't find that page", StringComparison.OrdinalIgnoreCase)
            || html.Contains("Looking for something?", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Last-resort title from the document head. Amazon appends " : Amazon.in: Category",
    /// which is noise in an alert message.
    /// </summary>
    private static string? DocumentTitle(string html)
    {
        var title = Clean(FirstGroup(DocumentTitleRegex(), html));
        if (title is null) return null;

        var suffix = title.IndexOf(" : Amazon", StringComparison.OrdinalIgnoreCase);
        return suffix > 0 ? title[..suffix] : title;
    }

    private static string? FirstGroup(Regex regex, string input)
    {
        var m = regex.Match(input);
        return m.Success ? m.Groups[1].Value : null;
    }

    private static string StripTags(string fragment)
    {
        var noScripts = ScriptStyleRegex().Replace(fragment, " ");
        var noTags = TagRegex().Replace(noScripts, " ");
        // The window cuts mid-markup, so drop the unterminated tag left at the end.
        var trimmed = DanglingTagRegex().Replace(noTags, " ");
        return Clean(trimmed) ?? "";
    }

    private static string? Clean(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var decoded = WebUtility.HtmlDecode(value);
        var collapsed = WhitespaceRegex().Replace(decoded, " ").Trim();
        return collapsed.Length == 0 ? null : collapsed;
    }

    [GeneratedRegex("""<span[^>]*\sid="productTitle"[^>]*>(.*?)</span>""", RegexOptions.Singleline)]
    private static partial Regex TitleRegex();

    [GeneratedRegex("""<span[^>]*\sid="title"[^>]*>(.*?)</span>""", RegexOptions.Singleline)]
    private static partial Regex MobileTitleRegex();

    [GeneratedRegex("""name="merchantID"\s+value="([A-Z0-9]{8,20})""")]
    private static partial Regex MerchantRegex();

    // Deliberately searched page-wide: on some layouts the visible availability block is empty
    // while this sentence still sits elsewhere in the markup.
    [GeneratedRegex("""(Only \d+ left in stock[^<]{0,40})""")]
    private static partial Regex StockHintRegex();

    [GeneratedRegex("""<span[^>]*\sid="glow-ingress-single-line"[^>]*>(.*?)</span>""", RegexOptions.Singleline)]
    private static partial Regex GlowSingleLineRegex();

    [GeneratedRegex("""<span[^>]*\sid="glow-ingress-line1"[^>]*>(.*?)</span>""", RegexOptions.Singleline)]
    private static partial Regex GlowLine1Regex();

    [GeneratedRegex("""<span[^>]*\sid="glow-ingress-line2"[^>]*>(.*?)</span>""", RegexOptions.Singleline)]
    private static partial Regex GlowLine2Regex();

    [GeneratedRegex("<title[^>]*>([\\s\\S]{1,300}?)</title>", RegexOptions.IgnoreCase)]
    private static partial Regex DocumentTitleRegex();

    [GeneratedRegex("""<span class="a-offscreen">([^<]{1,40})</span>""", RegexOptions.Singleline)]
    private static partial Regex OffscreenPriceRegex();

    [GeneratedRegex("""<span class="a-price-symbol">(?<sym>[^<]{0,3})</span><span class="a-price-whole">(?<whole>[\d,]+)(?:[\s\S]{0,150}?<span class="a-price-fraction">(?<frac>\d{1,2})</span>)?""")]
    private static partial Regex ComposedPriceRegex();

    [GeneratedRegex("""<span[^>]*\sid="priceblock_(?:ourprice|dealprice|saleprice)"[^>]*>([^<]{1,40})</span>""", RegexOptions.Singleline)]
    private static partial Regex LegacyPriceRegex();

    [GeneratedRegex("<(script|style)[^>]*>.*?</\\1>", RegexOptions.Singleline | RegexOptions.IgnoreCase)]
    private static partial Regex ScriptStyleRegex();

    [GeneratedRegex("<[^>]+>")]
    private static partial Regex TagRegex();

    [GeneratedRegex("<[^>]*$")]
    private static partial Regex DanglingTagRegex();

    [GeneratedRegex(@"\s+")]
    private static partial Regex WhitespaceRegex();
}
