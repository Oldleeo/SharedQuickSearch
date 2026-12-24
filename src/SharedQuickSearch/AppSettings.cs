using System.IO;
using System.Text.Json;

namespace SharedQuickSearch;

public sealed class AppSettings
{
    public List<string> IndexRoots { get; set; } = new();
    public List<string> ExcludedPaths { get; set; } = new();
    public int ResultLimit { get; set; } = 500;
    public double WindowWidth { get; set; } = 1380;
    public double WindowHeight { get; set; } = 820;
    public double PreviewWidth { get; set; } = 390;
    public bool AutoStart { get; set; }
    public string GlobalHotkey { get; set; } = "Ctrl+Alt+Space";
    public string ResultView { get; set; } = "LargeIcons";
    public string SortMode { get; set; } = "Relevance";
    public bool MinimizeToTray { get; set; } = true;
    public string Theme { get; set; } = "System";
    public bool PreviewVisible { get; set; } = true;
    public int UiRevision { get; set; }
    public bool ThumbnailPrefetch { get; set; } = true;
    public int ThumbnailCacheLimitMb { get; set; } = 2048;
    /// <summary>"Spotlight"：快捷键/打开软件只出现搜索条；"Window"：直接打开完整窗口。</summary>
    public string LaunchMode { get; set; } = "Spotlight";
    /// <summary>呼出时如果剪贴板里是一个 SKU，自动填进搜索框。只在本机读取，不上传。</summary>
    public bool ClipboardPrefill { get; set; } = true;
    public List<string> RecentQueries { get; set; } = new();
    public List<string> RecentFiles { get; set; } = new();
    /// <summary>首次引导（添加共享盘目录、排除文件夹、选项）是否完成。</summary>
    public bool OnboardingDone { get; set; }
    /// <summary>更新源：空 = GitHub Releases；也可以填自己服务器上 update.json 的 https 地址，或共享盘上的 update.json 路径。</summary>
    public string UpdateFeed { get; set; } = "";
    /// <summary>本机缩略图缓存放哪：空 = %LocalAppData%\Oldlee\共享速搜\thumbs；否则是选的文件夹下的“共享速搜缩略图”。</summary>
    public string ThumbnailCacheFolder { get; set; } = "";
    /// <summary>
    /// 全组共用缓存（缩略图 + 共享索引）：
    /// Auto（默认）= 自动在共享盘上找 .共享速搜缓存，没有就建一个；Manual = 用 TeamCacheFolder 指定的；Off = 不用。
    /// </summary>
    public string TeamCacheMode { get; set; } = TeamCacheModes.Auto;
    /// <summary>全组共用缓存的位置（共享盘上的 .共享速搜缓存）。Auto 模式下是上次自动找到的。</summary>
    public string TeamCacheFolder { get; set; } = "";
    /// <summary>双击 Ctrl 呼出（需要全局键盘钩子，默认关）。</summary>
    public bool DoubleCtrlSummon { get; set; }
    /// <summary>还欠一次完整扫描（用了同事的共享索引、或者迁移了旧索引）。完整扫描没出错地做完才清掉，中途退出下次启动接着做。</summary>
    public bool FullScanOwed { get; set; }
    /// <summary>
    /// 完整扫过一遍、没有中断的索引目录。不在这里面的都要自动补扫。
    /// 不能用“索引不是空的”来判断：扫描没做完时，实时监听也会零星收进来一些文件。null = 从旧版本升级，还没判断过。
    /// </summary>
    public List<string>? ScannedRoots { get; set; }
    /// <summary>把自己扫好的索引放进全组缓存给同事用。权限比别人大的电脑（老板、管理员）关掉。</summary>
    public bool PublishSharedIndex { get; set; } = true;
    /// <summary>同一个目录填了几个地址时，现在在用哪个。</summary>
    public List<string> ActiveAddresses { get; set; } = new();
    /// <summary>
    /// 确认过是同一份 / 确认不同的地址配对（RootAddresses.PairKey）。两边都没有的 = 待核对。
    /// 1.13.1 试装版只比了第一层文件夹名，记在 SameServers 里，不可靠，这里换了名字，会重新核对。
    /// </summary>
    public List<string> ConfirmedServers { get; set; } = new();
    public List<string> DifferentServers { get; set; } = new();
    /// <summary>地址（小写）→ 本机缩略图缓存统一用的地址。</summary>
    public Dictionary<string, string> AddressIdentities { get; set; } = new();

    public AppSettings Clone() => new()
    {
        IndexRoots = IndexRoots.ToList(),
        ExcludedPaths = ExcludedPaths.ToList(),
        ResultLimit = ResultLimit,
        WindowWidth = WindowWidth,
        WindowHeight = WindowHeight,
        PreviewWidth = PreviewWidth,
        AutoStart = AutoStart,
        GlobalHotkey = GlobalHotkey,
        ResultView = ResultView,
        SortMode = SortMode,
        MinimizeToTray = MinimizeToTray,
        Theme = Theme,
        PreviewVisible = PreviewVisible,
        UiRevision = UiRevision,
        ThumbnailPrefetch = ThumbnailPrefetch,
        ThumbnailCacheLimitMb = ThumbnailCacheLimitMb,
        LaunchMode = LaunchMode,
        ClipboardPrefill = ClipboardPrefill,
        RecentQueries = RecentQueries.ToList(),
        RecentFiles = RecentFiles.ToList(),
        OnboardingDone = OnboardingDone,
        UpdateFeed = UpdateFeed,
        ThumbnailCacheFolder = ThumbnailCacheFolder,
        TeamCacheMode = TeamCacheMode,
        TeamCacheFolder = TeamCacheFolder,
        DoubleCtrlSummon = DoubleCtrlSummon,
        FullScanOwed = FullScanOwed,
        ScannedRoots = ScannedRoots?.ToList(),
        PublishSharedIndex = PublishSharedIndex,
        ActiveAddresses = ActiveAddresses?.ToList() ?? new(),
        ConfirmedServers = ConfirmedServers?.ToList() ?? new(),
        AddressIdentities = AddressIdentities is null ? new() : new(AddressIdentities),
        DifferentServers = DifferentServers?.ToList() ?? new()
    };
}

public static class TeamCacheModes
{
    public const string Auto = "Auto";
    public const string Manual = "Manual";
    public const string Off = "Off";

    public static string Normalize(string? value) =>
        string.Equals(value, Off, StringComparison.OrdinalIgnoreCase) ? Off
        : string.Equals(value, Manual, StringComparison.OrdinalIgnoreCase) ? Manual
        : Auto;
}

public static class SettingsStore
{
    public static readonly string DataFolder = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Oldlee", "共享速搜");
    private static readonly string SettingsPath = Path.Combine(DataFolder, "settings.json");

    public static AppSettings Load()
    {
        try
        {
            if (!File.Exists(SettingsPath)) return new AppSettings();
            var value = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(SettingsPath)) ?? new AppSettings();
            value.IndexRoots = PathRules.NormalizeDistinct(value.IndexRoots).ToList();
            value.ExcludedPaths = PathRules.NormalizeDistinct(value.ExcludedPaths).ToList();
            return value;
        }
        catch { return new AppSettings(); }
    }

    public static void Save(AppSettings settings)
    {
        Directory.CreateDirectory(DataFolder);
        var normalized = settings.Clone();
        normalized.IndexRoots = PathRules.NormalizeDistinct(settings.IndexRoots).ToList();
        normalized.ExcludedPaths = PathRules.NormalizeDistinct(settings.ExcludedPaths).ToList();
        WriteAtomic(SettingsPath, JsonSerializer.Serialize(normalized, new JsonSerializerOptions { WriteIndented = true }));
    }

    /// <summary>先完整写进临时文件、落盘，再换上去：写到一半断电也不会把设置弄丢。</summary>
    internal static void WriteAtomic(string path, string text)
    {
        var temporary = path + ".tmp";
        using (var stream = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            stream.Write(System.Text.Encoding.UTF8.GetBytes(text));
            stream.Flush(flushToDisk: true);
        }
        File.Move(temporary, path, overwrite: true);
    }
}
