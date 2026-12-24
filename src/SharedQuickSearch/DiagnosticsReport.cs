using System.Diagnostics;
using System.Diagnostics.Eventing.Reader;
using System.IO;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;

namespace SharedQuickSearch;

/// <summary>“复制诊断信息”的内容。所有检查都在后台、都有时间上限：共享盘断开时照样十几秒内出结果。</summary>
internal static class DiagnosticsReport
{
    public static string HangLog => Path.Combine(SettingsStore.DataFolder, "hang.log");

    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
    public static uint CurrentThreadId() => GetCurrentThreadId();

    /// <summary>界面线程是在忙着算，还是在等别人（共享盘、别的程序）。</summary>
    public static string DescribeThread(uint threadId)
    {
        (TimeSpan Cpu, string State) Read()
        {
            using var process = Process.GetCurrentProcess();
            foreach (ProcessThread thread in process.Threads)
                if (thread.Id == threadId)
                    return (thread.TotalProcessorTime, thread.ThreadState == System.Diagnostics.ThreadState.Wait ? "等待 " + thread.WaitReason : thread.ThreadState.ToString());
            return (TimeSpan.Zero, "?");
        }
        var first = Read();
        Thread.Sleep(500);
        var second = Read();
        var busy = (second.Cpu - first.Cpu).TotalMilliseconds / 5;
        return busy > 40 ? $"界面线程在忙（CPU {busy:F0}%）" : $"界面线程在等（{second.State}，CPU {busy:F0}%）";
    }

    public static async Task<string> BuildAsync(AppSettings settings, FileIndexService index, ThumbnailService thumbnails, IndexMonitorService monitor, string status)
    {
        var text = new StringBuilder();
        var roots = settings.IndexRoots.ToArray();
        var shares = Task.WhenAll(roots.Take(8).Select(CheckRootAsync));
        var events = Limited(ReadEventLog, TimeSpan.FromSeconds(8), "读取超时");

        void Line(string value) => text.Append(value).Append("\r\n");
        void Title(string value) { Line(""); Line($"【{value}】"); }
        void Try(Action action) { try { action(); } catch (Exception ex) { Line("读取失败：" + ex.GetType().Name); } }

        Line($"共享速搜诊断信息 · {DateTime.Now:yyyy-MM-dd HH:mm:ss zzz}");
        Line("（文件名、文件夹名和搜索内容已去掉；保留了服务器名和共享名）");

        Title("环境");
        Try(() =>
        {
            using var process = Process.GetCurrentProcess();
            ThreadPool.GetAvailableThreads(out var free, out _);
            ThreadPool.GetMaxThreads(out var max, out _);
            Line($"版本 {UpdateService.CurrentVersion} · {(UpdateService.IsRunningInstalledCopy() ? "安装版" : "便携版 / 其它位置")} · {(Setup.InstallerEngine.IsLocalPath(Environment.ProcessPath ?? "") ? "从本机运行" : "从网络位置运行")}");
            Line($"{RuntimeInformation.OSDescription} · {Environment.ProcessorCount} 核 · 内存共 {GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / 1024 / 1024 / 1024.0:F1} GB");
            Line($"已运行 {(DateTime.Now - process.StartTime).TotalMinutes:F0} 分钟 · 占用内存 {process.WorkingSet64 / 1024 / 1024} MB · 线程 {process.Threads.Count} · 句柄 {process.HandleCount}");
            Line($"线程池：在用 {max - free} · 排队 {ThreadPool.PendingWorkItemCount}");
            if (UpdateService.Instance is { } updates) Line("更新：" + Diagnostics.Mask(updates.StatusText));
        });

        Title("索引和设置");
        Try(() =>
        {
            Line($"索引 {index.Count:N0} 条 · 目录 {roots.Length} 个 · 排除 {settings.ExcludedPaths.Count} 个 · 状态：{Diagnostics.Mask(status)}");
            if (settings.ActiveAddresses.Count > 0) Line("自动换过地址，现在用：" + string.Join("、", settings.ActiveAddresses.Select(Diagnostics.Mask)));
            Line($"地址配对：已确认同一份 {settings.ConfirmedServers.Count} · 确认不同 {settings.DifferentServers.Count} · 待确认 {RootAddresses.PendingPairs(PathRules.NormalizeDistinct(roots), settings.ConfirmedServers, settings.DifferentServers).Count}");
            Line($"扫描完整的目录 {settings.ScannedRoots?.Count.ToString() ?? "未判断"} / {roots.Length} · 还欠完整扫描：{(settings.FullScanOwed ? "是" : "否")}");
            foreach (var (root, state) in monitor.RootStates) Line($"监听 {Diagnostics.Mask(root)}：{state}");
            Line($"全组缓存 {settings.TeamCacheMode}：{(thumbnails.Team is { } team ? team.State + " · " + team.Describe() : "未开启")}");
            Line($"预热 {OnOff(settings.ThumbnailPrefetch)} · 双击 Ctrl {OnOff(settings.DoubleCtrlSummon)} · 剪贴板预填 {OnOff(settings.ClipboardPrefill)} · 打开方式 {settings.LaunchMode}");
        });

        Title("缩略图");
        Try(() =>
        {
            var stats = thumbnails.GetStats();
            Line($"内存 {stats.Memory} · 本机 {stats.Disk} · 全组 {stats.Team} · Windows {stats.WindowsCache} · 内嵌 {stats.Embedded} · 生成 {stats.Generated} · 失败 {stats.Failed} · 平均 {stats.AverageMilliseconds:F0} ms");
            Line($"预热 {stats.PrefetchDone}/{stats.PrefetchTotal}{(stats.PrefetchRunning ? "（进行中）" : "")} · 视频 {VideoFrameExtractor.Describe()}");
        });

        Title("共享盘现在的反应");
        foreach (var result in await shares.ConfigureAwait(false)) Line(result);
        if (roots.Length == 0) Line("没有配置目录");

        Title("界面卡住的记录（最近 12 行）");
        Lines(Diagnostics.TailLines(HangLog, 12, 500));

        Title("Windows 记录的无响应 / 崩溃（30 天内）");
        Line(await events.ConfigureAwait(false));

        Title("最近的操作");
        Lines(Diagnostics.Notes(30));

        Title("程序错误（最后 15 行）");
        Lines(Diagnostics.TailLines(Path.Combine(SettingsStore.DataFolder, "error.log"), 15));

        Title("视频取帧失败（最后 6 行）");
        Lines(Diagnostics.TailLines(Path.Combine(SettingsStore.DataFolder, "video-frames.log"), 6));
        return text.ToString();

        void Lines(IReadOnlyList<string> lines)
        {
            if (lines.Count == 0) Line("没有");
            foreach (var line in lines) Line(line);
        }
    }

    private static string OnOff(bool value) => value ? "开" : "关";

    /// <summary>一个索引目录：服务器端口通不通、看一眼文件夹多久、列一下多久。分开量，才知道慢在哪一步。</summary>
    private static async Task<string> CheckRootAsync(string root)
    {
        var wait = TimeSpan.FromSeconds(8);
        var known = ShareGuard.IsDown(root) ? "已标记断开" : "未标记断开";
        var network = Limited(() =>
        {
            var unc = UncPaths.ToUnc(root);
            if (unc is null) return "本机目录";
            var host = unc.TrimStart('\\').Split('\\')[0];
            var watch = Stopwatch.StartNew();
            using var client = new TcpClient();
            try { client.Connect(host, 445); return $"服务器端口 445 通（{watch.ElapsedMilliseconds} ms）"; }
            catch (SocketException ex) { return $"服务器端口 445 不通（{ex.SocketErrorCode}，{watch.ElapsedMilliseconds} ms）"; }
        }, wait, "服务器端口 445 超过 8 秒没回应");
        var look = Limited(() =>
        {
            var watch = Stopwatch.StartNew();
            var result = ShareGuard.ProbePath(root);
            return $"查看 {result}（{watch.ElapsedMilliseconds} ms）";
        }, wait, "查看超过 8 秒没回应");
        var list = Limited(() =>
        {
            var watch = Stopwatch.StartNew();
            try { var count = Directory.EnumerateFileSystemEntries(root).Take(50).Count(); return $"列前 {count} 项（{watch.ElapsedMilliseconds} ms）"; }
            catch (Exception ex) { return $"列目录失败：{ex.GetType().Name} 0x{ex.HResult:X8}（{watch.ElapsedMilliseconds} ms）"; }
        }, wait, "列目录超过 8 秒没回应");
        return $"{Diagnostics.Mask(root)}：{await network.ConfigureAwait(false)} · {await look.ConfigureAwait(false)} · {await list.ConfigureAwait(false)} · {known}";
    }

    private static async Task<string> Limited(Func<string> work, TimeSpan wait, string timeout)
    {
        var task = ShareGuard.OnOwnThread(() => { try { return work(); } catch (Exception ex) { return "失败：" + ex.GetType().Name; } });
        return await Task.WhenAny(task, Task.Delay(wait)).ConfigureAwait(false) == task ? await task.ConfigureAwait(false) : timeout;
    }

    /// <summary>
    /// Windows 自己记的“应用程序无响应 / 崩溃”：装这个版本之前卡死过的也查得到。
    /// 只看共享速搜，外加资源管理器（它也跟着卡，说明是共享盘的问题）。
    /// </summary>
    private static string ReadEventLog()
    {
        const string filter = "*[System[(EventID=1000 or EventID=1002 or EventID=1026) and TimeCreated[timediff(@SystemTime) <= 2592000000]]]";
        using var reader = new EventLogReader(new EventLogQuery("Application", PathType.LogName, filter) { ReverseDirection = true });
        var lines = new List<string>();
        for (var i = 0; i < 1500 && lines.Count < 10; i++)
        {
            using var record = reader.ReadEvent();
            if (record is null) break;
            string At(int n) => record.Properties.Count > n ? record.Properties[n].Value?.ToString() ?? "" : "";
            var first = At(0);
            var ours = first.Contains("共享速搜", StringComparison.Ordinal);
            if (!ours && !(record.Id == 1002 && first.Equals("explorer.exe", StringComparison.OrdinalIgnoreCase))) continue;
            var detail = record.Id switch
            {
                1002 => $"无响应 · {first} {At(1)}",
                1000 => $"崩溃 · {first} {At(1)} · 模块 {At(3)} · 代码 {At(6)}",
                _ => "异常退出 · " + first.Replace("\r", " ").Replace("\n", " ")
            };
            detail = Diagnostics.Mask(detail);
            lines.Add($"[{record.TimeCreated:yyyy-MM-dd HH:mm:ss}] {(detail.Length > 700 ? detail[..700] + "…" : detail)}");
        }
        return lines.Count == 0 ? "没有" : string.Join("\r\n", lines);
    }
}
