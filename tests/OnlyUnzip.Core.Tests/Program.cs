using System.Diagnostics;
using OnlyUnzip.Core;

// 轻量测试运行器：不依赖任何 NuGet 包，本地和 GitHub Actions 都能直接运行。
// 用法：OnlyUnzip.Core.Tests [7-Zip 路径] [测试名过滤]

var sevenZip = args.Length > 0 ? args[0] : Environment.GetEnvironmentVariable("SEVENZIP") ?? "";
if (!File.Exists(sevenZip))
{
    Console.WriteLine($"找不到 7-Zip：{sevenZip}");
    return 2;
}
var filter = args.Length > 1 ? args[1] : null;
var t = new Tests(sevenZip);
var tests = typeof(Tests).GetMethods()
    .Where(m => m.Name.StartsWith("T_", StringComparison.Ordinal))
    .Where(m => filter is null || m.Name.Contains(filter, StringComparison.OrdinalIgnoreCase))
    .ToList();
int pass = 0, fail = 0;
foreach (var m in tests)
{
    var sw = Stopwatch.StartNew();
    try
    {
        t.ResetWorkDir();
        if (m.Invoke(t, null) is Task task) await task;
        pass++;
        Console.WriteLine($"PASS {m.Name} ({sw.ElapsedMilliseconds} ms)");
    }
    catch (Exception e)
    {
        fail++;
        var inner = e is System.Reflection.TargetInvocationException { InnerException: { } ie } ? ie : e;
        Console.WriteLine($"FAIL {m.Name}: {inner.GetType().Name}: {inner.Message}");
        Console.WriteLine(inner.StackTrace?.Split('\n').FirstOrDefault(l => l.Contains("Tests.cs") || l.Contains("Core")) ?? "");
    }
}
Console.WriteLine($"\n共 {pass + fail} 项，通过 {pass}，失败 {fail}");
return fail == 0 ? 0 : 1;
