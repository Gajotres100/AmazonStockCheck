namespace AmazonStockCheck;

/// <summary>
/// Decides how long to wait before the next sweep.
///
/// Amazon does not publish a rate limit, so the only way to poll near the real ceiling is to
/// probe it: creep the interval down while requests come back clean, and back off hard the
/// moment a block appears. Polling too fast is self-defeating - a throttled IP answers with
/// interstitials, which is exactly when a restock goes unnoticed.
/// </summary>
public sealed class PacingController
{
    private const double SpeedUpFactor = 0.8;

    private readonly Config _config;
    private readonly Random _random = new();
    private int _cleanSweeps;

    public PacingController(Config config)
    {
        _config = config;
        CurrentIntervalSeconds = Math.Clamp(config.IntervalSeconds, config.MinIntervalSeconds, config.MaxIntervalSeconds);
    }

    public int CurrentIntervalSeconds { get; private set; }

    /// <summary>Set when the last sweep changed pace, so the caller can explain the change.</summary>
    public string? LastAdjustment { get; private set; }

    public void RecordSweep(int blockedCount, int totalCount)
    {
        LastAdjustment = null;

        if (!_config.AdaptivePacing)
            return;

        if (blockedCount > 0)
        {
            _cleanSweeps = 0;
            var previous = CurrentIntervalSeconds;

            // A whole sweep blocked is a harder signal than one product among several - but only
            // when there are several. With a single ASIN every block is trivially "the whole
            // sweep", so applying the extra penalty there punishes the ordinary case twice.
            var factor = totalCount > 1 && blockedCount == totalCount
                ? _config.BackOffFactor * 2
                : _config.BackOffFactor;
            CurrentIntervalSeconds = Math.Min(_config.MaxIntervalSeconds, (int)(CurrentIntervalSeconds * factor));

            if (CurrentIntervalSeconds != previous)
                LastAdjustment = $"blocked {blockedCount}/{totalCount} - slowing to {CurrentIntervalSeconds}s";
            return;
        }

        _cleanSweeps++;
        if (_cleanSweeps < _config.SpeedUpAfterCleanSweeps) return;

        _cleanSweeps = 0;
        var before = CurrentIntervalSeconds;
        CurrentIntervalSeconds = Math.Max(_config.MinIntervalSeconds, (int)(CurrentIntervalSeconds * SpeedUpFactor));

        if (CurrentIntervalSeconds != before)
            LastAdjustment = $"{_config.SpeedUpAfterCleanSweeps} clean sweeps - speeding up to {CurrentIntervalSeconds}s";
    }

    /// <summary>Interval plus jitter, scaled so a long interval is not given a trivial jitter.</summary>
    public TimeSpan NextDelay()
    {
        var jitter = Math.Min(_config.JitterSeconds, Math.Max(2, CurrentIntervalSeconds / 3));
        return TimeSpan.FromSeconds(CurrentIntervalSeconds + _random.Next(jitter + 1));
    }
}
