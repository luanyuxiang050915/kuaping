using System.Diagnostics;
using System.Reflection;
using Kvm.Core;
using Kvm.Tests;

if (args.Length >= 3 && args[0] == "probe")
{
    // 端到端探针：对真实运行中的被控端 exe 做一次配对/认证并发送无害事件
    string host = args[1];
    int port = int.Parse(args[2]);
    string? pin = args.Length > 3 ? args[3] : null;

    var res = await KvmClient.ConnectAsync(host, port, "PROBE-CLIENT", null, pin, CancellationToken.None);
    Console.WriteLine($"connected newlyPaired={res.NewlyPaired} peer={res.PeerName}");
    using (var sender = new InputSender(res.Client))
    {
        sender.EnqueueReleaseAll();
        sender.EnqueueControlState(true);
        await Task.Delay(200);
        sender.EnqueueControlState(false);
        await Task.Delay(400);
    }
    await res.Client.DisposeAsync();
    Console.WriteLine("probe done");
    return 0;
}

var methods = typeof(Tests)
    .GetMethods(BindingFlags.Public | BindingFlags.Static)
    .Where(m => m.ReturnType == typeof(Task) && m.GetParameters().Length == 0)
    .OrderBy(m => m.MetadataToken)
    .ToList();

int passed = 0, failed = 0;
foreach (var m in methods)
{
    var sw = Stopwatch.StartNew();
    try
    {
        await (Task)m.Invoke(null, null)!;
        passed++;
        Console.WriteLine($"  PASS  {m.Name}  ({sw.ElapsedMilliseconds} ms)");
    }
    catch (Exception ex)
    {
        failed++;
        var inner = ex is TargetInvocationException tie ? tie.InnerException ?? ex : ex;
        Console.WriteLine($"  FAIL  {m.Name}: {inner.Message}");
    }
}

Console.WriteLine();
Console.WriteLine($"通过 {passed}，失败 {failed}");
return failed == 0 ? 0 : 1;
