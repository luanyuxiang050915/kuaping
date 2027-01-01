namespace Kvm.Core;

/// <summary>被控端把收到的事件注入本机系统的出口。测试里可替换为记录器。</summary>
public interface IInputSink
{
    void Key(in KeyEvent e);
    void MouseMove(short dx, short dy);
    void MouseButton(MouseButtonId button, bool down);
    void MouseWheel(short delta, bool horizontal);
    void ReleaseAll();
}

public sealed class NullInputSink : IInputSink
{
    public static readonly NullInputSink Instance = new();
    public void Key(in KeyEvent e) { }
    public void MouseMove(short dx, short dy) { }
    public void MouseButton(MouseButtonId button, bool down) { }
    public void MouseWheel(short delta, bool horizontal) { }
    public void ReleaseAll() { }
}
