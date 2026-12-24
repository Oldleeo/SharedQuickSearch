using System.IO;

namespace SharedQuickSearch;

/// <summary>同一个共享文件夹的几个地址。Active：现在用的；All：用户填的全部（按填写顺序）。</summary>
public sealed record RootGroup(string Active, IReadOnlyList<string> All);

/// <summary>两个地址是不是同一份内容的结论。Unsure = 证据不够，先分开。</summary>
public enum Evidence { Unsure, Same, Different }

/// <summary>抽查用的一个文件：相对路径（带开头的分隔符）、大小、修改时间。</summary>
public sealed record FileSample(string Relative, long Size, DateTime ModifiedUtc);

/// <summary>
/// 同一台 NAS 常有几个 IP（不同楼层、不同网段）。用户可以把 \\192.0.2.17\素材 和 \\198.51.100.171\素材 都填进来，
/// 确认是同一份以后认成一个目录，索引里只存一份，哪个地址能用就用哪个。
///
/// “只有服务器地址不同”的一对地址有三种状态：
/// - 待核对：刚填进来，或者证据不够（空目录、没权限、超时、文件太少）。各算各的，索引和缩略图都不混用。
/// - 已确认同一份：合并、可以互相切换，本机缩略图共用一个身份。
/// - 已确认不同：只是碰巧同名的两台服务器，永远分开。
/// </summary>
public static class RootAddresses
{
    /// <summary>两个地址的配对，和先后顺序无关；不是“只差服务器地址”时返回 null。</summary>
    public static string? PairKey(string a, string b)
    {
        if (UncPaths.HostOf(a) is not { } hostA || UncPaths.HostOf(b) is not { } hostB) return null;
        var rest = a[(2 + hostA.Length)..];
        if (hostA.Equals(hostB, StringComparison.OrdinalIgnoreCase) || !rest.Equals(b[(2 + hostB.Length)..], StringComparison.OrdinalIgnoreCase)) return null;
        var hosts = new[] { hostA.ToLowerInvariant(), hostB.ToLowerInvariant() };
        Array.Sort(hosts, StringComparer.Ordinal);
        return $"{hosts[0]}|{hosts[1]}|{rest.ToLowerInvariant()}";
    }

    /// <summary>
    /// 按确认过的配对连成一组：A=B、B=C，三个就是一组，和填写顺序无关。
    /// 组里只要有一对确认过不同，证据就互相矛盾，整组都分开。
    /// </summary>
    private static List<List<string>> Clusters(IEnumerable<string> roots, IReadOnlyCollection<string> confirmed, IReadOnlyCollection<string> different)
    {
        var all = roots.ToList();
        var clusters = new List<List<string>>();
        var taken = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var start in all)
        {
            if (!taken.Add(start)) continue;
            var cluster = new List<string> { start };
            for (var i = 0; i < cluster.Count; i++)
                foreach (var other in all)
                    if (PairKey(cluster[i], other) is { } key && confirmed.Contains(key) && taken.Add(other)) cluster.Add(other);
            var conflict = cluster.Any(x => cluster.Any(y => PairKey(x, y) is { } key && different.Contains(key)));
            if (conflict) clusters.AddRange(cluster.Select(x => new List<string> { x }));
            else clusters.Add(cluster.OrderBy(all.IndexOf).ToList());
        }
        return clusters.OrderBy(x => all.IndexOf(x[0])).ToList();
    }

    /// <param name="active">上次在用的地址。</param>
    /// <param name="confirmed">确认过是同一份的配对（PairKey）。只有这些才合并。</param>
    /// <param name="different">确认过不同的配对。</param>
    public static IReadOnlyList<RootGroup> Group(IEnumerable<string> roots, IReadOnlyCollection<string> active, IReadOnlyCollection<string> confirmed, IReadOnlyCollection<string>? different = null) =>
        Clusters(roots, confirmed, different ?? Array.Empty<string>())
            .Select(g => new RootGroup(g.FirstOrDefault(x => active.Contains(x, StringComparer.OrdinalIgnoreCase)) ?? g[0], g)).ToList();

    /// <summary>把任意一个地址下的路径换成现在在用的地址；不相关的路径原样返回。</summary>
    public static string ToActive(string path, IReadOnlyList<RootGroup> groups)
    {
        foreach (var group in groups)
            foreach (var root in group.All)
                if (!ReferenceEquals(root, group.Active) && UncPaths.Rewrite(path, root, group.Active) is { } changed) return changed;
        return path;
    }

    /// <summary>还没有结论的配对。</summary>
    public static IReadOnlyList<(string A, string B, string Key)> PendingPairs(IReadOnlyList<string> roots, IReadOnlyCollection<string> confirmed, IReadOnlyCollection<string> different)
    {
        var result = new List<(string, string, string)>();
        var clusters = Clusters(roots, confirmed, different);
        bool Linked(string a, string b) => clusters.Any(g => g.Contains(a) && g.Contains(b)); // 通过第三个地址已经连上了
        for (var i = 0; i < roots.Count; i++)
            for (var j = i + 1; j < roots.Count; j++)
                if (PairKey(roots[i], roots[j]) is { } key && !confirmed.Contains(key) && !different.Contains(key) && !Linked(roots[i], roots[j])) result.Add((roots[i], roots[j], key));
        return result;
    }

    /// <summary>
    /// 待核对时先放一边、不扫描也不监听的地址：它连不上、索引里也没有它的东西，而另一个地址正常。
    /// 不放一边的话，每次扫描都会因为它报错，共享索引发布不了。它一恢复就重新核对。
    /// </summary>
    public static HashSet<string> Standby(IEnumerable<(string A, string B, string Key)> pending, Func<string, bool> isUp, Func<string, bool> hasEntries)
    {
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (a, b, _) in pending)
        {
            var (upA, upB) = (isUp(a), isUp(b));
            if (upA && upB) continue;
            var (hasA, hasB) = (hasEntries(a), hasEntries(b));
            if (!upA && !hasA && (upB || hasB)) result.Add(a);
            else if (!upB && !hasB && (upA || hasA)) result.Add(b);
        }
        return result;
    }

    /// <summary>
    /// 排除目录对所有“可能是同一份”的地址都生效（除非确认过不同）。
    /// 索引文件里还是旧地址、还没核对完、或者写排除时用的那个地址后来删掉了，都不会让排除过的东西露出来。
    /// </summary>
    /// <param name="identities">EffectiveIdentities 算出来的地址身份，包括已经从目录里删掉的地址。</param>
    public static IReadOnlyList<string> ExpandExclusions(IReadOnlyList<string> exclusions, IReadOnlyList<string> roots, IReadOnlyCollection<string> different, IReadOnlyDictionary<string, string>? identities = null)
    {
        string? Identity(string root) => identities is not null && identities.TryGetValue(root.ToLowerInvariant(), out var value) ? value : null;
        var known = roots.Concat(identities?.Keys ?? Enumerable.Empty<string>()).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var result = new List<string>(exclusions);
        foreach (var exclusion in exclusions)
            foreach (var from in known)
                foreach (var to in roots)
                {
                    if (PairKey(from, to) is not { } key || different.Contains(key)) continue;
                    // 已经不在目录里的地址：只有确认过是同一份的才算
                    if (!roots.Contains(from, StringComparer.OrdinalIgnoreCase) && (Identity(from) is not { } id || !id.Equals(Identity(to), StringComparison.OrdinalIgnoreCase))) continue;
                    if (UncPaths.Rewrite(exclusion, from, to) is { } alias) result.Add(alias);
                }
        return result.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>
    /// 删掉了一个地址、另一个还留着（或者换成了另一个）：写在删掉的那个下面的路径怎么办。
    /// 确认过是同一份：换到留着的下面。确认过不同：不动。还没确认：keepUnsure 时原样保留、另外加一条到留着的下面（排除规则宁可多藏），否则不动。
    /// </summary>
    public static List<string> Rebase(IEnumerable<string> paths, IReadOnlyList<string> before, IReadOnlyList<string> after, IReadOnlyCollection<string> confirmed, IReadOnlyCollection<string> different, bool keepUnsure)
    {
        var moves = new List<(string From, string To, bool Sure)>();
        foreach (var from in before.Where(x => !after.Contains(x, StringComparer.OrdinalIgnoreCase)))
        {
            var targets = after.Where(to => PairKey(from, to) is { } key && !different.Contains(key)).ToList();
            if (targets.FirstOrDefault(to => confirmed.Contains(PairKey(from, to)!)) is { } sure) moves.Add((from, sure, true));
            else if (keepUnsure) moves.AddRange(targets.Select(to => (from, to, false)));
        }
        var result = new List<string>();
        foreach (var path in paths)
        {
            var changes = moves.Select(x => (Path: UncPaths.Rewrite(path, x.From, x.To), x.Sure)).Where(x => x.Path is not null).ToList();
            if (!changes.Any(x => x.Sure)) result.Add(path);
            result.AddRange(changes.Select(x => x.Path!));
        }
        return result.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>还没完整扫过的目录。几个地址是同一份时，任意一个扫过就算。</summary>
    public static IReadOnlyList<string> Unscanned(IEnumerable<RootGroup> groups, IReadOnlyCollection<string> scanned) =>
        groups.Where(g => !g.All.Any(x => scanned.Contains(x, StringComparer.OrdinalIgnoreCase))).Select(g => g.Active).ToList();

    /// <summary>目录的增减只是同一份内容的地址增减（不需要重新扫描）。</summary>
    public static bool SameDirectories(IReadOnlyList<string> before, IReadOnlyList<RootGroup> after) =>
        before.All(x => after.Any(g => g.All.Contains(x, StringComparer.OrdinalIgnoreCase)))
        && after.All(g => g.All.Any(x => before.Contains(x, StringComparer.OrdinalIgnoreCase)));

    // ================= 缩略图身份 =================

    // 本机缩略图缓存按固定的一个地址起名：确认时定下来就存进设置，之后换地址、调换填写顺序、删掉其中一个都不变
    private static volatile (string From, string To)[] _primary = Array.Empty<(string, string)>();

    /// <summary>记下 a、b 共用一个身份。以前定过的沿用，都没定过就用 a。</summary>
    public static void ShareIdentity(IDictionary<string, string> identities, string a, string b)
    {
        string? Known(string root) => identities.TryGetValue(root.ToLowerInvariant(), out var value) ? value : null;
        var keep = Known(a) ?? Known(b) ?? a;
        var retired = Known(b);
        foreach (var key in identities.Where(x => retired is not null && x.Value.Equals(retired, StringComparison.OrdinalIgnoreCase)).Select(x => x.Key).ToList()) identities[key] = keep;
        identities[a.ToLowerInvariant()] = keep;
        identities[b.ToLowerInvariant()] = keep;
    }

    /// <summary>
    /// 存下来的身份是历史记录，真正生效的在这里按最终的全部结论重新算，和点选、确认的先后顺序无关。
    /// 分组只看现在填着的目录，和 Group、PendingPairs 用同一份结论：索引分开的，缩略图一定也分开。
    /// 已经删掉的地址只用来沿用旧缩略图的名字：它只和一组相连、又没有矛盾时才算数，不能靠它把两组连起来。
    /// </summary>
    public static IReadOnlyDictionary<string, string> EffectiveIdentities(IReadOnlyList<string> roots, IReadOnlyDictionary<string, string> saved, IReadOnlyCollection<string> confirmed, IReadOnlyCollection<string> different)
    {
        var removed = saved.Values.Concat(saved.Keys).Distinct(StringComparer.OrdinalIgnoreCase).Where(x => !roots.Contains(x, StringComparer.OrdinalIgnoreCase)).ToList();
        var groups = Clusters(roots, confirmed, different);
        // 每组能连到哪些已删掉的地址（只经过已删掉的地址，不穿过别的组）
        var links = groups.Select(group =>
        {
            var reach = Clusters(group.Concat(removed), confirmed, different).FirstOrDefault(x => group.All(x.Contains)) ?? group;
            return reach.Where(x => !group.Contains(x)).ToList();
        }).ToList();
        var result = new Dictionary<string, string>();
        for (var i = 0; i < groups.Count; i++)
        {
            var members = groups[i].Concat(links[i].Where(x => links.Where((_, n) => n != i).All(other => !other.Contains(x, StringComparer.OrdinalIgnoreCase)))).ToList();
            if (members.Count < 2) continue;
            // 历史记录有好几个时取固定的一个，不受填写顺序影响
            var canonical = members.Select(x => saved.TryGetValue(x.ToLowerInvariant(), out var value) ? value : null)
                .Where(x => x is not null && members.Contains(x, StringComparer.OrdinalIgnoreCase))
                .OrderBy(x => x, StringComparer.OrdinalIgnoreCase).FirstOrDefault() ?? members[0];
            foreach (var root in members) result[root.ToLowerInvariant()] = canonical;
        }
        return result;
    }

    /// <param name="identities">EffectiveIdentities 算出来的，不能直接用存下来的记录。</param>
    public static void SetIdentities(IReadOnlyDictionary<string, string> identities) =>
        _primary = identities.Where(x => !x.Key.Equals(x.Value, StringComparison.OrdinalIgnoreCase)).Select(x => (x.Key, x.Value)).ToArray();

    public static string Primary(string path)
    {
        foreach (var (from, to) in _primary)
            if (path.StartsWith(from, StringComparison.OrdinalIgnoreCase) && UncPaths.Rewrite(path, from, to) is { } changed) return changed;
        return path;
    }

    // ================= 核对是不是同一份（会访问共享盘，只在后台线程调用） =================

    private const int EnoughFiles = 12;
    private const int EnoughFolders = 3;
    private const int EnoughVariety = 8;

    /// <summary>
    /// 把一边抽出来的文件拿到另一边看：相对路径、大小、修改时间都一样才算对上。
    /// 至少 12 个文件、分布在 3 个以上文件夹、大小和时间各有 8 种以上才下结论（一批同时生成的同样大的文件说明不了问题）；九成五以上对得上 = 同一份，一半以下 = 不同，中间的不下结论。
    /// </summary>
    public static Evidence Compare(IEnumerable<FileSample> samples, string target)
    {
        int looked = 0, same = 0;
        var folders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var sizes = new HashSet<long>();
        var times = new HashSet<long>();
        foreach (var sample in samples)
        {
            sizes.Add(sample.Size);
            times.Add(sample.ModifiedUtc.Ticks / TimeSpan.TicksPerSecond);
            var path = target + sample.Relative;
            try
            {
                var info = new FileInfo(path);
                var found = info.Exists;
                if (!found && ShareGuard.ProbePath(path) != PathStatus.Missing) return Evidence.Unsure; // 断线、没权限：不能当成“没有这个文件”
                looked++;
                folders.Add(Path.GetDirectoryName(path) ?? "");
                if (found && info.Length == sample.Size && Math.Abs((info.LastWriteTimeUtc - sample.ModifiedUtc).TotalSeconds) <= 2) same++;
            }
            catch { return Evidence.Unsure; }
        }
        if (looked < EnoughFiles || folders.Count < EnoughFolders) return Evidence.Unsure;
        if (same >= looked * 0.95) return sizes.Count >= EnoughVariety && times.Count >= EnoughVariety ? Evidence.Same : Evidence.Unsure;
        // 大半对不上：先确认对面的目录本身还在，免得把刚断开当成“内容不同”
        return same <= looked * 0.5 && ShareGuard.ProbePath(target) == PathStatus.Exists ? Evidence.Different : Evidence.Unsure;
    }

    /// <summary>
    /// 两边都通：各抽一批到对面核对。两个方向都对得上、抽几个文件比内容也一样，才算同一份；
    /// 两个方向都对不上才算不同（一边暂时是空的、或者只是另一边的一部分，都不下结论）。和先后顺序无关。
    /// 注意：这里的“同一份”只是抽查没发现差别，镜像、备份盘也会这样，不能当成证明，不能据此自动合并。
    /// </summary>
    public static Evidence Verify(string a, string b)
    {
        try
        {
            var sample = Sample(a);
            var forward = Compare(sample, b);
            var backward = Compare(Sample(b), a);
            if (forward == Evidence.Different && backward == Evidence.Different) return Evidence.Different;
            if (forward != Evidence.Same || backward != Evidence.Same) return Evidence.Unsure;
            return sample.Take(12).All(x => SameContent(a + x.Relative, b + x.Relative)) ? Evidence.Same : Evidence.Unsure;
        }
        catch { return Evidence.Unsure; }
    }

    /// <summary>比开头和结尾各 64 KB：大小、时间都一样而内容不同的，一般在这里就看得出来，又不用整份读。</summary>
    private static bool SameContent(string a, string b)
    {
        using var first = new FileStream(a, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var second = new FileStream(b, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        if (first.Length != second.Length) return false;
        const int block = 64 * 1024;
        byte[] Read(FileStream stream, long offset)
        {
            var buffer = new byte[Math.Min(block, stream.Length - offset)];
            stream.Position = offset;
            stream.ReadExactly(buffer);
            return buffer;
        }
        return Read(first, 0).AsSpan().SequenceEqual(Read(second, 0)) &&
            (first.Length <= block || Read(first, first.Length - block).AsSpan().SequenceEqual(Read(second, second.Length - block)));
    }

    /// <summary>
    /// 最可靠的证明：从 a 往全组缓存文件夹里放一个随机名字的小文件，从 b 能读到同样的内容，就一定是同一个文件夹。
    /// 只写 .共享速搜缓存，用完马上删。写不了或读不到只表示“没证明出来”，不能说明不同。
    /// </summary>
    /// <param name="a">正在核对的目录。缓存必须和它在同一个共享里，别的共享里的公共缓存证明不了这个目录。</param>
    public static bool ProveSameFolder(string a, string b, string cacheA, string cacheB) =>
        UncPaths.ShareRoot(a) is { } shareA && UncPaths.ShareRoot(b) is { } shareB
        && shareA.Equals(UncPaths.ShareRoot(cacheA), StringComparison.OrdinalIgnoreCase) && shareB.Equals(UncPaths.ShareRoot(cacheB), StringComparison.OrdinalIgnoreCase)
        && ProveSameFolder(cacheA, cacheB);

    internal static bool ProveSameFolder(string cacheA, string cacheB)
    {
        if (!Path.GetFileName(cacheA.TrimEnd('\\', '/')).Equals(PathRules.TeamCacheFolderName, StringComparison.OrdinalIgnoreCase)) return false;
        var name = ".same-" + Guid.NewGuid().ToString("N");
        var file = Path.Combine(cacheA, name);
        try
        {
            if (!Directory.Exists(cacheA) || !Directory.Exists(cacheB)) return false;
            File.WriteAllText(file, name);
            return File.ReadAllText(Path.Combine(cacheB, name)) == name;
        }
        catch { return false; }
        finally { try { File.Delete(file); } catch { } }
    }

    /// <summary>从很多子文件夹里抽文件：每个文件夹最多 3 个，最多看 80 个文件夹、抽 40 个文件。空文件没有区分度，不要。</summary>
    private static List<FileSample> Sample(string root)
    {
        var random = new Random();
        var result = new List<FileSample>();
        var pending = new List<string> { root };
        for (var visited = 0; visited < 80 && pending.Count > 0 && result.Count < 40; visited++)
        {
            var index = random.Next(pending.Count);
            var folder = pending[index];
            pending.RemoveAt(index);
            var files = new List<FileInfo>();
            foreach (var item in new DirectoryInfo(folder).EnumerateFileSystemInfos("*", new EnumerationOptions { IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint }).Take(2000))
            {
                if (item is DirectoryInfo) { if (!PathRules.IsInIgnoredFolder(item.Name)) pending.Add(item.FullName); }
                else if (item is FileInfo { Length: > 0 } file) files.Add(file);
            }
            for (var i = 0; i < 3 && files.Count > 0; i++)
            {
                var pick = random.Next(files.Count);
                result.Add(new FileSample(files[pick].FullName[root.TrimEnd('\\', '/').Length..], files[pick].Length, files[pick].LastWriteTimeUtc));
                files.RemoveAt(pick);
            }
        }
        return result;
    }
}
