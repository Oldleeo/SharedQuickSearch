using System.Diagnostics;
using SharedQuickSearch;

/// <summary>共享盘断开、事件丢失、边打字边搜这些“偶尔才出事”的情况。共享盘用假的探测函数模拟，不需要真的 NAS。</summary>
internal static class ResilienceTests
{
    public static async Task RunAsync(Action<string, bool, string> check)
    {
        var folder = Path.Combine(Path.GetTempPath(), "sqs-resilience-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            await PrefixSearch(check, folder);
            await LostEvents(check, folder);
            await SystemFolders(check, folder);
            TwoAddresses(check, folder);
            await ChangeAddress(check, folder);
            BothAddresses(check, folder);
            await StaleIndex(check, folder);
            await UnfinishedScan(check, folder);
            UpdateMoments(check);
            await Guard(check);
            await Hang(check, folder);
        }
        finally { try { Directory.Delete(folder, recursive: true); } catch { } }
    }

    private static readonly string[] None = Array.Empty<string>();

    private static string NewRoot(string folder, string name)
    {
        var root = Path.Combine(folder, name, "root");
        Directory.CreateDirectory(root);
        return root;
    }

    private static void Touch(params string[] parts)
    {
        var path = Path.Combine(parts);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "x");
    }

    private static int Hits(FileIndexService index, string query) => index.Search(query, SearchCategory.All, 500).Count;

    // ---------------- 边打字边搜 ----------------

    private static async Task PrefixSearch(Action<string, bool, string> check, string folder)
    {
        var root = NewRoot(folder, "prefix");
        Touch(root, "白底图_01.jpg");
        Touch(root, "主图", "001.jpg");
        foreach (var name in new[] { "SKU145.jpg", "1-4白底.jpg", "1(4)白底.jpg", "14_5 主图.psd", "banner.jpg", "主图1-4.png", "a-b 详情页.jpg", "ab.c1.txt", "b 1.jpg", "白 14.jpg", "1 4 5.jpg" }) Touch(root, name);
        using var index = new FileIndexService(Path.Combine(folder, "prefix.json"));
        await index.RebuildAsync(new[] { root }, None, null, default);
        var fresh = Hits(index, "bdt");
        Hits(index, "zzz");
        Hits(index, "b");
        check("边打边搜：先打 b 再打成 bdt，白底图还在", fresh == 1 && Hits(index, "bdt") == 1, "");
        Hits(index, "主");
        check("边打边搜：先打“主”再打“主图”，路径命中的还在", Hits(index, "主图") >= 3, "");

        // 随机打字：每停一下都搜一次，结果必须和从头搜完全一样
        var random = new Random(20261222);
        const string keys = "14 5-_.ab白底主图dztx(";
        string? broken = null;
        for (var round = 0; round < 3000 && broken is null; round++)
        {
            var text = "";
            for (var i = 0; i < 6 && broken is null; i++)
            {
                text += keys[random.Next(keys.Length)];
                var typed = Paths(index, text);
                index.Search("zzqq", SearchCategory.All, 20); // 换掉前缀缓存
                var direct = Paths(index, text);
                if (!typed.SetEquals(direct)) broken = $"“{text}” {typed.Count} vs {direct.Count}";
                Paths(index, text);
            }
        }
        check("边打边搜：随机输入 1.8 万次，结果都等于直接搜", broken is null, broken ?? "");
    }

    private static HashSet<string> Paths(FileIndexService index, string text) => index.Search(text, SearchCategory.All, 500).Select(x => x.FullPath).ToHashSet();

    // ---------------- 丢事件 / 闪断 / 取消排除 ----------------

    private static async Task LostEvents(Action<string, bool, string> check, string folder)
    {
        {
            var root = NewRoot(folder, "lost");
            var sub = Path.Combine(root, "sub");
            Touch(sub, "old.jpg");
            using var index = new FileIndexService(Path.Combine(folder, "lost.json"));
            await index.RebuildAsync(new[] { root }, None, null, default);
            await Task.Delay(30);
            Touch(sub, "lost.jpg");
            Touch(sub, "seen.jpg");
            await index.ApplyChangesAsync(new[] { sub, Path.Combine(sub, "seen.jpg") }, None); // lost.jpg 的事件丢了
            await index.RebuildAsync(new[] { root }, None, null, default, quick: true);
            check("快速校准：文件夹更新过、但里面丢了事件，也能补回来", Hits(index, "lost") == 1, "");
            var again = await index.RebuildAsync(new[] { root }, None, null, default, quick: true);
            check("快速校准：变过一次的文件夹，之后能重新沿用", again.ReusedDirectories == 1, again.ReusedDirectories.ToString());

            await index.FlushAsync();
            using var reloaded = new FileIndexService(Path.Combine(folder, "lost.json"));
            await reloaded.LoadAsync(None);
            var afterRestart = await reloaded.RebuildAsync(new[] { root }, None, null, default, quick: true);
            check("快速校准：重启后照样能沿用", afterRestart.ReusedDirectories == 1, afterRestart.ReusedDirectories.ToString());

            File.Delete(Path.Combine(sub, "seen.jpg"));
            await index.ApplyChangesAsync(new[] { Path.Combine(sub, "seen.jpg") }, None);
            check("实时变更：真删掉的文件照常去掉", Hits(index, "seen") == 0, "");
        }
        {
            var root = NewRoot(folder, "blink");
            var file = Path.Combine(root, "sub", "keep.jpg");
            Touch(file);
            Touch(root, "sub", "sibling.jpg");
            using var index = new FileIndexService(Path.Combine(folder, "blink.json"));
            await index.RebuildAsync(new[] { root }, None, null, default);
            Directory.Move(root, root + "-offline");
            await index.ApplyChangesAsync(new[] { file }, None);
            check("闪断：共享盘连不上时，不把文件当成已删除", Hits(index, "keep") == 1, "");
            Directory.Move(root + "-offline", root);
            await index.RebuildAsync(new[] { root }, None, null, default, quick: true);
            check("闪断：恢复并校准后还在", Hits(index, "keep") == 1, "");
        }
        {
            var root = NewRoot(folder, "exclude");
            var hidden = Path.Combine(root, "p", "hidden");
            Touch(hidden, "h1.jpg");
            Touch(root, "p", "sibling.jpg");
            using var index = new FileIndexService(Path.Combine(folder, "exclude.json"));
            await index.RebuildAsync(new[] { root }, None, null, default);
            await index.ApplyExclusionsAsync(new[] { hidden });
            check("排除：马上生效", Hits(index, "h1") == 0, "");
            await index.RebuildAsync(new[] { root }, None, null, default, quick: true);
            check("取消排除：快速校准就能找回来", Hits(index, "h1") == 1, "");
        }
    }

    // ---------------- NAS 系统文件夹 ----------------

    private static async Task SystemFolders(Action<string, bool, string> check, string folder)
    {
        var root = NewRoot(folder, "system");
        Touch(root, "2-产品图", "主图.jpg");
        Touch(root, "@Recycle", "主图 删掉的.jpg");
        Touch(root, "@Recently-Snapshot", "GMT+08_2026-12-01", "2-产品图", "主图.jpg");
        Touch(root, "2-产品图", "@eaDir", "主图.jpg", "thumb.jpg");
        Touch(root, "素材 @Recycle 说明", "主图 正常.jpg"); // 名字里带着，但不是那个文件夹
        var file = Path.Combine(folder, "system.json");
        using (var index = new FileIndexService(file))
        {
            await index.RebuildAsync(new[] { root }, None, null, default);
            check("系统文件夹：回收站、快照、缩略图缓存不进索引，名字相似的不误伤", Hits(index, "主图") == 2 && index.Count == 4, index.Count.ToString());
            await index.ApplyChangesAsync(new[] { Path.Combine(root, "@Recycle"), Path.Combine(root, "@Recycle", "主图 删掉的.jpg") }, None);
            check("系统文件夹：实时变更也不收", index.Count == 4, index.Count.ToString());
        }
        // 旧版本存下来的索引里已经有快照：载入时清掉
        var old = new[] { "@Recently-Snapshot/a/主图.jpg", "2-产品图/主图.jpg" }.Select(x => Path.Combine(root, x)).Select(x => new FileEntry { Name = Path.GetFileName(x), FullPath = x, ParentPath = Path.GetDirectoryName(x)!, Extension = ".jpg", RootPath = root });
        File.WriteAllText(file, System.Text.Json.JsonSerializer.Serialize(old));
        using var upgraded = new FileIndexService(file);
        check("系统文件夹：升级后从旧索引里清掉", await upgraded.LoadAsync(None) == 1, "");
        check("保存：中文直接写进索引文件", File.ReadAllText(file).Contains("主图"), "");
    }

    // ---------------- 同一台 NAS 两个地址 ----------------

    private static void TwoAddresses(Action<string, bool, string> check, string folder)
    {
        const string a = @"\\192.0.2.17\共享素材库", b = @"\\198.51.100.171\共享素材库";
        string Cache(string share) => share + @"\.共享速搜缓存";
        var keyA = UncPaths.WithoutServer(a + @"\2-产品图\1.psd", Cache(a));
        check("两个地址：同一个文件算出来一样", keyA == UncPaths.WithoutServer(b + @"\2-产品图\1.psd", Cache(b)) && !keyA.Contains("192"), keyA);
        check("两个地址：同服务器不同共享分得开", UncPaths.WithoutServer(@"\\198.51.100.171\新项目1\1.psd", Cache(b)) != UncPaths.WithoutServer(b + @"\1.psd", Cache(b)), "");
        check("两个地址：别的服务器不动", UncPaths.WithoutServer(@"\\NAS2\共享素材库\1.psd", Cache(b)) == @"\\NAS2\共享素材库\1.psd", "");

        // 18 楼发布索引，25 楼拿来用（同一个缓存文件夹）
        var cache = Path.Combine(folder, "team");
        IReadOnlyList<RootMapping> Map(string share) => TeamIndexShare.MapRoots(new[] { share }, x => UncPaths.WithoutServer(x, Cache(share)))!;
        List<string> Exclude(string share) => new() { UncPaths.WithoutServer(share + @"\8-软件", Cache(share)) };
        FileEntry Entry(string path) => new() { Name = path[(path.LastIndexOf('\\') + 1)..], FullPath = path, ParentPath = path[..path.LastIndexOf('\\')], RootPath = a, Extension = ".psd" };
        TeamIndexShare.Publish(cache, new[] { Entry(a + @"\2-产品图\1.psd"), Entry(a + @"\8-软件\x.psd") }, Map(a), Exclude(a), "test");
        var got = TeamIndexShare.TryFetch(cache, Map(b), Exclude(b));
        check("两个地址：一层楼扫好的索引，另一层直接能用，路径换成自己的地址",
            got is { Entries.Count: 1 } && got.Value.Entries[0].FullPath == b + @"\2-产品图\1.psd" && got.Value.Entries[0].RootPath == b, got?.Entries.FirstOrDefault()?.FullPath ?? "没有");
        check("两个地址：不会重复发布", !TeamIndexShare.ShouldPublish(cache, Map(b), Exclude(b), TimeSpan.FromHours(6)), "");
    }

    private static void BothAddresses(Action<string, bool, string> check, string folder)
    {
        const string a = @"\\192.0.2.17\共享素材库", b = @"\\198.51.100.171\共享素材库", c = @"\\198.51.100.171\新项目1", local = @"D:\素材";
        var typed = new[] { a, c, b, local };
        var key = RootAddresses.PairKey(b, a)!;
        var pending = RootAddresses.Group(typed, None, None);
        check("两个都填：没核对之前各算各的", pending.Count == 4 && RootAddresses.PendingPairs(typed, None, None) is [(a, b, _)], string.Join(" ; ", pending.Select(x => x.Active)));
        var groups = RootAddresses.Group(typed, None, new[] { key });
        check("两个都填：确认后认成一个目录，别的不受影响", groups.Count == 3 && groups[0].All.SequenceEqual(new[] { a, b }) && RootAddresses.PendingPairs(typed, new[] { key }, None).Count == 0, string.Join(" ; ", groups.Select(x => x.Active)));
        var switched = RootAddresses.Group(typed, new[] { b }, new[] { key });
        check("两个都填：记得现在用的是哪个", switched[0].Active == b, switched[0].Active);
        check("两个都填：确认不同的不再核对，也不合并", RootAddresses.PendingPairs(typed, None, new[] { key }).Count == 0 && RootAddresses.Group(typed, None, None).Count == 4, "");
        check("两个都填：多加、删掉、换顺序都不算目录变化，换别的目录才算",
            RootAddresses.SameDirectories(new[] { a, c, local }, groups) && RootAddresses.SameDirectories(new[] { b, a, c, local }, groups)
            && !RootAddresses.SameDirectories(new[] { a, c }, groups) && !RootAddresses.SameDirectories(new[] { a, c, local, @"\\NAS\x" }, groups), "");

        var hide = new[] { a + @"\8-软件" };
        var hidden = RootAddresses.ExpandExclusions(hide, typed, None);
        check("排除：待核对、已确认时对两个地址都生效，确认不同后只管自己那个",
            hidden.SequenceEqual(new[] { a + @"\8-软件", b + @"\8-软件" }) && RootAddresses.ExpandExclusions(hide, typed, new[] { key }).SequenceEqual(hide), string.Join(" ; ", hidden));
        check("排除：名字相似的兄弟目录不误伤", PathRules.IsUnderAny(b + @"\8-软件\x.psd", hidden) && !PathRules.IsUnderAny(b + @"\8-软件新\x.psd", hidden), "");

        // 缩略图身份
        try
        {
            var ids = new Dictionary<string, string>();
            RootAddresses.SetIdentities(ids);
            check("缩略图身份：没确认的不共用", RootAddresses.Primary(a + @"\1.psd") != RootAddresses.Primary(b + @"\1.psd"), "");
            RootAddresses.ShareIdentity(ids, a, b);
            RootAddresses.SetIdentities(ids);
            var fixedKey = RootAddresses.Primary(b + @"\1.psd");
            check("缩略图身份：确认后两个地址一样", fixedKey == RootAddresses.Primary(a + @"\1.psd") && fixedKey == a + @"\1.psd", fixedKey);
            const string third = @"\\NAS\共享素材库";
            RootAddresses.ShareIdentity(ids, b, a);
            RootAddresses.ShareIdentity(ids, third, b);
            RootAddresses.SetIdentities(ids);
            check("缩略图身份：换顺序、再加第三个地址都不变", new[] { a, b, third }.All(x => RootAddresses.Primary(x + @"\1.psd") == fixedKey), "");
        }
        finally { RootAddresses.SetIdentities(new Dictionary<string, string>()); }
        check("两个都填：缓存文件夹跟着换地址", UncPaths.ChangeServer(a + @"\.共享速搜缓存", a, b) == b + @"\.共享速搜缓存" && UncPaths.ChangeServer(@"\\NAS2\x", a, b) == @"\\NAS2\x", "");

        ThreeAddresses(check);
        OnlyOneReachable(check);
        Identity(check, folder);
    }

    /// <summary>三个地址：只确认了 A=B、B=C，怎么排都是一组；有矛盾就全分开。</summary>
    private static void ThreeAddresses(Action<string, bool, string> check)
    {
        const string a = @"\\A\s", b = @"\\B\s", c = @"\\C\s";
        var (ab, bc, ac) = (RootAddresses.PairKey(a, b)!, RootAddresses.PairKey(b, c)!, RootAddresses.PairKey(a, c)!);
        var orders = new[] { new[] { a, b, c }, new[] { a, c, b }, new[] { b, a, c }, new[] { b, c, a }, new[] { c, a, b }, new[] { c, b, a } };
        check("三个地址：6 种顺序都连成一组，不再重复核对",
            orders.All(x => RootAddresses.Group(x, None, new[] { ab, bc }) is [{ All.Count: 3 } g] && g.All.SequenceEqual(x) && RootAddresses.PendingPairs(x, new[] { ab, bc }, None).Count == 0), "");
        check("三个地址：证据矛盾（A=B、B=C、A≠C）时 6 种顺序都分开", orders.All(x => RootAddresses.Group(x, None, new[] { ab, bc }, new[] { ac }).Count == 3), "");

        // 缩略图身份：像设置窗口那样逐条应用用户的选择，所有先后顺序的结果都一样
        (AppSettings Settings, string[] Keys) Apply(string[] typed, params (string A, string B, bool Same)[] steps)
        {
            var settings = new AppSettings { IndexRoots = typed.ToList() };
            foreach (var (x, y, same) in steps)
            {
                var key = RootAddresses.PairKey(x, y)!;
                settings.ConfirmedServers.Remove(key);
                settings.DifferentServers.Remove(key);
                (same ? settings.ConfirmedServers : settings.DifferentServers).Add(key);
                if (same) RootAddresses.ShareIdentity(settings.AddressIdentities, x, y);
            }
            return (settings, Keys(settings));
        }
        string[] Keys(AppSettings x)
        {
            RootAddresses.SetIdentities(RootAddresses.EffectiveIdentities(x.IndexRoots, x.AddressIdentities, x.ConfirmedServers, x.DifferentServers));
            return new[] { a, b, c }.Select(root => RootAddresses.Primary(root + @"\x.jpg")).ToArray();
        }
        try
        {
            var steps = new[] { (A: a, B: b, Same: true), (A: b, B: c, Same: true), (A: a, B: c, Same: false) };
            var permutations = new[] { new[] { 0, 1, 2 }, new[] { 0, 2, 1 }, new[] { 1, 0, 2 }, new[] { 1, 2, 0 }, new[] { 2, 0, 1 }, new[] { 2, 1, 0 } };
            check("三个地址：有矛盾时，36 种填写和点选顺序，三张同路径的图都各用各的缩略图",
                orders.All(typed => permutations.All(order => Apply(typed, order.Select(i => steps[i]).ToArray()).Keys.Distinct().Count() == 3)), "");
            check("三个地址：没有矛盾时，所有顺序都共用", orders.All(typed => Apply(typed, steps[0], steps[1]).Keys.Distinct().Count() == 1 && Apply(typed, steps[1], steps[0]).Keys.Distinct().Count() == 1), "");
            var flipped = Apply(orders[0], steps[0], steps[1], steps[2], (a, c, true), (a, c, false), (a, c, true));
            check("三个地址：反复改口，以最后一次为准", flipped.Keys.Distinct().Count() == 1, string.Join(" ; ", flipped.Keys));
            var conflicted = Apply(orders[1], steps[2], steps[0], steps[1]).Settings;
            var reloaded = System.Text.Json.JsonSerializer.Deserialize<AppSettings>(System.Text.Json.JsonSerializer.Serialize(conflicted.Clone()))!;
            check("三个地址：存盘重启后还是分开的", Keys(reloaded).Distinct().Count() == 3, "");
            var two = Apply(new[] { a, b }, steps[0]);
            two.Settings.IndexRoots = new() { b };
            // 删掉中间的 B：A、C 没有直接确认过，索引分成两组，缩略图也必须分开
            bool Consistent(AppSettings x)
            {
                var keys = Keys(x);
                var list = new[] { a, b, c };
                var groups = RootAddresses.Group(x.IndexRoots, None, x.ConfirmedServers, x.DifferentServers);
                return list.All(p => list.All(q => !x.IndexRoots.Contains(p) || !x.IndexRoots.Contains(q) || p == q ||
                    (keys[Array.IndexOf(list, p)] == keys[Array.IndexOf(list, q)]) == groups.Any(g => g.All.Contains(p) && g.All.Contains(q))));
            }
            var middle = Apply(new[] { a, b, c }, steps[0], steps[1]).Settings;
            middle.IndexRoots = new() { a, c };
            var middleKeys = Keys(middle);
            check("删掉中间地址：剩下两个分开，A 的旧缩略图还归 A，仍等待确认",
                middleKeys[0] == a + @"\x.jpg" && middleKeys[2] == c + @"\x.jpg" && RootAddresses.PendingPairs(middle.IndexRoots, middle.ConfirmedServers, middle.DifferentServers).Count == 1, string.Join(" ; ", middleKeys));
            middle.IndexRoots = new() { c, a, b };
            check("删掉中间地址：加回来以后又共用原来的", Keys(middle).Distinct().Single() == a + @"\x.jpg", "");
            // 所有结论组合 × 所有增删：索引分组和缩略图分组必须一致
            var pairs = new[] { (a, b), (b, c), (a, c) };
            var subsets = new[] { new[] { a }, new[] { b }, new[] { c }, new[] { a, b }, new[] { b, c }, new[] { a, c }, new[] { c, a }, new[] { a, b, c }, new[] { c, b, a } };
            var wrong = 0;
            for (var code = 0; code < 27; code++)
                foreach (var order in permutations)
                {
                    var verdicts = new[] { code % 3, code / 3 % 3, code / 9 }; // 0 没结论，1 同一个，2 不是
                    var chosen = order.Where(i => verdicts[i] > 0).Select(i => (pairs[i].Item1, pairs[i].Item2, verdicts[i] == 1)).ToArray();
                    var settings = Apply(orders[0], chosen).Settings;
                    foreach (var subset in subsets) { settings.IndexRoots = subset.ToList(); if (!Consistent(settings)) wrong++; }
                }
            check("索引分组和缩略图分组始终一致（27 种结论 × 6 种顺序 × 9 种增删）", wrong == 0, wrong.ToString());
            check("删掉一个地址后，留下的那个缩略图身份不变", Keys(two.Settings)[1] == two.Keys[1], Keys(two.Settings)[1]);
        }
        finally { RootAddresses.SetIdentities(new Dictionary<string, string>()); }
    }

    /// <summary>复测报告里的情况：A 一直连不上，索引全在 B，旧缩略图按 A 起名。</summary>
    private static void OnlyOneReachable(Action<string, bool, string> check)
    {
        const string a = @"\\A\素材", b = @"\\B\素材";
        var typed = new[] { a, b };
        var key = RootAddresses.PairKey(a, b)!;
        var pending = RootAddresses.PendingPairs(typed, None, None);
        HashSet<string> Standby(string[] up, string[] has) => RootAddresses.Standby(pending, up.Contains, has.Contains);
        check("只通一个：连不上又没有内容的先放一边，恢复后回来", Standby(new[] { b }, new[] { b }).SetEquals(new[] { a }) && Standby(new[] { a, b }, new[] { b }).Count == 0, "");
        check("只通一个：索引里有它的内容就不能放一边；两个都断时留着有内容的", Standby(new[] { b }, new[] { a }).Count == 0 && Standby(None, new[] { b }).SetEquals(new[] { a }) && Standby(None, None).Count == 0, "");

        // 用户在设置里选“是同一个”，旧缩略图是按 A 存的
        var ids = new Dictionary<string, string>();
        RootAddresses.ShareIdentity(ids, a, b);
        try
        {
            RootAddresses.SetIdentities(ids);
            check("只通一个：确认后 B 的文件按 A 找旧缩略图", RootAddresses.Primary(b + @"\x\1.psd") == a + @"\x\1.psd", "");

            // 排除写在 A 下面，然后把 A 删掉
            var hide = new[] { a + @"\hidden" };
            check("删掉备用地址：写在它下面的排除规则还对留下的地址生效", RootAddresses.ExpandExclusions(hide, new[] { b }, None, ids).Contains(b + @"\hidden"), "");
            check("删掉备用地址：排除规则直接换到留下的地址，相似名字和别的目录不动",
                RootAddresses.Rebase(new[] { a + @"\hidden", b + @"\x", @"\\C\素材\y" }, typed, new[] { b }, new[] { key }, None, true).SequenceEqual(new[] { b + @"\hidden", b + @"\x", @"\\C\素材\y" })
                && RootAddresses.Rebase(new[] { b + @"\hidden" }, new[] { b, a }, new[] { a }, new[] { key }, None, true).SequenceEqual(new[] { a + @"\hidden" }), "");
            check("删掉备用地址：确认过不同的不能换过去", RootAddresses.Rebase(hide, typed, new[] { b }, None, new[] { key }, true).SequenceEqual(hide) && !RootAddresses.ExpandExclusions(hide, new[] { b }, new[] { key }, ids).Contains(b + @"\hidden"), "");
            check("删掉备用地址：没确认过时，排除规则两边都留，最近使用不动",
                RootAddresses.Rebase(hide, typed, new[] { b }, None, None, true).SequenceEqual(new[] { a + @"\hidden", b + @"\hidden" }) && RootAddresses.Rebase(hide, typed, new[] { b }, None, None, false).SequenceEqual(hide), "");
            // 选过“不是同一个” → 只留 A → 再把 A 换成 B
            var no = new[] { key };
            check("说过不是同一个，再把 A 换成 B：不当成同一个目录，排除、最近使用、缩略图都不搬",
                UncPaths.FindMovedRoots(new[] { a }, new[] { b }).Count == 1 && !RootAddresses.SameDirectories(new[] { a }, RootAddresses.Group(new[] { b }, None, None, no))
                && RootAddresses.Rebase(hide, new[] { a }, new[] { b }, None, no, true).SequenceEqual(hide) && RootAddresses.Rebase(hide, new[] { a }, new[] { b }, None, no, false).SequenceEqual(hide)
                && RootAddresses.EffectiveIdentities(new[] { b }, ids, None, no).Count == 0, "");
            check("没确认过又不在目录里的地址，不影响别的目录", RootAddresses.ExpandExclusions(new[] { @"\\C\素材\hidden" }, new[] { b }, None, ids).Count == 1, "");

            RootAddresses.SetIdentities(RootAddresses.EffectiveIdentities(typed, ids, None, new[] { key }));
            check("改口说不是同一个：缩略图马上分开，A 的旧图还归 A", RootAddresses.Primary(b + @"\1.psd") == b + @"\1.psd" && RootAddresses.Primary(a + @"\1.psd") == a + @"\1.psd", "");
        }
        finally { RootAddresses.SetIdentities(new Dictionary<string, string>()); }
    }

    /// <summary>核对是不是同一份：自检报告里的几种误判都在这里。</summary>
    private static void Identity(Action<string, bool, string> check, string folder)
    {
        var stamp = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        string[] tops = { "Design", "Video", "Product", "Photos" };
        void Put(string root, string relative, string content, int minutes)
        {
            var path = Path.Combine(root, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, content + new string('x', minutes * 37 % 900));
            File.SetLastWriteTimeUtc(path, stamp.AddMinutes(minutes));
        }
        string Make(string name, int same, string own = "", int ownCount = 0)
        {
            var root = NewRoot(folder, name);
            foreach (var top in tops) Directory.CreateDirectory(Path.Combine(root, top));
            for (var i = 0; i < same; i++) Put(root, Path.Combine(tops[i % 4], "子" + i % 8, $"图{i}.jpg"), "内容" + i, i);
            for (var i = 0; i < ownCount; i++) Put(root, Path.Combine(tops[i % 4], "子" + i % 8, $"{own}{i}.jpg"), own + i, i);
            return root;
        }
        var original = Make("id-a", 60);
        var twin = Make("id-twin", 60);
        check("核对：真的同一份，认得出", RootAddresses.Verify(original, twin) == Evidence.Same, "");
        var leavesA = Make("id-leaf-a", 0, "onlyA", 40);
        var leavesB = Make("id-leaf-b", 0, "onlyB", 40);
        check("核对：一级目录一样、里面的文件完全不同，判为不同", RootAddresses.Verify(leavesA, leavesB) == Evidence.Different, "");
        var results = Enumerable.Range(0, 20).Select(_ => RootAddresses.Verify(Make("id-most-a", 80, "a", 20), Make("id-most-b", 80, "b", 20))).ToList();
        check("核对：五分之四重合，不判成同一份", results.All(x => x != Evidence.Same), string.Join(",", results.GroupBy(x => x).Select(g => $"{g.Key} {g.Count()}")));
        var superset = Make("id-super", 60, "多出来", 200);
        check("核对：一边是另一边的子集，不算同一份", RootAddresses.Verify(original, superset) == Evidence.Unsure && RootAddresses.Verify(superset, original) == Evidence.Unsure, "");
        check("核对：两边都空、文件太少、读不到，都不下结论",
            RootAddresses.Verify(Make("id-e1", 0), Make("id-e2", 0)) == Evidence.Unsure && RootAddresses.Verify(Make("id-f1", 5), Make("id-f2", 5)) == Evidence.Unsure
            && RootAddresses.Verify(original, original + "没有") != Evidence.Same, "");

        var empty = Make("id-empty", 0);
        check("核对：一边有内容、一边是空的，正反都不下结论", RootAddresses.Verify(original, empty) == Evidence.Unsure && RootAddresses.Verify(empty, original) == Evidence.Unsure, "");
        check("核对：换顺序结论不变", RootAddresses.Verify(leavesB, leavesA) == Evidence.Different && RootAddresses.Verify(twin, original) == Evidence.Same, "");

        // 名字、大小、时间全一样，内容不同
        string Clone(string name, char letter, bool varied)
        {
            var root = NewRoot(folder, name);
            for (var i = 0; i < 40; i++)
            {
                var path = Path.Combine(root, "夹" + i % 4, $"{i}.jpg");
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllText(path, new string(letter, varied ? 100 + i : 4));
                File.SetLastWriteTimeUtc(path, stamp.AddMinutes(varied ? i : 0));
            }
            return root;
        }
        check("核对：名字大小时间都一样、内容不同，不算同一份", RootAddresses.Verify(Clone("id-c1", 'A', true), Clone("id-c2", 'B', true)) == Evidence.Unsure, "");
        check("核对：一批同样大、同样时间的文件说明不了问题", RootAddresses.Verify(Clone("id-d1", 'A', false), Clone("id-d2", 'A', false)) == Evidence.Unsure, "");
        check("核对：别的共享里的公共缓存证明不了这个目录",
            !RootAddresses.ProveSameFolder(@"\\A\素材", @"\\B\素材", @"\\A\公共\.共享速搜缓存", @"\\B\公共\.共享速搜缓存"), "");

        var cacheA = Path.Combine(original, PathRules.TeamCacheFolderName);
        var cacheB = Path.Combine(twin, PathRules.TeamCacheFolderName);
        Directory.CreateDirectory(cacheA);
        Directory.CreateDirectory(cacheB);
        check("核对：缓存里放小文件能证明同一个文件夹，用完删掉", RootAddresses.ProveSameFolder(cacheA, cacheA) && !Directory.EnumerateFileSystemEntries(cacheA).Any(), "");
        check("核对：另一台的缓存读不到，不算证明；也不会往别的文件夹写", !RootAddresses.ProveSameFolder(cacheA, cacheB) && !RootAddresses.ProveSameFolder(original, original) && Directory.GetFiles(original).Length == 0, "");
    }

    /// <summary>旧索引配新设置：第一次能搜的时候、换地址后、重启后，排除过的都不能露出来；索引目录自己也不入库。</summary>
    private static async Task StaleIndex(Action<string, bool, string> check, string folder)
    {
        var one = Path.Combine(folder, "stale-one", "assets");
        var two = Path.Combine(folder, "stale-two", "assets");
        FileEntry File_(string root, string relative, bool directory = false) => new()
        {
            FullPath = relative.Length == 0 ? root : Path.Combine(root, relative), Name = relative.Length == 0 ? "assets" : Path.GetFileName(relative),
            ParentPath = Path.GetDirectoryName(relative.Length == 0 ? root : Path.Combine(root, relative))!, RootPath = root, IsDirectory = directory, Extension = directory ? "" : ".jpg", Size = 1
        };
        var path = Path.Combine(folder, "stale.json");
        File.WriteAllText(path, System.Text.Json.JsonSerializer.Serialize(new[]
        {
            File_(one, "", true), File_(one, "14-5.jpg"), File_(one, "hidden", true), File_(one, Path.Combine("hidden", "hidden.jpg")), File_(one, Path.Combine("hidden2", "hidden兄弟.jpg")),
            File_(two, "14-5.jpg"), File_(Path.Combine(folder, "stale-one", "assets2"), "14-5别的.jpg")
        }));
        // ExpandExclusions 对两个地址给出的就是这两条
        var hide = new[] { Path.Combine(one, "hidden"), Path.Combine(two, "hidden") };
        using (var index = new FileIndexService(path))
        {
            await index.LoadAsync(hide);
            check("旧索引：第一次能搜时，排除的搜不到，相似名字的还在", Hits(index, "hidden") == 1, Hits(index, "hidden").ToString());
            check("旧索引：索引目录自己不入库", index.Search("assets", SearchCategory.Folders, 100).Count == 0, "");
            await index.MoveRootAsync(one, two, hide);
            check("旧索引：换地址后也一样，两边都有的不重复，旧地址一条不剩",
                Hits(index, "hidden") == 1 && !index.HasAnyUnder(new[] { one }) && index.Search("14-5", SearchCategory.All, 100).Count(x => x.FullPath.StartsWith(two)) == 1, index.Count.ToString());
            check("旧索引：名字相似的另一个目录不受影响", Hits(index, "14-5别的") == 1, "");
            await index.FlushAsync();
        }
        using (var restarted = new FileIndexService(path))
        {
            await restarted.LoadAsync(hide);
            check("旧索引：重启后还是搜不到", Hits(restarted, "hidden") == 1, "");
        }
        // 只有换地址时才带排除规则（载入时漏了也兜得住）
        File.WriteAllText(path, System.Text.Json.JsonSerializer.Serialize(new[] { File_(one, "", true), File_(one, Path.Combine("hidden", "hidden.jpg")), File_(one, "14-5.jpg") }));
        using var late = new FileIndexService(path);
        await late.LoadAsync(None);
        await late.MoveRootAsync(one, two, hide);
        check("换地址：提交前按排除规则再过滤一遍", Hits(late, "hidden") == 0 && late.Count == 1, late.Count.ToString());

        // 实时监听会报“索引目录自己变了”
        var root = NewRoot(folder, "selfroot");
        Touch(root, "1.jpg");
        using var live = new FileIndexService(Path.Combine(folder, "self.json"));
        await live.RebuildAsync(new[] { root }, None, null, default);
        await live.ApplyChangesAsync(new[] { root }, None);
        check("实时变更：索引目录自己变了也不入库", live.Count == 1, live.Count.ToString());
    }

    private static async Task ChangeAddress(Action<string, bool, string> check, string folder)
    {
        string[] R(params string[] x) => x;
        const string a = @"\\192.0.2.17\素材", b = @"\\198.51.100.171\素材";
        check("换地址：认得出只换了 IP", UncPaths.FindMovedRoots(R(a, @"\\N\x"), R(b, @"\\N\x")) is [(a, b)], "");
        check("换地址：两个地址都加、或者换了文件夹，不算", UncPaths.FindMovedRoots(R(a), R(a, b)).Count == 0 && UncPaths.FindMovedRoots(R(a), R(@"\\198.51.100.171\别的")).Count == 0, "");

        var one = NewRoot(folder, "ip1");
        for (var i = 0; i < 40; i++)
        {
            Touch(one, "夹" + i % 5, $"图{i}.jpg");
            var file = Path.Combine(one, "夹" + i % 5, $"图{i}.jpg");
            File.WriteAllText(file, new string('x', 10 + i));
            File.SetLastWriteTimeUtc(file, new DateTime(2026, 1, 1, 0, i, 0, DateTimeKind.Utc));
        }
        using var index = new FileIndexService(Path.Combine(folder, "ip.json"));
        await index.RebuildAsync(new[] { one }, None, null, default);
        var two = Path.Combine(folder, "ip2", "root");
        Directory.CreateDirectory(Path.GetDirectoryName(two)!);
        var other = NewRoot(folder, "ip3");
        for (var i = 0; i < 40; i++)File.WriteAllText(Path.Combine(other, $"图{i}.jpg"), "别的内容");
        check("换地址：内容不一样的不认", index.LooksSame(one, other) == Evidence.Different, "");
        Directory.Move(one, two); // 同一份内容换了个地方，就像换了 IP
        check("换地址：内容一样的认得出", index.LooksSame(one, two) == Evidence.Same, "");
        check("换地址：索引里没有旧地址的东西、对面整个不见了，都不下结论", index.LooksSame(two, one) == Evidence.Unsure && index.LooksSame(one, one + "没有") == Evidence.Unsure, "");
        var count = index.Count;
        var moved = await index.MoveRootAsync(one, two);
        var hit = index.Search("图7", SearchCategory.All, 20)[0];
        check("换地址：不扫描，路径全部改好，马上能搜", moved == count && File.Exists(hit.FullPath) && hit.RootPath == two && Directory.Exists(hit.ParentPath), moved.ToString());
        Directory.CreateDirectory(one);
        Touch(one, "夹0", "图0.jpg");
        Touch(one, "夹0", "图1.jpg");
        using (var both = new FileIndexService(Path.Combine(folder, "both.json")))
        {
            await both.RebuildAsync(new[] { one, two }, None, null, default);
            check("换地址：以前两个地址都扫过的，合并后不重复", both.HasAnyUnder(new[] { one }) && await both.MoveRootAsync(one, two) > 0 && !both.HasAnyUnder(new[] { one }) && Hits(both, "图0") == 1 && both.Search("图0", SearchCategory.All, 20).Count == 1, both.Count.ToString());
        }
        var quick = await index.RebuildAsync(new[] { two }, None, null, default, quick: true);
        check("换地址：随后的快速核对沿用全部文件夹，不重新列", quick.ReusedDirectories == 5 && index.Count == count, quick.ReusedDirectories.ToString());
    }

    // ---------------- 没扫完 ----------------

    private static void UpdateMoments(Action<string, bool, string> check)
    {
        static TimeSpan M(double minutes) => TimeSpan.FromMinutes(minutes);
        var away = new UpdateMoment(false, false, false, AppVisible: true, ImportantScan: false, TimeSpan.Zero, M(10));
        var almost = TimeSpan.FromSeconds(599);
        check("更新时机：离开满 10 分钟才更新，9 分 59 秒不行", UpdateTiming.CanApply(away) && !UpdateTiming.CanApply(away with { Idle = almost }), "");
        check("更新时机：没在用、窗口收起，不用等 10 分钟", UpdateTiming.CanApply(away with { AppVisible = false, Idle = M(0) }), "");
        var scanning = away with { ImportantScan = true, ScanRunning = M(30) };
        check("更新时机：没扫完时，离开 0、9:59、10、11 分钟、5 小时都不打断",
            new[] { M(0), almost, M(10), M(11), M(300) }.All(x => !UpdateTiming.CanApply(scanning with { Idle = x }) && !UpdateTiming.CanApply(scanning with { Idle = x, AppVisible = false })), "");
        check("更新时机：扫描卡了 6 小时以上，不再一直挡着更新", UpdateTiming.CanApply(scanning with { ScanRunning = M(361) }) && !UpdateTiming.CanApply(scanning with { ScanRunning = M(359) }), "");
        check("更新时机：没扫完但离线、没在扫，照常更新", UpdateTiming.CanApply(away with { ImportantScan = false }), "");
        check("更新时机：拖文件、有别的窗口、刚挑完文件，都不更新",
            !UpdateTiming.CanApply(away with { DraggingOut = true }) && !UpdateTiming.CanApply(away with { OtherWindows = true }) && !UpdateTiming.CanApply(away with { HasCollected = true, AppVisible = false, Idle = M(1) }), "");
        check("底栏：没扫完不显示“实时同步”，扫完才显示",
            !IndexSummaryText.For(20, true, 0).Contains("实时同步") && IndexSummaryText.For(20, true, 0).Contains("还没扫完") && IndexSummaryText.For(160, false, 0) == "160 个文件 · 实时同步" && IndexSummaryText.For(0, true, 0) == "尚未建立索引", IndexSummaryText.For(20, true, 0));
    }

    /// <summary>同事遇到的：设置好了，却只有实时监听捡到的 20 个文件。</summary>
    private static async Task UnfinishedScan(Action<string, bool, string> check, string folder)
    {
        var old = NewRoot(folder, "unfinished-old");
        for (var i = 0; i < 300; i++) Touch(old, "夹" + i % 20, $"MC{i}.jpg");
        var now = Path.Combine(folder, "unfinished-new", "root");
        Directory.CreateDirectory(Path.GetDirectoryName(now)!);
        using var index = new FileIndexService(Path.Combine(folder, "unfinished.json"));
        await index.RebuildAsync(new[] { old }, None, null, default);
        check("没扫完：正常扫完的算扫过", index.LooksScanned(old), "");

        var failed = await index.RebuildAsync(new[] { now }, None, null, default); // 换了地址，刚好连不上
        check("没扫完：连不上时要记下来", failed.IncompleteRoots.Contains(now), "");
        Directory.Move(old, now);
        var fresh = Enumerable.Range(0, 20).Select(i => Path.Combine(now, "夹1", $"新{i}.jpg")).ToArray();
        foreach (var file in fresh) File.WriteAllText(file, "x");
        await index.ApplyChangesAsync(fresh, None);
        check("没扫完：只有实时监听捡到的 20 个，不能当成扫过", index.Count == 20 && !index.LooksScanned(now), index.Count.ToString());
        var scanned = new List<string>();
        var groups = RootAddresses.Group(new[] { now }, None, None);
        check("没扫完：会被列入补扫", RootAddresses.Unscanned(groups, scanned).SequenceEqual(new[] { now }), "");
        var resumed = await index.RebuildAsync(new[] { now }, None, null, default, quick: true); // 自动补扫
        check("没扫完：补扫一次就搜得到了", resumed.IncompleteRoots.Count == 0 && Hits(index, "MC164") == 1 && index.LooksScanned(now), index.Count.ToString());

        const string a = @"\\A\素材", b = @"\\B\素材";
        var both = RootAddresses.Group(new[] { a, b }, new[] { b }, new[] { RootAddresses.PairKey(a, b)! });
        check("没扫完：同一份的两个地址，扫过一个就行", RootAddresses.Unscanned(both, new[] { a }).Count == 0 && RootAddresses.Unscanned(both, None).SequenceEqual(new[] { b }), "");

        // 扫到一半被停掉
        using var half = new FileIndexService(Path.Combine(folder, "half.json"));
        using var stop = new CancellationTokenSource();
        var cancelled = false;
        try { await half.RebuildAsync(new[] { now }, None, new StopAtOnce(stop), stop.Token); } catch (OperationCanceledException) { cancelled = true; }
        await half.ApplyChangesAsync(fresh, None);
        check("没扫完：中途停止后只剩零星文件，也不能当成扫过", cancelled && !half.LooksScanned(now), half.Count.ToString());
        var shared = Enumerable.Range(0, 200).Select(i => new FileEntry { Name = $"同事{i}.jpg", FullPath = Path.Combine(now, $"同事{i}.jpg"), ParentPath = now, RootPath = now, Extension = ".jpg" }).ToList();
        check("没扫完：可以先换成同事的索引；扫完整的不会被覆盖",
            await half.ImportAsync(shared, None) == 0 && await half.ImportAsync(shared, None, replace: true) == 200 && await index.ImportAsync(shared, None) == 0, half.Count.ToString());

        // 服务器刚重启：目录在，但是空的
        Directory.Move(now, now + "-真的");
        Directory.CreateDirectory(now);
        var before = index.Count;
        var empty = await index.RebuildAsync(new[] { now }, None, null, default);
        check("突然变空：保留原来的索引，等下再扫", index.Count == before && empty.IncompleteRoots.Contains(now) && empty.Errors.Count == 1, index.Count.ToString());
        Directory.Delete(now);
        Directory.Move(now + "-真的", now);
        var back = await index.RebuildAsync(new[] { now }, None, null, default);
        check("突然变空：恢复后正常", back.IncompleteRoots.Count == 0 && index.Count == before, index.Count.ToString());
        foreach (var file in fresh) File.Delete(file);
        await index.RebuildAsync(new[] { now }, None, null, default, quick: true);
        check("真的删掉一部分：照常去掉", index.Count == before - 20, index.Count.ToString());
    }

    private sealed class StopAtOnce(CancellationTokenSource stop) : IProgress<IndexProgress>
    {
        public void Report(IndexProgress value) => stop.Cancel();
    }

    // ---------------- 诊断 ----------------

    private static async Task Hang(Action<string, bool, string> check, string folder)
    {
        foreach (var (input, expected) in new[]
        {
            (@"取帧失败 12 ms：\\NAS\设计部\新品 保密\主图 1.mp4", @"取帧失败 12 ms：\\NAS\设计部\….mp4"),
            (@"Could not find file '\\192.168.1.2\素材\a b\it's.psd'.", @"Could not find file '\\192.168.1.2\素材\….psd'."),
            (@"C:\Users\zhangsan\Desktop", @"C:\…"),
            (@"\\NAS\设计部", @"\\NAS\设计部"),
            ("搜索：5 项，12 ms", "搜索：5 项，12 ms")
        }) check("诊断：去掉文件名 " + expected, Diagnostics.Mask(input) == expected, Diagnostics.Mask(input));

        // 用一个线程冒充界面线程，中间卡 700 ms
        var log = Path.Combine(folder, "hang", "hang.log");
        using var queue = new System.Collections.Concurrent.BlockingCollection<Action>();
        var ui = new Thread(() => { foreach (var action in queue.GetConsumingEnumerable()) action(); }) { IsBackground = true };
        ui.Start();
        using (new HangWatch(log, queue.Add, () => "界面线程在等", TimeSpan.FromMilliseconds(250), TimeSpan.FromMilliseconds(20)))
        {
            await Task.Delay(400);
            check("看门狗：正常时不记", !File.Exists(log), "");
            queue.Add(() => { using (Diagnostics.Step("拖出 3 个文件")) Thread.Sleep(900); });
            await Task.Delay(600);
            check("看门狗：还卡着就已经写进文件", File.Exists(log) && File.ReadAllText(log).Contains("正在做：拖出 3 个文件 · 界面线程在等"), "");
            await Task.Delay(700);
            var lines = Diagnostics.TailLines(log, 10);
            check("看门狗：恢复后补上总时长，只记一次", lines.Count == 2 && lines[1].Contains("恢复 · 一共"), string.Join(" / ", lines));
        }
        queue.CompleteAdding();
    }

    // ---------------- 共享盘守卫 ----------------

    private static async Task Guard(Action<string, bool, string> check)
    {
        const string file = @"\\NAS\设计部\a\1.psd";
        var realProbe = ShareGuard.Probe;
        var realRetry = ShareGuard.RetryInterval;
        using var hang = new ManualResetEventSlim(false);
        var hanging = false;
        var calls = 0;
        var recovered = 0;
        var down = 0;
        void OnRecovered(string root) => Interlocked.Increment(ref recovered);
        void OnDown(string root) => Interlocked.Increment(ref down);
        ShareGuard.Recovered += OnRecovered;
        ShareGuard.WentDown += OnDown;
        try
        {
            ShareGuard.Reset();
            ShareGuard.RetryInterval = TimeSpan.FromMilliseconds(100);
            ShareGuard.Probe = path =>
            {
                Interlocked.Increment(ref calls);
                if (Volatile.Read(ref hanging)) hang.Wait(); // 像断开的 NAS：一直不返回
                return path.EndsWith("没有.psd", StringComparison.Ordinal) ? PathStatus.Missing : PathStatus.Exists;
            };

            check("守卫：认得出共享盘根目录", ShareGuard.RootOf(file) == @"\\NAS\设计部" && ShareGuard.RootOf(@"z:\x\y") == @"Z:\" && ShareGuard.RootOf("/tmp/x") is null, "");
            check("守卫：正常时文件在 / 不在分得清",
                await ShareGuard.CheckAsync(file, TimeSpan.FromSeconds(2)) == PathStatus.Exists &&
                await ShareGuard.CheckAsync(@"\\NAS\设计部\没有.psd", TimeSpan.FromSeconds(2)) == PathStatus.Missing, "");
            calls = 0;
            for (var i = 0; i < 200; i++) await ShareGuard.EnsureReachableAsync(file);
            check("守卫：刚确认过就不再问（200 次访问 0 次额外探测）", calls == 0, calls.ToString());

            ShareGuard.Reset();
            Volatile.Write(ref hanging, true);
            var watch = Stopwatch.StartNew();
            var task = ShareGuard.CheckAsync(file, TimeSpan.FromMilliseconds(400));
            var returned = watch.ElapsedMilliseconds;
            check("断开：点“打开”的那一刻马上返回，不卡界面", returned < 200, returned + " ms");
            var status = await task;
            check("断开：到时间就放弃，说共享盘没反应", status == PathStatus.Unreachable && watch.ElapsedMilliseconds < 2000, watch.ElapsedMilliseconds + " ms");
            check("断开：标记下来，通知一次", ShareGuard.IsDown(file) && down == 1, down.ToString());

            calls = 0;
            watch.Restart();
            var results = await Task.WhenAll(Enumerable.Range(0, 500).Select(i => ShareGuard.EnsureReachableAsync($@"\\NAS\设计部\{i}.jpg")));
            check("断开：500 张缩略图一起问，立刻都放弃", results.All(x => !x) && watch.ElapsedMilliseconds < 500, watch.ElapsedMilliseconds + " ms");
            check("断开：不堆积卡住的线程", calls <= 1, calls.ToString());
            check("断开：别的共享盘不受影响", !ShareGuard.IsDown(@"\\NAS2\素材\1.jpg"), "");

            Volatile.Write(ref hanging, false);
            hang.Set();
            for (var i = 0; i < 40 && ShareGuard.IsDown(file); i++) await Task.Delay(50);
            await Task.Delay(50);
            check("恢复：自动发现并通知一次", !ShareGuard.IsDown(file) && recovered == 1, recovered.ToString());
            check("恢复：马上能打开", await ShareGuard.CheckAsync(file, TimeSpan.FromSeconds(2)) == PathStatus.Exists, "");

            // 有的服务器不让看共享根目录，下面的文件夹能看
            ShareGuard.Reset();
            ShareGuard.Probe = path => path == @"\\NAS\设计部" ? PathStatus.Unreachable : PathStatus.Exists;
            check("守卫：根目录看不了、里面能看，不算断开", await ShareGuard.EnsureReachableAsync(file), "");
        }
        finally
        {
            hang.Set();
            ShareGuard.Recovered -= OnRecovered;
            ShareGuard.WentDown -= OnDown;
            ShareGuard.Probe = realProbe;
            ShareGuard.RetryInterval = realRetry;
            ShareGuard.Reset();
        }
    }
}
