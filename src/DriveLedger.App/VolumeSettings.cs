using System;
using System.ComponentModel;
using System.IO;
using System.Linq;
using DriveLedger.Core;
using DriveLedger.Windows;

namespace DriveLedger.App;

internal static class VolumeSettings
{
    const string FileName = "monitored-drives.txt";

    internal static char ParseDrive(string value)
    {
        var label = value.Trim();
        if (label.Length is < 1 or > 3 || !char.IsAsciiLetter(label[0]) ||
            label[1..] is not ("" or ":" or @":\"))
            throw new ArgumentException("请使用盘符，例如 C 或 D:");
        return char.ToUpperInvariant(label[0]);
    }

    internal static char[] Parse(string value) =>
        value.Split(',').Select(ParseDrive).Distinct().Order().ToArray();

    internal static string DatabasePath(string directory, char drive)
    {
        var letter = Accounting.DriveRoot(drive)[0];
        return Path.Combine(directory, letter == 'C' ? "ledger.db" : $"ledger-{letter}.db");
    }

    internal static char[] Read(string directory)
    {
        try
        {
            using var stream = new FileStream(Path.Combine(directory, FileName), FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            if (stream.Length > 256) throw new IOException("监控盘设置文件过大。");
            using var reader = new StreamReader(stream);
            return Parse(reader.ReadToEnd());
        }
        catch (FileNotFoundException) { return ['C']; }
        catch (DirectoryNotFoundException) { return ['C']; }
    }

    internal static void Save(string directory, char[] drives)
    {
        var target = Path.Combine(directory, FileName);
        var stage = Path.Combine(directory, $".monitored-drives-{Guid.NewGuid():N}.tmp");
        try
        {
            using (var file = new FileStream(stage, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                var bytes = System.Text.Encoding.UTF8.GetBytes(string.Join(",", drives));
                file.Write(bytes);
                file.Flush(true);
            }
            File.Move(stage, target, overwrite: true);
        }
        finally
        {
            if (File.Exists(stage)) File.Delete(stage);
        }
    }

    internal static string PipeName(Options options, char drive) =>
        options.FixtureRoot is not null || drive == 'C' ? options.Pipe : $"{options.Pipe}.{drive}";

    internal static char[] Available() => DriveInfo.GetDrives()
        .Where(IsLocalNtfs).Select(info => info.Name[0]).Order().ToArray();

    internal static bool IsLocalNtfs(DriveInfo info)
    {
        try
        {
            return info.DriveType == DriveType.Fixed && info.IsReady &&
                string.Equals(info.DriveFormat, "NTFS", StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    internal static void Validate(char[] drives, char[] previous)
    {
        if (drives.Length == 0) throw new ArgumentException("请至少选择一个盘。");
        var ids = new System.Collections.Generic.HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var drive in drives)
        {
            var root = Accounting.DriveRoot(drive);
            if (!IsLocalNtfs(new DriveInfo(root)))
            {
                if (previous.Contains(drive)) continue;
                throw new ArgumentException($"{drive}: 必须是可用的本地固定 NTFS 卷。");
            }
            try
            {
                if (!ids.Add(NativeMetadata.VolumeId(root)))
                    throw new ArgumentException($"{drive}: 和另一个已选盘符指向同一个卷。");
            }
            catch (Win32Exception error)
            {
                throw new IOException($"无法读取 {drive}: 的卷标识。", error);
            }
        }
    }
}
