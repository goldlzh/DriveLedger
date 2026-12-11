using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;

namespace DriveLedger.App;

public partial class MainWindow
{
    void ReloadDrives(char preferred)
    {
        var enabled = options.FixtureRoot is null ? VolumeSettings.Read(options.DataDir) : [options.Drive];
        DrivePicker.ItemsSource = enabled.Select(drive => $"{drive}:").ToArray();
        DrivePicker.SelectedItem = $"{(enabled.Contains(preferred) ? preferred : enabled[0])}:";
    }

    async void DriveChanged(object sender, SelectionChangedEventArgs e)
    {
        if (DrivePicker.SelectedItem is not string label || label[0] == currentDrive) return;
        currentDrive = label[0];
        requestVersion++;
        folder = displayedFolder = null;
        selectedCandle = displayedSource = null;
        ClearReport();
        ParentFolder.IsEnabled = WholeRange.IsEnabled = false;
        FolderText.Text = $"{label} 正在读取目录…";
        DiskTotal.Text = FileTotal.Text = UnknownTotal.Text = GrossTotal.Text = "—";
        if (IsLoaded) await RefreshAsync();
    }

    async void DriveSettingsClick(object sender, RoutedEventArgs e)
    {
        DriveSettingsButton.IsEnabled = false;
        try
        {
            var previous = VolumeSettings.Read(options.DataDir);
            var available = VolumeSettings.Available();
            var choices = previous.Union(available).Order().Select(drive => new CheckBox
            {
                Content = available.Contains(drive) ? $"{drive}:" : $"{drive}:（暂不可用）",
                Tag = drive,
                IsChecked = previous.Contains(drive),
                Margin = new Thickness(0, 7, 0, 7)
            }).ToArray();
            var list = new StackPanel();
            foreach (var choice in choices) list.Children.Add(choice);

            var save = new Button { Content = "保存", IsDefault = true, MinWidth = 75 };
            var cancel = new Button { Content = "取消", IsCancel = true, MinWidth = 75 };
            var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
            actions.Children.Add(cancel);
            actions.Children.Add(save);
            var layout = new DockPanel { Margin = new Thickness(18) };
            var description = new TextBlock
            {
                Text = "选择要同时监控的本地 NTFS 盘。保存会重启采集服务。",
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 0, 0, 12)
            };
            DockPanel.SetDock(description, Dock.Top);
            DockPanel.SetDock(actions, Dock.Bottom);
            layout.Children.Add(description);
            layout.Children.Add(actions);
            layout.Children.Add(new ScrollViewer { Content = list, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
            var dialog = new Window
            {
                Title = "监控盘设置", Owner = this, Content = layout, Width = 360, Height = 310,
                ResizeMode = ResizeMode.NoResize, WindowStartupLocation = WindowStartupLocation.CenterOwner,
                ShowInTaskbar = false
            };
            save.IsEnabled = choices.Any(choice => choice.IsChecked == true);
            foreach (var choice in choices)
                choice.Click += (_, _) => save.IsEnabled = choices.Any(item => item.IsChecked == true);
            save.Click += (_, _) => dialog.DialogResult = true;
            if (dialog.ShowDialog() != true) return;
            var selected = choices.Where(choice => choice.IsChecked == true).Select(choice => (char)choice.Tag).ToArray();
            if (previous.SequenceEqual(selected)) return;

            StatusText.Text = "正在保存监控盘设置…";
            await Task.Run(() => Installer.ConfigureDrives(selected));
            ReloadDrives(currentDrive);
            await RefreshAsync();
        }
        catch (Exception error) when (error is IOException or ArgumentException or UnauthorizedAccessException or
            InvalidOperationException or System.ComponentModel.Win32Exception or System.ServiceProcess.TimeoutException)
        {
            MessageBox.Show(this, error.Message, "监控盘设置", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            DriveSettingsButton.IsEnabled = true;
        }
    }
}
