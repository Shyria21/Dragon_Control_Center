namespace Sentinel;

public enum Level { Info, Warning, Critical }

/// <summary>
/// Compare chaque relevé aux seuils, avec anti-rebond (n relevés consécutifs) et hystérésis,
/// et émet un événement à chaque changement d'état (alerte, aggravation, retour à la normale).
/// </summary>
public sealed class AlertEngine
{
    sealed class State { public Level? Cur; public Level? Pending; public int Hits; public string Title = ""; public string Msg = ""; }

    readonly Dictionary<string, State> _st = new();
    readonly Dictionary<string, DateTime> _lastNotified = new();
    Settings _c = new();
    bool _gpuSeen;

    public readonly List<AlertEvent> History = new();

    /// <summary>(événement, faut-il afficher une notification Windows)</summary>
    public event Action<AlertEvent, bool>? Raised;

    public void Evaluate(Snapshot s, Settings c)
    {
        _c = c;
        const double Never = double.MaxValue;

        Th("cpu.temp", "Température CPU", s.Cpu?.Temp, c.CpuWarn, c.CpuCrit, "°C");
        Th("gpu.temp", "Température GPU", s.Gpu?.Temp, c.GpuWarn, c.GpuCrit, "°C");
        Th("gpu.hotspot", "Hotspot GPU", s.Gpu?.Hotspot, c.HotspotWarn, c.HotspotCrit, "°C");
        Th("vrm.temp", "Température VRM", s.Board?.Vrm, c.VrmWarn, c.VrmCrit, "°C");
        Th("ram.load", "Mémoire RAM réservée", s.Ram?.AlertPct, c.RamWarn, Never, "%", debounce: 5, hyst: 5);
        Th("cpu.load", "Charge CPU élevée", s.Cpu?.Load, c.CpuLoadInfo, Never, "%", debounce: 30, hyst: 15, warnLevel: Level.Info);
        Th("net.ping", "Latence Internet", s.Net?.Ping, c.PingWarn, Never, "ms", debounce: 5, hyst: 30);

        foreach (var d in s.Disks)
        {
            Th($"disk.temp.{d.Name}", $"Température {d.Name}", d.Temp, c.SsdWarn, c.SsdCrit, "°C");
            if (d.Health is double h)
                Flag($"disk.health.{d.Name}", h < c.HealthWarn, Level.Warning, $"Santé du disque {d.Name}",
                     $"Santé estimée à {h:0} % (seuil {c.HealthWarn:0} %). Pensez à sauvegarder vos données.", debounce: 1);
        }

        foreach (var v in s.Volumes)
            Th($"disk.space.{v.Letter}", $"Espace disque {v.Letter}", v.UsedPct, c.DiskWarn, Never, "%", debounce: 1, hyst: 1);

        if (s.Net != null)
            Flag("net.link", !s.Net.Connected, Level.Warning, "Réseau déconnecté",
                 "Aucune connexion réseau active.", okTitle: "Réseau reconnecté", debounce: 3);

        // Batteries (Logitech, Bluetooth) : un appareil éteint sort de la liste, son alerte disparaît sans bruit
        foreach (var gone in _st.Keys.Where(k => k.StartsWith("battery.") && !s.Batteries.Any(b => k == "battery." + b.Name)).ToList())
            _st.Remove(gone);
        foreach (var b in s.Batteries)
        {
            var key = "battery." + b.Name;
            double limit = c.BatteryWarn + (Get(key).Cur != null ? 3 : 0); // évite les allers-retours autour du seuil
            Flag(key, !b.Charging && b.Pct < limit, Level.Warning, $"{b.Label()} : batterie faible",
                 $"{b.Name} : il reste {b.Pct:0} % de batterie. Pensez à recharger.",
                 okTitle: $"{b.Label()} : {(b.Charging ? "en charge" : "batterie rechargée")}");
        }

        if (s.Gpu != null) _gpuSeen = true;
        Flag("gpu.lost", _gpuSeen && s.Gpu == null, Level.Critical, "Carte graphique introuvable",
             "La carte graphique ne répond plus aux capteurs.", okTitle: "Carte graphique détectée de nouveau", debounce: 3);

        // Alimentation : une tension qui s'écarte de plus de 5 % de sa valeur normale (norme ATX)
        if (s.Board?.Psu is { } psu)
            foreach (var (name, val, nominal) in new[] { ("+12 V", psu.V12, 12.0), ("+5 V", psu.V5, 5.0), ("+3,3 V", psu.V33, 3.3) })
                if (val is double v)
                    Flag($"psu.{nominal}", Math.Abs(v - nominal) / nominal > 0.05, Level.Warning, $"Alimentation : tension {name} anormale",
                         $"La tension {name} est à {v:0.00} V (normale : {nominal * 0.95:0.00} à {nominal * 1.05:0.00} V). L'alimentation est peut-être fatiguée.",
                         okTitle: $"Alimentation : tension {name} revenue à la normale", debounce: 5);

        foreach (var f in s.Board?.Fans ?? new())
            Flag($"fan.{f.N}", f.Rpm is 0 && !c.FansAllowedStop.Contains(f.N), Level.Critical, $"Ventilateur arrêté : {f.N}",
                 $"{f.N} tourne à 0 tr/min alors qu'il fonctionnait.", okTitle: $"Ventilateur {f.N} reparti", debounce: 3);
    }

    public StatusInfo Status()
    {
        var active = _st.Where(kv => kv.Value.Cur != null)
                        .OrderByDescending(kv => kv.Value.Cur)
                        .Select(kv => new ActiveAlert { Key = kv.Key, Level = Name(kv.Value.Cur!.Value), Title = kv.Value.Title, Message = kv.Value.Msg })
                        .ToList();
        var worst = _st.Values.Where(v => v.Cur is Level.Warning or Level.Critical).Select(v => v.Cur!.Value).DefaultIfEmpty(Level.Info).Max();
        return new StatusInfo
        {
            Level = active.Any(a => a.Level != "info") ? Name(worst) : "ok",
            Active = active,
        };
    }

    /// <summary>Événement ponctuel (démarrage, test…).</summary>
    public void Info(string key, string title, string msg, bool forceNotify = false) => Emit(Level.Info, key, title, msg, forceNotify);

    // ---------- Règles ----------

    void Th(string key, string label, double? v, double warn, double crit, string unit,
            int debounce = 3, double hyst = 3, Level warnLevel = Level.Warning)
    {
        if (v is not double val) return; // capteur absent : on garde l'état
        var st = Get(key);
        Level? target =
            val >= crit ? Level.Critical :
            val >= warn ? warnLevel :
            st.Cur != null && val > warn - hyst ? warnLevel :   // hystérésis : on attend de bien redescendre
            null;
        var seuil = target == Level.Critical ? crit : warn;
        Update(key, target, debounce, label,
               $"{label} : {val:0} {unit} (seuil {seuil:0} {unit})",
               $"{label} : retour à la normale", $"Valeur actuelle : {val:0} {unit}");
    }

    void Flag(string key, bool active, Level level, string title, string msg, string? okTitle = null, int debounce = 3)
        => Update(key, active ? level : null, debounce, title, msg, okTitle ?? $"{title} : résolu", "Situation revenue à la normale.");

    void Update(string key, Level? target, int debounce, string title, string msg, string okTitle, string okMsg)
    {
        var st = Get(key);
        if (target == st.Cur) { st.Pending = null; st.Hits = 0; if (target != null) st.Msg = msg; return; }

        bool worse = target != null && (st.Cur == null || target > st.Cur);
        if (worse)
        {
            if (st.Pending == target) st.Hits++; else { st.Pending = target; st.Hits = 1; }
            if (st.Hits < debounce) return;
        }

        var prev = st.Cur;
        st.Cur = target; st.Pending = null; st.Hits = 0;
        if (target != null) { st.Title = title; st.Msg = msg; }

        if (worse) Emit(target!.Value, key, title, msg);
        else if (target == null && prev != null) Emit(Level.Info, key, okTitle, okMsg);
    }

    void Emit(Level l, string key, string title, string msg, bool force = false)
    {
        var e = new AlertEvent { Time = DateTime.Now, Level = Name(l), Key = key, Title = title, Message = msg };
        lock (History)
        {
            History.Insert(0, e);
            if (History.Count > 300) History.RemoveRange(300, History.Count - 300);
        }

        bool notify = force || l switch { Level.Info => _c.NotifyInfo, Level.Warning => _c.NotifyWarning, _ => _c.NotifyCritical };
        var k = key + "|" + l;
        if (!force && notify && l != Level.Critical && _lastNotified.TryGetValue(k, out var t)
            && (DateTime.Now - t).TotalMinutes < _c.CooldownMinutes)
            notify = false; // anti-spam (sauf critiques)
        if (notify) _lastNotified[k] = DateTime.Now;

        Raised?.Invoke(e, notify);
    }

    State Get(string key) => _st.TryGetValue(key, out var s) ? s : _st[key] = new State();
    static string Name(Level l) => l switch { Level.Info => "info", Level.Warning => "warning", _ => "critical" };

    // ---------- Historique persistant ----------

    static string HistoryPath => Path.Combine(Settings.Dir, "history.json");

    public void LoadHistory()
    {
        History.AddRange(DataFile.Load<List<AlertEvent>>(HistoryPath) ?? new());
    }

    public void SaveHistory()
    {
        lock (History) DataFile.Save(HistoryPath, History, Json.Options);
    }
}
