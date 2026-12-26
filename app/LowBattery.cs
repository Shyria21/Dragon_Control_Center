namespace Sentinel;

/// <summary>
/// Décide quels appareils montrer dans la mini-fenêtre de batterie faible :
/// affichés dès l'alerte, jusqu'au branchement (en bleu quelques secondes) ou jusqu'au raccourci.
/// Fermé avec le raccourci, un appareil ne revient qu'une fois, quand sa batterie est presque vide.
/// </summary>
sealed class LowBattery
{
    public const double LastPct = 5;
    const long ChargingShownMs = 5000;

    sealed class Track { public bool Open; public int Closed; public long ChargeSince = -1; } // Closed : 0 non, 1 fermé, 2 fermé pour de bon

    readonly Dictionary<string, Track> _t = new();

    /// <summary>Appareils à montrer en ce moment.</summary>
    public List<BatteryInfo> Shown { get; private set; } = new();

    /// <param name="now">Horloge en millisecondes, qui ne recule jamais.</param>
    public void Update(Snapshot s, double warn, long now)
    {
        var shown = new List<BatteryInfo>();
        foreach (var b in s.Batteries)
        {
            _t.TryGetValue(b.Name, out var t);
            if (s.Status?.Active.Any(a => a.Key == "battery." + b.Name) == true)
            {
                t ??= _t[b.Name] = new Track();
                t.ChargeSince = -1;
                t.Open = t.Closed == 0 || t.Closed == 1 && b.Pct <= LastPct;
                if (t.Open) shown.Add(b);
            }
            else if (t != null && b.Charging && t.Open)
            {
                if (t.ChargeSince < 0) t.ChargeSince = now;
                if (now - t.ChargeSince < ChargingShownMs) shown.Add(b); else _t.Remove(b.Name);
            }
            else if (t != null && (b.Charging || b.Pct >= warn + 3)) _t.Remove(b.Name); // rechargé : la prochaine fois compte de nouveau
        }
        Shown = shown;
    }

    /// <summary>L'utilisateur ferme la mini-fenêtre.</summary>
    public void Close()
    {
        foreach (var b in Shown)
            if (_t.TryGetValue(b.Name, out var t)) { t.Closed = b.Pct <= LastPct ? 2 : 1; t.Open = false; }
        Shown = new();
    }
}
