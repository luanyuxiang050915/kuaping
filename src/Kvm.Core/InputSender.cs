using System.Collections.Concurrent;

namespace Kvm.Core;

/// <summary>
/// 控制端发送队列：钩子线程只做非阻塞入队，独立线程把连续的鼠标移动合并成一次写入，
/// 同一批里的按键/点击会先把已累积的位移冲刷掉，保证顺序。
/// </summary>
public sealed class InputSender : IDisposable
{
    private enum Kind : byte { Move, Key, Button, Wheel, ReleaseAll, ControlState, EdgeCross }

    private readonly struct Item
    {
        public readonly Kind Kind;
        public readonly short Dx;
        public readonly short Dy;
        public readonly KeyEvent Key;
        public readonly MouseButtonEvent Button;
        public readonly MouseWheelEvent Wheel;
        public readonly bool State;
        public readonly byte Edge;
        public readonly float Ratio;

        public Item(Kind kind)
        {
            Kind = kind;
            Dx = Dy = 0;
            Key = default;
            Button = default;
            Wheel = default;
            State = false;
            Edge = 0;
            Ratio = -1f;
        }

        public Item(short dx, short dy) : this(Kind.Move) { Dx = dx; Dy = dy; }
        public Item(KeyEvent k) : this(Kind.Key) { Key = k; }
        public Item(MouseButtonEvent b) : this(Kind.Button) { Button = b; }
        public Item(MouseWheelEvent w) : this(Kind.Wheel) { Wheel = w; }
        public Item(bool state) : this(Kind.ControlState) { State = state; }
        public Item(byte edge, float ratio) : this(Kind.EdgeCross) { Edge = edge; Ratio = ratio; }
    }

    private readonly KvmClient _client;
    private readonly BlockingCollection<Item> _queue = new(new ConcurrentQueue<Item>(), 8192);
    private readonly Thread _thread;
    private readonly byte[] _buf = new byte[8192];
    private long _dropped;
    private int _disposed;

    public long DroppedCount => Volatile.Read(ref _dropped);

    public InputSender(KvmClient client)
    {
        _client = client;
        _thread = new Thread(Run)
        {
            IsBackground = true,
            Name = "KvmSender",
            Priority = ThreadPriority.AboveNormal,
        };
        _thread.Start();
    }

    public void EnqueueMove(short dx, short dy) => Add(new Item(dx, dy));
    public void EnqueueKey(in KeyEvent e) => Add(new Item(e));
    public void EnqueueButton(in MouseButtonEvent e) => Add(new Item(e));
    public void EnqueueWheel(in MouseWheelEvent e) => Add(new Item(e));
    public void EnqueueReleaseAll() => Add(new Item(Kind.ReleaseAll));
    public void EnqueueControlState(bool remote) => Add(new Item(remote));
    public void EnqueueEdgeCross(byte direction, float ratio = -1f) => Add(new Item(direction, ratio));

    private void Add(in Item item)
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        if (!_queue.TryAdd(item)) Interlocked.Increment(ref _dropped);
    }

    private void Run()
    {
        int len = 0;
        int dx = 0, dy = 0;

        while (true)
        {
            Item item;
            try
            {
                if (!_queue.TryTake(out item, Timeout.Infinite)) break;
            }
            catch (InvalidOperationException) { break; } // CompleteAdding 且队列已空

            while (true)
            {
                if (item.Kind == Kind.Move)
                {
                    dx += item.Dx;
                    dy += item.Dy;
                }
                else
                {
                    if (dx != 0 || dy != 0)
                    {
                        len = AppendMove(len, dx, dy);
                        dx = 0;
                        dy = 0;
                    }
                    if (len > _buf.Length - 32)
                    {
                        Flush(len);
                        len = 0;
                    }
                    len = Append(len, item);
                }

                if (len > _buf.Length - 32)
                {
                    Flush(len);
                    len = 0;
                }

                if (!_queue.TryTake(out item)) break;
            }

            if (dx != 0 || dy != 0)
            {
                len = AppendMove(len, dx, dy);
                dx = 0;
                dy = 0;
            }
            if (len > 0)
            {
                Flush(len);
                len = 0;
            }
        }
    }

    private int AppendMove(int len, int dx, int dy)
    {
        short sx = (short)Math.Clamp(dx, short.MinValue, short.MaxValue);
        short sy = (short)Math.Clamp(dy, short.MinValue, short.MaxValue);
        return len + Frames.WriteMouseMove(_buf.AsSpan(len), sx, sy);
    }

    private int Append(int len, in Item item)
    {
        switch (item.Kind)
        {
            case Kind.Key: return len + Frames.WriteKey(_buf.AsSpan(len), item.Key);
            case Kind.Button: return len + Frames.WriteMouseButton(_buf.AsSpan(len), item.Button);
            case Kind.Wheel: return len + Frames.WriteMouseWheel(_buf.AsSpan(len), item.Wheel);
            case Kind.ReleaseAll: return len + Frames.WriteReleaseAll(_buf.AsSpan(len));
            case Kind.ControlState: return len + Frames.WriteControlState(_buf.AsSpan(len), item.State);
            case Kind.EdgeCross: return len + Frames.WriteEdgeCross(_buf.AsSpan(len), item.Edge, item.Ratio);
            default: return len;
        }
    }

    private void Flush(int len) => _client.SendBlocking(_buf.AsSpan(0, len));

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        try { _queue.CompleteAdding(); } catch { }
        try { _thread.Join(1000); } catch { }
        try { _queue.Dispose(); } catch { }
    }
}
