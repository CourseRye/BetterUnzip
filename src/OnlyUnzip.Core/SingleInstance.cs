using System.IO.Pipes;
using System.Text;

namespace OnlyUnzip.Core;

/// <summary>
/// 单实例：第二次启动时把参数通过命名管道转给已运行的程序，然后退出。
/// 旧版在第二个进程里新建了一个窗口对象，参数从未真正传给已运行的程序。
/// </summary>
public sealed class SingleInstance : IDisposable
{
    private readonly string _pipeName;
    private readonly Mutex _mutex;
    private readonly CancellationTokenSource _cts = new();

    private SingleInstance(string name, Mutex mutex)
    {
        _pipeName = name + ".pipe." + Environment.UserName;
        _mutex = mutex;
    }

    /// <summary>收到其他进程转来的路径；空列表表示只需要把窗口调到前台。</summary>
    public event Action<IReadOnlyList<string>>? ArgumentsReceived;

    /// <summary>尝试成为主实例。返回 null 表示已有实例在运行，参数已转发。</summary>
    public static SingleInstance? TryStart(string name, IReadOnlyList<string> args)
    {
        var mutex = new Mutex(true, name + ".mutex." + Environment.UserName, out var created);
        var instance = new SingleInstance(name, mutex);
        if (created)
        {
            instance.Listen();
            return instance;
        }
        mutex.Dispose();
        instance.Forward(args);
        return null;
    }

    /// <summary>把相对路径转为绝对路径，保证已运行的程序能找到文件。</summary>
    public static List<string> NormalizeArgs(IEnumerable<string> args, string workingDir) =>
        args.Where(a => !string.IsNullOrWhiteSpace(a))
            .Select(a => Path.IsPathRooted(a) ? a : Path.GetFullPath(Path.Combine(workingDir, a)))
            .ToList();

    private void Forward(IReadOnlyList<string> args)
    {
        for (var attempt = 0; attempt < 10; attempt++)
        {
            try
            {
                using var client = new NamedPipeClientStream(".", _pipeName, PipeDirection.Out);
                client.Connect(500);
                using var writer = new StreamWriter(client, new UTF8Encoding(false));
                foreach (var a in args) writer.WriteLine(a);
                writer.Flush();
                return;
            }
            catch (Exception e) when (e is TimeoutException or IOException)
            {
                Thread.Sleep(200);
            }
        }
    }

    private void Listen()
    {
        Task.Run(async () =>
        {
            while (!_cts.IsCancellationRequested)
            {
                try
                {
                    await using var server = new NamedPipeServerStream(_pipeName, PipeDirection.In, 1,
                        PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
                    await server.WaitForConnectionAsync(_cts.Token).ConfigureAwait(false);
                    using var reader = new StreamReader(server, Encoding.UTF8);
                    var lines = new List<string>();
                    string? line;
                    while ((line = await reader.ReadLineAsync().ConfigureAwait(false)) is not null)
                        if (line.Length > 0) lines.Add(line);
                    ArgumentsReceived?.Invoke(lines);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (IOException)
                {
                    await Task.Delay(100).ConfigureAwait(false);
                }
            }
        });
    }

    public void Dispose()
    {
        _cts.Cancel();
        try { _mutex.ReleaseMutex(); } catch (ApplicationException) { }
        _mutex.Dispose();
    }
}
