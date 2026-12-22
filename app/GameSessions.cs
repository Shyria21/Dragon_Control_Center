using System.Diagnostics;
using System.Text.Json;

namespace DragonControlCenter;

/// <summary>Rapport d'une partie : envoyé tel quel à l'interface (onglet « Parties »).</summary>
public sealed class GameSession
{
    public string Id = Guid.NewGuid().ToString("N");
    public string Game = "";        // nom affiché (titre de la fenêtre ou nom du produit)
    public string Process = "";     // nom du programme
    public long Start, End;         // millisecondes depuis 1970
    public bool Live;               // partie en cours
    public double? FpsAvg, FpsMin, FpsMax;
    public double? CpuMax, CpuAvg, CpuLoadAvg;
    public double? GpuMax, GpuAvg, GpuLoadAvg;
    public double? HotspotMax, VramMax;
    public List<string> Alerts = new();
    public List<FpsDrop> Drops = new();
    // Courbes (au plus ~300 points chacune)
    public List<long> Ts = new();
    public List<double?> Fps = new(), Cpu = new(), Gpu = new();
}

public sealed class FpsDrop { public long Time; public int Seconds; public double Min; }

/// <summary>
/// Repère les parties (un programme dont on mesure les FPS) et en fait un rapport quand le jeu se ferme.
/// Les navigateurs, Discord, etc. sont ignorés ; une partie de moins de 2 minutes n'est pas gardée.
/// </summary>
sealed class GameSessions
{
    // Une partie se termine quand le jeu se ferme. Jeu ouvert mais en arrière-plan (bureau, AFK…) :
    // la partie continue, et ne s'arrête qu'après 30 min sans le jeu au premier plan.
    // Un même jeu relancé moins de 10 min après : les deux rapports sont recollés.
    const int MinSeconds = 120, MaxKept = 50, IdleEndSeconds = 1800, MergeGapSeconds = 600;
    static readonly HashSet<string> NotGames = new(StringComparer.OrdinalIgnoreCase)
    {
        "chrome", "msedge", "firefox", "opera", "opera_gx", "brave", "vivaldi", "iexplore", "msedgewebview2",
        "discord", "spotify", "steam", "steamwebhelper", "epicgameslauncher", "battle.net", "galaxyclient", "eadesktop",
        "explorer", "dwm", "code", "devenv", "obs64", "obs32", "vlc", "mpc-hc64", "teams", "ms-teams", "slack", "zoom",
        "applicationframehost", "searchhost", "startmenuexperiencehost", "shellexperiencehost", "textinputhost",
        "nvidia overlay", "nvcontainer", "dragoncontrolcenter", "sentinel", "powershell", "windowsterminal", "cmd", "notepad",
        // Captures d'écran, enregistrement, outils Windows
        "snippingtool", "screenclippinghost", "screensketch", "sharex", "greenshot", "lightshot", "screenpresso", "flameshot",
        "gamebar", "gamebarftserver", "gamebarpresencewriter", "xboxpcapp", "xboxapp", "nvidia share", "nvsphelper64", "amdrsserv", "radeonsoftware",
        "systemsettings", "taskmgr", "mspaint", "paint", "photos", "microsoft.photos", "calculatorapp", "lockapp", "widgets", "phoneexperiencehost",
        "winword", "excel", "powerpnt", "outlook", "olk", "onenote", "acrobat", "acrord32", "claude", "chatgpt", "whatsapp", "telegram",
        "medal", "overwolf", "playnite.desktopapp", "goggalaxy", "ubisoftconnect", "upc", "riotclientux", "riotclientservices", "rockstarlauncher",
    };

    /// <summary>Un programme doit montrer des images pendant 30 s (moyenne ≥ 20 FPS) avant d'être reconnu comme un jeu.</summary>
    const int ConfirmSeconds = 30, ConfirmMinFps = 20, CandidateGiveUpSeconds = 10;

    sealed class Sample { public long T; public double? Fps, Cpu, Gpu, CpuLoad, GpuLoad, Hot, Vram; }

    readonly List<GameSession> _done = new();
    readonly List<Sample> _samples = new();
    readonly HashSet<string> _alerts = new();
    int _pid;
    string _proc = "", _title = "";
    long _start, _lastFps;
    bool _confirmed;   // false : programme en observation, pas encore reconnu comme jeu

    static string FilePath => Path.Combine(Settings.Dir, "sessions.json");

    /// <summary>Appelé quand la liste change (partie terminée).</summary>
    public event Action? Changed;

    public bool Active => _pid != 0;

    public void Load()
    {
        try
        {
            if (File.Exists(FilePath))
                _done.AddRange(JsonSerializer.Deserialize<List<GameSession>>(File.ReadAllText(FilePath), Json.Options) ?? new());
        }
        catch { }
        // Rapports coupés en morceaux (anciennes versions) : on les recolle
        bool merged = false;
        for (int i = 0; i + 1 < _done.Count;)
            if (CanMerge(_done[i + 1], _done[i])) { _done[i] = Merge(_done[i + 1], _done[i]); _done.RemoveAt(i + 1); merged = true; }
            else i++;
        if (merged) Save();
    }

    static bool CanMerge(GameSession older, GameSession newer)
        => string.Equals(older.Process, newer.Process, StringComparison.OrdinalIgnoreCase)
           && newer.Start >= older.End - 1000 && newer.Start - older.End <= MergeGapSeconds * 1000L;

    /// <summary>Recolle deux rapports du même jeu (le plus ancien d'abord).</summary>
    static GameSession Merge(GameSession a, GameSession b)
    {
        double wa = Math.Max(1, a.End - a.Start), wb = Math.Max(1, b.End - b.Start);
        static double? WAvg(double? x, double wx, double? y, double wy)
            => x is double p && y is double q ? Math.Round((p * wx + q * wy) / (wx + wy), 1) : x ?? y;
        static double? Mx(double? x, double? y) => x is double p && y is double q ? Math.Max(p, q) : x ?? y;
        static double? Mn(double? x, double? y) => x is double p && y is double q ? Math.Min(p, q) : x ?? y;

        var r = new GameSession
        {
            Id = a.Id, Game = a.Game, Process = a.Process, Start = a.Start, End = b.End,
            FpsAvg = WAvg(a.FpsAvg, wa, b.FpsAvg, wb), FpsMin = Mn(a.FpsMin, b.FpsMin), FpsMax = Mx(a.FpsMax, b.FpsMax),
            CpuMax = Mx(a.CpuMax, b.CpuMax), CpuAvg = WAvg(a.CpuAvg, wa, b.CpuAvg, wb), CpuLoadAvg = WAvg(a.CpuLoadAvg, wa, b.CpuLoadAvg, wb),
            GpuMax = Mx(a.GpuMax, b.GpuMax), GpuAvg = WAvg(a.GpuAvg, wa, b.GpuAvg, wb), GpuLoadAvg = WAvg(a.GpuLoadAvg, wa, b.GpuLoadAvg, wb),
            HotspotMax = Mx(a.HotspotMax, b.HotspotMax), VramMax = Mx(a.VramMax, b.VramMax),
            Alerts = a.Alerts.Union(b.Alerts).ToList(),
            Drops = a.Drops.Concat(b.Drops).Take(10).ToList(),
        };
        // Courbes mises bout à bout, avec un trou pendant la coupure
        r.Ts.AddRange(a.Ts); r.Fps.AddRange(a.Fps); r.Cpu.AddRange(a.Cpu); r.Gpu.AddRange(a.Gpu);
        if (b.Start > a.End) { r.Ts.Add((a.End + b.Start) / 2); r.Fps.Add(null); r.Cpu.Add(null); r.Gpu.Add(null); }
        r.Ts.AddRange(b.Ts); r.Fps.AddRange(b.Fps); r.Cpu.AddRange(b.Cpu); r.Gpu.AddRange(b.Gpu);
        while (r.Ts.Count > 300) // ramène à ~300 points en moyennant par paires
        {
            static double? Pair(double? x, double? y) => x is double p && y is double q ? Math.Round((p + q) / 2, 1) : x ?? y;
            var ts = new List<long>(); var f = new List<double?>(); var c = new List<double?>(); var g = new List<double?>();
            for (int k = 0; k < r.Ts.Count; k += 2)
            {
                bool two = k + 1 < r.Ts.Count;
                ts.Add(r.Ts[k]);
                f.Add(two ? Pair(r.Fps[k], r.Fps[k + 1]) : r.Fps[k]);
                c.Add(two ? Pair(r.Cpu[k], r.Cpu[k + 1]) : r.Cpu[k]);
                g.Add(two ? Pair(r.Gpu[k], r.Gpu[k + 1]) : r.Gpu[k]);
            }
            r.Ts = ts; r.Fps = f; r.Cpu = c; r.Gpu = g;
        }
        return r;
    }

    void Save()
    {
        try { File.WriteAllText(FilePath, JsonSerializer.Serialize(_done, Json.Options)); } catch { }
    }

    /// <summary>Un relevé par seconde.</summary>
    public void Update(Snapshot s, int gamePid)
    {
        long now = s.Ts;
        // Fin de partie : le jeu s'est fermé, ou plus aucune image depuis longtemps
        // Programme en observation qui ne fait plus d'images ou s'est fermé : ce n'était pas un jeu
        if (_pid != 0 && !_confirmed && (!Alive(_pid) || now - _lastFps > CandidateGiveUpSeconds * 1000L))
            Discard();
        if (_pid != 0 && (!Alive(_pid) || now - _lastFps > IdleEndSeconds * 1000L))
            Finish();

        if (gamePid != 0 && gamePid != _pid && s.Fps != null)
        {
            var proc = ProcName(gamePid);
            if (proc == null || NotGames.Contains(proc) || IsWindowsProgram(gamePid)) goto keep;
            if (_pid != 0 && _confirmed && Alive(_pid)) goto keep; // le jeu tourne toujours : on ignore l'autre programme
            if (_pid != 0 && _confirmed) Finish(); else Discard();
            _pid = gamePid; _proc = proc; _title = Title(gamePid, proc); _start = now; _lastFps = now;
            _confirmed = false;
        }
        keep:
        if (_pid == 0) return;

        double? fps = gamePid == _pid ? s.Fps : null;
        if (fps != null) _lastFps = now;
        double? vram = s.Gpu?.VramUsed is double v ? v / 1024 : null;
        _samples.Add(new Sample { T = now, Fps = fps, Cpu = s.Cpu?.Temp, Gpu = s.Gpu?.Temp, CpuLoad = s.Cpu?.Load, GpuLoad = s.Gpu?.Load, Hot = s.Gpu?.Hotspot, Vram = vram });
        if (_samples.Count > 6 * 3600) _samples.RemoveAt(0); // au-delà de 6 h, on garde les 6 dernières heures
        foreach (var a in s.Status?.Active ?? new())
            if (a.Level is "warning" or "critical") _alerts.Add(a.Title);

        // Reconnu comme jeu après 30 s d'images à une cadence de jeu
        if (!_confirmed && now - _start >= ConfirmSeconds * 1000L)
        {
            var f = _samples.Where(x => x.Fps != null).Select(x => x.Fps!.Value).ToList();
            if (f.Count >= ConfirmSeconds * 2 / 3 && f.Average() >= ConfirmMinFps) _confirmed = true;
            else Discard();
        }
    }

    /// <summary>Oublie le programme en observation, sans rapport.</summary>
    void Discard()
    {
        _pid = 0; _confirmed = false;
        _samples.Clear(); _alerts.Clear();
    }

    /// <summary>Programme de Windows lui-même (dossier C:\Windows) : jamais un jeu.</summary>
    static bool IsWindowsProgram(int pid)
    {
        try
        {
            using var p = System.Diagnostics.Process.GetProcessById(pid);
            var path = p.MainModule?.FileName;
            if (path == null) return false;
            var win = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            return path.StartsWith(win + "\\", StringComparison.OrdinalIgnoreCase)
                || path.Contains("\\WindowsApps\\Microsoft.Windows", StringComparison.OrdinalIgnoreCase)
                || path.Contains("\\WindowsApps\\Microsoft.ScreenSketch", StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    void Finish()
    {
        if (!_confirmed) { Discard(); return; }
        var r = Build(live: false);
        _pid = 0; _confirmed = false;
        _samples.Clear();
        _alerts.Clear();
        if (r == null) return;
        if (_done.Count > 0 && CanMerge(_done[0], r)) r = Merge(_done[0], r); // même jeu relancé juste après
        else if ((r.End - r.Start) / 1000 < MinSeconds) return;
        else _done.Insert(0, r);
        _done[0] = r;
        if (_done.Count > MaxKept) _done.RemoveRange(MaxKept, _done.Count - MaxKept);
        Save();
        Changed?.Invoke();
    }

    /// <summary>Partie en cours (si elle dure depuis au moins 30 s), puis les parties terminées.</summary>
    public List<GameSession> List()
    {
        var list = new List<GameSession>();
        if (_pid != 0 && _confirmed && Build(live: true) is { } cur) list.Add(cur);
        list.AddRange(_done);
        return list;
    }

    /// <summary>À la fermeture du logiciel : enregistre la partie en cours.</summary>
    public void Stop()
    {
        if (_pid != 0) Finish();
    }

    public void Delete(string id)
    {
        if (_done.RemoveAll(x => x.Id == id) > 0) Save();
    }

    GameSession? Build(bool live)
    {
        if (_samples.Count == 0) return null;
        static double? Avg(IEnumerable<double?> v) { var l = v.Where(x => x != null).Select(x => x!.Value).ToList(); return l.Count == 0 ? null : Math.Round(l.Average(), 1); }
        static double? Max(IEnumerable<double?> v) { var l = v.Where(x => x != null).Select(x => x!.Value).ToList(); return l.Count == 0 ? null : Math.Round(l.Max(), 1); }
        static double? Min(IEnumerable<double?> v) { var l = v.Where(x => x != null).Select(x => x!.Value).ToList(); return l.Count == 0 ? null : Math.Round(l.Min(), 1); }

        var r = new GameSession
        {
            Game = _title, Process = _proc, Start = _start, End = _samples[^1].T, Live = live,
            FpsAvg = Avg(_samples.Select(x => x.Fps)), FpsMin = Min(_samples.Select(x => x.Fps)), FpsMax = Max(_samples.Select(x => x.Fps)),
            CpuMax = Max(_samples.Select(x => x.Cpu)), CpuAvg = Avg(_samples.Select(x => x.Cpu)), CpuLoadAvg = Avg(_samples.Select(x => x.CpuLoad)),
            GpuMax = Max(_samples.Select(x => x.Gpu)), GpuAvg = Avg(_samples.Select(x => x.Gpu)), GpuLoadAvg = Avg(_samples.Select(x => x.GpuLoad)),
            HotspotMax = Max(_samples.Select(x => x.Hot)), VramMax = Max(_samples.Select(x => x.Vram)),
            Alerts = _alerts.ToList(),
        };

        // Chutes de FPS : au moins 3 s sous 70 % de la moyenne
        if (r.FpsAvg is double avg && avg > 0)
        {
            double limit = avg * 0.7;
            int i = 0;
            while (i < _samples.Count && r.Drops.Count < 10)
            {
                if (_samples[i].Fps is double f && f < limit)
                {
                    int j = i; double low = f;
                    while (j + 1 < _samples.Count && _samples[j + 1].Fps is double g && g < limit) { j++; low = Math.Min(low, g); }
                    int secs = (int)((_samples[j].T - _samples[i].T) / 1000) + 1;
                    if (secs >= 3) r.Drops.Add(new FpsDrop { Time = _samples[i].T, Seconds = secs, Min = Math.Round(low) });
                    i = j + 1;
                }
                else i++;
            }
        }

        // Courbes réduites à ~300 points (moyenne par tranche)
        int step = Math.Max(1, (int)Math.Ceiling(_samples.Count / 300.0));
        for (int k = 0; k < _samples.Count; k += step)
        {
            var chunk = _samples.Skip(k).Take(step).ToList();
            r.Ts.Add(chunk[0].T);
            r.Fps.Add(Avg(chunk.Select(x => x.Fps)));
            r.Cpu.Add(Avg(chunk.Select(x => x.Cpu)));
            r.Gpu.Add(Avg(chunk.Select(x => x.Gpu)));
        }
        return r;
    }

    static bool Alive(int pid)
    {
        try { using var p = System.Diagnostics.Process.GetProcessById(pid); return !p.HasExited; } catch { return false; }
    }

    static string? ProcName(int pid)
    {
        try { using var p = System.Diagnostics.Process.GetProcessById(pid); return p.ProcessName; } catch { return null; }
    }

    /// <summary>Nom lisible du jeu : titre de sa fenêtre, sinon nom du produit, sinon nom du programme.</summary>
    static string Title(int pid, string proc)
    {
        try
        {
            using var p = System.Diagnostics.Process.GetProcessById(pid);
            var t = p.MainWindowTitle?.Trim();
            if (!string.IsNullOrEmpty(t) && t.Length <= 60) return t;
            var prod = p.MainModule?.FileVersionInfo.ProductName?.Trim();
            if (!string.IsNullOrEmpty(prod)) return prod;
        }
        catch { }
        return proc;
    }
}
