using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Diagnostics.Tracing;
using Microsoft.Diagnostics.Tracing.Session;

namespace Sentinel;

/// <summary>
/// Mesure les images par seconde du jeu au premier plan, comme PresentMon : on écoute les événements
/// « Present » que DirectX et le pilote graphique envoient à Windows (suivi d'événements ETW) et on les compte.
/// Nécessite les droits administrateur ; sinon les FPS restent vides.
/// </summary>
sealed class FpsMonitor : IDisposable
{
    const string SessionName = "Sentinel-FPS";
    static readonly Guid Dxgi = new("CA11C036-0102-4A2D-A6AD-F03CFED5D3C9");    // DirectX 10/11/12
    static readonly Guid D3d9 = new("783ACA0A-790E-4D7F-8451-AA850511C6B9");    // DirectX 9
    static readonly Guid DxgKrnl = new("802EC45A-1E99-4B83-9920-87C98277BA9D"); // pilote graphique (Vulkan, OpenGL…)
    const int DxgiPresentStart = 42, D3d9PresentStart = 1, DxgKrnlPresentInfo = 184;

    readonly object _lock = new();
    readonly Dictionary<int, int> _api = new(), _krnl = new();
    readonly Stopwatch _clock = Stopwatch.StartNew();
    readonly int _selfPid = Environment.ProcessId;
    TraceEventSession? _session;
    double _lastSample;
    double? _smoothed;
    int _lastPid;

    public bool Running { get; private set; }

    public void Start()
    {
        if (!HardwareService.IsAdmin) return;
        var t = new Thread(Run) { IsBackground = true, Name = "FPS" };
        t.Start();
    }

    void Run()
    {
        try
        {
            TraceEventSession.GetActiveSession(SessionName)?.Stop(true); // reste d'une exécution précédente
            _session = new TraceEventSession(SessionName) { StopOnDispose = true };
            _session.EnableProvider(Dxgi, TraceEventLevel.Informational, ulong.MaxValue);
            _session.EnableProvider(D3d9, TraceEventLevel.Informational, ulong.MaxValue);
            _session.EnableProvider(DxgKrnl, TraceEventLevel.Informational, 0x1 | 0x8000000);
            _session.Source.AllEvents += OnEvent;
            Running = true;
            _session.Source.Process(); // bloque jusqu'à l'arrêt de la session
        }
        catch { }
        finally { Running = false; }
    }

    void OnEvent(TraceEvent e)
    {
        int id = (int)e.ID;
        Dictionary<int, int>? target =
            (id == DxgiPresentStart && e.ProviderGuid == Dxgi) || (id == D3d9PresentStart && e.ProviderGuid == D3d9) ? _api :
            (id == DxgKrnlPresentInfo && e.ProviderGuid == DxgKrnl) ? _krnl : null;
        if (target == null) return;
        lock (_lock) target[e.ProcessID] = target.GetValueOrDefault(e.ProcessID) + 1;
    }

    /// <summary>Nom du jeu mesuré au dernier relevé (nom du programme), ou null.</summary>
    public string? Game { get; private set; }
    /// <summary>Identifiant du programme mesuré au dernier relevé, ou 0.</summary>
    public int GamePid { get; private set; }
    int _gamePid;
    readonly Dictionary<int, string> _names = new();

    /// <summary>
    /// À appeler une fois par seconde : FPS du jeu au premier plan. Si c'est Sentinel qui est
    /// au premier plan (fenêtre complète ouverte par-dessus le jeu), on garde le dernier jeu mesuré tant qu'il tourne.
    /// Renvoie null s'il n'y a pas de jeu.
    /// </summary>
    public double? Sample() => Sample(ForegroundPid());

    // Un programme ordinaire dessine quelques images de temps en temps : il n'est affiché comme jeu
    // qu'après 3 relevés de suite à 10 images par seconde ou plus. Ensuite, il est mesuré à toute vitesse.
    const int MinFps = 10, MinSamples = 3;
    int _checkedPid, _streak, _game; // _game : dernier programme reconnu
    bool _mayBeGame;

    bool IsGame(int pid, double fps)
    {
        if (pid != _checkedPid) { _checkedPid = pid; _mayBeGame = GameSessions.MayBeGame(pid); _streak = 0; }
        if (!_mayBeGame) return false;
        if (pid == _game) return true;
        _streak = fps >= MinFps ? _streak + 1 : 0;
        if (_streak < MinSamples) return false;
        _game = pid;
        return true;
    }

    double? Sample(int fg)
    {
        if (!Running) return null;
        double now = _clock.Elapsed.TotalSeconds, dt = now - _lastSample;
        _lastSample = now;
        int Count(int p) { int api = _api.GetValueOrDefault(p), krnl = _krnl.GetValueOrDefault(p); return api > 0 ? api : krnl; }
        int pid = 0, count = 0;
        lock (_lock)
        {
            if (fg != 0 && fg != _selfPid && Count(fg) >= 2) { pid = fg; count = Count(fg); }
            else if (_gamePid != 0 && (fg == _selfPid || fg == 0) && Count(_gamePid) >= 2) { pid = _gamePid; count = Count(_gamePid); }
            _api.Clear();
            _krnl.Clear();
        }
        if (pid != 0 && dt > 0.2 && !IsGame(pid, count / dt)) pid = 0;
        if (pid != _lastPid) { _smoothed = null; _lastPid = pid; }
        if (pid == 0 || dt <= 0.2) { _smoothed = null; Game = null; GamePid = 0; return null; }
        _gamePid = pid;
        GamePid = pid;
        Game = NameOf(pid);
        double fps = count / dt;
        _smoothed = _smoothed is double prev ? prev * 0.4 + fps * 0.6 : fps;
        return Math.Round(_smoothed.Value);
    }

    string? NameOf(int pid)
    {
        if (_names.TryGetValue(pid, out var n)) return n;
        try { using var p = Process.GetProcessById(pid); n = p.ProcessName; } catch { n = null; }
        if (n != null) _names[pid] = n;
        return n;
    }

    static int ForegroundPid()
    {
        var h = GetForegroundWindow();
        if (h == IntPtr.Zero) return 0;
        GetWindowThreadProcessId(h, out uint pid);
        return (int)pid;
    }

    public void Dispose()
    {
        try { _session?.Dispose(); } catch { }
    }

    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint pid);
}
