using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace SharedQuickSearch;

/// <summary>
/// 诊断：记最近做过什么（只在内存里，最多 80 条）、界面卡住时正在做什么（写进本机 hang.log）。
/// 只在本机，不自动发送；用户点“复制诊断信息”才会放进剪贴板。
/// 记录里不写文件名和搜索内容，只写动作、数量和耗时。
/// </summary>
public static class Diagnostics
{
    private const int MaxNotes = 80;
    private static readonly Queue<string> NoteQueue = new();
    private static volatile string _step = "";

    public static void Note(string text)
    {
        lock (NoteQueue)
        {
            NoteQueue.Enqueue($"{DateTime.Now:HH:mm:ss.f} {Mask(text)}");
            while (NoteQueue.Count > MaxNotes) NoteQueue.Dequeue();
        }
    }

    public static IReadOnlyList<string> Notes(int last) { lock (NoteQueue) return NoteQueue.TakeLast(last).ToList(); }

    /// <summary>界面线程正在做的事。卡住时看门狗会把它写进日志。</summary>
    public static string CurrentStep => _step;

    /// <summary>标记界面线程开始做一件可能会卡的事，Dispose 时结束。只在界面线程上用。</summary>
    public static IDisposable Step(string name)
    {
        var previous = _step;
        _step = name;
        return new StepScope(previous);
    }

    private sealed class StepScope(string previous) : IDisposable
    {
        public void Dispose() => _step = previous;
    }

    // ================= 去掉文件名 =================

    // \\服务器\共享 或 盘符 留着（判断是哪个共享盘要用），后面的文件夹和文件名换成 …，只留扩展名
    private static readonly Regex PathPattern = new(
        @"(?<root>\\\\[^\\/\s'""“”]+\\[^\\/\r\n'""“”]+|(?<![A-Za-z])[A-Za-z]:)(?<rest>[\\/](?:[^\r\n'""“”]|'(?![\s.,:;)）]|$))*)?",
        RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.Multiline);
    private static readonly Regex ExtensionPattern = new(@"\.[A-Za-z0-9]{1,5}$", RegexOptions.Compiled);

    public static string Mask(string text) => PathPattern.Replace(text, match =>
    {
        var rest = match.Groups["rest"].Value;
        if (rest.Length <= 1) return match.Value;
        return match.Groups["root"].Value + @"\…" + ExtensionPattern.Match(rest.TrimEnd()).Value;
    });

    /// <summary>日志文件的最后几行（去掉文件名）。读不到返回空。</summary>
    public static IReadOnlyList<string> TailLines(string path, int lines, int maxLineLength = 240)
    {
        try
        {
            if (!File.Exists(path)) return Array.Empty<string>();
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            const int window = 64 * 1024;
            var cut = stream.Length > window;
            if (cut) stream.Seek(-window, SeekOrigin.End);
            using var reader = new StreamReader(stream, Encoding.UTF8);
            var all = reader.ReadToEnd().Split('\n').Skip(cut ? 1 : 0).Select(x => x.TrimEnd()).Where(x => x.Length > 0);
            // 先去掉文件名再截断：反过来会把路径切成认不出来的半截
            return all.TakeLast(lines).Select(Mask).Select(x => x.Length > maxLineLength ? x[..maxLineLength] + "…" : x).ToList();
        }
        catch { return Array.Empty<string>(); }
    }
}

/// <summary>
/// 界面看门狗：每秒请界面线程应一声，超过 3 秒没应就记下来。
/// 卡住的当下就写进文件，用户强制关掉程序也留得住；恢复后再补一行总共卡了多久。
/// </summary>
public sealed class HangWatch : IDisposable
{
    private readonly Action<Action> _post;
    private readonly Func<string>? _describeThread;
    private readonly string _logPath;
    private readonly TimeSpan _threshold;
    private readonly TimeSpan _interval;
    private readonly ManualResetEventSlim _stop = new(false);

    /// <param name="post">把一个动作交给界面线程（不等待）。</param>
    /// <param name="describeThread">卡住时说一下界面线程是在忙还是在等（后台线程调用）。</param>
    public HangWatch(string logPath, Action<Action> post, Func<string>? describeThread = null, TimeSpan? threshold = null, TimeSpan? interval = null)
    {
        _logPath = logPath;
        _post = post;
        _describeThread = describeThread;
        _threshold = threshold ?? TimeSpan.FromSeconds(3);
        _interval = interval ?? TimeSpan.FromSeconds(1);
        new Thread(Loop) { IsBackground = true, Name = "界面看门狗", Priority = ThreadPriority.AboveNormal }.Start();
    }

    private void Loop()
    {
        while (!_stop.Wait(_interval))
        {
            var answered = 0;
            try { _post(() => Volatile.Write(ref answered, 1)); } catch { return; }
            var start = Environment.TickCount64;
            var logged = false;
            var last = start;
            while (Volatile.Read(ref answered) == 0)
            {
                if (_stop.Wait(50)) return;
                var now = Environment.TickCount64;
                // 自己也停了好几秒：是电脑睡眠了，不是界面卡住。重新计时
                if (now - last > 5000) { start = now; }
                last = now;
                if (logged || now - start < _threshold.TotalMilliseconds) continue;
                logged = true;
                var step = Diagnostics.CurrentStep;
                string thread;
                try { thread = _describeThread?.Invoke() ?? ""; } catch { thread = ""; }
                last = Environment.TickCount64;
                Write($"卡住 · 正在做：{(step.Length > 0 ? step : "未标记")}{(thread.Length > 0 ? " · " + thread : "")}{Recent()}");
            }
            if (logged) Write($"恢复 · 一共 {(Environment.TickCount64 - start) / 1000.0:F1} 秒");
        }
    }

    private static string Recent()
    {
        var notes = Diagnostics.Notes(3);
        return notes.Count == 0 ? "" : " · 之前：" + string.Join(" ｜ ", notes);
    }

    private void Write(string text)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_logPath)!);
            if (File.Exists(_logPath) && new FileInfo(_logPath).Length > 128 * 1024) File.Move(_logPath, _logPath + ".old", overwrite: true);
            File.AppendAllText(_logPath, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {Diagnostics.Mask(text)}\n", Encoding.UTF8);
        }
        catch { }
    }

    public void Dispose() => _stop.Set();
}
