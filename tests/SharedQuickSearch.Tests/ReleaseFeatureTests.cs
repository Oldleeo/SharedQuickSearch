using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using SharedQuickSearch;

internal static class ReleaseFeatureTests
{
    internal static async Task Run(Action<string, bool> check)
    {
        var root = Path.Combine(Path.GetTempPath(), "SharedQuickSearchFeatureTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var settings = new AppSettings();
            check("v1.12 默认自动共享，双击 Ctrl 仍默认关闭", settings.TeamCacheMode == TeamCacheModes.Auto && settings.TeamCacheFolder == "" && !settings.DoubleCtrlSummon);
            check("新增设置克隆保留", new AppSettings { TeamCacheFolder = "team", ThumbnailCacheFolder = "local", DoubleCtrlSummon = true }.Clone() is { TeamCacheFolder: "team", ThumbnailCacheFolder: "local", DoubleCtrlSummon: true });
            check("共享缓存不重复嵌套固定目录", TeamThumbnailCache.NormalizeFolder(TeamThumbnailCache.NormalizeFolder(root)) == TeamThumbnailCache.NormalizeFolder(root));
            // This is a private local test directory, never a real NAS share.
            var team = new TeamThumbnailCache(root);
            check("本机文件不上传全组缓存", team.KeyFor(new FileEntry { FullPath = Path.Combine(root, "private.psd") }) is null);
            var stamp = new DateTime(2026, 10, 28, 0, 0, 0, DateTimeKind.Utc);
            FileEntry Entry(string path, long size = 1) => new() { FullPath = path, Size = size, LastWriteUtc = stamp };
            var shared = Entry(@"\\NAS\素材\A.psd");
            var key = team.KeyFor(shared)!;
            check("共享缓存键不含原文件名且不区分路径大小写", key.Length == 40 && key == team.KeyFor(Entry(@"\\nas\素材\a.PSD")));
            check("共享缓存随文件大小变化失效", key != team.KeyFor(Entry(@"\\NAS\素材\A.psd", 2)));
            // 同名的两台服务器：没确认是同一份之前，本机缩略图不能共用
            var one = Entry(@"\\One\Assets\A.jpg"); var two = Entry(@"\\Two\Assets\A.jpg");
            RootAddresses.SetIdentities(new Dictionary<string, string>());
            check("待核对的地址不共用本机缩略图", ThumbnailDiskCache.KeyFor(one) != ThumbnailDiskCache.KeyFor(two));
            var before = ThumbnailDiskCache.KeyFor(one);
            var identities = new Dictionary<string, string>();
            RootAddresses.ShareIdentity(identities, @"\\One\Assets", @"\\Two\Assets");
            RootAddresses.ShareIdentity(identities, @"\\Two\Assets", @"\\One\Assets"); // 换填写顺序再确认一次
            RootAddresses.SetIdentities(identities);
            check("确认同一份后共用，原来的缓存接着用，和填写顺序无关", ThumbnailDiskCache.KeyFor(one) == before && ThumbnailDiskCache.KeyFor(two) == before);
            RootAddresses.SetIdentities(new Dictionary<string, string>());
            check("网络路径不能作为本机缓存", ThumbnailService.ResolveLocalFolder(@"\\NAS\素材") == ThumbnailService.DefaultFolder);

            var image = BitmapSource.Create(2, 2, 96, 96, PixelFormats.Bgra32, null, new byte[16], 8);
            image.Freeze();
            var preview = new ThumbResult(image, 200, 100, false);
            var packed = ThumbnailDiskCache.Pack(preview);
            check("共享与本机缩略图格式往返一致", ThumbnailDiskCache.Unpack(packed) is { Width: 200, Height: 100, LowQuality: false, Image: not null });
            check("损坏共享缩略图被忽略", ThumbnailDiskCache.Unpack(new byte[17]) is null);

            check("缓存读写探测成功", await team.ProbeAsync() == TeamCacheState.ReadWrite);
            team.Write(key, preview);
            check("全组缓存写后可读", await team.TryReadAsync(shared, key) is { Width: 200, Height: 100 });
            team.Write(key, preview with { LowQuality = true, Width = 20 });
            check("低清缓存不能覆盖已有清晰缓存", await team.TryReadAsync(shared, key) is { Width: 200, LowQuality: false });

            // 旧缩略图按 A 存、索引在 B：确认同一份时应选 A，旧图接着用；都没存过就用先填的
            using (var service = new ThumbnailService(256, Path.Combine(root, "身份")))
            {
                const string a = @"\\A\素材", b = @"\\B\素材";
                var entries = Enumerable.Range(0, 20).Select(i => { var e = Entry($@"{b}\{i}.jpg", 10 + i); e.Extension = ".jpg"; return e; }).ToList();
                check("没有旧缩略图时用先填的地址", service.PreferredAddress(entries, a, b) == a && service.PreferredAddress(entries, b, a) == b);
                var disk = new ThumbnailDiskCache(service.CacheFolder, 64 * 1024 * 1024);
                foreach (var e in entries) disk.Write(ThumbnailDiskCache.KeyFor(a + e.FullPath[b.Length..], e), preview);
                check("旧缩略图按哪个地址存的就用哪个，和填写顺序无关", service.PreferredAddress(entries, a, b) == a && service.PreferredAddress(entries, b, a) == a);
                var ids = new Dictionary<string, string>();
                RootAddresses.ShareIdentity(ids, a, b);
                RootAddresses.SetIdentities(ids);
                check("确认后旧缩略图全部对得上", entries.All(e => disk.Contains(ThumbnailDiskCache.KeyFor(e))));
                RootAddresses.SetIdentities(new Dictionary<string, string>());
                // 旧缩略图只在列表最后 1/3：最多抽 400 个也要覆盖到整个列表
                var many = Enumerable.Range(0, 799).Select(i => { var e = Entry($@"{b}\多\{i}.jpg", 10 + i); e.Extension = ".jpg"; return e; }).ToList();
                foreach (var e in many.Skip(530)) disk.Write(ThumbnailDiskCache.KeyFor(b + e.FullPath[b.Length..], e), preview);
                check("选键抽样覆盖整个列表", service.PreferredAddress(many, a, b) == b);
                check("没确认时一张都不共用", entries.All(e => !disk.Contains(ThumbnailDiskCache.KeyFor(e))));
            }

            var local = new ThumbnailDiskCache(Path.Combine(root, "local"), 64 * 1024 * 1024);
            local.Write(key, preview);
            var foreign = Path.Combine(local.Folder, key[..2], "用户文件.sqt");
            File.WriteAllText(foreign, "keep");
            var outside = Path.Combine(root, "outside");
            Directory.CreateDirectory(outside);
            var outsideFile = Path.Combine(outside, key + ".sqt");
            File.WriteAllText(outsideFile, "keep outside");
            Directory.CreateSymbolicLink(Path.Combine(local.Folder, "ff"), outside);
            local.Clear();
            check("清空缓存保留用户文件", File.Exists(foreign) && !local.Contains(key));
            check("清空缓存不跟随目录链接", File.Exists(outsideFile));
            Directory.Delete(Path.Combine(local.Folder, "ff"));
        }
        finally { Directory.Delete(root, true); }
    }
}
