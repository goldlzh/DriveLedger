namespace DriveLedger.Core;

public sealed record DiskCandle(DateTimeOffset Start, DateTimeOffset End, long Open, long High, long Low,
    long Close, long AddedBytes, long ReleasedBytes);

public static class DiskTrend
{
    public static TimeSpan IntervalFor(TimeSpan duration)
    {
        var intervals = new[] { TimeSpan.FromMinutes(15), TimeSpan.FromMinutes(30), TimeSpan.FromHours(1),
            TimeSpan.FromHours(2), TimeSpan.FromHours(4), TimeSpan.FromHours(8), TimeSpan.FromDays(1), TimeSpan.FromDays(7) };
        return intervals.FirstOrDefault(interval => duration.TotalSeconds <= 120 * interval.TotalSeconds, intervals[^1]);
    }

    // Read pairs of observed endpoints. A missing interval never contributes movement to a candle.
    public static IReadOnlyList<DiskCandle> Build(IEnumerable<DiskSample> samples, TimeSpan interval)
    {
        if (interval <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(interval));
        var candles = new List<DiskCandle>();
        DiskSample? previous = null;
        DiskCandle? candle = null;
        long? bucket = null;
        foreach (var sample in samples)
        {
            if (previous is not null && sample.At > previous.At &&
                sample.At - previous.At <= TimeSpan.FromMinutes(2) && sample.VolumeId == previous.VolumeId)
            {
                var nextBucket = (sample.At.UtcTicks - 1) / interval.Ticks;
                var open = previous.TotalBytes - previous.FreeBytes;
                var close = sample.TotalBytes - sample.FreeBytes;
                var added = Math.Max(0, close - open);
                var released = Math.Max(0, open - close);
                if (candle is not null && bucket == nextBucket)
                {
                    candle = candle with { End = sample.At, High = Math.Max(candle.High, close),
                        Low = Math.Min(candle.Low, close), Close = close,
                        AddedBytes = candle.AddedBytes + added, ReleasedBytes = candle.ReleasedBytes + released };
                    candles[^1] = candle;
                }
                else
                {
                    candle = new(previous.At, sample.At, open, Math.Max(open, close), Math.Min(open, close), close, added, released);
                    candles.Add(candle);
                    bucket = nextBucket;
                }
            }
            else
            {
                candle = null;
            }
            previous = sample;
        }
        return candles;
    }
}
