using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using Kvm.Core;

namespace Kvm.Tests;

internal static class Check
{
    public static void True(bool cond, string msg)
    {
        if (!cond) throw new Exception("断言失败: " + msg);
    }

    public static void Equal<T>(T expected, T actual, string msg)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
            throw new Exception($"断言失败: {msg}（期望={expected}，实际={actual}）");
    }

    public static async Task<T> ThrowsAsync<T>(Func<Task> action, string msg) where T : Exception
    {
        try
        {
            await action();
        }
        catch (T ex)
        {
            return ex;
        }
        catch (Exception ex)
        {
            throw new Exception($"断言失败: {msg}（期望 {typeof(T).Name}，实际 {ex.GetType().Name}: {ex.Message}）");
        }
        throw new Exception($"断言失败: {msg}（期望抛出 {typeof(T).Name}，实际没有异常）");
    }

    public static async Task WaitUntil(Func<bool> cond, string msg, int timeoutMs = 3000)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (!cond())
        {
            if (sw.ElapsedMilliseconds > timeoutMs) throw new Exception("等待超时: " + msg);
            await Task.Delay(10);
        }
    }
}

internal sealed class RecordingSink : IInputSink
{
    private readonly object _gate = new();
    private readonly List<object> _entries = new();

    public int Count
    {
        get { lock (_gate) return _entries.Count; }
    }

    public List<object> Snapshot()
    {
        lock (_gate) return new List<object>(_entries);
    }

    public void Key(in KeyEvent e) { lock (_gate) _entries.Add(e); }
    public void MouseMove(short dx, short dy) { lock (_gate) _entries.Add(new MouseMoveEvent(dx, dy)); }
    public void MouseButton(MouseButtonId button, bool down) { lock (_gate) _entries.Add(new MouseButtonEvent(button, down)); }
    public void MouseWheel(short delta, bool horizontal) { lock (_gate) _entries.Add(new MouseWheelEvent(delta, horizontal)); }
    public void ReleaseAll() { lock (_gate) _entries.Add("ReleaseAll"); }
}

internal static class Net
{
    public static int FreeTcpPort()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        int port = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return port;
    }

    public static int FreeUdpPort()
    {
        using var u = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        return ((IPEndPoint)u.Client.LocalEndPoint!).Port;
    }
}
