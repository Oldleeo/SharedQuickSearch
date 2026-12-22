using System.Collections.Concurrent;
using System.IO;

namespace SharedQuickSearch;

/// <summary>
/// 实时监听共享盘变化，650ms 去抖后批量交给索引。
/// 缓冲区开到 64 KB（默认 8 KB，大批量拷贝时很容易溢出丢事件）；
/// 一旦溢出或网络断开，触发 NeedsReconcile，由主窗口安排一次快速校准补齐。
/// </summary>
public sealed class IndexMonitorService : IDisposable
{
    private readonly FileIndexService _index;
    private readonly List<FileSystemWatcher> _watchers = new();
    private readonly ConcurrentDictionary<string, byte> _changed = new(StringComparer.OrdinalIgnoreCase);
    private readonly System.Threading.Timer _debounce;
    private readonly object _gate = new();
    private readonly SemaphoreSlim _flushGate = new(1, 1);
    private IReadOnlyCollection<string> _exclusions = Array.Empty<string>();
    private readonly ConcurrentDictionary<string, string> _rootStates = new(StringComparer.OrdinalIgnoreCase);

    public event Action<int>? IndexChanged;
    /// <summary>监听丢了事件（缓冲溢出 / 网络中断），需要校准。参数是出问题的根目录。</summary>
    public event Action<string>? NeedsReconcile;
    public IReadOnlyDictionary<string, string> RootStates => _rootStates;

    public IndexMonitorService(FileIndexService index)
    {
        _index = index;
        _debounce = new System.Threading.Timer(_ => _ = FlushAsync(), null, Timeout.Infinite, Timeout.Infinite);
    }

    private int _generation;

    /// <summary>
    /// （重新）开始监听。可能卡很久（共享盘断开时），只在后台线程调用。
    /// 所有访问共享盘的步骤都在锁外面做：卡在这里时，Stop / 退出程序不用跟着等。
    /// 新的监听先开好再换下旧的，中间不留空档，不会漏掉这段时间的变化。
    /// </summary>
    public void Start(IEnumerable<string> roots, IReadOnlyCollection<string> exclusions)
    {
        int generation;
        lock (_gate) { generation = ++_generation; _exclusions = exclusions; }
        var watchers = new List<FileSystemWatcher>();
        var states = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var root in PathRules.NormalizeDistinct(roots))
        {
            if (Volatile.Read(ref _generation) != generation) break; // 又有人重新开始了，或者要退出了
            if (!Directory.Exists(root)) { states[root] = "离线（使用快照）"; continue; }
            FileSystemWatcher? watcher = null;
            try
            {
                watcher = new FileSystemWatcher(root)
                {
                    IncludeSubdirectories = true,
                    InternalBufferSize = 64 * 1024,
                    NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.Size | NotifyFilters.LastWrite
                };
                watcher.Created += OnChanged;
                watcher.Changed += OnChanged;
                watcher.Deleted += OnChanged;
                watcher.Renamed += (_, e) => { Queue(e.OldFullPath); Queue(e.FullPath); };
                var capturedRoot = root;
                watcher.Error += (_, _) =>
                {
                    _rootStates[capturedRoot] = "监听中断，等待校准";
                    NeedsReconcile?.Invoke(capturedRoot);
                };
                watcher.EnableRaisingEvents = true;
                watchers.Add(watcher);
                states[root] = "实时监听中";
            }
            catch
            {
                try { watcher?.Dispose(); } catch { }
                states[root] = "无法监听（使用定时校准）";
            }
        }
        List<FileSystemWatcher> retired;
        lock (_gate)
        {
            if (_generation != generation) retired = watchers;
            else
            {
                retired = _watchers.ToList();
                _watchers.Clear();
                _watchers.AddRange(watchers);
                _rootStates.Clear();
                foreach (var (root, state) in states) _rootStates[root] = state;
            }
        }
        Retire(retired);
    }

    private void OnChanged(object sender, FileSystemEventArgs e) => Queue(e.FullPath);

    private void Queue(string path)
    {
        // 全组缩略图缓存在共享盘上不停地写：这些变化不是素材变化，直接丢掉，也不触发防抖
        if (PathRules.IsInIgnoredFolder(path)) return;
        if (!PathRules.IsExcluded(path, _exclusions)) _changed[PathRules.Normalize(path)] = 0;
        _debounce.Change(650, Timeout.Infinite);
    }

    private async Task FlushAsync()
    {
        // 同一时间只跑一批；上一批没处理完时新来的变化留到下一批
        if (!await _flushGate.WaitAsync(0).ConfigureAwait(false)) { _debounce.Change(650, Timeout.Infinite); return; }
        try
        {
            var paths = _changed.Keys.ToArray();
            foreach (var path in paths) _changed.TryRemove(path, out _);
            if (paths.Length == 0) return;
            var changed = await _index.ApplyChangesAsync(paths, _exclusions).ConfigureAwait(false);
            if (changed > 0) IndexChanged?.Invoke(changed);
        }
        catch { }
        finally { _flushGate.Release(); }
    }

    /// <summary>停止监听。不等共享盘，界面线程可以直接调用。</summary>
    public void Stop()
    {
        List<FileSystemWatcher> retired;
        lock (_gate)
        {
            _generation++;
            retired = _watchers.ToList();
            _watchers.Clear();
            _rootStates.Clear();
        }
        Retire(retired);
    }

    /// <summary>关掉监听要关闭共享盘上的句柄，断线时也可能卡住：放到单独的线程上。</summary>
    private static void Retire(List<FileSystemWatcher> watchers)
    {
        if (watchers.Count == 0) return;
        _ = ShareGuard.OnOwnThread(() =>
        {
            foreach (var watcher in watchers) try { watcher.EnableRaisingEvents = false; watcher.Dispose(); } catch { }
            return true;
        });
    }

    public void Dispose()
    {
        Stop();
        _debounce.Dispose();
    }
}
