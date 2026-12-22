using System.Collections.Specialized;
using System.Diagnostics;
using System.IO;
using System.Windows;

namespace SharedQuickSearch;

public static class FileActions
{
    /// <summary>共享盘多久没反应就不等了。界面一直能用，只是这次操作放弃。</summary>
    private static readonly TimeSpan OpenWait = TimeSpan.FromSeconds(10);
    private const string UnreachableMessage = "共享盘没有反应，可能在维修或断网，恢复后再试";

    /// <summary>
    /// 打开文件。检查和启动都在后台：共享盘断开时光是问一句“文件还在吗”就可能卡几十秒，
    /// 在界面线程上做，整个窗口会变成“未响应”。
    /// </summary>
    public static Task OpenAsync(FileEntry entry) => StartAsync(entry, () => new ProcessStartInfo(entry.FullPath) { UseShellExecute = true });

    /// <summary>打开所在位置并选中；文件夹就直接打开它。</summary>
    public static Task RevealAsync(FileEntry entry) => entry.IsDirectory
        ? OpenAsync(entry)
        : StartAsync(entry, () => new ProcessStartInfo("explorer.exe", $"/select,\"{entry.FullPath}\"") { UseShellExecute = true });

    private static async Task StartAsync(FileEntry entry, Func<ProcessStartInfo> create)
    {
        switch (await ShareGuard.CheckAsync(entry.FullPath, OpenWait))
        {
            case PathStatus.Unreachable: throw new IOException(UnreachableMessage);
            case PathStatus.Missing: throw new FileNotFoundException("文件可能已被移动或删除", entry.FullPath);
        }
        var launch = ShareGuard.OnOwnThread(() => { using var process = Process.Start(create()); return true; }, sta: true);
        // Windows 可能在这一步弹“选择打开方式”并一直等用户选：已经交给它了，不再等
        if (await Task.WhenAny(launch, Task.Delay(OpenWait)) == launch) await launch;
        else _ = launch.ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
    }

    public static void CopyItems(IEnumerable<FileEntry> entries)
    {
        // 不逐个检查是否存在：共享盘上每次检查都是一次网络往返，选得多会卡住界面。离线快照里的条目跳过。
        var paths = Reachable(entries).Select(x => x.FullPath).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (paths.Length == 0) throw new IOException(UnreachableMessage);
        using var step = Diagnostics.Step($"复制 {paths.Length} 个文件到剪贴板");
        var files = new StringCollection(); files.AddRange(paths); System.Windows.Clipboard.SetFileDropList(files);
    }

    /// <summary>去掉离线快照里的、和已知没反应的共享盘上的。只查内存里的状态，不访问共享盘。</summary>
    public static IReadOnlyList<FileEntry> Reachable(IEnumerable<FileEntry> entries) =>
        entries.Where(x => !x.IsOffline && !ShareGuard.IsDown(x.FullPath)).ToList();

    public static void CopyPaths(IEnumerable<FileEntry> entries) => System.Windows.Clipboard.SetText(string.Join(Environment.NewLine, entries.Select(x => x.FullPath)));
    public static void CopyNames(IEnumerable<FileEntry> entries) => System.Windows.Clipboard.SetText(string.Join(Environment.NewLine, entries.Select(x => x.Name)));
}
