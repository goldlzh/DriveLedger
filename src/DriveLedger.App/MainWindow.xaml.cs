using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using DriveLedger.Core;
using DriveLedger.Windows;
using Forms = System.Windows.Forms;
namespace DriveLedger.App;

public partial class MainWindow : Window
{
    readonly Options options;
    readonly SemaphoreSlim refreshGate = new(1);
    readonly Forms.NotifyIcon tray;
    readonly DispatcherTimer timer;
    ReportSnapshot? report;
    (DateTimeOffset From, DateTimeOffset To)? requestedWindow;
    DiskCandle? selectedCandle;
    char currentDrive;
    string? displayedFolder;
    string? folder;
    bool exiting;
    int requestVersion;
    public MainWindow(Options options)
    {
        this.options = options;
        InitializeComponent();
        ReloadDrives(options.Drive);
        DriveSettingsButton.IsEnabled = options.FixtureRoot is null && Installer.CanConfigure(options.DataDir);
        FromDate.SelectedDate = DateTime.Today;
        ToDate.SelectedDate = DateTime.Today;
        tray = new Forms.NotifyIcon { Text = "C盘空间账本", Icon = System.Drawing.SystemIcons.Information, Visible = true };
        var menu = new Forms.ContextMenuStrip();
        menu.Items.Add("打开账本", null, (_, _) => Dispatcher.Invoke(Open));
        menu.Items.Add("退出查看器（采集服务继续）", null, (_, _) => Dispatcher.Invoke(() => { exiting = true; Close(); }));
        tray.ContextMenuStrip = menu;
        tray.DoubleClick += (_, _) => Dispatcher.Invoke(Open);
        Closing += (_, e) =>
        {
            if (exiting) return;
            e.Cancel = true;
            Hide();
            requestVersion++;
            ClearReport();
        };
        timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(30) };
        Closed += (_, _) => { tray.Dispose(); timer.Stop(); };
        timer.Tick += async (_, _) => { if (IsVisible && refreshGate.CurrentCount > 0) await RefreshAsync(); };
        Loaded += async (_, _) => { timer.Start(); await RefreshAsync(); };
    }
    internal void Open()
    {
        var reload = IsLoaded && !IsVisible;
        Show();
        WindowState = WindowState.Normal;
        Activate();
        if (reload) _ = RefreshAsync();
    }
    async Task RefreshAsync(bool sourcesOnly = false)
    {
        var version = ++requestVersion;
        var from = new DateTimeOffset(FromDate.SelectedDate ?? DateTime.Today);
        var to = new DateTimeOffset((ToDate.SelectedDate ?? DateTime.Today).AddDays(1).AddTicks(-1));
        if (from > to) { StatusText.Text = "起始日期不能晚于结束日期。"; return; }
        if (requestedWindow != (from, to)) selectedCandle = null;
        requestedWindow = (from, to);
        var selectedFolder = folder;
        var drive = currentDrive;
        var source = selectedCandle;
        var loadFiles = Sources.SelectedIndex == 1;
        await refreshGate.WaitAsync();
        try
        {
            if (version != requestVersion) return;
            var existing = sourcesOnly && report is { } current && current.From == from && current.To == to ? current : null;
            var previousStatus = StatusText.Text;
            StatusText.Text = existing is null ? "正在读取统计…" : "正在读取变化来源…";
            var next = await Task.Run(() =>
            {
                if (existing is null)
                    return Viewer.ReadDashboard(options.DataDir, from, to, selectedFolder, loadFiles, source, drive);
                var scopedFrom = source?.Start ?? (existing.DiskDeltaBytes.HasValue ? existing.FirstObservation!.At : from);
                var scopedTo = source?.End ?? (existing.DiskDeltaBytes.HasValue ? existing.LastObservation!.At : to);
                var scoped = Viewer.ReadSources(options.DataDir, scopedFrom, scopedTo, selectedFolder, loadFiles, drive);
                return scoped is null ? null : existing with
                {
                    Folders = scoped.Folders,
                    Files = scoped.Files,
                    FileDetailsComplete = existing.FileDetailsAvailableFrom is not { } cutoff || scopedFrom >= cutoff
                };
            });
            if (version != requestVersion) return;
            if (next is null)
            {
                DiskTotal.Text = FileTotal.Text = UnknownTotal.Text = "未知";
                GrossTotal.Text = "等待采集";
                StatusText.Text = $"{drive}: 尚无账本。请确认后台服务已经启动，首次启用新盘时需要建立索引。";
                WindowText.Text = "数据目录 " + options.DataDir;
                ClearReport();
                return;
            }
            var rows = await Task.Run(() => (
                Folders: next.Folders.Select(f => new FolderRow(f.Path, f.NetBytes, f.AddedBytes, f.ReleasedBytes, f.MigratedInBytes, f.MigratedOutBytes)).ToArray(),
                Files: next.Files.Select(f => new FileRow(f, f.Path ?? f.OldPath ?? "路径未解析（已计入总账）", Viewer.Kind(f.Kind), Bytes(f.AddedBytes), Bytes(f.ReleasedBytes), Time(f.At), Time(f.PreviousObservedAt))).ToArray(),
                Candles: existing is not null ? candles : DiskTrend.Build(next.Samples, DiskTrend.IntervalFor(to - from))));
            if (version != requestVersion) return;
            report = next with { Samples = [] };
            candles = rows.Candles;
            displayedFolder = selectedFolder;
            displayedSource = source;
            Apply(next, rows.Folders, rows.Files, loadFiles);
            if (existing is not null)
            {
                StatusText.Text = previousStatus;
                return;
            }
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(1));
            try
            {
                var live = await ControlPipeClient.SendAsync(ControlCommand.Status, deadline.Token, VolumeSettings.PipeName(options, drive));
                if (version == requestVersion) StatusText.Text += live.Success ? " · 通信正常" : " · 服务拒绝请求：" + live.Error;
            }
            catch (Exception e) when (e is IOException or OperationCanceledException or UnauthorizedAccessException)
            {
                if (version == requestVersion) StatusText.Text += " · 后台服务未连接，当前显示已保存历史。";
            }
        }
        catch (Exception e) { if (version == requestVersion) StatusText.Text = "读取失败：" + e.Message; }
        finally { refreshGate.Release(); }
    }
    static string Bytes(long? n) => n.HasValue ? Accounting.DisplayBytes(n.Value) : "未知";
    static string Time(DateTimeOffset? at) => at?.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss zzz") ?? "未知";
    void ClearReport()
    {
        report = null;
        candles = [];
        Folders.ItemsSource = Files.ItemsSource = null;
        FileInfo.Clear();
        Coverage.Clear();
        Trend.Children.Clear();
    }
    void Apply(ReportSnapshot r, FolderRow[] folderRows, FileRow[] fileRows, bool loadFiles)
    {
        DiskTotal.Text = Bytes(r.DiskDeltaBytes); FileTotal.Text = Bytes(r.NetBytes); UnknownTotal.Text = Bytes(r.UnattributedBytes);
        GrossTotal.Text = Bytes(r.AddedBytes) + " / " + Bytes(r.ReleasedBytes);
        StatusText.Text = $"{r.Status.State} · 基准{(r.Status.BaselineReady ? "已就绪" : "未完成")} · 已观察 {r.Status.FilesObserved:N0} · 访问失败 {r.Status.AccessFailures:N0} · 状态更新 {Time(r.Status.UpdatedAt)}";
        if (r.Status.State == "降级运行") StatusText.Foreground = Brushes.DarkRed;
        else StatusText.Foreground = Brushes.DarkSlateGray;
        WindowText.Text = $"实际比较：{Time(r.FirstObservation?.At)} → {Time(r.LastObservation?.At)}。" + (r.DiskDeltaBytes is null ? "有效磁盘样本不足或卷身份不同，磁盘变化未知。" : "正数为多占用，负数为释放。") + "\n" + Explain(r.Status.Message);
        Folders.ItemsSource = folderRows;
        ParentFolder.IsEnabled = displayedFolder is not null;
        FolderText.Text = (displayedFolder ?? Accounting.DriveRoot(currentDrive)) + $" · {r.Folders.Count:N0} 个直属子目录。双击下钻，子目录数字已含其内部变化。";
        Files.ItemsSource = fileRows;
        FileInfo.Clear();
        DetailText.Text = loadFiles
            ? $"当前目录直属文件 · 已加载 {r.Files.Count:N0} 条，按增减与迁移量显示前 {MonitorStore.DashboardFileLimit:N0} 条。"
                + (r.FileDetailsComplete ? "" : $"明细保留起点 {Time(r.FileDetailsAvailableFrom)}。")
            : "打开文件变化明细后加载当前目录的直属文件。";
        Coverage.Text = "采集状态：" + r.Status.State + "\n" + Explain(r.Status.Message) + "\n\n" + string.Join("\n\n", r.CoverageNotes.Select(n => $"{Time(n.Start)} → {Time(n.End)}\n{CoverageName(n.Code)}：{Explain(n.Message)}"));
        SourceHeading.Text = displayedSource is { } candle
            ? $"变化来源 · {candle.Start.ToLocalTime():MM-dd HH:mm} – {candle.End.ToLocalTime():MM-dd HH:mm}"
            : "变化来源 · 整个查询区间";
        WholeRange.IsEnabled = displayedSource is not null;
        DrawTrend();
    }
    static string Explain(string? message)
    {
        if (message?.Contains("active-set continuity degraded", StringComparison.Ordinal) == true)
            return "活动文件跟踪连续性中断：部分此前已打开的写入文件无法保证完整跟踪。手动核对不能消除此历史缺口。\n技术记录：" + message;
        return message ?? "";
    }
    static string CoverageName(string code) => code switch
    {
        "sample-gap" => "磁盘采样缺口", "observation-window" => "实际观测窗口", "baseline-incomplete" => "初始索引未完成",
        "volume-change" => "磁盘身份变化", "active-set" => "活动文件连续性缺失", "metadata-unavailable" => "元数据暂不可读",
        "creation-confirmed" => "创建证据补齐", "startup" => "采集停止后的重启区间", "paused" => "用户暂停区间",
        "journal-gap" => "变更日志连续性缺口", "journal-unavailable" => "变更日志不可用，依赖核对扫描",
        "incomplete-scan" => "核对扫描未完成，保留未见文件", "active-set-unavailable" => "活动文件跟踪记录缺失或损坏",
        "active-set-recovered" => "已证实新内核会话，活动文件跟踪恢复", "dirty-overflow" => "活动文件超过跟踪上限，覆盖降级",
        "creation-allocation-unavailable" => "有创建证据但分配大小未知", _ => code
    };
    async Task Send(ControlCommand command)
    {
        var label = command switch { ControlCommand.Pause => "暂停", ControlCommand.Resume => "恢复", ControlCommand.Rescan => "核对", _ => "控制" };
        var drive = currentDrive;
        StatusText.Text = $"正在发送 {drive}: 的{label}请求…";
        try
        {
            var result = await ControlPipeClient.SendAsync(command, pipeName: VolumeSettings.PipeName(options, drive));
            if (!result.Success) throw new IOException(result.Error);
            if (drive != currentDrive) return;
            await RefreshAsync();
            if (drive == currentDrive) StatusText.Text += " · " + label + "请求已接收，状态将在采集周期内更新。";
        }
        catch (Exception e) { MessageBox.Show("服务控制失败：" + e.Message + "\n请检查后台服务是否运行。", "C盘空间账本"); }
    }
    async void RefreshClick(object sender, RoutedEventArgs e) => await RefreshAsync();
    async void TodayClick(object sender, RoutedEventArgs e) { FromDate.SelectedDate = ToDate.SelectedDate = DateTime.Today; await RefreshAsync(); }
    async void WeekClick(object sender, RoutedEventArgs e) { FromDate.SelectedDate = DateTime.Today.AddDays(-6); ToDate.SelectedDate = DateTime.Today; await RefreshAsync(); }
    async void RootClick(object sender, RoutedEventArgs e) { folder = null; await RefreshAsync(sourcesOnly: true); }
    async void ParentClick(object sender, RoutedEventArgs e)
    {
        var parent = Accounting.Ancestors(folder).FirstOrDefault();
        folder = parent is { Length: > 3 } ? parent : null;
        await RefreshAsync(sourcesOnly: true);
    }
    async void DrillClick(object sender, MouseButtonEventArgs e) { if (Folders.SelectedItem is FolderRow row) { folder = row.Path; await RefreshAsync(sourcesOnly: true); } }
    async void SourceTabChanged(object sender, SelectionChangedEventArgs e)
    {
        if (IsLoaded && IsVisible && ReferenceEquals(sender, e.OriginalSource) && Sources.SelectedIndex == 1)
            await RefreshAsync(sourcesOnly: true);
    }
    async void WholeRangeClick(object sender, RoutedEventArgs e) { selectedCandle = null; await RefreshAsync(sourcesOnly: true); }
    async void PauseClick(object sender, RoutedEventArgs e) => await Send(ControlCommand.Pause);
    async void ResumeClick(object sender, RoutedEventArgs e) => await Send(ControlCommand.Resume);
    async void ScanClick(object sender, RoutedEventArgs e) => await Send(ControlCommand.Rescan);
    void TrendSizeChanged(object sender, SizeChangedEventArgs e) => DrawTrend();
    void FileSelected(object sender, SelectionChangedEventArgs e)
    {
        if (Files.SelectedItem is not FileRow row) return;
        var f = row.Source;
        FileInfo.Text = $"{row.Kind} · {row.Path}\n原路径：{f.OldPath ?? "无"} · 迁移：{Bytes(f.MigratedBytes)} · 当前分配：{Bytes(f.AllocatedBytes)} · 逻辑大小：{Bytes(f.LogicalBytes)}\n实际观测：{row.Previous} → {row.At} · 全部硬链接：{string.Join(" | ", f.Paths ?? [])}\n身份：{f.FileId}";
    }
    async void ExportClick(object sender, RoutedEventArgs e)
    {
        if (report is not { } current) { MessageBox.Show("尚无可导出的统计。", "C盘空间账本"); return; }
        var drive = currentDrive;
        var exportFrom = displayedSource?.Start ?? current.From;
        var exportTo = displayedSource?.End ?? current.To;
        var exportFolder = displayedFolder;
        var dialog = new Microsoft.Win32.SaveFileDialog { Filter = "CSV 文件|*.csv", FileName = $"{drive}盘空间账本.csv" };
        if (dialog.ShowDialog(this) != true) return;
        try
        {
            await Task.Run(() =>
            {
                var snapshot = Viewer.Read(options.DataDir, exportFrom, exportTo, exportFolder, drive)
                    ?? throw new IOException("账本数据库不可用。");
                using var writer = new StreamWriter(dialog.FileName, false, new UTF8Encoding(true));
                Viewer.Export(snapshot, writer);
            });
            MessageBox.Show("已导出所选时段和目录的全部查询明细。", "C盘空间账本");
        }
        catch (Exception error) { MessageBox.Show("导出失败：" + error.Message, "C盘空间账本"); }
    }
    sealed record FolderRow(string Path, long NetBytes, long AddedBytes, long ReleasedBytes, long InBytes, long OutBytes)
    {
        public string Net => Bytes(NetBytes);
        public string Added => Bytes(AddedBytes);
        public string Released => Bytes(ReleasedBytes);
        public string In => Bytes(InBytes);
        public string Out => Bytes(OutBytes);
    }
    sealed record FileRow(FileChange Source, string Path, string Kind, string Added, string Released, string At, string Previous)
    {
        public long AddedBytes => Source.AddedBytes;
        public long ReleasedBytes => Source.ReleasedBytes;
    }
}
