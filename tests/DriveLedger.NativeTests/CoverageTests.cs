using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json;
using DriveLedger.Core;
using DriveLedger.Windows;
using Microsoft.Data.Sqlite;

static class CoverageTests
{
    static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    static void Fixture(Action<MonitorStore, string> run)
    {
        var root = Path.Combine(Environment.CurrentDirectory, "artifacts", "coverage-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var store = new MonitorStore(Path.Combine(root, "fixture.db"));
            store.Initialize();
            run(store, root);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, true);
        }
    }

    public static void Register(List<(string, Action)> tests)
    {
        tests.Add(("missing references require journal deletion evidence; transient creation notes coalesce", () => Fixture((store, _) =>
        {
            const string volume = "fixture";
            var collector = new Collector(store, new());
            var from = DateTimeOffset.Now.AddMinutes(-1);
            FileObservation File(ulong id) => new(NativeMetadata.Identity(volume, id), [@"C:\fixture\" + id], 32, 32);
            store.ApplyBatch([File(1), File(2)], [], from, baseline: true);
            var records = Enumerable.Range(3, 400).Select(id => new UsnRecord((ulong)id, 0, id, 0x300, "temporary")).ToList();
            records.Add(new(1, 0, 401, 0x200, "deleted"));
            records.Add(new(2, 0, 402, 1, "missing-without-delete"));
            void Apply() => collector.ApplyJournalPage(new(403, records), volume, 1, id => throw new Win32Exception(id % 3 == 0 ? 2 : id % 3 == 1 ? 87 : 3), _ => true, null, false, default);
            Apply();
            Apply();
            var report = store.QueryReport(from, DateTimeOffset.Now);
            Check(report.ReleasedBytes == 32 && report.Files.Single().FileId == File(1).FileId, "missing FRN inferred a release without FILE_DELETE");
            Check(!report.CoverageNotes.Any(n => n.Code == "metadata-unavailable"), "transient FRN errors produced metadata noise");
            Check(report.CoverageNotes.Single(n => n.Code == "creation-allocation-unavailable").Occurrences == 400, "churn or replay duplicated creation notes");
            store.ApplyBatch([], [File(2).FileId], DateTimeOffset.Now);
            Check(store.QueryReport(from, DateTimeOffset.Now).ReleasedBytes == 64, "unproven deletion dropped the indexed allocation");
        })));

        tests.Add(("active failure retries back off, gone references retire and accounting survives", () => Fixture((store, _) =>
        {
            var collector = new Collector(store, new(JournalInterval: TimeSpan.FromTicks(1)));
            const string volume = "fixture";
            var records = Enumerable.Range(1, 6).Select(i => new UsnRecord((ulong)i, 0, i, 1, "writer")).ToArray();
            collector.ApplyJournalPage(new(7, records), volume, 1,
                id => new(NativeMetadata.Identity(volume,id), [@"C:\fixture\" + id], 8, 8), _ => true, null, true, default);
            var calls = 0;
            FileObservation Fail(ulong id)
            {
                calls++;
                throw id switch
                {
                    1 => new Win32Exception(2), 2 => new Win32Exception(3),
                    3 => new Win32Exception(87), 4 => new Win32Exception(5),
                    5 => new UnauthorizedAccessException("fixture"), _ => new IOException("fixture")
                };
            }
            collector.RefreshActiveFiles(volume, Fail, default);
            collector.RefreshActiveFiles(volume, Fail, default);
            Check(calls == 6, "failed writers were polled again immediately");
            using var sidecar = JsonDocument.Parse(System.IO.File.ReadAllText(store.DatabasePath + ".active.json"));
            Check(sidecar.RootElement.GetProperty("References").EnumerateArray().Select(x => x.GetUInt64()).SequenceEqual(new ulong[] {3,4,5,6}), "permanently missing references were not retired");
            var now = DateTimeOffset.Now;
            var notes = store.QueryReport(now.AddMinutes(-1), now).CoverageNotes;
            Check(notes.Count(n => n.Code == "metadata-unavailable") == 6, "distinct failure reasons missing");
            var closes = Enumerable.Range(3, 400).Select(i => new UsnRecord((ulong)i, 0, i, 0x80000000, "closed")).ToArray();
            collector.ApplyJournalPage(new(500, closes), volume, 1,
                id => throw new Win32Exception(id == 3 ? 87 : 5), _ => true, null, false, default);
            using var afterClose = JsonDocument.Parse(System.IO.File.ReadAllText(store.DatabasePath + ".active.json"));
            Check(afterClose.RootElement.GetProperty("References").GetArrayLength() == 0, "denied closed files filled the writer set");
            Check(afterClose.RootElement.GetProperty("FinalReads").EnumerateArray().Select(x => x.GetUInt64()).SequenceEqual(new ulong[] {3,4,5,6}), "unknown denied closes filled the retry set or known writers were lost");
            Check(store.QueryReport(now.AddMinutes(-1), DateTimeOffset.Now).CoverageNotes.Where(n => n.Code == "metadata-unavailable").Sum(n => n.Occurrences) == 406,
                "concurrent failed closes lost coverage");
            store.ApplyBatch([], records.Select(r => NativeMetadata.Identity(volume, r.FileReference)).ToArray(), now);
            Check(store.QueryReport(now.AddMinutes(-1), now).ReleasedBytes == 48, "refresh error destroyed deletion evidence");
            var tracker = new ActiveFileTracker();
            tracker.TryTrack(1, 0, 0);
            tracker.BackOff(1, 0);
            Check(tracker.SelectForRefresh(Stopwatch.Frequency * 9).Length == 0 && tracker.SelectForRefresh(Stopwatch.Frequency * 10).Length == 1, "inaccessible writer never retried");
            tracker.BackOff(1, Stopwatch.Frequency * 10);
            tracker.TryTrack(1, 128, Stopwatch.Frequency * 11);
            Check(tracker.SelectForRefresh(Stopwatch.Frequency * 11).Length == 1, "readable journal observation did not restore polling");
        })));

        tests.Add(("final allocations survive denied closes, restart, deletion and reopening", () => Fixture((store, _) =>
        {
            const string volume = "fixture";
            var from = DateTimeOffset.Now.AddMinutes(-1);
            var collector = new Collector(store, new());
            collector.RestoreActive(volume, 1);
            FileObservation File(ulong id, long? bytes) => new(NativeMetadata.Identity(volume, id), [@"C:\fixture\" + id], bytes, bytes);
            UsnRecord Event(ulong id, uint reason) => new(id, 0, (long)id, reason, "file");
            var ids = new ulong[] { 1, 2, 3 };
            collector.ApplyJournalPage(new(4, ids.Select(id => Event(id, 1)).ToArray()), volume, 1,
                id => File(id, 4), _ => true, null, true, default);
            var beforeClose = Stopwatch.GetTimestamp();
            collector.ApplyJournalPage(new(8, ids.Select(id => Event(id, 0x80000001)).ToArray()), volume, 1,
                id => throw new Win32Exception(id == 1 ? 87 : 5), _ => true, null, false, default);
            collector.ApplyJournalPage(new(9, [Event(4, 0x100), Event(4, 0x80000100)]), volume, 1,
                _ => throw new IOException("creation metadata temporarily unavailable"), _ => true, null, false, default);
            var firstPoll = new List<ulong>();
            collector.RefreshActiveFiles(volume, id => { firstPoll.Add(id); return File(id, 32); }, default, timestamp: beforeClose);
            Check(firstPoll.SequenceEqual(new ulong[] {4}), "transient create and close missed its first poll or denied writers ignored backoff");
            Check(store.QueryReport(from, DateTimeOffset.Now).AddedBytes == 32, "grouped creation evidence failed to recover its allocation");

            var restarted = new Collector(store, new());
            restarted.RestoreActive(volume, 1);
            // ID 2 opens a new writer before recovery. ID 3 has conclusive deletion proof.
            restarted.ApplyJournalPage(new(10, [Event(2, 1)]), volume, 1, id => File(id, 8), _ => true, null, false, default);
            restarted.ApplyJournalPage(new(12, [Event(3, 0x80000200)]), volume, 1, _ => throw new Win32Exception(2), _ => true, null, false, default);

            var start = Stopwatch.GetTimestamp();
            var refreshed = new List<ulong>();
            void Poll(int seconds, long? finalSize)
            {
                refreshed.Clear();
                restarted.RefreshActiveFiles(volume, id => {
                    refreshed.Add(id);
                    return File(id, id == 1 ? finalSize : 16);
                }, default, timestamp: start + seconds * Stopwatch.Frequency);
            }
            Poll(0, null);
            Check(refreshed.Order().SequenceEqual(new ulong[] {1,2}), "pending final allocation lost on restart or deleted writer retained");
            Poll(5, 64);
            Check(refreshed.SequenceEqual(new ulong[] {2}), "unknown final allocation was polled too early");
            Poll(10, 64);
            Check(refreshed.Order().SequenceEqual(new ulong[] {1,2}), "final allocation was not recovered after backoff");
            Poll(15, 64);
            Check(refreshed.SequenceEqual(new ulong[] {2}), "finished writer remained active or reopened writer was dropped");
            restarted.ApplyJournalPage(new(16, [Event(1, 0x80000200)]), volume, 1, _ => throw new Win32Exception(2), _ => true, null, false, default);
            var report = store.QueryReport(from, DateTimeOffset.Now);
            Check(report.AddedBytes == 104 && report.ReleasedBytes == 68, "final growth or release accounting was lost");
            using var sidecar = JsonDocument.Parse(System.IO.File.ReadAllText(store.DatabasePath + ".active.json"));
            Check(sidecar.RootElement.GetProperty("FinalReads").GetArrayLength() == 0 &&
                sidecar.RootElement.GetProperty("References").EnumerateArray().Single().GetUInt64() == 2, "final retry state was not durable");
        })));

        tests.Add(("metadata coverage persists bounded observations per reason and bucket after reopening", () => Fixture((store, _) =>
        {
            var start = DateTimeOffset.FromUnixTimeSeconds(1800000000);
            var writer = new MonitorStore(store.DatabasePath);
            var reasons = new Dictionary<string, int> { ["Win32 5"] = 2, ["IO"] = 1 };
            for (var i = 59; i >= 0; i--)
                writer.RecordMetadataFailures(reasons, start.AddSeconds(i * 5));
            writer.RecordMetadataFailures(reasons, start.AddMinutes(5));
            var report = store.QueryReport(start, start.AddMinutes(6));
            var notes = report.CoverageNotes.Where(n => n.Code == "metadata-unavailable").ToArray();
            Check(notes.Length == 4 && notes.Sum(n => n.Occurrences) == 183, "wrong durable count or bucket boundaries");
            Check(notes.Where(n => n.Start == start).All(n => n.End == start.AddSeconds(295)), "automatic interval exceeded observed endpoints");
            Check(!store.QueryReport(start.AddMinutes(5).AddMilliseconds(1), start.AddDays(1)).CoverageNotes.Any(n => n.Code == "metadata-unavailable"), "metadata failure contaminated future window");
        })));

        tests.Add(("daily prune runs while a scan is still in progress", () => Fixture((store, root) =>
        {
            var scan = Path.Combine(root, "scan");
            Directory.CreateDirectory(scan);
            System.IO.File.WriteAllText(Path.Combine(scan, "marker"), "fixture");
            var now = DateTimeOffset.Now;
            // Maintenance comes due during the first traversal batch delay.
            store.Prune(now.AddDays(-1).AddSeconds(2));
            var collector = new Collector(store, new(FixtureScanRoot: scan, BatchSize: 1, BatchDelay: TimeSpan.FromSeconds(15)));
            using var stop = new CancellationTokenSource();
            var run = Task.Run(() => collector.RunAsync(stop.Token));
            try
            {
                Check(SpinWait.SpinUntil(() => store.ReadLastPruned() >= now || run.IsCompleted, TimeSpan.FromSeconds(12)), "daily retention waited for scan completion");
                Check(store.ReadLastPruned() >= now && store.ReadLastCompletedScan() is null && store.ReadCollectorStatus().State == "核对中", "maintenance failed to run during traversal");
            }
            finally
            {
                stop.Cancel();
                run.GetAwaiter().GetResult();
            }
        })));

        tests.Add(("scheduled maintenance runs with the next scan deferred and stays deferred after restart", () => Fixture((store, root) =>
        {
            var now = DateTimeOffset.Now;
            var scan = Directory.CreateDirectory(Path.Combine(root, "scan")).FullName;
            store.SetNextScanAttemptAt(now.AddDays(2));
            store.ApplyBatch([new("old", [Path.Combine(scan, "old")], 4, 4)], [], now.AddDays(-31));
            void RunUntilReady()
            {
                using var stop = new CancellationTokenSource();
                var collector = new Collector(store, new(FixtureScanRoot: scan, JournalInterval: TimeSpan.FromMilliseconds(50)));
                var run = Task.Run(() => collector.RunAsync(stop.Token));
                try
                {
                    Check(SpinWait.SpinUntil(() => store.ReadLastPruned() >= now &&
                        store.ReadCollectorStatus().State == "运行中" || run.IsCompleted, TimeSpan.FromSeconds(10)), "due maintenance did not finish");
                }
                finally
                {
                    stop.Cancel();
                    run.GetAwaiter().GetResult();
                }
            }
            RunUntilReady();
            var first = store.ReadLastPruned();
            Check(first.HasValue && store.ReadLastCompletedScan() is null, "maintenance depended on a scan");
            Check(store.QueryReport(now.AddDays(-32), now).Files.Count == 0, "deferred scan blocked event retention");
            RunUntilReady();
            Check(store.ReadLastPruned() == first, "restart reran daily maintenance early");
        })));
    }
}
