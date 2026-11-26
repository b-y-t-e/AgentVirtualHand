using AgentVirtualHand.Assist.Safety;

namespace AgentVirtualHand.Assist.Desktop;

/// <summary>
/// Zgoda osoby przy komputerze na podglad i sterowanie pulpitem. Ustawiana TYLKO z okna assist -
/// nie ma endpointu, ktory by ja wlaczal. Stan zyje w pamieci: po restarcie wszystko jest wylaczone.
/// Sterowanie wymaga podgladu - zdjecie podgladu zdejmuje tez sterowanie. W wersji safe sterowania nie ma wcale.
/// </summary>
public sealed class DesktopAccess
{
    private volatile bool _view;
    private volatile bool _control;
    private int _controlRevocation;

    internal int ControlRevocation => Volatile.Read(ref _controlRevocation);

    public bool CanView
    {
        get => _view;
        set
        {
            _view = value;
            if (!value) CanControl = false;
        }
    }

    public bool CanControl
    {
        get => _view && _control;
        set
        {
            var allowed = value && _view && !AssistEdition.IsSafe;
            if (!allowed && _control)
            {
                _control = false;
                Interlocked.Increment(ref _controlRevocation);
            }
            else _control = allowed;
        }
    }

    /// <summary>Recent operation text and optional live activity (true for control, false for view).</summary>
    public event Action<string, bool?>? Activity;

    internal void Report(string text, bool? liveControl) => Activity?.Invoke(text, liveControl);
}
