namespace Kvm.Core;

public readonly record struct HotkeyDef(bool Ctrl, bool Alt, bool Shift, bool Win, uint Vk)
{
    private static readonly Dictionary<string, uint> Named = BuildNamed();
    private static readonly Dictionary<uint, string> ReverseNamed = Named
        .GroupBy(kv => kv.Value).ToDictionary(g => g.Key, g => g.First().Key);

    private static Dictionary<string, uint> BuildNamed()
    {
        var d = new Dictionary<string, uint>(StringComparer.OrdinalIgnoreCase);
        for (int i = 1; i <= 24; i++) d["F" + i] = (uint)(0x70 + i - 1);
        d["SPACE"] = 0x20; d["TAB"] = 0x09; d["PAUSE"] = 0x13;
        d["SCROLLLOCK"] = 0x91; d["SCROLL"] = 0x91;
        d["INSERT"] = 0x2D; d["HOME"] = 0x24; d["PAGEUP"] = 0x21;
        d["END"] = 0x23; d["PAGEDOWN"] = 0x22; d["CAPSLOCK"] = 0x14;
        d["PRINTSCREEN"] = 0x2C; d["APPS"] = 0x5D;
        d["SEMICOLON"] = 0xBA; d["EQUALS"] = 0xBB; d["COMMA"] = 0xBC; d["MINUS"] = 0xBD;
        d["PERIOD"] = 0xBE; d["SLASH"] = 0xBF; d["BACKTICK"] = 0xC0; d["LBRACKET"] = 0xDB;
        d["BACKSLASH"] = 0xDC; d["RBRACKET"] = 0xDD; d["QUOTE"] = 0xDE;
        return d;
    }

    public static bool IsModifierVk(uint vk) => vk is
        0x10 or 0x11 or 0x12 or 0x5B or 0x5C or   // 通用 Shift/Ctrl/Alt/LWin/RWin
        0xA0 or 0xA1 or 0xA2 or 0xA3 or 0xA4 or 0xA5; // 左右专用

    public static bool TryParse(string? text, out HotkeyDef def)
    {
        def = default;
        if (string.IsNullOrWhiteSpace(text)) return false;
        var parts = text.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length == 0) return false;

        bool ctrl = false, alt = false, shift = false, win = false;
        uint vk = 0;
        foreach (var part in parts)
        {
            switch (part.ToUpperInvariant())
            {
                case "CTRL":
                case "CONTROL":
                    ctrl = true;
                    continue;
                case "ALT":
                    alt = true;
                    continue;
                case "SHIFT":
                    shift = true;
                    continue;
                case "WIN":
                case "WINDOWS":
                    win = true;
                    continue;
            }

            if (vk != 0) return false; // 只能有一个主键
            if (!TryParseKey(part, out vk)) return false;
        }

        if (vk == 0 || IsModifierVk(vk)) return false;
        if (!ctrl && !alt && !shift && !win) return false; // 至少一个修饰键，防止误触
        def = new HotkeyDef(ctrl, alt, shift, win, vk);
        return true;
    }

    private static bool TryParseKey(string token, out uint vk)
    {
        vk = 0;
        if (token.Length == 1)
        {
            char c = char.ToUpperInvariant(token[0]);
            if ((c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9'))
            {
                vk = c;
                return true;
            }
        }
        return Named.TryGetValue(token, out vk);
    }

    public string KeyName
    {
        get
        {
            if (Vk >= 'A' && Vk <= 'Z') return ((char)Vk).ToString();
            if (Vk >= '0' && Vk <= '9') return ((char)Vk).ToString();
            if (ReverseNamed.TryGetValue(Vk, out var name)) return name;
            return "0x" + Vk.ToString("X2");
        }
    }

    public override string ToString()
    {
        var parts = new List<string>(5);
        if (Ctrl) parts.Add("Ctrl");
        if (Alt) parts.Add("Alt");
        if (Shift) parts.Add("Shift");
        if (Win) parts.Add("Win");
        parts.Add(KeyName);
        return string.Join("+", parts);
    }
}

/// <summary>
/// 纯逻辑的热键识别器：喂入每一次按键，返回是否应该吞掉该事件，以及是否触发了切换。
/// 只跟踪修饰键状态，与 Win32 钩子解耦，方便单测。
/// </summary>
public sealed class HotkeyStateMachine
{
    private readonly HotkeyDef _def;
    private readonly HashSet<uint> _down = new();
    private bool _keyConsumedDown;

    public HotkeyDef Definition => _def;

    public HotkeyStateMachine(HotkeyDef def)
    {
        _def = def;
    }

    public void Reset()
    {
        _down.Clear();
        _keyConsumedDown = false;
    }

    public bool Process(uint vk, bool down, out bool toggled)
    {
        toggled = false;

        if (HotkeyDef.IsModifierVk(vk))
        {
            if (down) _down.Add(vk);
            else _down.Remove(vk);
            return false;
        }

        if (vk != _def.Vk) return false;

        if (down)
        {
            if (_keyConsumedDown) return true;      // 按住不放产生的重复按下
            if (!ModifiersMatch()) return false;
            _keyConsumedDown = true;
            toggled = true;
            return true;
        }

        if (_keyConsumedDown)
        {
            _keyConsumedDown = false;
            return true;                            // 吞掉与已消费按下对应的抬起
        }
        return false;
    }

    private bool ModifiersMatch()
    {
        bool ctrl = _down.Contains(0x11) || _down.Contains(0xA2) || _down.Contains(0xA3);
        bool alt = _down.Contains(0x12) || _down.Contains(0xA4) || _down.Contains(0xA5);
        bool shift = _down.Contains(0x10) || _down.Contains(0xA0) || _down.Contains(0xA1);
        bool win = _down.Contains(0x5B) || _down.Contains(0x5C);
        return ctrl == _def.Ctrl && alt == _def.Alt && shift == _def.Shift && win == _def.Win;
    }
}
