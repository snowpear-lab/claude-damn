using System.Diagnostics;
using System.IO;
using ClaudeDamn.Core;

/// <summary>Process ownership uses synthetic trees. The shutdown check owns its disposable child process.</summary>
internal static class OpenedProgramTests
{
    private const string Sid = "S-1-5-21-test";
    private const string Cli = @"C:\Users\Me\.local\bin\claude.exe";
    private const string Node = @"C:\Program Files\nodejs\node.exe";
    private const string Chrome = @"C:\Program Files\Google\Chrome\Application\chrome.exe";

    private static readonly (int Id, int Parent, string Path, bool Window)[] Claude =
    [
        (10, 1, @"C:\Users\Me\AppData\Local\Programs\Claude\Claude.exe", true),
        (11, 10, @"C:\Users\Me\AppData\Local\Programs\Claude\resources\helper.exe", true),
        (12, 10, @"C:\Users\Me\AppData\Local\Claude-Data\claude-code\claude.exe", false),
        (13, 12, @"C:\Program Files\Git\bin\bash.exe", false),
        (14, 13, Node, false),
        (15, 13, @"C:\Program Files\Git\mingw64\libexec\git-core\git-remote-https.exe", false),
        (16, 13, @"C:\Python\pythonw3.13.exe", true),
        (17, 16, @"C:\Python\python.exe", false),
        (18, 10, @"C:\Users\Me\.local\bin\uvw.exe", true),
        (19, 13, "", true) // its path cannot be read
    ];

    private static readonly (int Id, int Parent, string Path, bool Window)[] Opened =
    [
        (30, 13, @"C:\Users\Me\AppData\Local\Kingsoft\WPS Office\office6\wps.exe", true),
        (31, 30, @"C:\Users\Me\AppData\Local\Kingsoft\WPS Office\office6\wpscloudsvr.exe", true),
        (32, 14, Chrome, true),
        (33, 32, Chrome, true),
        (34, 10, @"C:\Program Files\Microsoft VS Code\Code.exe", true),
        (35, 34, @"C:\Windows\System32\WindowsPowerShell\v1.0\powershell.exe", false),
        (43, 41, @"C:\Users\Me\AppData\Local\Kingsoft\WPS Office\office6\et.exe", true)
    ];

    // One session runs in T3 Code, the other in a terminal of the editor that was opened from Claude.
    private static readonly (int Id, int Parent, string Path, bool Window)[] CliSessions =
        [(36, 35, Cli, false), (37, 36, Node, false), (41, 40, Cli, false), (42, 41, Node, false)];

    public static Task RunAsync(ICollection<string> failures)
    {
        void Check(bool ok, string message) { if (!ok) failures.Add("从 Claude 打开的程序：" + message); }
        var rows = Claude.Concat(Opened).Concat(CliSessions).Append((40, 1, @"C:\Apps\T3 Code (Beta).exe", true)).ToArray();
        VerifyTree(rows, Check);
        VerifyTree(rows.Reverse().ToArray(), Check);
        VerifyProgramKind(Check);
        VerifyShutdown(Check);
        return Task.CompletedTask;
    }

    private static void VerifyShutdown(Action<bool, string> check)
    {
        using var child = Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"), "/d /q")
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true
        })!;
        try
        {
            var (path, sid) = ProcessSnapshot.InspectProcess(child.Id);
            var target = new ProcessInfo(child.Id, Environment.ProcessId, "cmd.exe", path, sid);
            var session = child.SessionId;
            check(!WindowsProcessInspector.TryStopOwned(target, session + 1, force: true) &&
                !WindowsProcessInspector.TryStopOwned(target with { Path = Chrome }, session, force: true) &&
                !WindowsProcessInspector.TryStopOwned(target with { UserSid = Sid }, session, force: true) &&
                !child.HasExited, "会话、路径或用户不匹配时不得关闭程序");
            check(WindowsProcessInspector.TryStopOwned(target, session, force: true) && child.WaitForExit(3000),
                "可关闭核实过的测试子进程");
        }
        finally
        {
            child.StandardInput.Close();
            if (!child.WaitForExit(3000)) child.Kill();
        }
    }

    private static void VerifyTree((int Id, int Parent, string Path, bool Window)[] rows, Action<bool, string> check)
    {
        var entries = rows.Select(p => new RawProcessEntry(p.Id, p.Parent,
            p.Path.Length > 0 ? Path.GetFileName(p.Path) : "unknown.exe")).ToArray();
        var read = new List<int>();
        (string, string) Inspect(int id) { read.Add(id); return (rows.Single(p => p.Id == id).Path, Sid); }
        bool Window(string path) => rows.First(p => p.Path == path).Window;
        static bool Same(IReadOnlyList<ProcessInfo> tree, params (int Id, int Parent, string Path, bool Window)[][] expected) =>
            tree.Select(p => p.ProcessId).Order().SequenceEqual(expected.SelectMany(p => p).Select(p => p.Id).Order());

        check(Same(WindowsProcessInspector.FilterClaudeTree(entries, Inspect, Sid, isWindowProgram: Window), Claude),
            "WPS、浏览器、编辑器和它们启动的程序不算 Claude。命令行工具、Git、后台脚本、Claude 自带程序和无法读取的程序仍要检查");
        check(read.Count == read.Distinct().Count(), "每个进程只应读取一次");
        check(Same(WindowsProcessInspector.FilterCliTree(entries, Inspect, Sid, [Cli], isWindowProgram: Window), CliSessions),
            "CLI 一侧规则相同，编辑器终端里的 CLI 仍受保护");
        var gateway = WindowsProcessInspector.FilterClaudeTree(entries, Inspect, Sid, [Cli]);
        check(Same(gateway, Claude, Opened, CliSessions), "网关授权需要完整列表，否则编辑器里的 Git 会被拒绝");
        check(gateway.Where(p => !WindowsProcessInspector.BelongsToDesktop(p, gateway, Window)).Select(p => p.ProcessId).Order()
            .SequenceEqual([36, 37, 41, 42, 43]), "网关也要把编辑器终端里的 CLI 算作 CLI，断开 CLI 时才拦得住它");
    }

    private static void VerifyProgramKind(Action<bool, string> check)
    {
        check(ProcessSnapshot.IsWindowProgram(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe")) &&
            !ProcessSnapshot.IsWindowProgram(Path.Combine(Environment.SystemDirectory, "cmd.exe")), "应从文件头区分窗口程序和命令行程序");
        var path = Path.GetTempFileName();
        try
        {
            check(!ProcessSnapshot.IsWindowProgram(path) && !ProcessSnapshot.IsWindowProgram(path + ".missing"),
                "读不出类型的文件不能当作窗口程序");
            // The running test host is a command line program. Its subsystem field turns the copy into a window program.
            var image = File.ReadAllBytes(Environment.ProcessPath!);
            var subsystem = BitConverter.ToInt32(image, 0x3C) + 4 + 20 + 68;
            image[subsystem] = 2;
            File.WriteAllBytes(path, image);
            check(ProcessSnapshot.IsWindowProgram(path), "读取失败后应重新读取");
            image[subsystem] = 3;
            File.WriteAllBytes(path, image);
            check(!ProcessSnapshot.IsWindowProgram(path), "同一路径换成控制台程序后不应沿用旧判断");
            image[subsystem] = 2;
            File.WriteAllBytes(path, image);
            check(ProcessSnapshot.IsWindowProgram(path), "同一路径换回窗口程序后应重新识别");
            File.Delete(path);
            check(!ProcessSnapshot.IsWindowProgram(path), "已删除的文件不应再判为窗口程序");
        }
        finally { File.Delete(path); }
    }
}
