using System.Diagnostics;
using System.IO;
using System.Text.Json;

namespace SharedQuickSearch;

public sealed record IndexProgress(
    int ScannedCount,
    string CurrentPath,
    double? Percent,
    TimeSpan Elapsed,
    TimeSpan? EstimatedRemaining,
    double ItemsPerSecond);
/// <summary>文件夹预览：挑出来做拼图的几个文件，以及直接子项的数量。全部来自本机索引，不访问共享盘。</summary>
public sealed record FolderPreviewInfo(IReadOnlyList<FileEntry> Samples, int FileCount, int FolderCount, DateTime NewestUtc);

public sealed record IndexBuildResult(int EntryCount, int SkippedCount, IReadOnlyList<string> Errors, TimeSpan Elapsed, int ReusedDirectories = 0)
{
    /// <summary>这次没扫完整的索引目录（连不上、中途断开、突然变成空的）：要再补扫。</summary>
    public IReadOnlyCollection<string> IncompleteRoots { get; init; } = Array.Empty<string>();
}

/// <summary>一次搜索的完整结果：排好序的前 N 项、总命中数、各分类命中数、识别出的条件、耗时。</summary>
public sealed record SearchResponse(
    IReadOnlyList<FileEntry> Items,
    int TotalMatches,
    IReadOnlyDictionary<SearchCategory, int> CategoryCounts,
    ParsedQuery Query,
    TimeSpan Elapsed);

/// <summary>
/// 本机文件索引。
/// 并发模型：所有写操作（扫描提交、实时变更、排除规则）都经过同一把异步锁串行执行；
/// 扫描进行时到达的实时变更先记下来，扫描结果提交后再补上，不会丢也不会被覆盖。
/// 读（搜索）只拿不可变快照，不加锁、不等待。
/// 保存合并：变更后 30 秒内的多次修改只写一次文件；扫描完成立即写；退出前 FlushAsync。
/// </summary>
public sealed class FileIndexService : IDisposable
{
    private static readonly HashSet<string> BuiltInIgnoredFileNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "Thumbs.db",
        "ehthumbs.db",
        "desktop.ini",
        ".DS_Store"
    };

    private const int ParallelThreshold = 20_000;
    private const int PrefixCacheLimit = 80_000;
    // 每次保存都要重写整个索引（20 万条约 80 MB）：攒 30 秒写一次。退出前会写；万一断电，丢的这点变化下次校准会补上
    private static readonly TimeSpan SaveDelay = TimeSpan.FromSeconds(30);
    // 中文直接写，不转成 \uXXXX：文件更小，读写更快；旧版本照样读得出来
    private static readonly JsonSerializerOptions SaveOptions = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>预先算好的搜索字段，条目不变就一直复用，不重复做小写和拼音。</summary>
    private sealed class SearchRecord
    {
        public SearchRecord(FileEntry entry)
        {
            Entry = entry;
            Name = entry.Name.ToLowerInvariant();
            // 只拿根目录以下的相对路径参与匹配：所有文件共有的 \\192.0.2.17\共享素材库 前缀没有区分度，
            // 还会让输入单个数字时命中全部文件。
            var full = entry.FullPath;
            var root = entry.RootPath;
            var relative = root.Length > 0 && full.Length > root.Length && full.StartsWith(root, StringComparison.OrdinalIgnoreCase)
                ? full[root.Length..] : full;
            Path = relative.ToLowerInvariant();
            Compact = QueryParser.Compact(Name);
            var pinyin = Pinyin.Convert(entry.Name);
            PinyinFull = pinyin?.Full;
            PinyinInitials = pinyin?.Initials;
        }
        public FileEntry Entry { get; }
        public string Name { get; }
        public string Path { get; }
        public string Compact { get; }
        public string? PinyinFull { get; }
        public string? PinyinInitials { get; }
    }

    private sealed class Snapshot
    {
        public static readonly Snapshot Empty = new(new List<SearchRecord>());
        public Snapshot(List<SearchRecord> records)
        {
            Records = records;
            ByPath = new Dictionary<string, SearchRecord>(records.Count, StringComparer.OrdinalIgnoreCase);
            foreach (var record in records) ByPath[record.Entry.FullPath] = record;
            Children = new Lazy<Dictionary<string, List<FileEntry>>>(() =>
            {
                var map = new Dictionary<string, List<FileEntry>>(StringComparer.OrdinalIgnoreCase);
                foreach (var record in records)
                {
                    var parent = record.Entry.ParentPath;
                    if (string.IsNullOrEmpty(parent)) continue;
                    if (!map.TryGetValue(parent, out var list)) map[parent] = list = new List<FileEntry>();
                    list.Add(record.Entry);
                }
                return map;
            }, LazyThreadSafetyMode.ExecutionAndPublication);
        }
        public List<SearchRecord> Records { get; }
        public Dictionary<string, SearchRecord> ByPath { get; }

        /// <summary>父目录 → 直接子项。第一次用到时才建（20 万条约几十毫秒），之后同一个快照直接查。</summary>
        public Lazy<Dictionary<string, List<FileEntry>>> Children { get; }
    }

    private sealed record PrefixCache(Snapshot Snapshot, string TextKey, string?[] PinyinTerms, string? PinyinWhole, List<SearchRecord> Matches)
    {
        /// <summary>
        /// 继续往后输入时，新结果是不是一定在这份结果里。
        /// 例外：接着打的字让某一段开始能按拼音匹配（“14” → “14b”），会多出原来没有的结果，这时要从头搜。
        /// </summary>
        public bool Covers(Snapshot snapshot, ParsedQuery query, string?[] pinyinTerms, string? pinyinWhole)
        {
            if (!ReferenceEquals(Snapshot, snapshot) || !query.IsPureText || !query.TextKey.StartsWith(TextKey, StringComparison.Ordinal)) return false;
            if (pinyinWhole is not null && PinyinWhole is null) return false;
            for (var i = 0; i < PinyinTerms.Length && i < pinyinTerms.Length; i++)
                if (pinyinTerms[i] is not null && PinyinTerms[i] is null) return false;
            return true;
        }

        /// <summary>
        /// 只有一个有效字符时只比文件名，不比路径、拼音和去分隔符的写法，结果偏少，不能给后面的输入当范围：
        /// 以前先打 b 再打成 bdt，“白底图”就搜不到了。
        /// </summary>
        public static bool CanKeep(ParsedQuery query) => query.IsPureText && query.CompactText.Length >= 2;
    }

    private readonly string _indexPath;
    // 1.12 之前的索引文件：1.10 以前全角 ／ ＼ 被当成分隔符，旧文件里这类路径是错的，读进来时要迁移
    private readonly string? _legacyPath;
    // 1.9 之前全角 ／ ＼ 被当成路径分隔符：旧索引里这类文件的路径是错的，下一次校准要完整扫描
    private volatile bool _needsFullScan;
    /// <summary>载入时迁移了旧索引、去掉了一些条目：要尽快完整扫一遍补回来。</summary>
    public bool NeedsFullScan => _needsFullScan;
    /// <summary>最近一次完成的扫描是不是完整扫描（被迁移强制成完整的也算）。</summary>
    public bool LastRebuildWasFull { get; private set; }
    private readonly SemaphoreSlim _mutate = new(1, 1);
    private readonly SemaphoreSlim _saveGate = new(1, 1);
    private readonly HashSet<string> _deferred = new(StringComparer.OrdinalIgnoreCase);
    private readonly Timer _saveTimer;
    private volatile Snapshot _snapshot = Snapshot.Empty;
    private volatile PrefixCache? _prefixCache;
    private string[] _roots = Array.Empty<string>();
    private bool _rebuilding;
    private long _version;
    private long _savedVersion;

    public FileIndexService(string? indexPath = null, string? legacyPath = null)
    {
        _indexPath = indexPath ?? Path.Combine(SettingsStore.DataFolder, "file-index-v2.json");
        _legacyPath = indexPath is null ? Path.Combine(SettingsStore.DataFolder, "file-index-v1.json") : legacyPath;
        _saveTimer = new Timer(_ => _ = SaveIfDirtyAsync(), null, Timeout.Infinite, Timeout.Infinite);
    }

    public int Count => _snapshot.Records.Count;

    /// <summary>当前索引条目快照（后台缩略图预热用）。</summary>
    public IReadOnlyList<FileEntry> SnapshotEntries() => _snapshot.Records.Select(x => x.Entry).ToArray();

    /// <summary>
    /// 文件夹预览：先在这个文件夹里挑最近修改的图片 / 设计稿，不够再往下找几层子文件夹（最多 3 层、40 个文件夹）。
    /// 只查本机索引，不列共享盘目录。
    /// </summary>
    public FolderPreviewInfo FolderPreview(string folderPath, int sampleCount = 3)
    {
        var children = _snapshot.Children.Value;
        var key = PathRules.Normalize(folderPath);
        if (!children.TryGetValue(key, out var direct)) return new FolderPreviewInfo(Array.Empty<FileEntry>(), 0, 0, DateTime.MinValue);

        var files = 0;
        var folders = 0;
        var newest = DateTime.MinValue;
        foreach (var entry in direct)
        {
            if (entry.IsDirectory) folders++; else files++;
            if (entry.LastWriteUtc > newest) newest = entry.LastWriteUtc;
        }

        var samples = new List<FileEntry>(sampleCount);
        var queue = new Queue<(List<FileEntry> Items, int Depth)>();
        queue.Enqueue((direct, 0));
        var visited = 0;
        while (queue.Count > 0 && samples.Count < sampleCount && visited++ < 40)
        {
            var (items, depth) = queue.Dequeue();
            foreach (var entry in items.Where(x => !x.IsDirectory && FileTypes.HasVisualPreview(x.Extension)).OrderByDescending(x => x.LastWriteUtc))
            {
                samples.Add(entry);
                if (samples.Count >= sampleCount) break;
            }
            if (depth >= 3) continue;
            foreach (var sub in items.Where(x => x.IsDirectory).OrderByDescending(x => x.LastWriteUtc))
                if (children.TryGetValue(sub.FullPath, out var subItems)) queue.Enqueue((subItems, depth + 1));
        }
        return new FolderPreviewInfo(samples, files, folders, newest);
    }

    public bool TryGet(string path, out FileEntry? entry)
    {
        if (_snapshot.ByPath.TryGetValue(PathRules.Normalize(path), out var record)) { entry = record.Entry; return true; }
        entry = null;
        return false;
    }

    public void SetRoots(IEnumerable<string> roots) => _roots = PathRules.NormalizeDistinct(roots).OrderByDescending(x => x.Length).ToArray();

    // ================= 载入 / 保存 =================

    public async Task<int> LoadAsync(IReadOnlyCollection<string> exclusions)
    {
        try
        {
            // 新格式文件在就只读它；只有旧文件时才做一次迁移。保留旧文件供升级失败回退使用。
            // （以前每次启动都检查全角斜杠：文件名里本来就有 ／ 的用户会每次启动都重扫一遍）
            var legacy = !File.Exists(_indexPath) && _legacyPath is not null && File.Exists(_legacyPath);
            var source = legacy ? _legacyPath! : _indexPath;
            if (!File.Exists(source)) return 0;
            List<FileEntry> entries;
            await using (var stream = File.OpenRead(source))
                entries = await JsonSerializer.DeserializeAsync<List<FileEntry>>(stream) ?? new();

            var originalCount = entries.Count;
            if (legacy && entries.Any(x => x.Name.IndexOfAny(FullWidthSeparators) >= 0))
            {
                entries.RemoveAll(x => x.Name.IndexOfAny(FullWidthSeparators) >= 0);
                _needsFullScan = true;
            }
            var normalizedExclusions = PathRules.NormalizeDistinct(exclusions);
            var records = await Task.Run(() =>
            {
                var relist = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var kept = new List<SearchRecord>(entries.Count);
                foreach (var entry in entries)
                {
                    if (IsRootItself(entry)) continue;
                    if (PathRules.IsUnderAny(entry.FullPath, normalizedExclusions)) relist.Add(entry.ParentPath);
                    else if (!IsBuiltInIgnored(entry)) kept.Add(new SearchRecord(entry));
                }
                return ForgetListing(kept, relist);
            });
            await _mutate.WaitAsync();
            try { Publish(new Snapshot(records)); }
            finally { _mutate.Release(); }
            if (records.Count != originalCount || legacy) await SaveNowAsync(CancellationToken.None);
            return records.Count;
        }
        catch
        {
            _snapshot = Snapshot.Empty;
            return 0;
        }
    }

    /// <summary>
    /// 用同事共享的索引作为起点（只在本机还没有索引时）。按自己的排除规则过滤后直接可以搜，
    /// 调用方随后做一次快速校准，把共享索引之后的变化补上。返回导入的条数；本机已经有索引时返回 0。
    /// </summary>
    /// <param name="replace">现有索引没扫完整（只有实时监听捡到的零星文件）时，允许换掉它。</param>
    public async Task<int> ImportAsync(IReadOnlyList<FileEntry> entries, IReadOnlyCollection<string> exclusions, bool replace = false)
    {
        var normalizedExclusions = PathRules.NormalizeDistinct(exclusions);
        var records = await Task.Run(() =>
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var list = new List<SearchRecord>(entries.Count);
            foreach (var entry in entries)
            {
                entry.FullPath = PathRules.Normalize(entry.FullPath);
                entry.ParentPath = PathRules.Normalize(entry.ParentPath);
                entry.RootPath = PathRules.Normalize(entry.RootPath);
                if (entry.FullPath.Length == 0 || !seen.Add(entry.FullPath)) continue;
                if (PathRules.IsUnderAny(entry.FullPath, normalizedExclusions) || IsBuiltInIgnored(entry) || IsRootItself(entry)) continue;
                list.Add(new SearchRecord(entry));
            }
            return list;
        }).ConfigureAwait(false);
        await _mutate.WaitAsync().ConfigureAwait(false);
        try
        {
            if ((_snapshot.Records.Count > 0 && (!replace || _snapshot.Records.Count >= records.Count)) || _rebuilding) return 0; // 已经有了 / 正在扫：不覆盖
            Publish(new Snapshot(records));
        }
        finally { _mutate.Release(); }
        await SaveNowAsync(CancellationToken.None).ConfigureAwait(false);
        return records.Count;
    }

    /// <summary>退出前调用：把还没落盘的变更写掉。</summary>
    public Task FlushAsync() => Task.Run(SaveIfDirtyAsync);

    private void Publish(Snapshot snapshot)
    {
        _snapshot = snapshot;
        _prefixCache = null;
        Interlocked.Increment(ref _version);
    }

    private int _saveScheduled;

    /// <summary>已经排了一次就不再往后推：共享盘上一直有变化时，也保证每 30 秒能存一次。</summary>
    private void ScheduleSave()
    {
        if (Interlocked.Exchange(ref _saveScheduled, 1) == 0) _saveTimer.Change(SaveDelay, Timeout.InfiniteTimeSpan);
    }

    private async Task SaveIfDirtyAsync()
    {
        Volatile.Write(ref _saveScheduled, 0);
        if (Interlocked.Read(ref _version) == Interlocked.Read(ref _savedVersion)) return;
        try { await SaveNowAsync(CancellationToken.None).ConfigureAwait(false); } catch { ScheduleSave(); }
    }

    private async Task SaveNowAsync(CancellationToken cancellationToken)
    {
        await _saveGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var version = Interlocked.Read(ref _version);
            var entries = _snapshot.Records.Select(x => x.Entry).ToList();
            Directory.CreateDirectory(Path.GetDirectoryName(_indexPath) ?? SettingsStore.DataFolder);
            var temporaryPath = _indexPath + ".tmp";
            await using (var stream = new FileStream(temporaryPath, FileMode.Create, FileAccess.Write, FileShare.None, 64 * 1024, true))
            {
                await JsonSerializer.SerializeAsync(stream, entries, SaveOptions, cancellationToken).ConfigureAwait(false);
            }
            File.Move(temporaryPath, _indexPath, true);
            Interlocked.Exchange(ref _savedVersion, version);
        }
        finally { _saveGate.Release(); }
    }

    // ================= 扫描 =================

    /// <param name="quick">
    /// 快速校准：目录修改时间和上次一样就直接沿用上次的子项，不再列目录内容。
    /// 新增、删除、改名都会改变所在目录的修改时间，所以能发现；只有“原地覆盖保存”不会，那部分由实时监听负责。
    /// 手动“刷新索引”用完整扫描（quick = false）。
    /// </param>
    private static readonly char[] FullWidthSeparators = { '／', '＼' };

    public async Task<IndexBuildResult> RebuildAsync(
        IReadOnlyCollection<string> roots,
        IReadOnlyCollection<string> exclusions,
        IProgress<IndexProgress>? progress,
        CancellationToken cancellationToken,
        bool quick = false)
    {
        if (_needsFullScan) quick = false;
        var started = DateTime.UtcNow;
        var normalizedRoots = PathRules.NormalizeDistinct(roots);
        var normalizedExclusions = PathRules.NormalizeDistinct(exclusions);
        SetRoots(normalizedRoots);

        await _mutate.WaitAsync(cancellationToken);
        _rebuilding = true;
        _mutate.Release();

        var previous = _snapshot;
        var entries = new List<FileEntry>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var errors = new List<string>();
        var failedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        // 这次扫描里每个文件夹的 (列出内容时的修改时间, 当前修改时间)，提交前统一写进记录
        var listings = new Dictionary<string, (DateTime Listed, DateTime Modified)>(StringComparer.OrdinalIgnoreCase);
        var incomplete = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var skipped = 0;
        var scanned = 0;
        var reused = 0;
        var processedDirectories = 0;
        var lastReportUtc = DateTime.MinValue;

        try
        {
            progress?.Report(new IndexProgress(0, "正在连接索引目录…", null, TimeSpan.Zero, null, 0));

            await Task.Run(() =>
            {
                // 快速校准要用：上次每个目录下有哪些子项
                Dictionary<string, List<FileEntry>>? childrenByParent = null;
                if (quick && previous.Records.Count > 0)
                {
                    childrenByParent = new Dictionary<string, List<FileEntry>>(StringComparer.OrdinalIgnoreCase);
                    foreach (var record in previous.Records)
                    {
                        var parent = PathRules.Normalize(record.Entry.ParentPath);
                        if (!childrenByParent.TryGetValue(parent, out var list)) childrenByParent[parent] = list = new List<FileEntry>();
                        list.Add(record.Entry);
                    }
                }

                foreach (var root in normalizedRoots)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (PathRules.IsUnderAny(root, normalizedExclusions)) { skipped++; continue; }
                    if (!Directory.Exists(root))
                    {
                        errors.Add($"无法访问：{root}");
                        failedPaths.Add(root);
                        incomplete.Add(root);
                        continue;
                    }

                    var beforeRoot = entries.Count;
                    var pending = new Stack<string>();
                    pending.Push(root);
                    while (pending.Count > 0)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        var current = pending.Pop();
                        if (PathRules.IsUnderAny(current, normalizedExclusions)) { skipped++; continue; }
                        processedDirectories++;

                        // 快速校准：目录没变，沿用上次的子项
                        if (childrenByParent is not null && !current.Equals(root, StringComparison.OrdinalIgnoreCase)
                            && previous.ByPath.TryGetValue(current, out var known) && known.Entry.IsDirectory
                            && childrenByParent.TryGetValue(current, out var children))
                        {
                            DateTime currentModified;
                            try { currentModified = Directory.GetLastWriteTimeUtc(current); } catch { currentModified = DateTime.MinValue; }
                            if (currentModified != DateTime.MinValue && currentModified == known.Entry.ListedUtc)
                            {
                                reused++;
                                var hidChild = false;
                                foreach (var child in children)
                                {
                                    if (PathRules.IsUnderAny(child.FullPath, normalizedExclusions)) { skipped++; hidChild = true; continue; }
                                    if (IsBuiltInIgnored(child)) { skipped++; continue; }
                                    if (seen.Add(child.FullPath)) entries.Add(child);
                                    if (child.IsDirectory) pending.Push(child.FullPath);
                                    scanned++;
                                }
                                listings[current] = (hidChild ? default : currentModified, currentModified);
                                ReportMaybe(current);
                                continue;
                            }
                        }

                        try
                        {
                            // 先记修改时间再列内容：列的过程中有变化，下次会发现时间对不上，重新列
                            DateTime modified;
                            try { modified = Directory.GetLastWriteTimeUtc(current); } catch { modified = DateTime.MinValue; }
                            var hidChild = false;
                            var options = new EnumerationOptions
                            {
                                RecurseSubdirectories = false,
                                // 子文件夹没权限就跳过；索引目录自己没权限必须报出来，不能当成“里面是空的”
                                IgnoreInaccessible = !current.Equals(root, StringComparison.OrdinalIgnoreCase),
                                ReturnSpecialDirectories = false,
                                AttributesToSkip = FileAttributes.ReparsePoint
                            };
                            foreach (var item in new DirectoryInfo(current).EnumerateFileSystemInfos("*", options))
                            {
                                cancellationToken.ThrowIfCancellationRequested();
                                var fullPath = PathRules.Normalize(item.FullName);
                                if (PathRules.IsUnderAny(fullPath, normalizedExclusions)) { skipped++; hidChild = true; continue; }
                                if (IsBuiltInIgnored(item)) { skipped++; continue; }
                                if (seen.Add(fullPath))
                                {
                                    long size = 0;
                                    if (item is FileInfo file) { try { size = file.Length; } catch { } }
                                    entries.Add(CreateEntry(item, root, size, TryGetModified(item)));
                                }
                                if (item is DirectoryInfo) pending.Push(fullPath);
                                scanned++;
                                if (scanned % 100 == 0) ReportMaybe(fullPath);
                            }
                            // 里面有被排除的东西：以后取消排除时修改时间不会变，所以不标记成“列全了”
                            listings[current] = (hidChild ? default : modified, modified);
                        }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
                        {
                            failedPaths.Add(current);
                            // 根目录都列不出来，或者扫到一半断线：这个目录没扫完。个别文件夹自己有问题不算
                            if (current.Equals(root, StringComparison.OrdinalIgnoreCase) || ShareGuard.ProbePath(root) != PathStatus.Exists) incomplete.Add(root);
                            if (errors.Count < 20) errors.Add($"跳过 {current}：{ex.Message}");
                        }
                        ReportMaybe(current);

                        void ReportMaybe(string path)
                        {
                            if (DateTime.UtcNow - lastReportUtc < TimeSpan.FromMilliseconds(400)) return;
                            progress?.Report(CreateProgress(scanned, processedDirectories, pending.Count, started, path));
                            lastReportUtc = DateTime.UtcNow;
                        }
                    }

                    // 上次有很多东西，这次一个都没有，又没报错：多半是服务器刚启动、共享还没挂好。保留上次的，等下再扫
                    if (entries.Count == beforeRoot && !failedPaths.Contains(root))
                    {
                        var own = new[] { root };
                        if (previous.Records.Where(x => PathRules.IsUnderAny(x.Entry.FullPath, own)).Skip(100).Any())
                        {
                            errors.Add($"{root} 现在是空的，先保留上次的索引");
                            failedPaths.Add(root);
                            incomplete.Add(root);
                        }
                    }
                }
            }, cancellationToken);

            // 访问失败的位置保留上次的记录，网络抖一下不会把索引清空
            if (failedPaths.Count > 0)
            {
                foreach (var record in previous.Records)
                {
                    var oldEntry = record.Entry;
                    if (PathRules.IsUnderAny(oldEntry.FullPath, normalizedExclusions) || IsBuiltInIgnored(oldEntry)) continue;
                    if (!failedPaths.Any(failed => PathRules.IsSameOrChild(oldEntry.FullPath, failed))) continue;
                    if (seen.Add(oldEntry.FullPath)) entries.Add(oldEntry);
                }
            }

            // 复用没变的搜索记录（不重算小写、拼音）
            var records = await Task.Run(() => entries.Select(entry => ApplyListing(entry, listings)).Select(entry =>
                previous.ByPath.TryGetValue(entry.FullPath, out var old) && ReferenceEquals(old.Entry, entry) ? old : new SearchRecord(entry)).ToList(), cancellationToken);

            await _mutate.WaitAsync(CancellationToken.None);
            try
            {
                Publish(new Snapshot(records));
                _rebuilding = false;
                // 扫描期间到达的实时变更，在新结果上补做一遍
                if (_deferred.Count > 0)
                {
                    var deferred = _deferred.ToArray();
                    _deferred.Clear();
                    await Task.Run(() => ApplyCore(deferred, normalizedExclusions), CancellationToken.None);
                }
            }
            finally { _mutate.Release(); }

            await SaveNowAsync(CancellationToken.None);
            var elapsed = DateTime.UtcNow - started;
            progress?.Report(new IndexProgress(Count, "索引完成", 100, elapsed, TimeSpan.Zero,
                elapsed.TotalSeconds <= 0 ? 0 : Count / elapsed.TotalSeconds));
            if (failedPaths.Count == 0) _needsFullScan = false;
            LastRebuildWasFull = !quick;
            return new IndexBuildResult(Count, skipped, errors, DateTime.UtcNow - started, reused) { IncompleteRoots = incomplete };
        }
        finally
        {
            if (_rebuilding)
            {
                // 取消或出错：放弃这次扫描，但扫描期间记下的实时变更要应用到旧索引上
                await _mutate.WaitAsync(CancellationToken.None);
                try
                {
                    _rebuilding = false;
                    if (_deferred.Count > 0)
                    {
                        var deferred = _deferred.ToArray();
                        _deferred.Clear();
                        if (ApplyCore(deferred, normalizedExclusions) > 0) ScheduleSave();
                    }
                }
                finally { _mutate.Release(); }
            }
        }
    }

    /// <summary>文件夹的列出时间变了就换一个新对象；没变的沿用原对象（搜索记录和缩略图都不用重来）。</summary>
    private static FileEntry ApplyListing(FileEntry entry, Dictionary<string, (DateTime Listed, DateTime Modified)> listings)
    {
        if (!entry.IsDirectory) return entry;
        var (listed, modified) = listings.TryGetValue(entry.FullPath, out var value) ? value : (default, entry.LastWriteUtc);
        if (modified == DateTime.MinValue) modified = entry.LastWriteUtc;
        return entry.ListedUtc == listed && entry.LastWriteUtc == modified ? entry : entry.WithListing(listed, modified);
    }

    /// <summary>这些文件夹下次快速校准时重新列一遍内容（刚从里面去掉过东西、或者有变化没能确认）。</summary>
    private static List<SearchRecord> ForgetListing(List<SearchRecord> records, HashSet<string> folders)
    {
        if (folders.Count == 0) return records;
        for (var i = 0; i < records.Count; i++)
        {
            var entry = records[i].Entry;
            if (entry.IsDirectory && entry.ListedUtc != default && folders.Contains(entry.FullPath))
                records[i] = new SearchRecord(entry.WithListing(default, entry.LastWriteUtc));
        }
        return records;
    }

    /// <summary>索引目录自己的那一条：约定不入库。旧版本实时监听会误收进来，载入、导入、换地址时去掉。</summary>
    private static bool IsRootItself(FileEntry entry) => entry.IsDirectory && entry.FullPath.Equals(entry.RootPath, StringComparison.OrdinalIgnoreCase);

    // ================= 换服务器地址 =================

    /// <summary>
    /// from 已经连不上时，用索引里记着的文件去 to 核对是不是同一份。索引里没有 from 的文件就没有证据。
    /// 会访问共享盘，只在后台线程调用。
    /// </summary>
    public Evidence LooksSame(string from, string to)
    {
        var folder = new[] { from };
        var files = _snapshot.Records.Select(x => x.Entry).Where(x => !x.IsDirectory && x.Size > 0 && PathRules.IsUnderAny(x.FullPath, folder)).ToList();
        var step = Math.Max(1, files.Count / 40);
        var samples = files.Where((_, i) => i % step == 0).Take(40).Select(x => new FileSample(x.FullPath[from.Length..], x.Size, x.LastWriteUtc)).ToList();
        return RootAddresses.Compare(samples, to);
    }

    /// <summary>
    /// 从旧版本升级时判断一个目录以前有没有完整扫过：有“列全过”的文件夹，或者条目够多。
    /// 实时监听捡来的零星文件两样都没有。判断错了也只是多扫一遍。
    /// </summary>
    public bool LooksScanned(string root)
    {
        var folder = new[] { root };
        var count = 0;
        foreach (var record in _snapshot.Records)
        {
            if (!PathRules.IsUnderAny(record.Entry.FullPath, folder)) continue;
            if (record.Entry.IsDirectory && record.Entry.ListedUtc != default) return true;
            if (++count >= 1000) return true;
        }
        return false;
    }

    /// <summary>索引里有没有这些目录（包括目录自己那一条）。</summary>
    public bool HasAnyUnder(IReadOnlyCollection<string> roots)
    {
        var folders = roots.ToArray();
        return _snapshot.Records.Any(record => PathRules.IsUnderAny(record.Entry.FullPath, folders));
    }

    /// <summary>
    /// 把索引里 from 下面的路径全部改成 to，不访问共享盘；同时按排除规则再过滤一遍，提交的快照里一定没有排除过的东西。
    /// 返回改了多少条；正在扫描时返回 0。
    /// </summary>
    public async Task<int> MoveRootAsync(string from, string to, IReadOnlyCollection<string>? exclusions = null)
    {
        var hidden = PathRules.NormalizeDistinct(exclusions ?? Array.Empty<string>());
        await _mutate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_rebuilding) return 0;
            var moved = 0;
            var records = await Task.Run(() =>
            {
                var folder = new[] { from };
                string Change(string path) => PathRules.IsUnderAny(path, folder) ? to + path[from.Length..] : path;
                // 以前两个地址都扫过的话，新地址下已经有一份：每个路径只留一条
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var relist = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var kept = new List<SearchRecord>(_snapshot.Records.Count);
                foreach (var record in _snapshot.Records)
                {
                    var current = record;
                    var entry = record.Entry;
                    if (PathRules.IsUnderAny(entry.FullPath, folder))
                    {
                        moved++;
                        if (entry.FullPath.Length == from.Length) continue; // 目录自己那一条
                        var copy = entry.WithListing(entry.ListedUtc, entry.LastWriteUtc);
                        copy.FullPath = Change(entry.FullPath);
                        copy.ParentPath = Change(entry.ParentPath);
                        copy.RootPath = Change(entry.RootPath);
                        copy.IsOffline = false;
                        entry = copy;
                        current = new SearchRecord(copy);
                    }
                    if (IsRootItself(entry)) continue;
                    if (PathRules.IsUnderAny(entry.FullPath, hidden)) relist.Add(entry.ParentPath);
                    else if (seen.Add(entry.FullPath)) kept.Add(current);
                }
                return ForgetListing(kept, relist);
            }).ConfigureAwait(false);
            if (moved == 0) return 0;
            Publish(new Snapshot(records));
            ScheduleSave();
            return moved;
        }
        finally { _mutate.Release(); }
    }

    // ================= 实时变更 =================

    public async Task<int> ApplyChangesAsync(IEnumerable<string> paths, IReadOnlyCollection<string> exclusions)
    {
        var normalized = paths.Select(PathRules.Normalize).Where(x => x.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (normalized.Length == 0) return 0;
        var normalizedExclusions = PathRules.NormalizeDistinct(exclusions);
        await _mutate.WaitAsync();
        try
        {
            if (_rebuilding)
            {
                foreach (var path in normalized) _deferred.Add(path);
                return 0;
            }
            var changed = await Task.Run(() => ApplyCore(normalized, normalizedExclusions));
            if (changed > 0) ScheduleSave();
            return changed;
        }
        finally { _mutate.Release(); }
    }

    /// <summary>在当前快照上应用一批路径变化，生成新快照。必须在 _mutate 内调用。</summary>
    private int ApplyCore(IReadOnlyCollection<string> paths, IReadOnlyList<string> exclusions)
    {
        var current = _snapshot;
        var map = new Dictionary<string, SearchRecord>(current.ByPath, StringComparer.OrdinalIgnoreCase);
        var removedPrefixes = new List<string>();
        var changed = 0;
        // 去掉过东西、或者没能确认的文件夹：下次快速校准重新列一遍，万一是共享盘闪断造成的误判也能补回来
        var relist = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var rootAlive = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        void Relist(string path)
        {
            var parent = map.TryGetValue(path, out var known) ? known.Entry.ParentPath : PathRules.Normalize(Path.GetDirectoryName(path) ?? "");
            if (parent.Length > 0) relist.Add(parent);
        }

        foreach (var path in paths)
        {
            if (PathRules.IsInIgnoredFolder(path)) continue;
            // 索引目录自己不入库，只收它里面的东西（里面一有变化，监听就会报它自己也变了）
            if (_roots.Contains(path, StringComparer.OrdinalIgnoreCase) && !_roots.Any(x => x.Length < path.Length && PathRules.IsSameOrChild(path, x))) continue;
            if (PathRules.IsUnderAny(path, exclusions))
            {
                Relist(path);
                if (map.Remove(path, out var gone)) { changed++; if (gone.Entry.IsDirectory) removedPrefixes.Add(path); }
                continue;
            }

            FileSystemInfo? info = null;
            try { info = Directory.Exists(path) ? new DirectoryInfo(path) : File.Exists(path) ? new FileInfo(path) : null; } catch { }
            if (info is null)
            {
                Relist(path);
                // 查不到不等于删了：共享盘断开时所有文件都“查不到”。根目录也连不上，或者报的是网络错误，就先留着
                var owner = RootFor(path);
                if (!rootAlive.TryGetValue(owner, out var alive))
                    rootAlive[owner] = alive = owner.Length == 0 || ShareGuard.ProbePath(owner) == PathStatus.Exists;
                if (!alive || ShareGuard.ProbePath(path) != PathStatus.Missing) continue;
                // 删除：文件 O(1)；目录记下前缀，最后一次扫描统一去掉子项
                if (map.Remove(path, out var gone)) { changed++; if (gone.Entry.IsDirectory) removedPrefixes.Add(path); }
                else removedPrefixes.Add(path);
                continue;
            }
            if (IsBuiltInIgnored(info))
            {
                if (map.Remove(path)) changed++;
                continue;
            }

            var root = RootFor(path);
            var wasKnown = map.TryGetValue(path, out var before);
            var entry = CreateEntry(info, root, info is FileInfo f ? TryGetLength(f) : 0, TryGetModified(info));
            // 只知道文件夹变了，没有重新列它：列出时间保持原来的，校准时会发现对不上
            if (before is { Entry.IsDirectory: true }) entry.ListedUtc = before.Entry.ListedUtc;
            map[path] = new SearchRecord(entry);
            changed++;

            if (info is DirectoryInfo && !wasKnown)
            {
                // 新出现的目录（例如整个文件夹拷进来）：把里面的内容一起收进来
                var pending = new Stack<string>();
                pending.Push(path);
                while (pending.Count > 0)
                {
                    var folder = pending.Pop();
                    try
                    {
                        foreach (var child in new DirectoryInfo(folder).EnumerateFileSystemInfos("*", new EnumerationOptions { RecurseSubdirectories = false, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint }))
                        {
                            var childPath = PathRules.Normalize(child.FullName);
                            if (PathRules.IsUnderAny(childPath, exclusions) || IsBuiltInIgnored(child)) continue;
                            map[childPath] = new SearchRecord(CreateEntry(child, root, child is FileInfo file ? TryGetLength(file) : 0, TryGetModified(child)));
                            changed++;
                            if (child is DirectoryInfo) pending.Push(childPath);
                        }
                    }
                    catch { }
                }
            }
        }

        if (removedPrefixes.Count > 0)
        {
            var prefixes = removedPrefixes.Select(x => x + PathRules.Separator).ToArray();
            var doomed = new List<string>();
            foreach (var key in map.Keys)
                foreach (var prefix in prefixes)
                    if (key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) { doomed.Add(key); break; }
            foreach (var key in doomed) map.Remove(key);
            changed += doomed.Count;
        }

        if (changed == 0 && !relist.Any(x => map.TryGetValue(x, out var folder) && folder.Entry.ListedUtc != default)) return 0;
        Publish(new Snapshot(ForgetListing(map.Values.ToList(), relist)));
        if (changed == 0) ScheduleSave();
        return changed;
    }

    private string RootFor(string path)
    {
        foreach (var root in _roots)
            if (PathRules.IsSameOrChild(path, root)) return root;
        return "";
    }

    public async Task<int> ApplyExclusionsAsync(IReadOnlyCollection<string> exclusions)
    {
        var normalized = PathRules.NormalizeDistinct(exclusions);
        await _mutate.WaitAsync();
        try
        {
            var current = _snapshot;
            var relist = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var filtered = new List<SearchRecord>(current.Records.Count);
            foreach (var record in current.Records)
            {
                if (PathRules.IsUnderAny(record.Entry.FullPath, normalized)) relist.Add(record.Entry.ParentPath);
                else if (!IsBuiltInIgnored(record.Entry)) filtered.Add(record);
            }
            ForgetListing(filtered, relist);
            var removed = current.Records.Count - filtered.Count;
            if (removed > 0)
            {
                Publish(new Snapshot(filtered));
                ScheduleSave();
            }
            return removed;
        }
        finally { _mutate.Release(); }
    }

    public void UpdateRootAvailability(IEnumerable<string> roots)
    {
        var states = PathRules.NormalizeDistinct(roots).ToDictionary(x => x, x => { try { return Directory.Exists(x); } catch { return false; } }, StringComparer.OrdinalIgnoreCase);
        var ordered = states.Keys.OrderByDescending(x => x.Length).ToArray();
        foreach (var record in _snapshot.Records)
        {
            var root = ordered.FirstOrDefault(x => PathRules.IsSameOrChild(record.Entry.FullPath, x));
            if (root is null) continue;
            record.Entry.RootPath = root;
            record.Entry.IsOffline = !states[root];
        }
    }

    // ================= 搜索 =================

    public IReadOnlyList<FileEntry> Search(string? query, SearchCategory category, int limit,
        SearchSort sort = SearchSort.Relevance, bool descending = false) =>
        SearchDetailed(query, category, limit, sort, descending).Items;

    public SearchResponse SearchDetailed(string? query, SearchCategory category, int limit,
        SearchSort sort = SearchSort.Relevance, bool descending = false)
    {
        var watch = Stopwatch.StartNew();
        var parsed = QueryParser.Parse(query);
        var snapshot = _snapshot;
        limit = Math.Clamp(limit, 20, 5000);
        var effectiveCategory = parsed.Category ?? category;

        if (parsed.IsEmpty)
        {
            var recent = snapshot.Records.Where(x => FileTypes.Matches(x.Entry, effectiveCategory)).Select(x => new Ranked(x.Entry, 0));
            var items = Sort(recent, sort == SearchSort.Relevance ? SearchSort.Modified : sort, sort == SearchSort.Relevance || descending)
                .Take(Math.Min(limit, 100)).Select(x => x.Entry).ToArray();
            return new SearchResponse(items, items.Length, EmptyCounts, parsed, watch.Elapsed);
        }

        // 纯文字、而且是在上一次的基础上继续输入：只在上一次的命中里筛（打字越多越快）
        var pinyinTerms = parsed.Terms.Select(t => { var c = QueryParser.Compact(t); return Pinyin.IsPinyinQuery(c) ? c : null; }).ToArray();
        var pinyinWhole = Pinyin.IsPinyinQuery(parsed.CompactText) ? parsed.CompactText : null;
        var cache = _prefixCache;
        var source = cache is not null && cache.Covers(snapshot, parsed, pinyinTerms, pinyinWhole) ? cache.Matches : snapshot.Records;
        List<SearchRecord> matches = source.Count >= ParallelThreshold
            ? source.AsParallel().Where(r => IsMatch(r, parsed, pinyinTerms, pinyinWhole)).ToList()
            : source.Where(r => IsMatch(r, parsed, pinyinTerms, pinyinWhole)).ToList();

        if (PrefixCache.CanKeep(parsed) && matches.Count <= PrefixCacheLimit)
            _prefixCache = new PrefixCache(snapshot, parsed.TextKey, pinyinTerms, pinyinWhole, matches);

        var counts = new Dictionary<SearchCategory, int>
        {
            [SearchCategory.All] = matches.Count,
            [SearchCategory.Images] = 0, [SearchCategory.Design] = 0, [SearchCategory.Documents] = 0,
            [SearchCategory.Videos] = 0, [SearchCategory.Folders] = 0
        };
        foreach (var record in matches)
        {
            var entry = record.Entry;
            if (entry.IsDirectory) { counts[SearchCategory.Folders]++; continue; }
            if (FileTypes.Images.Contains(entry.Extension)) counts[SearchCategory.Images]++;
            else if (FileTypes.Design.Contains(entry.Extension)) counts[SearchCategory.Design]++;
            if (FileTypes.Documents.Contains(entry.Extension)) counts[SearchCategory.Documents]++;
            if (FileTypes.Videos.Contains(entry.Extension)) counts[SearchCategory.Videos]++;
        }

        var joined = string.Join(' ', parsed.Terms);
        var ranked = matches
            .Where(x => FileTypes.Matches(x.Entry, effectiveCategory))
            .Select(x => new Ranked(x.Entry, Rank(x, parsed, joined)));
        var result = Sort(ranked, sort, descending).Take(limit).Select(x => x.Entry).ToArray();
        var total = effectiveCategory == SearchCategory.All ? matches.Count : counts[effectiveCategory];
        return new SearchResponse(result, total, counts, parsed, watch.Elapsed);
    }

    private static readonly IReadOnlyDictionary<SearchCategory, int> EmptyCounts = new Dictionary<SearchCategory, int>();

    private static bool IsMatch(SearchRecord r, ParsedQuery q, string?[] pinyinTerms, string? pinyinWhole)
    {
        var entry = r.Entry;
        foreach (var excluded in q.Excludes)
            if (r.Name.Contains(excluded, StringComparison.Ordinal) || (r.PinyinInitials?.Contains(excluded, StringComparison.Ordinal) ?? false)) return false;
        if (q.Extensions.Count > 0 && (entry.IsDirectory || !q.Extensions.Contains(entry.Extension))) return false;
        if (q.MinSize is { } min && (entry.IsDirectory || entry.Size < min)) return false;
        if (q.MaxSize is { } max && (entry.IsDirectory || entry.Size > max)) return false;
        if (q.ModifiedAfterUtc is { } after && entry.LastWriteUtc < after) return false;
        if (!q.HasText) return true;

        // 只输入一个字符时只看文件名：路径里到处都是单个数字和字母，匹配路径等于全部命中
        if (q.Terms.Count == 1 && q.Terms[0].Length == 1) return r.Name.Contains(q.Terms[0], StringComparison.Ordinal);

        var all = true;
        for (var i = 0; i < q.Terms.Count; i++)
        {
            var term = q.Terms[i];
            if (r.Name.Contains(term, StringComparison.Ordinal) || r.Path.Contains(term, StringComparison.Ordinal)) continue;
            if (pinyinTerms[i] is { } py && r.PinyinInitials is not null
                && (r.PinyinInitials.Contains(py, StringComparison.Ordinal) || r.PinyinFull!.Contains(py, StringComparison.Ordinal))) continue;
            all = false;
            break;
        }
        if (all) return true;

        // 整段去分隔符再比：14-5 能找到 SKU_14_5、14 5、145
        var compact = q.CompactText;
        if (compact.Length >= 2 && r.Compact.Contains(compact, StringComparison.Ordinal)) return true;
        if (pinyinWhole is not null && r.PinyinInitials is not null
            && (r.PinyinInitials.Contains(pinyinWhole, StringComparison.Ordinal) || r.PinyinFull!.Contains(pinyinWhole, StringComparison.Ordinal))) return true;
        return false;
    }

    private static int Rank(SearchRecord item, ParsedQuery q, string query)
    {
        if (!q.HasText) return 4;
        if (item.Name.Equals(query, StringComparison.Ordinal)) return 0;
        if (item.Name.StartsWith(query, StringComparison.Ordinal)) return 1;
        if (item.Name.Contains(query, StringComparison.Ordinal)) return 2;
        var inName = true;
        var inPath = true;
        foreach (var term in q.Terms)
        {
            if (item.Name.Contains(term, StringComparison.Ordinal)) continue;
            inName = false;
            if (!item.Path.Contains(term, StringComparison.Ordinal)) { inPath = false; break; }
        }
        if (inName) return 3;
        if (inPath) return 4;
        return 5; // 分隔符容错或拼音命中
    }

    private sealed record Ranked(FileEntry Entry, int Rank);

    private static IEnumerable<Ranked> Sort(IEnumerable<Ranked> source, SearchSort sort, bool descending)
    {
        IOrderedEnumerable<Ranked> ordered = sort switch
        {
            SearchSort.Name => descending ? source.OrderByDescending(x => x.Entry.Name, NaturalStringComparer.Current) : source.OrderBy(x => x.Entry.Name, NaturalStringComparer.Current),
            SearchSort.Modified => descending ? source.OrderByDescending(x => x.Entry.LastWriteUtc) : source.OrderBy(x => x.Entry.LastWriteUtc),
            SearchSort.Size => descending ? source.OrderByDescending(x => x.Entry.Size) : source.OrderBy(x => x.Entry.Size),
            SearchSort.Type => descending ? source.OrderByDescending(x => x.Entry.TypeLabel, StringComparer.CurrentCultureIgnoreCase) : source.OrderBy(x => x.Entry.TypeLabel, StringComparer.CurrentCultureIgnoreCase),
            SearchSort.Path => descending ? source.OrderByDescending(x => x.Entry.FullPath, StringComparer.CurrentCultureIgnoreCase) : source.OrderBy(x => x.Entry.FullPath, StringComparer.CurrentCultureIgnoreCase),
            _ => source.OrderBy(x => x.Rank).ThenBy(x => x.Entry.IsDirectory ? 0 : 1).ThenBy(x => x.Entry.Name.Length)
        };
        return ordered.ThenBy(x => x.Entry.Name, NaturalStringComparer.Current);
    }

    // ================= 工具 =================

    private static FileEntry CreateEntry(FileSystemInfo item, string root, long size, DateTime modified) => new()
    {
        Name = item.Name,
        FullPath = PathRules.Normalize(item.FullName),
        ParentPath = PathRules.Normalize(Path.GetDirectoryName(item.FullName) ?? root),
        Extension = item is DirectoryInfo ? "" : Path.GetExtension(item.Name),
        IsDirectory = item is DirectoryInfo,
        Size = size,
        LastWriteUtc = modified,
        CreatedUtc = TryGetCreated(item),
        RootPath = root
    };
    private static long TryGetLength(FileInfo file) { try { return file.Length; } catch { return 0; } }
    private static DateTime TryGetModified(FileSystemInfo info) { try { return info.LastWriteTimeUtc; } catch { return DateTime.MinValue; } }
    private static DateTime TryGetCreated(FileSystemInfo info) { try { return info.CreationTimeUtc; } catch { return DateTime.MinValue; } }
    private static bool IsBuiltInIgnored(FileSystemInfo info) =>
        (info is FileInfo && BuiltInIgnoredFileNames.Contains(info.Name)) || PathRules.IsInIgnoredFolder(info.FullName);
    private static bool IsBuiltInIgnored(FileEntry entry) =>
        (!entry.IsDirectory && BuiltInIgnoredFileNames.Contains(entry.Name)) || PathRules.IsInIgnoredFolder(entry.FullPath);

    private static IndexProgress CreateProgress(int scanned, int processedDirectories, int pendingDirectories, DateTime started, string currentPath)
    {
        var elapsed = DateTime.UtcNow - started;
        var rate = elapsed.TotalSeconds < 0.5 ? 0 : scanned / elapsed.TotalSeconds;
        if (processedDirectories < 2 || scanned < 20 || rate <= 0)
            return new IndexProgress(scanned, currentPath, null, elapsed, null, rate);
        var averageItemsPerDirectory = Math.Max(1, scanned / (double)processedDirectories);
        var estimatedRemainingItems = pendingDirectories * averageItemsPerDirectory;
        var estimatedTotal = scanned + estimatedRemainingItems;
        double? percent = estimatedTotal <= 0 ? null : Math.Clamp(scanned / estimatedTotal * 100, 1, 99);
        var remaining = TimeSpan.FromSeconds(Math.Clamp(estimatedRemainingItems / rate, 0, 24 * 60 * 60));
        return new IndexProgress(scanned, currentPath, percent, elapsed, remaining, rate);
    }

    public void Dispose()
    {
        _saveTimer.Dispose();
        // 在线程池上等，避免在界面线程上同步等待异步方法造成死锁
        try { Task.Run(SaveIfDirtyAsync).Wait(TimeSpan.FromSeconds(3)); } catch { }
    }
}
