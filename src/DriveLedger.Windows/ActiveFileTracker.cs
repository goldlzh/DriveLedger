using System.Diagnostics;

namespace DriveLedger.Windows;

internal sealed class ActiveFileTracker
{
    internal const int Capacity = 8_192;
    internal const int HighFrequencyCapacity = 4_096;
    const int LowFrequencyRounds = 6;
    const double ActivityWindowSeconds = 30;
    // Give the first repeat check precedence over small changes without displacing heavy writers.
    const long FirstRefreshPriorityBytes = 64 * 1024;

    readonly Dictionary<ulong, Entry> files = [];

    internal IEnumerable<ulong> References => files.Where(pair => !pair.Value.FinalRead).Select(pair => pair.Key);
    internal IEnumerable<ulong> FinalReads => files.Where(pair => pair.Value.FinalRead).Select(pair => pair.Key);
    internal bool Contains(ulong reference) => files.ContainsKey(reference);
    internal void Clear() => files.Clear();
    internal void Remove(ulong reference) => files.Remove(reference);

    internal bool TryTrack(ulong reference, long? allocatedBytes, long now, bool finalRead = false)
    {
        if (!files.TryGetValue(reference, out var entry))
        {
            if (files.Count >= Capacity)
                return false;
            files.Add(reference, entry = new Entry());
        }

        entry.FinalRead = finalRead;
        entry.Observe(allocatedBytes, now);
        return true;
    }

    internal ulong[] SelectForRefresh(long now)
    {
        var eligible = files.Where(file => now >= file.Value.RetryAt);
        if (files.Count <= HighFrequencyCapacity)
            return eligible.Select(file => file.Key).ToArray();

        var ranked = eligible.OrderByDescending(file => file.Value.Priority(now))
            .ThenByDescending(file => file.Value.NeedsFirstRefresh)
            .ThenBy(file => file.Key)
            .ToArray();
        if (ranked.Length <= HighFrequencyCapacity)
            return ranked.Select(file => file.Key).ToArray();
        var lowFrequencyCount = ranked.Length - HighFrequencyCapacity;
        var lowFrequencyBudget = (lowFrequencyCount + LowFrequencyRounds - 1) / LowFrequencyRounds;
        return ranked.Take(HighFrequencyCapacity)
            .Concat(ranked.Skip(HighFrequencyCapacity)
                .OrderBy(file => file.Value.LastRefresh)
                .Take(lowFrequencyBudget))
            .Select(file => file.Key)
            .ToArray();
    }

    internal bool Refreshed(ulong reference, long? allocatedBytes, long now)
    {
        var entry = files[reference];
        if (entry.FinalRead)
        {
            if (allocatedBytes.HasValue) return files.Remove(reference);
            BackOff(reference, now);
        }
        entry.NeedsFirstRefresh = false;
        entry.LastRefresh = now;
        entry.Observe(allocatedBytes, now);
        return false;
    }

    internal void BackOff(ulong reference, long now)
    {
        if (!files.TryGetValue(reference, out var entry)) return;
        entry.RetrySeconds = Math.Min(300, Math.Max(10, entry.RetrySeconds * 2));
        entry.RetryAt = now + entry.RetrySeconds * Stopwatch.Frequency;
        entry.LastRefresh = now;
    }

    sealed class Entry
    {
        long? allocation;
        long change;
        long changedAt;
        internal bool NeedsFirstRefresh = true;
        internal bool FinalRead;
        internal long LastRefresh;
        internal int RetrySeconds;
        internal long RetryAt;

        internal double Priority(long now) =>
            Math.Max(Activity(now), NeedsFirstRefresh ? FirstRefreshPriorityBytes : 0);

        internal double Activity(long now) => change == 0 ? 0 :
            change * Math.Max(0, 1 - Stopwatch.GetElapsedTime(changedAt, now).TotalSeconds / ActivityWindowSeconds);

        internal void Observe(long? allocatedBytes, long now)
        {
            if (allocatedBytes.HasValue)
            {
                RetryAt = 0;
                RetrySeconds = 0;
            }
            if (allocatedBytes is not >= 0)
                return;

            if (allocation is { } previous)
            {
                var difference = Math.Abs(allocatedBytes.Value - previous);
                if (difference > Activity(now))
                {
                    change = difference;
                    changedAt = now;
                }
            }

            allocation = allocatedBytes;
        }
    }
}
