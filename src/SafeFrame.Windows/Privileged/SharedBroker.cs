using SafeFrame.Core.Privileged;

namespace SafeFrame.Windows.Privileged;

/// <summary>
/// One helper connection shared by all handlers during an apply/undo, so the user sees a single
/// UAC prompt per operation. <see cref="Close"/> ends the session (the helper process exits);
/// the next privileged request launches a fresh helper and asks again.
/// </summary>
public sealed class SharedBroker
{
    private readonly Func<IPrivilegedBroker> _factory;
    private readonly object _gate = new();
    private IPrivilegedBroker? _current;

    public SharedBroker(Func<IPrivilegedBroker> factory) => _factory = factory;

    public IPrivilegedBroker Get()
    {
        lock (_gate) return _current ??= _factory();
    }

    public bool IsOpen { get { lock (_gate) return _current is not null; } }

    public void Close()
    {
        IPrivilegedBroker? b;
        lock (_gate) { b = _current; _current = null; }
        b?.Dispose();
    }
}
