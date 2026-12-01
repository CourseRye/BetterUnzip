using Microsoft.UI.Dispatching;
using OnlyUnzip.Core;

namespace OnlyUnzip.App;

public static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        WinRT.ComWrappersSupport.InitializeComWrappers();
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
}
