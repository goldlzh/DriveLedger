using DriveLedger.Core;
using System.Diagnostics;
using System.ComponentModel;
using System.Text.Json;

namespace DriveLedger.Windows;
public sealed record CollectorOptions(string Volume = "C:\\", TimeSpan? SampleInterval = null, TimeSpan? JournalInterval = null, TimeSpan? ScanInterval = null, string? FixtureScanRoot = null, string? InstallAccountSid = null, int BatchSize = 256, TimeSpan? ScanBudget = null, TimeSpan? BatchDelay = null, string? ExcludedRoot = null);
public sealed class Collector
{
    readonly MonitorStore store;
    readonly CollectorOptions options;
    readonly Func<UsnJournal, ulong, FileObservation> observe;
    readonly Func<string?> bootSessionProvider;
    string? bootSession;
    DateTimeOffset? activeDegradedSince;
    DateTimeOffset? activeGapAt;
    readonly object gate = new();
    DateTimeOffset? pausedAt;
    readonly Queue<(DateTimeOffset Start, DateTimeOffset End)> pauses = new();
    int scanRequested;
    int running;
    long failures, observed;
    string? sampleError;
    readonly ActiveFileTracker activeFiles = new();
    long? lastActiveRefresh;
    public Collector(MonitorStore store, CollectorOptions options) : this(store, options, (journal, reference) => journal.Resolve(reference))
    {
    }

    internal Collector(MonitorStore store, CollectorOptions options, Func<UsnJournal, ulong, FileObservation> observe, Func<string?>? bootSessionProvider = null)
    {
        this.observe = observe;
        this.bootSessionProvider = bootSessionProvider ?? ReadBootSession;
        this.store = store;
        if (options.Volume is not { Length: 3 } || options.Volume[1..] != @":\")
            throw new ArgumentException("A drive root is required.", nameof(options));
        this.options = options with { Volume = Accounting.DriveRoot(options.Volume[0]) };
        if (options.BatchSize is < 1 or > 4096)
            throw new ArgumentOutOfRangeException(nameof(options));
        foreach (var interval in new[]
        {
            options.SampleInterval,
            options.JournalInterval,
            options.ScanInterval,
            options.ScanBudget
        }

        )
            if (interval <= TimeSpan.Zero)
                throw new ArgumentOutOfRangeException(nameof(options));
        if (options.JournalInterval > TimeSpan.FromSeconds(60))
            throw new ArgumentOutOfRangeException(nameof(options));
        if (options.FixtureScanRoot is not null && !Accounting.IsWithin(Path.GetFullPath(options.FixtureScanRoot), options.Volume))
            throw new ArgumentException("Fixture must be on the monitored drive.");
        if (options.ExcludedRoot is not null &&
            (!Accounting.IsWithin(options.ExcludedRoot, options.Volume) || options.ExcludedRoot.Length <= 3))
            throw new ArgumentException("Excluded scope must be a directory on the monitored drive.");
    }

    public void Pause()
    {
        lock (gate)
            pausedAt ??= DateTimeOffset.Now;
    }

    public void Resume()
    {
        lock (gate)
        {
            if (pausedAt is { } at)
            {
                pauses.Enqueue((at, DateTimeOffset.Now));
                pausedAt = null;
                RequestScan();
            }
        }
    }

    public void RequestScan() => Interlocked.Exchange(ref scanRequested, 1);
    bool Paused
    {
        get
        {
            lock (gate)
                return pausedAt.HasValue;
        }
    }

    void Status(string state, bool? ready = null, string? message = null)
    {
        if (activeDegradedSince is not null)
        {
            if (state == "运行中")
                state = "降级运行";
            message = $"active-set continuity degraded since {activeDegradedSince:O}; prior open writers are not fully tracked. " + message;
            RecordActiveGap(false);
        }

        var old = store.ReadCollectorStatus();
        store.SetCollectorStatus(old with { State = state, BaselineReady = ready ?? old.BaselineReady, FilesObserved = observed, AccessFailures = failures, Message = message ?? Volatile.Read(ref sampleError), UpdatedAt = DateTimeOffset.Now });
    }

    public async Task RunAsync(CancellationToken cancellationToken)
    {
        if (Interlocked.Exchange(ref running, 1) != 0)
            throw new InvalidOperationException("Collector is already running");
        activeFiles.Clear();
        lastActiveRefresh = null;
        activeJson = null;
        activeDegradedSince = null;
        activeGapAt = null;
        bootSession = bootSessionProvider();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        Task? sampler = null;
        try
        {
            var drive = new DriveInfo(options.Volume);
            if (drive.DriveType != DriveType.Fixed || !drive.IsReady || drive.DriveFormat != "NTFS")
                throw new NotSupportedException($"{options.Volume} 必须是已连接的本地固定 NTFS 卷。");
            var volumeId = NativeMetadata.VolumeId(options.Volume);
            store.Initialize();
            var previous = store.ReadCollectorStatus();
            if (previous.UpdatedAt is { } last)
                store.AddCoverageGap("startup", "Collector was stopped", last, DateTimeOffset.Now);
            Status("初始化");
            sampler = Task.Run(() => SampleLoop(volumeId, stop.Token), stop.Token);
            await IndexLoop(volumeId, stop.Token);
        }
        catch (OperationCanceledException)when (stop.IsCancellationRequested)
        {
        }
        catch (Exception e)
        {
            Status("错误", message: e.Message);
            throw;
        }
        finally
        {
            stop.Cancel();
            if (sampler is not null)
                try
                {
                    await sampler;
                }
                catch (OperationCanceledException)
                {
                }

            lock (gate)
            {
                if (pausedAt is { } at)
                {
                    pauses.Enqueue((at, DateTimeOffset.Now));
                    pausedAt = null;
                }
            }

            DrainPauses();
            RecordActiveGap(true);
            if (cancellationToken.IsCancellationRequested)
                Status("已停止");
            Interlocked.Exchange(ref running, 0);
        }
    }

    async Task SampleLoop(string volumeId, CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            if (!Paused)
            {
                try
                {
                    var sample = NativeMetadata.Sample(options.Volume);
                    if (!string.Equals(sample.VolumeId, volumeId, StringComparison.OrdinalIgnoreCase))
                        throw new IOException("盘符对应的卷已更换。");
                    store.RecordDiskSample(sample);
                    Volatile.Write(ref sampleError, null);
                }
                catch (Exception e)when (e is Win32Exception or IOException or Microsoft.Data.Sqlite.SqliteException)
                {
                    Volatile.Write(ref sampleError, "Disk sampling: " + e.Message);
                }
            }

            await Task.Delay(options.SampleInterval ?? TimeSpan.FromSeconds(60), token);
        }
    }

    void DrainPauses()
    {
        lock (gate)
        {
            while (pauses.TryDequeue(out var p))
                store.AddCoverageGap("paused", "Collection paused by user", p.Start, p.End);
        }
    }

    async Task IndexLoop(string volumeId, CancellationToken token)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        var maintenance = Task.Run(() => PruneLoop(stop.Token), stop.Token);
        var indexing = IndexVolume(volumeId, stop.Token);
        try
        {
            await Task.WhenAny(indexing, maintenance);
        }
        finally
        {
            stop.Cancel();
            await Task.WhenAll(indexing, maintenance);
        }
    }

    async Task PruneLoop(CancellationToken token)
    {
        var next = store.ReadLastPruned()?.AddDays(1) ?? DateTimeOffset.MinValue;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            var now = DateTimeOffset.Now;
            if (next > now)
            {
                await Task.Delay(next - now > TimeSpan.FromDays(1) ? TimeSpan.FromDays(1) : next - now, token);
                continue;
            }
            try
            {
                store.Prune(now);
                next = now.AddDays(1);
            }
            catch (Microsoft.Data.Sqlite.SqliteException error) when (error.SqliteErrorCode is 5 or 6)
            {
                next = now.AddMinutes(1);
            }
        }
    }

    async Task IndexVolume(string volumeId, CancellationToken token)
    {
        UsnJournal? journal = null;
        JournalState? state = null;
        var next = 0L;
        var scanInterval = options.ScanInterval ?? TimeSpan.FromDays(1);
        var nextScan = store.ReadNextScanAttemptAt() ?? DateTimeOffset.MinValue;
        var cp = store.ReadCheckpoint();
        if (cp is not null && !string.Equals(cp.VolumeId, volumeId, StringComparison.OrdinalIgnoreCase))
        {
            Status("初始化", false);
            nextScan = DateTimeOffset.MinValue;
        }
        try
        {
            try
            {
                journal = new(options.Volume);
                if (!string.Equals(journal.VolumeId, volumeId, StringComparison.OrdinalIgnoreCase))
                    throw new IOException("盘符对应的卷已更换。");
                state = journal.Query();
                RestoreActive(journal.VolumeId, state.JournalId);
                // Durable active continuity state must precede even an empty journal checkpoint.
                PersistActive(journal.VolumeId, state.JournalId);
                if (cp is not null && string.Equals(cp.VolumeId, journal.VolumeId, StringComparison.OrdinalIgnoreCase) &&
                    cp.JournalId == state.JournalId.ToString() && cp.NextUsn >= Math.Max(state.FirstUsn, state.LowestValidUsn) && cp.NextUsn <= state.NextUsn)
                {
                    next = cp.NextUsn;
                    if (store.ReadCollectorStatus().BaselineReady && store.ReadLastCompletedScan() is { } completed)
                    {
                        var completedDeadline = completed + scanInterval;
                        if (completedDeadline > nextScan) nextScan = completedDeadline;
                    }
                }
                else
                {
                    next = state.NextUsn;
                    if (cp is not null) DegradeActive("Journal checkpoint continuity was lost");
                    store.AddCoverageGap("journal-gap", "No continuous journal checkpoint; metadata reconciliation required", store.ReadCollectorStatus().UpdatedAt ?? DateTimeOffset.Now, DateTimeOffset.Now);
                }
            }
            catch (Exception e)when (e is Win32Exception or NotSupportedException)
            {
                journal?.Dispose();
                journal = null;
                store.AddCoverageGap("journal-unavailable", e.Message, DateTimeOffset.Now);
            }

            while (true)
            {
                token.ThrowIfCancellationRequested();
                VerifyVolume(volumeId);
                DrainPauses();
                if (Paused)
                {
                    Status("已暂停");
                    await Task.Delay(options.JournalInterval ?? TimeSpan.FromSeconds(5), token);
                    continue;
                }

                if (DateTimeOffset.Now >= nextScan || Interlocked.Exchange(ref scanRequested, 0) == 1)
                {
                    var start = DateTimeOffset.Now;
                    // Persist before traversal so process termination cannot cause a restart storm.
                    store.SetNextScanAttemptAt(start + scanInterval);
                    var baseline = !store.ReadCollectorStatus().BaselineReady;
                    Status("核对中");
                    var id = Guid.NewGuid().ToString("N");
                    if (!baseline && journal is not null && state is not null)
                    {
                        try
                        {
                            next = CatchUp(journal, state, next, null, false, token);
                        }
                        catch (Exception e)when (e is Win32Exception or InvalidDataException or NotSupportedException)
                        {
                            DegradeActive(e.Message);
                            store.AddCoverageGap("journal-gap", e.Message, start, DateTimeOffset.Now);
                            journal.Dispose();
                            journal = null;
                        }
                    }

                    var scope = new ScanScope(Path.GetFullPath(options.FixtureScanRoot ?? options.Volume));
                    if (options.ExcludedRoot is not null)
                        scope.Skip(options.ExcludedRoot);
                    bool complete;
                    try
                    {
                        complete = await Scan(id, baseline, volumeId, scope, token, () =>
                        {
                            if (journal is null || state is null)
                                return true;
                            try
                            {
                                // Scan metadata has already committed. Newer journal/active reads
                                // follow it and share the active scan membership before reconciliation.
                                next = CatchUp(journal, state, next, id, baseline, token);
                                RefreshActiveFiles(journal, token, id, baseline);
                                return true;
                            }
                            catch (Exception exception)when (exception is Win32Exception or InvalidDataException or NotSupportedException)
                            {
                                DegradeActive(exception.Message);
                                store.AddCoverageGap("journal-gap", exception.Message, start, DateTimeOffset.Now);
                                journal.Dispose();
                                journal = null;
                                return false;
                            }
                        });
                    }
                    catch (OperationCanceledException)
                    {
                        store.SetNextScanAttemptAt(DateTimeOffset.Now + scanInterval);
                        store.AddCoverageGap("incomplete-scan", "Scan cancelled; unseen files retained", start, DateTimeOffset.Now);
                        throw;
                    }

                    if (journal is not null && state is not null)
                    {
                        try
                        {
                            next = CatchUp(journal, state, next, id, baseline, token);
                        }
                        catch (Exception e)when (e is Win32Exception or InvalidDataException or NotSupportedException)
                        {
                            complete = false;
                            DegradeActive(e.Message);
                            store.AddCoverageGap("journal-gap", e.Message, start, DateTimeOffset.Now);
                            state = journal.Query();
                            next = state.NextUsn;
                        }
                    }

                    // Initial and partial scans remain explicitly covered even after current status becomes ready.
                    VerifyVolume(volumeId);
                    using var anchor = complete && scope.HasSkippedPaths ? NativeMetadata.TryOpenScanAnchor(scope.Root, volumeId) : null;
                    if (scope.HasSkippedPaths && anchor is null) complete = false;
                    store.CompleteScan(id, DateTimeOffset.Now, complete, baseline, scope, anchor is null ? null : fileId =>
                    {
                        token.ThrowIfCancellationRequested();
                        return NativeMetadata.IsMissingReference(anchor, volumeId, fileId);
                    });
                    if (baseline || !complete)
                        store.AddCoverageGap(baseline ? "initial-baseline" : "incomplete-scan", "Metadata coverage interval; unavailable paths remain unknown", start, DateTimeOffset.Now);
                    Status("运行中", true);
                    // Attempt scheduling is separate from truthful successful completion.
                    // Partial work waits the normal interval, including across restarts.
                    nextScan = DateTimeOffset.Now + scanInterval;
                    store.SetNextScanAttemptAt(nextScan);
                }

                if (journal is not null && state is not null)
                    try
                    {
                        var current = journal.Query();
                        if (current.JournalId != state.JournalId || next < Math.Max(current.FirstUsn, current.LowestValidUsn) || next > current.NextUsn)
                            throw new InvalidDataException("Journal identity or range changed");
                        next = CatchUp(journal, state, next, null, false, token);
                    }
                    catch (Exception e)when (e is Win32Exception or InvalidDataException or NotSupportedException)
                    {
                        DegradeActive(e.Message);
                        store.AddCoverageGap("journal-gap", e.Message, store.ReadCollectorStatus().UpdatedAt ?? DateTimeOffset.Now, DateTimeOffset.Now);
                        try
                        {
                            state = journal.Query();
                            next = state.NextUsn;
                        }
                        catch (Win32Exception)
                        {
                            journal.Dispose();
                            journal = null;
                        }

                        nextScan = DateTimeOffset.MinValue;
                    }

                if (journal is not null)
                    RefreshActiveFiles(journal, token);
                Status("运行中");
                await Task.Delay(options.JournalInterval ?? TimeSpan.FromSeconds(5), token);
            }
        }
        finally
        {
            journal?.Dispose();
        }
    }

    void VerifyVolume(string volumeId)
    {
        if (!string.Equals(NativeMetadata.VolumeId(options.Volume), volumeId, StringComparison.OrdinalIgnoreCase))
            throw new IOException("盘符对应的卷已更换。");
    }

    async Task<bool> Scan(string scanId, bool baseline, string volumeId, ScanScope scope,
        CancellationToken token, Func<bool> refresh)
    {
        var complete = true;
        var batch = new List<FileObservation>(options.BatchSize);
        var start = DateTimeOffset.Now;
        var deadline = start + (options.ScanBudget ?? TimeSpan.FromMinutes(30));
        var localFailures = 0;
        var refreshAt = DateTimeOffset.Now + (options.JournalInterval ?? TimeSpan.FromSeconds(5));
        foreach (var item in NativeMetadata.Walk(scope.Root, (path, fileId, exception) =>
        {
            scope.Skip(path, fileId);
            if (exception is null) return;
            failures++;
            if (path.Equals(scope.Root, StringComparison.OrdinalIgnoreCase) || !Accounting.IsWithin(path, scope.Root))
                complete = false;
            else
                localFailures++;
        }, token, options.ExcludedRoot, volumeId))
        {
            if (Paused || DateTimeOffset.Now > deadline)
            {
                complete = false;
                break;
            }

            batch.Add(Scope(item));
            observed++;
            if (batch.Count >= options.BatchSize || DateTimeOffset.Now >= refreshAt)
            {
                store.ApplyBatch(batch, [], DateTimeOffset.Now, true, baseline: baseline, scanId: scanId);
                batch.Clear();
                complete &= refresh();
                refreshAt = DateTimeOffset.Now + (options.JournalInterval ?? TimeSpan.FromSeconds(5));
                await Task.Delay(options.BatchDelay ?? TimeSpan.FromMilliseconds(10), token);
            }
        }

        if (batch.Count > 0)
            store.ApplyBatch(batch, [], DateTimeOffset.Now, true, baseline: baseline, scanId: scanId);
        complete &= refresh();
        token.ThrowIfCancellationRequested();
        complete &= !Paused && DateTimeOffset.Now <= deadline;
        if (complete && localFailures > 0)
            store.AddCoverageGap("incomplete-scan", $"Metadata unavailable at {localFailures} entries; unseen files in those paths retained.", start, DateTimeOffset.Now);
        return complete;
    }

    bool HasScopeFilter => options.FixtureScanRoot is not null || options.ExcludedRoot is not null;

    bool IsMonitoredPath(string path) =>
        (options.FixtureScanRoot is null || Accounting.IsWithin(path, options.FixtureScanRoot)) &&
        (options.ExcludedRoot is null || !Accounting.IsWithin(path, options.ExcludedRoot));

    FileObservation Scope(FileObservation item) => !HasScopeFilter ? item : item with
    {
        Paths = item.Paths.Where(IsMonitoredPath).ToArray()
    };
    sealed record ActiveState(string VolumeId, ulong JournalId, ulong[]? References, string? BootSession = null,
        DateTimeOffset? DegradedSince = null, ulong[]? FinalReads = null);
    string? activeJson;
    string? activeVolume;
    ulong activeJournal;
    internal static string? ReadBootSession()
    {
        try
        {
            using var system = System.Diagnostics.Process.GetProcessById(4);
            if (system.ProcessName != "System" || system.SessionId != 0)
                return null;
            // Fixed kernel-process creation time, not wall-clock-minus-uptime estimation.
            return "system-process-start:" + system.StartTime.ToUniversalTime().Ticks;
        }
        catch (Exception exception)when (exception is Win32Exception or InvalidOperationException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    void DegradeActive(string message)
    {
        activeDegradedSince ??= DateTimeOffset.Now;
        activeGapAt ??= activeDegradedSince;
        if (activeVolume is not null) PersistActive(activeVolume, activeJournal);
        store.AddCoverageGap("active-set-unavailable", message, DateTimeOffset.Now);
        RequestScan();
    }

    void RecordActiveGap(bool force)
    {
        if (activeDegradedSince is null || activeGapAt is null)
            return;
        var now = DateTimeOffset.Now;
        if (!force && now - activeGapAt < TimeSpan.FromMinutes(1))
            return;
        store.AddCoverageGap("active-set-unavailable", "Open-writer tracking continuity remains degraded", activeGapAt.Value, now);
        activeGapAt = now;
    }

    internal void RestoreActive(string volume, ulong journal)
    {
        activeVolume = volume;
        activeJournal = journal;
        var path = store.DatabasePath + ".active.json";
        if (!File.Exists(path))
        {
            if (store.ReadCheckpoint()is not null)
                DegradeActive("Active writer state is missing for an existing checkpoint");
            return;
        }

        try
        {
            if (new FileInfo(path).Length > 256 * 1024)
                throw new InvalidDataException("Active set file exceeds bound");
            var json = File.ReadAllText(path);
            var state = JsonSerializer.Deserialize<ActiveState>(json) ?? throw new InvalidDataException("Invalid active set");
            if (string.IsNullOrWhiteSpace(state.VolumeId) || state.References is null ||
                state.References.Length + (state.FinalReads?.Length ?? 0) > ActiveFileTracker.Capacity ||
                state.DegradedSince > DateTimeOffset.Now || state.BootSession?.Length > 128)
                throw new InvalidDataException("Active set structure is invalid or exceeds bound");
            if (state.VolumeId == volume && state.JournalId == journal && state.FinalReads is not null)
                foreach (var reference in state.FinalReads)
                    activeFiles.TryTrack(reference, null, 0, finalRead: true);
            if (bootSession is not null && state.BootSession is not null && bootSession != state.BootSession)
            {
                if (state.DegradedSince is { } since)
                    store.AddCoverageGap("active-set-recovered", "Verified kernel boot-session change ended prior open-writer lifetime", since, DateTimeOffset.Now);
                // A full kernel session change retires the old writer set. Sleep/resume and
                // application restarts retain the same System-process creation timestamp.
                return;
            }

            if (state.VolumeId == volume && state.JournalId == journal)
            {
                foreach (var reference in state.References)
                    activeFiles.TryTrack(reference, null, 0);
                activeJson = json;
                activeDegradedSince = state.DegradedSince;
                activeGapAt = activeDegradedSince is null ? null : DateTimeOffset.Now;
                if (activeDegradedSince is not null)
                    store.AddCoverageGap("active-set-unavailable", "Open-writer continuity was already degraded before restart", DateTimeOffset.Now);
            }
            else
                DegradeActive("Active writer state volume or journal identity changed");
        }
        catch (Exception e)when (e is IOException or InvalidDataException or JsonException or UnauthorizedAccessException)
        {
            DegradeActive(e.Message);
        }
    }

    void PersistActive(string volume, ulong journal)
    {
        var json = JsonSerializer.Serialize(new ActiveState(volume, journal, activeFiles.References.Order().ToArray(),
            bootSession, activeDegradedSince, activeFiles.FinalReads.Order().ToArray()));
        if (json == activeJson)
            return;
        var path = store.DatabasePath + ".active.json";
        var temporary = path + ".tmp";
        using (var file = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
        {
            var bytes = System.Text.Encoding.UTF8.GetBytes(json);
            file.Write(bytes);
            file.Flush(true);
        }

        File.Move(temporary, path, true);
        activeJson = json;
    }

    void RefreshActiveFiles(UsnJournal journal, CancellationToken token, string? scanId = null, bool baseline = false)
        => RefreshActiveFiles(journal.VolumeId, id => observe(journal, id), token, scanId, baseline);

    internal void RefreshActiveFiles(string volumeId, Func<ulong, FileObservation> read, CancellationToken token,
        string? scanId = null, bool baseline = false, long? timestamp = null)
    {
        var now = timestamp ?? Stopwatch.GetTimestamp();
        if (lastActiveRefresh is { } previous && Stopwatch.GetElapsedTime(previous, now) < (options.JournalInterval ?? TimeSpan.FromSeconds(5)))
            return;
        lastActiveRefresh = now;

        var removed = false;
        var errors = new Dictionary<string, int>();
        var batch = new List<FileObservation>(options.BatchSize);
        foreach (var reference in activeFiles.SelectForRefresh(now))
        {
            token.ThrowIfCancellationRequested();
            if (Paused)
                break;
            long? allocatedBytes = null;
            try
            {
                var item = Scope(read(reference));
                if (item.Paths.Count == 0)
                {
                    activeFiles.Remove(reference);
                    removed = true;
                    continue;
                }

                batch.Add(item);
                allocatedBytes = item.AllocatedBytes;
            }
            catch (Exception exception)when (exception is Win32Exception or IOException or UnauthorizedAccessException)
            {
                CountFailure(exception, errors);
                // The FRN can disappear before FILE_DELETE arrives. Retire the polling
                // candidate only; the indexed allocation still requires deletion proof.
                if (exception is Win32Exception { NativeErrorCode: 2 or 3 } or FileNotFoundException or DirectoryNotFoundException)
                {
                    activeFiles.Remove(reference);
                    removed = true;
                }
                else
                    activeFiles.BackOff(reference, now);
                continue;
            }

            removed |= activeFiles.Refreshed(reference, allocatedBytes, now);
            if (batch.Count >= options.BatchSize)
            {
                store.ApplyBatch(batch, [], DateTimeOffset.Now, true, baseline: baseline, scanId: scanId);
                batch.Clear();
            }
        }

        if (batch.Count > 0)
            store.ApplyBatch(batch, [], DateTimeOffset.Now, true, baseline: baseline, scanId: scanId);
        store.RecordMetadataFailures(errors, DateTimeOffset.Now);
        if (removed)
            PersistActive(volumeId, activeJournal);
    }

    void CountFailure(Exception error, Dictionary<string, int> reasons)
    {
        failures++;
        // Free-form IO messages can contain a different path for every reference.
        var reason = error is Win32Exception win32
            ? $"Win32 {win32.NativeErrorCode}: {new Win32Exception(win32.NativeErrorCode).Message}"
            : $"{error.GetType().Name} (0x{error.HResult:X8})";
        reasons[reason] = reasons.GetValueOrDefault(reason) + 1;
    }

    static bool IsMissingReference(Exception error) =>
        error is Win32Exception { NativeErrorCode: 2 or 3 or 87 } or FileNotFoundException or DirectoryNotFoundException;

    long CatchUp(UsnJournal journal, JournalState state, long next, string? scanId, bool baseline, CancellationToken token)
    {
        var target = journal.Query().NextUsn;
        // One bounded page coalesces repeated changes; no wait-for-close, so active writers are refreshed each poll.
        while (next < target)
        {
            token.ThrowIfCancellationRequested();
            if (Paused)
                break;
            var page = journal.Read(next, state.JournalId);
            if (page.NextUsn <= next)
                break;
            ApplyJournalPage(page, journal.VolumeId, state.JournalId, id => observe(journal, id),
                record => CreationIsInScope(journal, record), scanId, baseline, token);
            next = page.NextUsn;
        }

        if (scanId is not null)
            store.ApplyBatch([], [], DateTimeOffset.Now, new JournalCheckpoint(journal.VolumeId, state.JournalId.ToString(), next));
        return next;
    }

    internal void ApplyJournalPage(JournalPage page, string volumeId, ulong journalId, Func<ulong, FileObservation> read,
        Func<UsnRecord, bool> creationInScope, string? scanId, bool baseline, CancellationToken token)
    {
        var observations = new List<FileObservation>();
        var deleted = new List<string>();
        var creationEvidence = new List<string>();
        var errors = new Dictionary<string, int>();
        var overflow = false;
        var now = Stopwatch.GetTimestamp();
        void RetryFinalRead(ulong reference, bool backOff = true)
        {
            if (activeFiles.TryTrack(reference, null, now, finalRead: true))
            {
                if (backOff) activeFiles.BackOff(reference, now);
            }
            else
                overflow = true;
        }
        foreach (var group in page.Records.GroupBy(r => r.FileReference))
        {
            token.ThrowIfCancellationRequested();
            var reason = group.Aggregate(0u, (value, r) => value | r.Reason);
            var closed = (group.Last().Reason & 0x80000000) != 0;
            if (!closed && activeFiles.Contains(group.Key))
                activeFiles.TryTrack(group.Key, null, now); // A new writer can reopen before a pending final read.
            // CLOSE summaries repeat previously accumulated FILE_CREATE flags. Only
            // a non-close creation record establishes fresh creation provenance.
            var hasCreation = group.Any(record => (record.Reason & 0x80000100) == 0x100 && creationInScope(record));
            if (hasCreation)
                creationEvidence.Add(NativeMetadata.Identity(volumeId, group.Key));
            FileObservation item;
            try
            {
                item = Scope(read(group.Key));
            }
            catch (Exception e) when (IsMissingReference(e))
            {
                if ((reason & 0x200) != 0)
                {
                    deleted.Add(NativeMetadata.Identity(volumeId, group.Key));
                    activeFiles.Remove(group.Key);
                }
                else if (closed && activeFiles.Contains(group.Key))
                {
                    CountFailure(e, errors);
                    if (e is Win32Exception { NativeErrorCode: 87 })
                        RetryFinalRead(group.Key);
                    else
                        activeFiles.Remove(group.Key);
                }
                continue;
            }
            catch (Exception exception)when (exception is Win32Exception or IOException or UnauthorizedAccessException)
            {
                if (exception is Win32Exception && options.FixtureScanRoot is not null && !hasCreation && !activeFiles.Contains(group.Key))
                    continue;
                CountFailure(exception, errors);
                if (closed)
                {
                    if (activeFiles.Contains(group.Key))
                        RetryFinalRead(group.Key);
                    else if (hasCreation && exception is IOException)
                        RetryFinalRead(group.Key, backOff: false);
                    continue;
                }
                // Retain a bounded retry candidate; an observation race is not deletion evidence.
                if (!activeFiles.TryTrack(group.Key, null, Stopwatch.GetTimestamp()))
                    overflow = true;
                continue;
            }
            if (item.Paths.Count == 0) continue;
            observations.Add(item);
            observed++;
            if (closed)
            {
                if (item.AllocatedBytes is null && !item.IsDirectory && (hasCreation || activeFiles.Contains(group.Key)))
                    RetryFinalRead(group.Key);
                else
                    activeFiles.Remove(group.Key);
            }
            else if (!activeFiles.TryTrack(group.Key, item.AllocatedBytes, Stopwatch.GetTimestamp()))
                overflow = true;
        }

        if (overflow)
        {
            store.AddCoverageGap("dirty-overflow", "Active writer set exceeded bound; scan requested", DateTimeOffset.Now);
            DegradeActive("Active writer set exceeded bound");
        }
        PersistActive(volumeId, journalId);
        var at = DateTimeOffset.Now;
        store.ApplyJournalBatch(observations, deleted, creationEvidence, at, new(volumeId, journalId.ToString(), page.NextUsn), baseline, scanId, errors);
    }

    bool CreationIsInScope(UsnJournal journal, UsnRecord record)
    {
        if (!HasScopeFilter)
            return true;
        // Proof-only rows must obey the same fixture boundary as readable observations.
        // Parent metadata can scope creation even when the new object's first read races.
        try
        {
            var parent = journal.Resolve(record.ParentReference);
            return parent.Paths.Any(path => IsMonitoredPath(Path.Combine(path, record.Name)));
        }
        catch (Exception exception) when (exception is Win32Exception or IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
