using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using AgentVirtualHand.Assist.Desktop;
using AgentVirtualHand.Assist.Diagnostics;
using AgentVirtualHand.Assist.Safety;
using AgentVirtualHand.Server;
using AgentVirtualHand.Services;
using AgentVirtualHand.ViewModels;
using Avalonia.Threading;

namespace AgentVirtualHand.Assist.ViewModels;

/// <summary>
/// Minimalny ekran pomocy ("assist"): po uruchomieniu sam stawia link, sam wystawia kod i wpuszcza
/// kazda maszyne na caly czas dzialania aplikacji. Pokazuje kod, licznik i opcje autostartu.
/// Zamkniecie okna odcina wszystkich i zatrzymuje link.
/// </summary>
public sealed class AssistViewModel : INotifyPropertyChanged
{
    // Dostep "na zawsze" = do konca dzialania aplikacji. Stan zyje w pamieci, wiec zamkniecie konczy sesje.
    private static readonly TimeSpan ForeverWindow = TimeSpan.FromDays(3650);

    private readonly SessionManager _sessions = new() { SessionDuration = ForeverWindow };
    private readonly ShellRunner _shell = new();
    private readonly RemoteHttpServer _server;
    private readonly LinkHost _link;
    private readonly DispatcherTimer _timer;

    private bool _inviting;
    private string _code = "";
    private int _connected;
    private readonly AssistStartup _startup = new();
    private bool _autostartEnabled;
    private string _startupError = "";

    // Podglad i sterowanie pulpitem: zgoda tylko z tego okna, w pamieci (po restarcie wylaczone).
    private readonly DesktopAccess _desktop = new();
    private DateTimeOffset _lastDesktopActivity = DateTimeOffset.MinValue;
    private bool _lastActivityWasControl;

    // Zmiany (exec, zapis plikow): domyslnie zamkniete, otwiera je tylko checkbox w tym oknie.
    private readonly ChangeAccess _changes = new();
    private DurationChoice _changeDuration = DurationChoices[0];

    // Pelny slad tego, co robia pomocnicy (i czego im odmowiono) - okno pokazuje tylko kilka ostatnich.
    private readonly AuditLog _auditLog = AuditLog.ForThisEdition();

    public AssistViewModel()
    {
        if (OperatingSystem.IsWindows())
        {
            try { _autostartEnabled = _startup.IsEnabled(); }
            catch (Exception ex) { StartupError = $"Cannot read startup setting: {ex.Message}"; }
        }

        _server = CreateServer();
        _desktop.Activity += (text, liveControl) => Dispatcher.UIThread.Post(() => OnDesktopActivity(text, liveControl));
        _link = new LinkHost(_sessions) { Changes = _changes };

        _sessions.Audit += _auditLog.Write;
        _server.Audit += _auditLog.Write;
        _link.Audit += _auditLog.Write;

        // Uzycie kodu jest juz zgoda na wpuszczenie - kazda maszyna, ktora dolaczy, dostaje dostep od razu.
        _link.PeerJoined += peer => _sessions.Open(peer.Key, peer.Name);
        _sessions.Changed += () => Dispatcher.UIThread.Post(Refresh);
        _link.Changed += () => Dispatcher.UIThread.Post(Refresh);

        _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _timer.Tick += (_, _) => Refresh();
        _timer.Start();

        _ = StartAsync();
    }

    private RemoteHttpServer CreateServer()
    {
        RemoteHttpServer? server = null;
        void Audit(string kind, string text) => server?.ReportAudit(kind, text);

        var diag = new DiagApi(_shell, Audit, text => Dispatcher.UIThread.Post(() => OnDesktopActivity(text, null)));
        var desktop = OperatingSystem.IsWindows() ? new DesktopApi(_desktop, Audit) : null;
        server = new RemoteHttpServer(_sessions, _shell)
        {
            Changes = _changes,
            ExtraEndpoints = api =>
            {
                diag.Map(api);
                desktop?.Map(api);
            },
            ExtraHelp = () => DiagHelp.Markdown(_changes.ChangesAllowed) + (desktop is null ? "" : DesktopHelp.Markdown()),
        };
        return server;
    }

    // --- zmiany ---

    public sealed record DurationChoice(string Label, TimeSpan? Span)
    {
        public override string ToString() => Label;
    }

    public static IReadOnlyList<DurationChoice> DurationChoices { get; } =
    [
        new("for 15 minutes", TimeSpan.FromMinutes(15)),
        new("for 1 hour", TimeSpan.FromHours(1)),
        new("for 4 hours", TimeSpan.FromHours(4)),
        new("until I untick it", null),
    ];

    public string WindowTitle => AssistEdition.WindowTitle;

    /// <summary>avh-assist-safe nie ma checkboxa zmian ani sterowania - tylko odczyt, zawsze.</summary>
    public bool CanAllowChanges => ChangeAccess.CanEverAllow;

    public bool IsSafeEdition => AssistEdition.IsSafe;

    public DurationChoice ChangeDuration
    {
        get => _changeDuration;
        set => Set(ref _changeDuration, value ?? DurationChoices[0]);
    }

    /// <summary>"Allow changes" - exec i zapis plikow. Odznaczenie zatrzymuje wszystko, co jeszcze biegnie.</summary>
    public bool ChangesAllowed
    {
        get => _changes.ChangesAllowed;
        set
        {
            if (value == _changes.ChangesAllowed || !CanAllowChanges) return;
            if (value)
            {
                _changes.Allow(_changeDuration.Span);
                ReportChanges($"Changes allowed {_changeDuration.Label}");
                RaiseChanges();
            }
            else StopChanges("Changes turned off");
        }
    }

    public bool CanPickDuration => CanAllowChanges && !_changes.ChangesAllowed;

    public string ChangesStatus => !_changes.ChangesAllowed
        ? "Read-only: the helper can look, but cannot run commands or change files."
        : _changes.Remaining is { } left
            ? $"Commands and file changes allowed - {(int)left.TotalMinutes}:{left.Seconds:00} left"
            : "Commands and file changes allowed until you untick it";

    /// <summary>
    /// Zamkniecie bramki: z okna albo po czasie. Bramka zamyka sie od razu, a procesy zabijamy poza watkiem okna -
    /// KillAll czeka na kazdy zabity proces i zamrozilby okno.
    /// </summary>
    private void StopChanges(string reason)
    {
        _changes.Revoke();
        _ = Task.Run(_shell.KillAll);
        ReportChanges($"{reason} - anything still running was stopped");
        RaiseChanges();
    }

    /// <summary>Zgoda na zmiany i jej koniec - w oknie i w logu audytu, zeby log pokazywal, co szlo za zgoda.</summary>
    private void ReportChanges(string text)
    {
        _server.ReportAudit("changes", text);
        OnDesktopActivity(text, null);
    }

    private void RaiseChanges()
    {
        OnPropertyChanged(nameof(ChangesAllowed));
        OnPropertyChanged(nameof(CanPickDuration));
        OnPropertyChanged(nameof(ChangesStatus));
    }

    // --- pulpit ---

    public bool CanShareScreen => OperatingSystem.IsWindows();

    /// <summary>Sterowanie mysza i klawiatura moze wszystko - w wersji safe go nie ma.</summary>
    public bool CanControlScreen => CanShareScreen && !AssistEdition.IsSafe;

    /// <summary>"Allow screen view" - zrzuty, lista okien, odczyt kontrolek.</summary>
    public bool ScreenView
    {
        get => _desktop.CanView;
        set
        {
            if (value == _desktop.CanView) return;
            _desktop.CanView = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(ScreenControl));
            OnPropertyChanged(nameof(DesktopStatus));
        }
    }

    /// <summary>"Allow mouse &amp; keyboard control" - klikanie i pisanie; wymaga podgladu.</summary>
    public bool ScreenControl
    {
        get => _desktop.CanControl;
        set
        {
            if (value == _desktop.CanControl || (value && !CanControlScreen)) return;
            _desktop.CanControl = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(DesktopStatus));
        }
    }

    /// <summary>Ostatnie akcje na pulpicie (najnowsza na gorze) - osoba przy komputerze widzi, co sie dzieje.</summary>
    public ObservableCollection<string> DesktopLog { get; } = [];

    public bool HasDesktopLog => DesktopLog.Count > 0;

    /// <summary>Czy ktos wlasnie (w ostatnich sekundach) patrzy albo steruje - wtedy pasek na czerwono.</summary>
    public bool DesktopLive => DateTimeOffset.Now - _lastDesktopActivity < TimeSpan.FromSeconds(10);

    public string DesktopStatus => !_desktop.CanView
        ? ""
        : DesktopLive
            ? (_lastActivityWasControl ? "Your computer is being controlled" : "Your screen is being viewed")
            : _desktop.CanControl ? "Screen view and control allowed" : "Screen view allowed";

    private void OnDesktopActivity(string text, bool? liveControl)
    {
        DesktopLog.Insert(0, $"{DateTime.Now:HH:mm:ss}  {text}");
        while (DesktopLog.Count > 6) DesktopLog.RemoveAt(DesktopLog.Count - 1);
        OnPropertyChanged(nameof(HasDesktopLog));

        if (liveControl is not { } control) return;
        _lastDesktopActivity = DateTimeOffset.Now;
        _lastActivityWasControl = control;
        OnPropertyChanged(nameof(DesktopLive));
        OnPropertyChanged(nameof(DesktopStatus));
    }

    /// <summary>Kod, ktory wystarczy podac osobie pomagajacej.</summary>
    public string Code
    {
        get => _code;
        private set => Set(ref _code, value);
    }

    public bool HasCode => Code.Length > 0;

    public bool CanAutostart => AssistStartup.IsSupported;

    public bool AutostartEnabled
    {
        get => _autostartEnabled;
        set
        {
            if (value == _autostartEnabled || !OperatingSystem.IsWindows()) return;
            UpdateAutostart(value);
        }
    }

    internal bool UpdateAutostart(bool enabled)
    {
        if (!OperatingSystem.IsWindows()) return true;
        try
        {
            _startup.SetEnabled(enabled);
            Set(ref _autostartEnabled, enabled, nameof(AutostartEnabled));
            StartupError = "";
            return true;
        }
        catch (Exception ex)
        {
            StartupError = $"Cannot change startup setting: {ex.Message}";
            OnPropertyChanged(nameof(AutostartEnabled));
            return false;
        }
    }

    public string StartupError
    {
        get => _startupError;
        private set
        {
            if (Set(ref _startupError, value)) OnPropertyChanged(nameof(HasStartupError));
        }
    }

    public bool HasStartupError => StartupError.Length > 0;

    public string ConnectedText => _connected switch
    {
        0 => "Waiting for a connection",
        1 => "1 connected",
        _ => $"{_connected} connected",
    };

    private async Task StartAsync()
    {
        await _server.StartAsync();
        _link.LoopbackPort = _server.Port;
        await _link.StartAsync(maxPeers: 16);
        await EnsureCodeAsync();
        Refresh();
    }

    /// <summary>
    /// Pilnuje, zeby zawsze byl wazny kod. Jednorazowy kod znika po uzyciu i wygasa po 15 min -
    /// gdy go brak, wystawiamy kolejny, zeby ekran nigdy nie zostal bez kodu.
    /// </summary>
    private async Task EnsureCodeAsync()
    {
        if (_inviting || !_link.IsHosting) return;

        var soon = DateTimeOffset.Now + TimeSpan.FromMinutes(1);
        var stillValid = _link.InvitationCode.Length > 0 && _link.InvitationExpiresAt is { } exp && exp > soon;
        if (stillValid) return;

        _inviting = true;
        try { await _link.InviteAsync(); }
        catch { /* chwilowy brak linku - sprobujemy przy kolejnym ticku */ }
        finally { _inviting = false; }
    }

    private void Refresh()
    {
        if (!_inviting) _ = EnsureCodeAsync();

        if (_changes.HasExpired) StopChanges("Time for changes is up");
        else if (_changes.ChangesAllowed) OnPropertyChanged(nameof(ChangesStatus));

        Code = _link.InvitationCode;
        _connected = _sessions.Sessions.Count;

        OnPropertyChanged(nameof(HasCode));
        OnPropertyChanged(nameof(ConnectedText));
        OnPropertyChanged(nameof(DesktopLive));
        OnPropertyChanged(nameof(DesktopStatus));
    }

    /// <summary>Aktualizacje: przycisk restartu pod licznikiem, gdy nowsza wersja jest pobrana.</summary>
    public UpdatePrompt? Updates { get; private set; }

    public void AttachUpdates(IAppUpdates updates)
    {
        Updates = new UpdatePrompt(updates);
        Updates.Failed += message =>
            StartupError = $"Update could not be installed: {message}. Close and reopen this window.";
        OnPropertyChanged(nameof(Updates));
    }

    /// <summary>Odcina wszystkich jak zamknięcie okna, potem Velopack podmienia pliki i uruchamia nową wersję.</summary>
    public Task RestartForUpdateAsync() => Updates?.RestartAsync(ShutdownBlocking) ?? Task.CompletedTask;

    /// <summary>Zamkniecie okna: odetnij wszystkich i zatrzymaj serwer. Czeka na watku roboczym (jak host).</summary>
    public void ShutdownBlocking()
    {
        _timer.Stop();
        _desktop.CanView = false; // od tej chwili zadne zadanie nie dostanie ekranu ani wejscia
        Task.Run(async () =>
        {
            _sessions.RevokeAll("assist window closed");
            _shell.KillAll();
            await _link.StopAsync().ConfigureAwait(false);
            await _server.StopAsync().ConfigureAwait(false);
        }).Wait(TimeSpan.FromSeconds(5));
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    private bool Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        OnPropertyChanged(name);
        return true;
    }
}
