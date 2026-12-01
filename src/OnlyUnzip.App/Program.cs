using Microsoft.UI.Dispatching;
using OnlyUnzip.Core;

namespace OnlyUnzip.App;

public static class Program
{
    /// <summary>更新后由旧进程带上这个参数重新启动，后面跟旧进程的 PID。</summary>
    public const string UpdatedArg = "--updated";

    /// <summary>本次启动是不是刚更新完。</summary>
    public static bool JustUpdated { get; private set; }

    [STAThread]
    private static void Main(string[] args)
    {
        WinRT.ComWrappersSupport.InitializeComWrappers();
        args = WaitForOldInstance(args);
        // 点击系统通知启动时会带上以 ---- 开头的激活参数，它不是文件路径
        var paths = SingleInstance.NormalizeArgs(args.Where(a => !a.StartsWith("----", StringComparison.Ordinal)),
            Environment.CurrentDirectory);
        // 已有实例在运行时，把拖到 exe 上的文件转给它，然后直接退出
        var instance = SingleInstance.TryStart(Constants.AppName, paths);
        if (instance is null) return;

        Microsoft.UI.Xaml.Application.Start(p =>
        {
            var context = new DispatcherQueueSynchronizationContext(DispatcherQueue.GetForCurrentThread());
            SynchronizationContext.SetSynchronizationContext(context);
            _ = new App(instance, paths);
        });
        instance.Dispose();
    }

    /// <summary>更新后重启时，先等旧进程完全退出，否则会被当成第二个实例。</summary>
    private static string[] WaitForOldInstance(string[] args)
    {
        var i = Array.IndexOf(args, UpdatedArg);
        if (i < 0) return args;
        JustUpdated = true;
        if (i + 1 < args.Length && int.TryParse(args[i + 1], out var pid))
        {
            try
            {
                using var old = System.Diagnostics.Process.GetProcessById(pid);
                old.WaitForExit(15000);
            }
            catch (ArgumentException) { } // 已经退出
            catch (InvalidOperationException) { }
            return args.Where((_, k) => k != i && k != i + 1).ToArray();
        }
        return args.Where((_, k) => k != i).ToArray();
    }
}
