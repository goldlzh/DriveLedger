using Microsoft.Data.Sqlite;

namespace DriveLedger.Core;

public sealed partial class MonitorStore
{
    public const int DashboardFileLimit = 500;

    public ReportSnapshot QueryReport(DateTimeOffset from, DateTimeOffset to, string? folder = null) =>
        ReadReport(from, to, folder, compact: false, loadFiles: true, null, null, 'C');

    public ReportSnapshot QueryDashboard(DateTimeOffset from, DateTimeOffset to, string? folder = null,
        bool loadFiles = false, DateTimeOffset? sourceFrom = null, DateTimeOffset? sourceTo = null, char drive = 'C') =>
        ReadReport(from, to, folder, compact: true, loadFiles, sourceFrom, sourceTo, drive);

    public ReportSources QueryDashboardSources(DateTimeOffset from, DateTimeOffset to, string? folder, bool loadFiles, char drive = 'C')
    {
        if (to < from) throw new ArgumentException("End precedes start.");
        using var c = Open();
        Execute(c, null, "PRAGMA temp_store=FILE");
        using var t = c.BeginTransaction(deferred: true);
        var sources = ReadSources(c, t, from.ToUnixTimeMilliseconds(), to.ToUnixTimeMilliseconds(),
            folder is null ? null : Accounting.NormalizePath(folder), compact: true, loadFiles, drive);
        t.Commit();
        return sources;
    }

    ReportSnapshot ReadReport(DateTimeOffset from, DateTimeOffset to, string? folder, bool compact, bool loadFiles,
        DateTimeOffset? sourceFrom, DateTimeOffset? sourceTo, char drive)
    {
        if (to < from) throw new ArgumentException("End precedes start."); folder = folder is null ? null : Accounting.NormalizePath(folder);
        if (sourceFrom < from || sourceTo > to || sourceFrom > sourceTo)
            throw new ArgumentException("Source interval must be within the report.");
        using var c = Open();
        if (compact) Execute(c, null, "PRAGMA temp_store=FILE");
        using var t = c.BeginTransaction(deferred: true); var samples = new List<DiskSample>();
        using var disk=File.Exists(DiskSampleDatabasePath)?OpenSamples(queryOnly:true):null;
        using var diskTransaction=disk?.BeginTransaction(deferred:true);
        using (var cmd = Command(disk??c, diskTransaction??t, "SELECT payload FROM samples WHERE at >= $0 AND at <= $1 ORDER BY at", from.ToUnixTimeMilliseconds(), to.ToUnixTimeMilliseconds()))
        using (var r = cmd.ExecuteReader()) while (r.Read()) samples.Add(Decode<DiskSample>(r.GetString(0))!);
        var notes = new List<CoverageNote>();
        if(disk is null)notes.Add(new("samples-unavailable","Disk sample database is missing; available legacy samples are shown without creating replacement history.",from,to));
        if (compact)
        {
            using var cmd = Command(c, t, """
                SELECT json_extract(payload,'$.Code'), COUNT(*), MIN(start), MAX(COALESCE(end,start)), MIN(json_extract(payload,'$.Message'))
                FROM coverage WHERE start<=$1 AND (end IS NULL OR end >= $0) GROUP BY 1 ORDER BY 3
                """, from.ToUnixTimeMilliseconds(), to.ToUnixTimeMilliseconds());
            using var r = cmd.ExecuteReader();
            while (r.Read())
                notes.Add(new(r.GetString(0), $"共 {r.GetInt64(1):N0} 条记录。示例：{r.GetString(4)}",
                    DateTimeOffset.FromUnixTimeMilliseconds(r.GetInt64(2)), DateTimeOffset.FromUnixTimeMilliseconds(r.GetInt64(3))));
        }
        else
        {
            using var cmd = Command(c, t, "SELECT payload FROM coverage WHERE start<=$1 AND (end IS NULL OR end >= $0)", from.ToUnixTimeMilliseconds(), to.ToUnixTimeMilliseconds());
            using var r = cmd.ExecuteReader();
            while (r.Read()) notes.Add(Decode<CoverageNote>(r.GetString(0))!);
        }
        var gapCount = 0;
        DateTimeOffset? firstGap = null, lastGap = null;
        for (var i = 1; i < samples.Count; i++)
        {
            if (samples[i].At - samples[i - 1].At <= TimeSpan.FromMinutes(2)) continue;
            if (compact)
            {
                gapCount++;
                firstGap ??= samples[i - 1].At;
                lastGap = samples[i].At;
            }
            else
                notes.Add(new("sample-gap", "No disk observations inside this interval; change has not been distributed across days.", samples[i - 1].At, samples[i].At));
        }
        if (firstGap is { } gapStart)
            notes.Add(new("sample-gap", $"共 {gapCount:N0} 段采样缺口，图表在缺口处分开。", gapStart, lastGap));
        var first = samples.FirstOrDefault(); var last = samples.LastOrDefault();
        long? delta = samples.Count >= 2 && samples.All(x => x.VolumeId == first!.VolumeId) ? (last!.TotalBytes - last.FreeBytes) - (first!.TotalBytes - first.FreeBytes) : null;
        if (samples.Select(x => x.VolumeId).Distinct().Skip(1).Any()) notes.Add(new("volume-change", "Disk delta unavailable across volume identities.", from, to));
        var attributedFrom = delta is null ? from : first!.At; var attributedTo = delta is null ? to : last!.At;
        if (attributedFrom != from || attributedTo != to) notes.Add(new("observation-window", "Attribution is restricted to actual disk endpoints.", attributedFrom, attributedTo));
        var detailFrom = (sourceFrom ?? attributedFrom).ToUnixTimeMilliseconds();
        var detailTo = (sourceTo ?? attributedTo).ToUnixTimeMilliseconds();
        var sources = ReadSources(c, t, detailFrom, detailTo, folder, compact, loadFiles, drive);
        long added,released;
        using(var cmd=Command(c,t,"SELECT COALESCE(SUM(added),0),COALESCE(SUM(released),0) FROM volume_deltas WHERE at>$0 AND at<=$1",attributedFrom.ToUnixTimeMilliseconds(),attributedTo.ToUnixTimeMilliseconds()))
        using(var r=cmd.ExecuteReader()){r.Read();added=r.GetInt64(0);released=r.GetInt64(1);}
        var cutoff = Decode<DateTimeOffset?>(Meta(c, t, "detailsFrom")); var status = Decode<CollectorStatus>(Meta(c, t, "status")) ?? new();
        if (!status.BaselineReady) notes.Add(new("baseline-incomplete", "File attribution baseline is not ready.", from, to));
        var result = new ReportSnapshot(from, to, first, last, delta, added, released, sources.Folders, sources.Files, samples, notes, cutoff is null || (sourceFrom ?? attributedFrom) >= cutoff, cutoff, status);diskTransaction?.Commit(); t.Commit(); return result;
    }

    static ReportSources ReadSources(SqliteConnection c, SqliteTransaction t, long detailFrom, long detailTo,
        string? folder, bool compact, bool loadFiles, char drive)
    {
        var scope = folder ?? Accounting.DriveRoot(drive);
        var folders = new List<FolderChange>();
        var folderSql = compact ? """
            SELECT path,SUM(added),SUM(released),SUM(moved_in),SUM(moved_out) FROM directory_deltas
            WHERE at>$0 AND at<=$1 AND driveledger_direct_child(path,$2)
            GROUP BY path ORDER BY SUM(added)-SUM(released)+SUM(moved_in)-SUM(moved_out) DESC
            """ : """
            SELECT path,SUM(added),SUM(released),SUM(moved_in),SUM(moved_out) FROM directory_deltas
            WHERE at>$0 AND at<=$1 GROUP BY path ORDER BY SUM(added)-SUM(released)+SUM(moved_in)-SUM(moved_out) DESC
            """;
        if (compact) c.CreateFunction<string?, string, bool>("driveledger_direct_child", DirectChild, isDeterministic: true);
        using (var cmd = Command(c, t, folderSql, compact ? [detailFrom, detailTo, scope] : [detailFrom, detailTo]))
        using (var r = cmd.ExecuteReader()) while (r.Read()) folders.Add(new(r.GetString(0), r.GetInt64(1), r.GetInt64(2), r.GetInt64(3), r.GetInt64(4)));
        var files = new List<FileChange>();
        if (loadFiles)
        {
            var fileSql = compact ? """
                SELECT payload FROM events WHERE at>$0 AND at<=$1 AND
                (driveledger_direct_child(json_extract(payload,'$.Path'),$2) OR driveledger_direct_child(json_extract(payload,'$.OldPath'),$2))
                ORDER BY json_extract(payload,'$.AddedBytes') + json_extract(payload,'$.ReleasedBytes') +
                    json_extract(payload,'$.MigratedBytes') DESC, at DESC, id DESC LIMIT $3
                """ : "SELECT payload FROM events WHERE at>$0 AND at<=$1 ORDER BY at,id";
            using var cmd = Command(c, t, fileSql, compact ? [detailFrom, detailTo, scope, DashboardFileLimit] : [detailFrom, detailTo]);
            using var r = cmd.ExecuteReader();
            while (r.Read()) files.Add(Decode<FileChange>(r.GetString(0))!);
        }
        if (!compact && folder is not null) { folders = folders.Where(x => Accounting.IsWithin(x.Path, folder)).ToList(); files = files.Where(x => (x.Path is not null && Accounting.IsWithin(x.Path, folder)) || (x.OldPath is not null && Accounting.IsWithin(x.OldPath, folder))).ToList(); }
        return new(folders, files);
    }

    static bool DirectChild(string? path, string scope)
    {
        if (path is null || path.Length <= 3) return false;
        var slash = path.LastIndexOf('\\');
        return slash >= 2 && path.AsSpan(0, slash == 2 ? 3 : slash).Equals(scope, StringComparison.OrdinalIgnoreCase);
    }
}
