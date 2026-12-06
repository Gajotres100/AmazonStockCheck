namespace AmazonStockCheck;

public enum Availability
{
    /// <summary>Buyable right now (add-to-cart present and stock text is not negative).</summary>
    InStock,

    /// <summary>Page says currently unavailable / out of stock.</summary>
    OutOfStock,

    /// <summary>Not sold by Amazon itself, but third-party offers exist.</summary>
    OtherSellersOnly,

    /// <summary>Page loaded but nothing could be matched - layout changed or partial render.</summary>
    Unknown,

    /// <summary>Amazon served a captcha / "automated access" wall instead of the product page.</summary>
    Blocked,

    /// <summary>ASIN does not resolve to a product page.</summary>
    NotFound,

    /// <summary>Network or HTTP error.</summary>
    Error,
}

public sealed record ProductStatus(
    string Asin,
    Availability Availability,
    string? Title = null,
    string? Price = null,
    string? RawAvailabilityText = null,
    string? Detail = null)
{
    public string Url { get; init; } = "";

    /// <summary>Which page layout answered: "mobile" or "desktop".</summary>
    public string Source { get; init; } = "";

    /// <summary>Size of the fetched HTML, for judging how expensive the poll was.</summary>
    public int Bytes { get; init; }

    /// <summary>
    /// The delivery location Amazon applied to this response, e.g. "Delivering to Mumbai 400001".
    /// Availability is region-dependent, so a check is only meaningful for the location it saw.
    /// </summary>
    public string? DeliverTo { get; init; }

    /// <summary>
    /// The merchant holding the buy box, e.g. A1G3PUPKCIO8DY. A listing that shows a buy box
    /// but cannot actually be bought has so far always belonged to one particular seller, so
    /// this is recorded to find out whether that holds.
    /// </summary>
    public string? Merchant { get; init; }

    /// <summary>
    /// Amazon's own quantity sentence, e.g. "Only 1 left in stock." It is not always rendered
    /// in the visible availability block, so it is searched for across the whole page.
    /// </summary>
    public string? StockHint { get; init; }

    public bool IsBuyable => Availability is Availability.InStock or Availability.OtherSellersOnly;

    /// <summary>True when the check produced a real answer about stock, not a block/error.</summary>
    public bool IsConclusive =>
        Availability is Availability.InStock or Availability.OutOfStock or Availability.OtherSellersOnly;

    public string ShortDescription => Availability switch
    {
        Availability.InStock => "IN STOCK",
        Availability.OutOfStock => "out of stock",
        Availability.OtherSellersOnly => "IN STOCK (other sellers)",
        Availability.Unknown => "unknown",
        Availability.Blocked => "blocked by Amazon",
        Availability.NotFound => "product not found",
        _ => "error",
    };
}
