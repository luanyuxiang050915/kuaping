using System.Numerics;

namespace Kvm.Core;

/// <summary>记录当前处于按下状态的键和鼠标键，用于断线/退出时补发释放，防止卡键。</summary>
public sealed class PressedState
{
    private readonly Dictionary<ushort, KeyEvent> _keys = new();
    private int _buttonMask;

    public int KeyCount => _keys.Count;
    public int ButtonMask => _buttonMask;
    public bool IsKeyDown(ushort vk) => _keys.ContainsKey(vk);
    public bool IsButtonDown(MouseButtonId b) => (_buttonMask & (1 << (int)b)) != 0;
    public IEnumerable<KeyEvent> KeysDown => _keys.Values;

    public void Key(in KeyEvent e)
    {
        if (e.Down) _keys[e.Vk] = e;
        else _keys.Remove(e.Vk);
    }

    public void Button(MouseButtonId b, bool down)
    {
        int bit = 1 << (int)b;
        if (down) _buttonMask |= bit;
        else _buttonMask &= ~bit;
    }

    /// <summary>取出所有按下的键对应的抬起事件，并清空。</summary>
    public List<KeyEvent> DrainReleasedKeys()
    {
        var list = new List<KeyEvent>(_keys.Count);
        foreach (var k in _keys.Values) list.Add(k with { Down = false });
        _keys.Clear();
        return list;
    }

    /// <summary>取出所有按下的鼠标键对应的抬起事件，并清空。</summary>
    public List<MouseButtonEvent> DrainReleasedButtons()
    {
        var list = new List<MouseButtonEvent>(5);
        for (int i = 0; i < 5; i++)
        {
            if ((_buttonMask & (1 << i)) != 0) list.Add(new MouseButtonEvent((MouseButtonId)i, false));
        }
        _buttonMask = 0;
        return list;
    }

    public void Clear()
    {
        _keys.Clear();
        _buttonMask = 0;
    }

    public int Count => _keys.Count + BitOperations.PopCount((uint)_buttonMask);
}
