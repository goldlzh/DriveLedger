using DriveLedger.Core;
using Microsoft.Data.Sqlite;

internal static class StorageTests
{
    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static object? Sql(string path, string sql)
    {
        using var c = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path }.ToString());
        c.Open();
        c.CreateCollation("DRIVELEDGER_PATH", StringComparer.OrdinalIgnoreCase.Compare);
        using var command = c.CreateCommand();
        command.CommandText = sql;
        return command.ExecuteScalar();
    }

    private static long Number(string path, string sql) => Convert.ToInt64(Sql(path, sql));

    public static void Register(List<(string, Action<MonitorStore>)> tests, DateTimeOffset start)
    {
        tests.Add(("identical refreshes keep path rowids and skip redundant file updates", s =>
        {
            var f = new FileObservation("target", [@"C:\Ä\a", @"C:\links\a"], 10, 10);
            s.ApplyBatch([f, new("sentinel", [@"C:\sentinel"], 1, 1)], [], start, baseline: true, scanId: "base");
            var original = Number(s.DatabasePath, "SELECT min(rowid) FROM file_paths WHERE id='target'");
            Sql(s.DatabasePath, """
                CREATE TABLE file_updates(n INTEGER);
                CREATE TRIGGER count_updates AFTER UPDATE ON files BEGIN INSERT INTO file_updates VALUES(1); END;
                """);
            for (var i = 0; i < 4; i++)
                s.ApplyBatch([f with { Paths = [@"C:/links/a", @"C:/Ä/a"] }], [], start, baseline: true, scanId: "base");
            Check(Number(s.DatabasePath, "SELECT count(*) FROM file_updates") == 0, "identical payload or scan rewritten");
            s.ApplyBatch([f with { Paths = [@"C:\ä\a", @"C:\links\a"] }], [], start.AddSeconds(1), baseline: true, scanId: "new");
            Check(Number(s.DatabasePath, "SELECT min(rowid) FROM file_paths WHERE id='target'") == original, "unchanged links rewritten");
            Check(Number(s.DatabasePath, "SELECT count(*) FROM file_updates") == 1, "changed scan/timestamp lost");
            s.ApplyBatch([f with { Paths = [@"C:\moved\a"] }], [], start.AddSeconds(2), baseline: true);
            Check(Number(s.DatabasePath, @"SELECT count(*) FROM file_paths WHERE id='target' AND path='C:\moved\a'") == 1, "real move missing");
            Check(Number(s.DatabasePath, "SELECT count(*) FROM file_paths WHERE id='target'") == 1, "stale hard links");
        }));

        tests.Add(("daily directory compaction preserves offsets midnight cutoffs moves and repeated prune", s =>
        {
            var path = @"C:\Ä\deep\a";
            void Observe(string id, string name, long bytes, DateTimeOffset at) =>
                s.ApplyBatch([new(id, [name], bytes, bytes)], [], at);
            Observe("midnight", path + "-boundary", 37, start);
            for (var i = 1; i <= 64; i++)
                Observe("changing", path, i, start.AddMilliseconds(i));
            Observe("changing", @"C:\Moved\a", 80, start.AddHours(4));
            Observe("changing", @"C:\Moved\a", 50, start.AddHours(20));
            Observe("adjacent", path + "-tomorrow", 43, start.AddDays(1));
            Observe("later", path + "-later", 19, start.AddDays(1).AddMinutes(1));

            FolderChange[] Totals(DateTimeOffset from, DateTimeOffset to) =>
                s.QueryReport(from, to).Folders.OrderBy(x => x.Path, StringComparer.Ordinal).ToArray();
            var windows = new[] { (start.AddMilliseconds(-1), start), (start,start.AddDays(1)),
                (start,start.AddDays(1).AddMilliseconds(-1)), (start.AddDays(1),start.AddDays(2)) };
            var expected = windows.Select(w => Totals(w.Item1, w.Item2)).ToArray();
            var cutoff = start.AddHours(4);
            s.Prune(cutoff.AddDays(30));
            Check(Number(s.DatabasePath, $"SELECT count(*) FROM directory_deltas WHERE at={cutoff.ToUnixTimeMilliseconds()}") > 0,
                "detail expired exactly at cutoff");
            s.Prune(start.AddDays(33));
            s.Prune(start.AddDays(34));
            for (var i = 0; i < windows.Length; i++)
                Check(expected[i].SequenceEqual(Totals(windows[i].Item1, windows[i].Item2)), $"day window {i} changed");
            Check(Number(s.DatabasePath, @"SELECT count(*) FROM directory_days WHERE path='C:\Ä\deep'") == 2, "expected one bucket per day/path");
            Check(Number(s.DatabasePath, "SELECT count(DISTINCT at) FROM directory_deltas") == 2, "millisecond rows survived");
            var read = new MonitorStore(s.DatabasePath, true);
            Check(read.QueryDashboardSources(start, start.AddDays(1), @"C:\ä", false).Folders.Single().MigratedOutBytes == 64,
                "indexed Unicode parent omitted migrated bytes");
            s.Prune(start.AddDays(368));
            Check(Number(s.DatabasePath, "SELECT count(*) FROM directory_days") == 0, "expired directory buckets survived");
        }));

        tests.Add(("offset changes keep same-date folder buckets on the correct reporting day", s =>
        {
            var east = new DateTimeOffset(2026, 3, 4, 2, 0, 0, TimeSpan.FromHours(8));
            var west = new DateTimeOffset(2026, 3, 4, 19, 0, 0, TimeSpan.FromHours(-5));
            var boundary = new DateTimeOffset(2026, 3, 4, 0, 0, 0, TimeSpan.Zero);
            s.ApplyBatch([new("file", [@"C:\travel\file"], 10, 10)], [], east);
            s.ApplyBatch([new("file", [@"C:\travel\file"], 42, 42)], [], west);
            long Total(DateTimeOffset from) => s.QueryDashboardSources(from,from.AddDays(1),null,false).Folders.Single().AddedBytes;
            var yesterday = boundary.AddDays(-1);
            Check(Total(yesterday) == 10 && Total(boundary) == 32, "invalid UTC day fixture");
            s.Prune(west.AddDays(31));
            Check(Total(yesterday) == 10 && Total(boundary) == 32, "compaction mixed offsets across a UTC day boundary");
            Check(Number(s.DatabasePath, @"SELECT count(*) FROM directory_days WHERE path='C:\travel'") == 2,
                "offset-bearing day keys merged");
        }));

        tests.Add(("read-only legacy folder history works before and after writer migration", s =>
        {
            s.ApplyBatch([new("id", [@"C:\Ä\子\a"], 10, 10)], [], start.AddMinutes(1));
            Sql(s.DatabasePath, "DROP INDEX directory_parent_time; DROP TABLE directory_days; ALTER TABLE directory_deltas DROP COLUMN parent_indexed;");
            var read = new MonitorStore(s.DatabasePath, true);
            read.Initialize();
            Check(read.QueryDashboardSources(start, start.AddDays(1), @"c:\ä", false).Folders.Single().AddedBytes == 10,
                "legacy folder lookup failed");
            Check(Number(s.DatabasePath, "SELECT count(*) FROM sqlite_master WHERE name='directory_days'") == 0, "reader changed legacy schema");
            s.Initialize();
            s.ApplyBatch([new("new", [@"C:\ä\子\new"], 5, 5)], [], start.AddMinutes(2));
            Check(read.QueryDashboardSources(start, start.AddDays(1), @"c:\ä", false).Folders.Sum(f => f.AddedBytes) == 15,
                "old rows and new indexed rows did not combine");
            s.Prune(start.AddDays(32));
            Check(read.QueryDashboardSources(start, start.AddDays(1), @"c:\ä", false).Folders.Sum(f => f.AddedBytes) == 15,
                "reopened reader missed daily history");
        }));

        tests.Add(("large directory rollup can resume a failed batch without losing or duplicating bytes", s =>
        {
            var first = start.ToUnixTimeMilliseconds();
            Sql(s.DatabasePath, $"""
                DROP INDEX directory_parent_time;
                WITH RECURSIVE n(i) AS (VALUES(1) UNION ALL SELECT i+1 FROM n WHERE i<9000)
                INSERT INTO directory_deltas(at,day,path,added,released,moved_in,moved_out)
                SELECT {first}+1,'2026-01-01+08:00','C:\busy'||printf('%05d',i),1,0,0,0 FROM n;
                CREATE TRIGGER stop_rollup BEFORE DELETE ON directory_deltas WHEN OLD.path='C:\busy09000'
                BEGIN SELECT RAISE(ABORT,'fixture interruption'); END;
                """);
            s.Initialize();
            try { s.Prune(start.AddDays(31)); throw new InvalidOperationException("fixture interruption not reached"); }
            catch (SqliteException e) when (e.SqliteErrorCode == 19) { }
            var pending = Number(s.DatabasePath, "SELECT count(*) FROM directory_deltas");
            Check(pending > 0 && pending < 9000, "all historical rows used a single transaction");
            Check(s.ReadLastPruned() is null, "failed maintenance marked complete");
            Check(s.QueryDashboardSources(start,start.AddDays(1),null,false).Folders.Sum(f => f.AddedBytes) == 9000,
                "interrupted report doubled or lost bytes");
            Sql(s.DatabasePath, "DROP TRIGGER stop_rollup");
            s.Prune(start.AddDays(31));
            Check(Number(s.DatabasePath, "SELECT count(*) FROM directory_deltas") == 0, "unfinished detail rows");
            Check(Number(s.DatabasePath, "SELECT SUM(added) FROM directory_days") == 9000, "retry miscounted rollup");
        }));

        tests.Add(("incremental vacuum reclaims free pages and truncates both WALs", s =>
        {
            var paths = new[] { s.DatabasePath, s.DiskSampleDatabasePath };
            foreach (var path in paths)
            {
                Check(Number(path, "PRAGMA auto_vacuum") == 2, "new database lacks incremental vacuum");
                Sql(path, "CREATE TABLE discard(data BLOB); INSERT INTO discard VALUES(zeroblob(1048576)); DROP TABLE discard;");
                Check(Number(path, "PRAGMA freelist_count") > 0, "fixture did not free pages");
            }
            s.Prune(start);
            foreach (var path in paths)
            {
                Check(Number(path, "PRAGMA freelist_count") == 0, "free pages were not reclaimed");
                Check(new FileInfo(path + "-wal").Length == 0, "WAL not truncated");
            }
            Check(s.ReadLastPruned() == start, "maintenance timestamp not persisted");
            var legacyPath = Path.Combine(Path.GetDirectoryName(s.DatabasePath)!, "legacy.db");
            Sql(legacyPath, "PRAGMA auto_vacuum=NONE; CREATE TABLE meta(key TEXT PRIMARY KEY,value TEXT NOT NULL);");
            var legacy = new MonitorStore(legacyPath);
            legacy.Initialize();
            legacy.Prune(start);
            Check(Number(legacyPath, "PRAGMA auto_vacuum") == 0, "legacy main database was rebuilt");
        }));

        tests.Add(("compact consumed receipts deduplicate later proof after deletion and restart", s =>
        {
            var f = new FileObservation("consumed", [@"C:\folder\a"], 31, 31);
            s.ApplyBatch([f], [], start, unknownAsBaseline: true);
            s.ApplyJournalBatch([], ["consumed"], ["consumed"], start.AddSeconds(1), new("v", "j", 1));
            // Simulate the larger pre-migration receipt.
            Sql(s.DatabasePath, """
                UPDATE creation_provenance SET payload='{"Observation":{"FileId":"consumed","Paths":[]}}' WHERE proven=2;
                DELETE FROM meta WHERE key='compactCreationReceipts';
                """);
            s.Initialize();
            s.Prune(start.AddDays(31));
            Check(Number(s.DatabasePath, "SELECT length(payload) FROM creation_provenance WHERE id='consumed' AND proven=2") == 2,
                "legacy receipt retained its allocation payload");
            s.ApplyJournalBatch([], [], ["consumed"], start.AddDays(32), new("v", "j", 2));
            s.ApplyBatch([f], [], start.AddDays(32).AddMinutes(1), unknownAsBaseline: true);
            var report = s.QueryReport(start.AddSeconds(-1), start.AddDays(33));
            Check(report.AddedBytes == 31 && report.ReleasedBytes == 31, "later journal proof rearmed deleted allocation");
        }));
    }
}
