using System;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Security.Principal;
using System.ServiceProcess;
using System.Threading;
using System.Threading.Tasks;
using DriveLedger.Core;
using DriveLedger.Windows;
namespace DriveLedger.App;

public static class CollectionHost
{
    public static async Task RunAsync(Options options, CancellationToken cancellationToken)
    {
        if (!Directory.Exists(Path.GetPathRoot(options.DataDir))) throw new IOException("数据盘不可用；未改用 C 盘。");
        Directory.CreateDirectory(options.DataDir);
        if (options.FixtureRoot is not null)
        {
            await CollectDriveAsync(options, options.Drive, cancellationToken);
            return;
        }

        var drives = VolumeSettings.Read(options.DataDir);
        await Task.WhenAll(drives.Select(drive =>
            Task.Run(() => KeepCollectingAsync(options, drive, cancellationToken), cancellationToken)));
    }

    static async Task KeepCollectingAsync(Options options, char drive, CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            try
            {
                await CollectDriveAsync(options, drive, token);
            }
            catch (Exception error) when (error is IOException or Win32Exception or NotSupportedException or
                UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException)
            {
                // This drive's history and collector status remain independent of every other drive.
                System.Diagnostics.Trace.TraceError($"{drive}: {error.Message}");
            }
            if (!token.IsCancellationRequested)
                await Task.Delay(TimeSpan.FromSeconds(20), token);
        }
    }

    static async Task CollectDriveAsync(Options options, char drive, CancellationToken cancellationToken)
    {
        var volume = Accounting.DriveRoot(drive);
        var store = new MonitorStore(VolumeSettings.DatabasePath(options.DataDir, drive));
        store.Initialize();
        var sid = options.Sid ?? WindowsIdentity.GetCurrent().User!.Value;
        var excludeData = Accounting.IsWithin(options.DataDir, volume) ? options.DataDir : null;
        var collector = new Collector(store, new CollectorOptions(Volume: volume,
            SampleInterval: TimeSpan.FromSeconds(options.SampleSeconds), JournalInterval: TimeSpan.FromSeconds(options.PollSeconds),
            FixtureScanRoot: options.FixtureRoot, InstallAccountSid: sid, ExcludedRoot: excludeData));
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var collecting = collector.RunAsync(lifetime.Token);
        var pipe = new ControlPipeServer(collector, store, sid, VolumeSettings.PipeName(options, drive)).RunAsync(lifetime.Token);
        try
        {
            var first = await Task.WhenAny(collecting, pipe);
            if (!lifetime.IsCancellationRequested)
            {
                await first;
                throw new IOException("采集或通信任务意外结束");
            }
        }
        finally
        {
            lifetime.Cancel();
            try { await Task.WhenAll(collecting, pipe); }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        }
    }
}

public sealed class ServiceHost : ServiceBase
{
    readonly Options options;
    CancellationTokenSource? lifetime;
    Task? work;
    public ServiceHost(Options options)
    {
        this.options = options;
        ServiceName = "CDriveSpaceMonitor";
        CanStop = true;
        AutoLog = true;
    }
    protected override void OnStart(string[] args)
    {
        lifetime = new CancellationTokenSource();
        work = Task.Run(() => CollectionHost.RunAsync(options, lifetime.Token));
        _ = work.ContinueWith(t =>
        {
            if (t.IsFaulted)
            {
                ExitCode = 1;
                Stop();
            }
        }, TaskScheduler.Default);
    }
    protected override void OnStop()
    {
        lifetime?.Cancel();
        RequestAdditionalTime(30000);
        try { work?.GetAwaiter().GetResult(); }
        catch (OperationCanceledException) { }
        catch { ExitCode = 1; }
        lifetime?.Dispose();
    }
}
