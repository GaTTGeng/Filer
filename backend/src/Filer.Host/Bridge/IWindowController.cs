namespace Filer.Host.Bridge;

public sealed record WindowStateSnapshot(
    bool IsMaximized,
    bool IsMinimized,
    bool IsFocused);

public interface IWindowController
{
    WindowStateSnapshot GetState();
    void Minimize();
    WindowStateSnapshot ToggleMaximize();
    void Close();
    void StartDrag();
    void SetModalBackdrop(bool visible);

    event EventHandler<WindowStateSnapshot>? StateChanged;
}

public sealed class NoOpWindowController : IWindowController
{
    private WindowStateSnapshot _state = new(IsMaximized: false, IsMinimized: false, IsFocused: true);

    public event EventHandler<WindowStateSnapshot>? StateChanged;

    public WindowStateSnapshot GetState() => _state;

    public void Minimize()
    {
        _state = _state with { IsMinimized = true, IsFocused = false };
        StateChanged?.Invoke(this, _state);
    }

    public WindowStateSnapshot ToggleMaximize()
    {
        _state = _state with { IsMaximized = !_state.IsMaximized, IsMinimized = false };
        StateChanged?.Invoke(this, _state);
        return _state;
    }

    public void Close()
    {
        // No-op in headless mode.
    }

    public void SetModalBackdrop(bool visible) { }

    public void StartDrag()
    {
        // No-op in headless mode.
    }
}
