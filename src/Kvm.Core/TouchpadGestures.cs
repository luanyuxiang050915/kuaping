namespace Kvm.Core;

/// <summary>触控板上的一个触点，坐标为归一化后的 0..1（左上为原点）。</summary>
public readonly record struct TouchpadPoint(float X, float Y);

public enum SwipeDirection
{
    Up,
    Down,
    Left,
    Right,
}

public abstract record TouchpadGesture;

/// <summary>滚轮增量，单位为 Windows 的 WHEEL_DELTA 的分数（120 为一格）。</summary>
public sealed record ScrollGesture(int WheelX, int WheelY) : TouchpadGesture;

/// <summary>双指缩放，语义是 Ctrl + 滚轮。</summary>
public sealed record ZoomGesture(int WheelDelta) : TouchpadGesture;

public sealed record SwipeGesture(SwipeDirection Direction) : TouchpadGesture;

public sealed record TapGesture(int Fingers) : TouchpadGesture;

/// <summary>
/// 最近一次收到触控板指针事件 / 鼠标按键的时间。
/// 供鼠标钩子判断滚轮或按键是否来自触控板（已由手势引擎处理），避免两条路径重复转发。
/// </summary>
public static class TouchpadActivity
{
    private static long _lastPointerMs;
    private static long _lastButtonMs;

    public static void Mark() => Volatile.Write(ref _lastPointerMs, Environment.TickCount64);

    public static bool IsRecent(int windowMs = 250)
    {
        long last = Volatile.Read(ref _lastPointerMs);
        return last != 0 && Environment.TickCount64 - last < windowMs;
    }

    public static void MarkButton() => Volatile.Write(ref _lastButtonMs, Environment.TickCount64);

    public static bool IsButtonRecent(int windowMs = 200)
    {
        long last = Volatile.Read(ref _lastButtonMs);
        return last != 0 && Environment.TickCount64 - last < windowMs;
    }

    public static void Clear()
    {
        Volatile.Write(ref _lastPointerMs, 0);
        Volatile.Write(ref _lastButtonMs, 0);
    }
}

/// <summary>
/// 触控板多指手势识别（纯逻辑，可单测）。
/// 输入是每一帧的触点集合（id → 归一化坐标），输出是滚动 / 缩放 / 三指滑动 / 多指轻触。
/// </summary>
public sealed class TouchpadGestureEngine
{
    /// <summary>手指扫过整块触控板对应的滚轮单位总量（120 = 一格）。</summary>
    public const float UnitsPerFullSweep = 2400f;

    /// <summary>双指距离拉开到原来的两倍对应的缩放滚轮单位总量。</summary>
    public const float ZoomUnitsPerFullPinch = 720f;

    public const int StepUnits = 120;
    public const int EndFlushMin = 20;

    public const float TapMaxMove = 0.035f;
    public const int TapMaxMs = 320;
    public const float SwipeThreshold = 0.22f;
    public const float PinchEnterRatio = 1.12f;

    private double _scrollGain;
    private double _zoomGain;
    private bool _naturalScroll;

    private readonly Dictionary<uint, TouchpadPoint> _prev = new();
    private bool _started;
    private long _startMs;
    private long _now;
    private int _maxFingers;
    private float _moved;
    private TouchpadPoint _startCentroid;
    private float _swipeDx;
    private float _swipeDy;
    private bool _zooming;
    private float _pinchRefDist;
    private float _pinchPrevDist;
    private float _zoomAcc;
    private float _accX;
    private float _accY;

    public TouchpadGestureEngine(double scrollGain = 1.0, double zoomGain = 1.0, bool naturalScroll = false)
    {
        Configure(scrollGain, zoomGain, naturalScroll);
    }

    /// <summary>运行时修改灵敏度 / 滚动方向（下一次手势立即生效）。</summary>
    public void Configure(double scrollGain, double zoomGain, bool naturalScroll)
    {
        _scrollGain = scrollGain <= 0 ? 1.0 : scrollGain;
        _zoomGain = zoomGain <= 0 ? 1.0 : zoomGain;
        _naturalScroll = naturalScroll;
    }

    public List<TouchpadGesture> Update(IReadOnlyDictionary<uint, TouchpadPoint> contacts, long nowMs)
    {
        _now = nowMs;
        var events = new List<TouchpadGesture>(2);
        int n = contacts.Count;

        if (n == 0)
        {
            if (_started) EndGesture(events);
            return events;
        }

        var centroid = Centroid(contacts);

        if (!_started)
        {
            _started = true;
            _startMs = nowMs;
            _maxFingers = n;
            _moved = 0;
            _startCentroid = centroid;
            _swipeDx = 0;
            _swipeDy = 0;
            _zooming = false;
            _pinchRefDist = 0;
            _pinchPrevDist = 0;
            _zoomAcc = 0;
            _accX = 0;
            _accY = 0;
            Snapshot(contacts);
            return events;
        }

        _maxFingers = Math.Max(_maxFingers, n);

        if (TryCommonCentroid(contacts, out var commonNow, out var commonPrev))
        {
            float dx = commonNow.X - commonPrev.X;
            float dy = commonNow.Y - commonPrev.Y;
            _moved = Math.Max(_moved, Distance(centroid, _startCentroid));

            if (n >= 3)
            {
                _swipeDx += dx;
                _swipeDy += dy;
            }
            else if (n == 2)
            {
                HandleTwoFingers(contacts, dx, dy, events);
            }
        }

        Snapshot(contacts);
        return events;
    }

    private void HandleTwoFingers(IReadOnlyDictionary<uint, TouchpadPoint> contacts, float dx, float dy, List<TouchpadGesture> events)
    {
        bool zoomHandled = false;

        if (TryDistance(contacts, out float dist) && TryPrevDistance(contacts, out float prevDist) && prevDist > 1e-4f)
        {
            if (!_zooming)
            {
                if (_pinchRefDist <= 0) _pinchRefDist = prevDist;
                float rel = dist / _pinchRefDist;
                if (rel > PinchEnterRatio || rel < 1f / PinchEnterRatio)
                {
                    _zooming = true;
                    _pinchPrevDist = prevDist;
                    _accX = 0;
                    _accY = 0;
                }
            }

            if (_zooming)
            {
                float units = (dist - _pinchPrevDist) / _pinchRefDist * ZoomUnitsPerFullPinch * (float)_zoomGain;
                _pinchPrevDist = dist;
                _zoomAcc += units;
                EmitSteps(ref _zoomAcc, isZoom: true, events);
                zoomHandled = true;
            }
        }

        if (zoomHandled) return;

        // 传统方向（与鼠标滚轮一致）：手指向上 → 内容向下 → 滚轮为正
        float signX = _naturalScroll ? -1f : 1f;
        float signY = _naturalScroll ? 1f : -1f;
        _accX += dx * UnitsPerFullSweep * (float)_scrollGain * signX;
        _accY += dy * UnitsPerFullSweep * (float)_scrollGain * signY;

        int wx = 0, wy = 0;
        DrainFullSteps(ref _accX, ref wx);
        DrainFullSteps(ref _accY, ref wy);
        if (wx != 0 || wy != 0) events.Add(new ScrollGesture(wx, wy));
    }

    private static void EmitSteps(ref float acc, bool isZoom, List<TouchpadGesture> events)
    {
        int step = 0;
        DrainFullSteps(ref acc, ref step);
        if (step != 0 && isZoom) events.Add(new ZoomGesture(step));
    }

    private static void DrainFullSteps(ref float acc, ref int total)
    {
        while (Math.Abs(acc) >= StepUnits)
        {
            int step = (int)(Math.Abs(acc) / StepUnits) * StepUnits * Math.Sign(acc);
            total += step;
            acc -= step;
        }
    }

    private void EndGesture(List<TouchpadGesture> events)
    {
        long duration = _now - _startMs;

        if (Math.Abs(_accX) >= EndFlushMin || Math.Abs(_accY) >= EndFlushMin)
            events.Add(new ScrollGesture((int)_accX, (int)_accY));
        if (Math.Abs(_zoomAcc) >= EndFlushMin)
            events.Add(new ZoomGesture((int)_zoomAcc));

        if (duration <= TapMaxMs && _moved <= TapMaxMove)
        {
            events.Add(new TapGesture(_maxFingers));
        }
        else if (_maxFingers >= 3)
        {
            float ax = Math.Abs(_swipeDx);
            float ay = Math.Abs(_swipeDy);
            if (Math.Max(ax, ay) >= SwipeThreshold)
            {
                if (ax >= ay)
                    events.Add(new SwipeGesture(_swipeDx < 0 ? SwipeDirection.Left : SwipeDirection.Right));
                else
                    events.Add(new SwipeGesture(_swipeDy < 0 ? SwipeDirection.Up : SwipeDirection.Down));
            }
        }

        _started = false;
        _prev.Clear();
    }

    private static TouchpadPoint Centroid(IReadOnlyDictionary<uint, TouchpadPoint> c)
    {
        float sx = 0, sy = 0;
        foreach (var p in c.Values)
        {
            sx += p.X;
            sy += p.Y;
        }
        return new TouchpadPoint(sx / c.Count, sy / c.Count);
    }

    private bool TryCommonCentroid(IReadOnlyDictionary<uint, TouchpadPoint> c, out TouchpadPoint now, out TouchpadPoint prev)
    {
        float nx = 0, ny = 0, px = 0, py = 0;
        int k = 0;
        foreach (var kv in c)
        {
            if (!_prev.TryGetValue(kv.Key, out var p)) continue;
            nx += kv.Value.X;
            ny += kv.Value.Y;
            px += p.X;
            py += p.Y;
            k++;
        }
        if (k == 0)
        {
            now = default;
            prev = default;
            return false;
        }
        now = new TouchpadPoint(nx / k, ny / k);
        prev = new TouchpadPoint(px / k, py / k);
        return true;
    }

    private bool TryDistance(IReadOnlyDictionary<uint, TouchpadPoint> c, out float dist)
    {
        float x1 = 0, y1 = 0, x2 = 0, y2 = 0;
        int i = 0;
        foreach (var p in c.Values)
        {
            if (i == 0) { x1 = p.X; y1 = p.Y; }
            else if (i == 1) { x2 = p.X; y2 = p.Y; }
            i++;
        }
        dist = 0;
        if (i < 2) return false;
        dist = MathF.Sqrt((x2 - x1) * (x2 - x1) + (y2 - y1) * (y2 - y1));
        return true;
    }

    private bool TryPrevDistance(IReadOnlyDictionary<uint, TouchpadPoint> c, out float dist)
    {
        dist = 0;
        float x1 = 0, y1 = 0, x2 = 0, y2 = 0;
        int i = 0;
        foreach (var id in c.Keys)
        {
            if (!_prev.TryGetValue(id, out var p)) return false;
            if (i == 0) { x1 = p.X; y1 = p.Y; }
            else if (i == 1) { x2 = p.X; y2 = p.Y; }
            i++;
        }
        if (i < 2) return false;
        dist = MathF.Sqrt((x2 - x1) * (x2 - x1) + (y2 - y1) * (y2 - y1));
        return true;
    }

    private void Snapshot(IReadOnlyDictionary<uint, TouchpadPoint> c)
    {
        _prev.Clear();
        foreach (var kv in c) _prev[kv.Key] = kv.Value;
    }

    private static float Distance(TouchpadPoint a, TouchpadPoint b)
    {
        float dx = a.X - b.X;
        float dy = a.Y - b.Y;
        return MathF.Sqrt(dx * dx + dy * dy);
    }
}
