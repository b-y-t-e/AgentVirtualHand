using AgentVirtualHand.Server;

namespace AgentVirtualHand.Assist.Safety;

/// <summary>
/// Zgoda osoby przy komputerze na zmiany (exec, skrypty, zapis plikow). Ustawiana TYLKO z okna assist -
/// nie ma endpointu ani zmiennej srodowiskowej, ktore by ja wlaczaly. Stan w pamieci: po restarcie
/// zamknieta. Na okreslony czas albo do odznaczenia. W wersji safe nie da sie jej otworzyc.
/// </summary>
public sealed class ChangeAccess(TimeProvider clock) : IChangeGate
{
    private readonly Lock _lock = new();
    private bool _allowed;
    private DateTimeOffset? _until;

    public ChangeAccess() : this(TimeProvider.System) { }

    /// <summary>Czy wersja w ogole pozwala na zmiany (avh-assist-safe: nigdy).</summary>
    public static bool CanEverAllow => !AssistEdition.IsSafe;

    public bool ChangesAllowed
    {
        get
        {
            lock (_lock)
                return CanEverAllow && _allowed && (_until is not { } until || clock.GetUtcNow() < until);
        }
    }

    /// <summary>Czy zgoda byla dana i wlasnie minal jej czas - okno ma ja wtedy zdjac (i zatrzymac procesy).</summary>
    public bool HasExpired
    {
        get
        {
            lock (_lock)
                return _allowed && _until is { } until && clock.GetUtcNow() >= until;
        }
    }

    /// <summary>Koniec zgody; null = bez limitu albo brak zgody.</summary>
    public DateTimeOffset? Until
    {
        get { lock (_lock) return _allowed ? _until : null; }
    }

    public TimeSpan? Remaining
    {
        get
        {
            lock (_lock)
            {
                if (!_allowed || _until is not { } until) return null;
                var left = until - clock.GetUtcNow();
                return left > TimeSpan.Zero ? left : TimeSpan.Zero;
            }
        }
    }

    public string DeniedMessage => ChangeGates.ReadOnlyHint + (CanEverAllow
        ? " Running commands or changing files needs the person at this computer to tick 'Allow changes' in the Support window - ask them if a change is really needed."
        : " This edition never allows changes.");

    /// <summary>Otwiera bramke na <paramref name="duration"/> (null = do odznaczenia).</summary>
    public void Allow(TimeSpan? duration)
    {
        if (!CanEverAllow) return;
        if (duration is { } d && d <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(duration));
        lock (_lock)
        {
            _allowed = true;
            _until = duration is { } span ? clock.GetUtcNow() + span : null;
        }
    }

    public void Revoke()
    {
        lock (_lock)
        {
            _allowed = false;
            _until = null;
        }
    }
}
