using System.Collections.Concurrent;
using System.IO;

namespace SharedQuickSearch;

/// <summary>一个路径现在能不能用：在、确实不在、共享盘没反应。</summary>
public enum PathStatus { Exists, Missing, Unreachable }

/// <summary>
/// 共享盘守卫：碰共享盘之前先在这里问一声“它还有反应吗”。
///
/// 为什么需要：NAS 重启、维修、断网时，Windows 对它的每一次访问（哪怕只是 File.Exists）都可能卡几十秒，而且没法取消。
/// 在界面线程上卡住，窗口就变成“未响应”；在线程池上卡住，搜索和本机缓存的缩略图也跟着排不上队。
///
/// 做法：
/// - 每次探测都在单独的后台线程上，调用方最多等指定的时间，绝不跟着卡。
/// - 同一个共享盘同时只有一个探测；15 秒内确认过有反应就不再问，正常使用时几乎没有额外开销。
/// - 没反应就标记为断开：之后的访问立刻返回，不再一个个去等。断开期间每 5 秒在后台看一次，恢复了触发 Recovered。
/// 不依赖 WPF，后端测试直接测。
/// </summary>
public static class ShareGuard
{
    public static readonly TimeSpan DefaultWait = TimeSpan.FromSeconds(4);
    private static readonly TimeSpan ConfirmedFor = TimeSpan.FromSeconds(15);
    private const int MaxPathChecks = 4;

    /// <summary>断开期间多久看一次（测试里会改小）。</summary>
    internal static TimeSpan RetryInterval { get; set; } = TimeSpan.FromSeconds(5);
    /// <summary>真正去访问的那一步（测试里换成假的）。</summary>
    internal static Func<string, PathStatus> Probe { get; set; } = ProbePath;

    private static readonly ConcurrentDictionary<string, Share> Shares = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>某个共享盘没反应了（参数：共享盘根目录）。在后台线程触发。</summary>
    public static event Action<string>? WentDown;
    /// <summary>断开的共享盘恢复了。在后台线程触发。</summary>
    public static event Action<string>? Recovered;

    private sealed class Share(string root)
    {
        public readonly string Root = root;
        public readonly object Sync = new();
        public string? Sample; // 最近一次要访问的路径
        public Task<bool>? Pending;
        public DateTime PendingSince;
        public DateTime ConfirmedAt;
        public bool Down;
        public bool Watching;
        public int PathChecks;
    }

    /// <summary>\\服务器\共享\… → \\服务器\共享；Z:\… → Z:\。认不出来返回 null（不管它）。</summary>
    public static string? RootOf(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        if (path.StartsWith(@"\\", StringComparison.Ordinal)) return path.StartsWith(@"\\?\", StringComparison.Ordinal) ? null : UncPaths.ShareRoot(path);
        return path.Length >= 2 && path[1] == ':' && char.IsLetter(path[0]) ? char.ToUpperInvariant(path[0]) + @":\" : null;
    }

    private static Share? For(string path)
    {
        if (RootOf(path) is not { } root) return null;
        var share = Shares.GetOrAdd(root, x => new Share(x));
        share.Sample = path;
        return share;
    }

    /// <summary>
    /// 已经知道它没反应（或者问了 1.5 秒还没回音）。不等待、不访问共享盘，界面线程可以直接用。
    /// </summary>
    public static bool IsDown(string path)
    {
        if (For(path) is not { } share) return false;
        lock (share.Sync)
            return share.Down || (share.Pending is not null && DateTime.UtcNow - share.PendingSince > TimeSpan.FromSeconds(1.5));
    }

    /// <summary>提前在后台问一声，不等结果（比如鼠标刚按下、可能要拖出时）。</summary>
    public static void Warm(string path)
    {
        if (For(path) is not { } share) return;
        lock (share.Sync)
            if (!share.Down && DateTime.UtcNow - share.ConfirmedAt > ConfirmedFor) StartProbe(share);
    }

    /// <summary>共享盘有没有反应。有反应马上返回 true；已知断开马上返回 false；不确定时最多等 wait。</summary>
    public static async Task<bool> EnsureReachableAsync(string path, TimeSpan? wait = null, CancellationToken cancellationToken = default)
    {
        if (For(path) is not { } share) return true;
        Task<bool> probe;
        lock (share.Sync)
        {
            if (share.Down) return false;
            if (DateTime.UtcNow - share.ConfirmedAt <= ConfirmedFor) return true;
            probe = StartProbe(share);
        }
        if (await Finished(probe, wait ?? DefaultWait, cancellationToken).ConfigureAwait(false)) return await probe.ConfigureAwait(false);
        MarkDown(share);
        return false;
    }

    /// <summary>文件 / 文件夹还在不在。最多等 wait，超时算共享盘没反应。</summary>
    public static async Task<PathStatus> CheckAsync(string path, TimeSpan wait, CancellationToken cancellationToken = default)
    {
        if (For(path) is not { } share) return await OnOwnThread(() => Probe(path)).ConfigureAwait(false);
        var deadline = DateTime.UtcNow + wait;
        // 用户主动点了打开：就算标记着断开也真的再问一次，说不定刚恢复
        Task<bool>? retry = null;
        lock (share.Sync) if (share.Down) retry = StartProbe(share);
        if (retry is not null)
        {
            if (!await Finished(retry, wait, cancellationToken).ConfigureAwait(false) || !await retry.ConfigureAwait(false)) return PathStatus.Unreachable;
        }
        else if (!await EnsureReachableAsync(path, wait, cancellationToken).ConfigureAwait(false)) return PathStatus.Unreachable;

        // 卡住的检查没法取消：同一个共享盘最多同时 4 个，不会越点越多
        if (Interlocked.Increment(ref share.PathChecks) > MaxPathChecks) { Interlocked.Decrement(ref share.PathChecks); return PathStatus.Unreachable; }
        var check = OnOwnThread(() =>
        {
            try { return Probe(path); }
            finally { Interlocked.Decrement(ref share.PathChecks); }
        });
        var left = deadline - DateTime.UtcNow;
        if (await Finished(check, left > TimeSpan.FromSeconds(1) ? left : TimeSpan.FromSeconds(1), cancellationToken).ConfigureAwait(false))
            return await check.ConfigureAwait(false);
        MarkDown(share);
        return PathStatus.Unreachable;
    }

    // 必须在 share.Sync 里调用
    private static Task<bool> StartProbe(Share share)
    {
        if (share.Pending is { } running) return running;
        share.PendingSince = DateTime.UtcNow;
        // 完成处理要拿同一把锁，所以会等这里把 Pending 设好
        return share.Pending = OnOwnThread(() =>
        {
            var alive = Alive(share.Root);
            // 闲置后第一次访问可能抖一下；也有的服务器不让看共享根目录、只让看下面的文件夹
            if (!alive) { Thread.Sleep(300); alive = Alive(share.Root) || (share.Sample is { } sample && Alive(sample)); }
            lock (share.Sync)
            {
                share.Pending = null;
                if (alive) share.ConfirmedAt = DateTime.UtcNow;
            }
            if (alive) MarkUp(share); else MarkDown(share);
            return alive;
        });
    }

    private static bool Alive(string root)
    {
        try { return Probe(root) == PathStatus.Exists; } catch { return false; }
    }

    private static void MarkUp(Share share)
    {
        lock (share.Sync)
        {
            if (!share.Down) return;
            share.Down = false;
        }
        Raise(Recovered, share.Root);
    }

    private static void MarkDown(Share share)
    {
        bool changed, watch;
        lock (share.Sync)
        {
            // 等超时的同时探测刚好成功了：以探测为准
            if (DateTime.UtcNow - share.ConfirmedAt < TimeSpan.FromSeconds(1) && share.PathChecks == 0) return;
            changed = !share.Down;
            share.Down = true;
            share.ConfirmedAt = DateTime.MinValue;
            watch = !share.Watching;
            share.Watching = true;
        }
        if (watch) _ = WatchAsync(share);
        if (changed) Raise(WentDown, share.Root);
    }

    private static async Task WatchAsync(Share share)
    {
        while (true)
        {
            await Task.Delay(RetryInterval).ConfigureAwait(false);
            lock (share.Sync)
            {
                if (!share.Down) { share.Watching = false; return; }
                StartProbe(share); // 上一个还卡着就继续等它，不再开新的
            }
        }
    }

    private static void Raise(Action<string>? handlers, string root)
    {
        if (handlers is null) return;
        foreach (var handler in handlers.GetInvocationList()) try { ((Action<string>)handler)(root); } catch { }
    }

    private static async Task<bool> Finished(Task task, TimeSpan wait, CancellationToken cancellationToken)
    {
        if (task.IsCompleted) return true;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var first = await Task.WhenAny(task, Task.Delay(wait, stop.Token)).ConfigureAwait(false);
        stop.Cancel();
        if (first == task) return true;
        cancellationToken.ThrowIfCancellationRequested();
        return false;
    }

    /// <summary>单独开一个线程跑：可能一卡几十秒的访问不能占线程池。sta：交给 Windows 打开文件时需要。</summary>
    public static Task<T> OnOwnThread<T>(Func<T> work, bool sta = false)
    {
        var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try { completion.TrySetResult(work()); }
            catch (Exception ex) { completion.TrySetException(ex); }
        }) { IsBackground = true, Name = "共享盘访问" };
        if (sta && OperatingSystem.IsWindows()) thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return completion.Task;
    }

    /// <summary>
    /// 同步看一眼路径在不在（会卡，只在后台线程用）。
    /// File.Exists 对“没有这个文件”和“网络断了”都返回 false，这里按错误类型分开；没权限也算在，交给 Windows 去提示。
    /// </summary>
    public static PathStatus ProbePath(string path)
    {
        try { File.GetAttributes(path); return PathStatus.Exists; }
        catch (UnauthorizedAccessException) { return PathStatus.Exists; }
        catch (FileNotFoundException) { return PathStatus.Missing; }
        catch (DirectoryNotFoundException) { return PathStatus.Missing; }
        catch (IOException) { return PathStatus.Unreachable; }
        catch { return PathStatus.Missing; } // 路径写法不合法
    }

    /// <summary>测试用：忘掉所有状态。</summary>
    internal static void Reset() => Shares.Clear();
}
