using System.Diagnostics;
using System.IO;
using System.Text.RegularExpressions;

namespace SharedQuickSearch;

/// <summary>
/// 清理旧版本更新程序 / 安装程序在 %TEMP%\.net 下解压的运行库。
/// 文件夹名就是程序文件名。还在运行的程序有的运行库要到退出时才加载，这时“没被占用”不等于“用不着”：
/// 1.13.6 的更新器就是删了自己的 vcruntime140_cor3.dll，退出时崩了一次。所以先看程序在不在运行，再看文件有没有被占用；有一样不对，整个文件夹都不动。
/// </summary>
public static class ExtractedRuntime
{
    // 只认“共享速搜-1.2.3”和“共享速搜-1.2.3-安装”，后面可以带浏览器加的“ (1)”
    private static readonly Regex Name = new(@"^共享速搜-(\d+\.\d+\.\d+)(-安装)?( ?\(\d+\))?$", RegexOptions.CultureInvariant);

    public static string DefaultFolder => Path.Combine(Path.GetTempPath(), ".net");

    /// <summary>删掉已经用不着的，返回删了几个。只能在主程序里调用，更新器和安装程序不要清理。</summary>
    public static int Clean(string folder, string currentVersion, Func<string, bool> isRunning)
    {
        var removed = 0;
        try
        {
            if (!Directory.Exists(folder)) return 0;
            foreach (var item in Directory.EnumerateDirectories(folder, "共享速搜-*").ToList())
            {
                try
                {
                    var name = Path.GetFileName(item);
                    if (Name.Match(name) is not { Success: true } match || UpdateRules.Compare(match.Groups[1].Value, currentVersion) > 0) continue;
                    if (InUse(item) || isRunning(name)) continue;
                    Directory.Delete(item, recursive: true);
                    removed++;
                }
                catch { }
            }
        }
        catch { }
        return removed;
    }

    /// <summary>有没有同名程序在运行。查不出来就当作在运行。</summary>
    public static bool IsRunning(string name)
    {
        try
        {
            if (string.Equals(Path.GetFileNameWithoutExtension(Environment.ProcessPath), name, StringComparison.OrdinalIgnoreCase)) return true;
            var found = Process.GetProcessesByName(name);
            foreach (var process in found) process.Dispose();
            return found.Length > 0;
        }
        catch { return true; }
    }

    private static bool InUse(string folder)
    {
        foreach (var file in Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories))
        {
            // 已经加载的 DLL 不能以写方式打开
            try { using var probe = new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None); }
            catch { return true; }
        }
        return false;
    }
}
