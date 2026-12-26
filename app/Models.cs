namespace Sentinel;

// Relevé envoyé à l'interface toutes les secondes. Champs publics : sérialisés tels quels en JSON (camelCase).

public sealed class Snapshot
{
    public long Ts;
    public bool IsAdmin;
    public long UptimeSec;
    public CpuInfo? Cpu;
    public GpuInfo? Gpu;
    public RamInfo? Ram;
    public BoardInfo? Board;
    public List<DiskInfo> Disks = new();
    public List<VolumeInfo> Volumes = new();
    public NetInfo? Net;
    public List<BatteryInfo> Devices = new(); // appareils Logitech (avec G HUB) et Bluetooth
    [System.Text.Json.Serialization.JsonIgnore]
    public IEnumerable<BatteryInfo> Batteries => Devices.Where(d => d.HasBattery && d.Pct > 0);
    public double? TotalPower;
    public double? Fps;                      // images/s du jeu au premier plan (admin requis)
    public string? FpsGame;                  // nom du programme mesuré
    public double? CpuTempMax, GpuTempMax;   // maximum depuis le lancement du logiciel
    public int SensorCount;
    public List<SensorGroup> Sensors = new();
    public StatusInfo? Status;
}

public sealed class NV { public string N = ""; public double? V; }
public sealed class FanInfo { public string N = ""; public double? Rpm; public double? Pct; }

public sealed class CpuInfo
{
    public string Name = "";
    public double? Temp, Load, Clock, ClockMax, Power, Voltage;
    public List<NV> Cores = new();
    public List<NV> CoreTemps = new();
}

public sealed class GpuInfo
{
    public string Name = "";
    public double? Temp, Hotspot, MemTemp, Load, Clock, MemClock, Power, VramUsed, VramTotal;
    public List<FanInfo> Fans = new();
}

public sealed class RamInfo
{
    public double? Used, Available, Total, Load, Temp;
    /// <summary>Mémoire réellement réservée par les programmes (Go et % de la RAM) : c'est elle qui déclenche l'alerte.</summary>
    public double? Committed, CommitPct;
    public double? AlertPct => CommitPct ?? Load;
}

/// <summary>Tensions de l'alimentation mesurées par la carte mère (null si le capteur n'existe pas).</summary>
public sealed class PsuInfo
{
    public double? V12, V5, V33;

    public static PsuInfo? From(List<NV> volts)
    {
        static double? Pick(List<NV> l, Func<string, bool> name, double lo, double hi)
            => l.FirstOrDefault(v => name(v.N.Replace(" ", "").ToUpperInvariant()) && v.V is double x && x > lo && x < hi)?.V;
        var p = new PsuInfo
        {
            V12 = Pick(volts, n => n.Contains("12V"), 9, 15),
            V5 = Pick(volts, n => (n.Contains("+5V") || n == "5V" || n.Contains("5VCC")) && !n.Contains("SB"), 4, 6),
            V33 = Pick(volts, n => (n.Contains("3.3V") || n.Contains("3,3V") || n.Contains("3VCC") || n.Contains("AVCC3")) && !n.Contains("SB"), 2.5, 4),
        };
        return p.V12 == null && p.V5 == null && p.V33 == null ? null : p;
    }
}

public sealed class BoardInfo
{
    public string Name = "";
    public double? Vrm;
    public List<NV> Temps = new();
    public List<FanInfo> Fans = new();
    public List<NV> Volts = new();
    public PsuInfo? Psu;
}

public sealed class DiskInfo { public string Name = ""; public double? Temp, Used, Read, Write, Health, Activity; }

public sealed class VolumeInfo { public string Letter = ""; public string Label = ""; public double TotalGb, FreeGb, UsedPct; }

public sealed class NetInfo { public string Name = ""; public bool Connected; public double? Down, Up, Ping, SpeedMbps; public string Ip = ""; }

public sealed class BatteryInfo
{
    public string Name = "";
    public string Kind = "other"; // voir Labels
    public bool Usb, Bluetooth;
    public bool HasBattery = true;
    public double Pct;            // 0 : batterie pas encore lue
    public bool Charging, Full;   // sur le câble ; Full : chargé à fond
    public double? HoursLeft;

    static readonly Dictionary<string, string> Labels = new()
    {
        ["mouse"] = "Souris", ["keyboard"] = "Clavier", ["headset"] = "Casque", ["earbuds"] = "Écouteurs", ["gamepad"] = "Manette",
        ["speaker"] = "Enceinte", ["phone"] = "Téléphone", ["wheel"] = "Volant", ["webcam"] = "Webcam", ["mic"] = "Micro",
    };
    public string Label() => Labels.GetValueOrDefault(Kind, Name);

    /// <summary>Type deviné d'après le nom, quand l'appareil ne le dit pas lui-même.</summary>
    public static string KindFromName(string name)
    {
        bool Is(string words) => System.Text.RegularExpressions.Regex.IsMatch(name, words, System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        return Is(@"xbox|controller|manette|gamepad|joystick|dualsense|dualshock|joy-?con") ? "gamepad"
            : Is(@"buds|airpods(?! max)|\bWF-|écouteur|earphone") ? "earbuds"
            : Is(@"\bG(25|27|29|920|923)\b|wheel|volant") ? "wheel"
            : Is(@"webcam|streamcam|\bbrio\b|\bC(270|310|505|615|910|920|922|925|930)|camera|caméra") ? "webcam"
            : Is(@"microphone|\byeti\b|snowball") ? "mic"
            : Is(@"headset|headphone|casque|airpods max|\bWH-|arctis") ? "headset"
            : Is(@"speaker|enceinte|soundbar|soundcore|\bboom\b") ? "speaker"
            : Is(@"keyboard|clavier") ? "keyboard"
            : Is(@"mouse|souris") ? "mouse" : "other";
    }
}

public sealed class SensorGroup { public string Hw = ""; public string Type = ""; public List<SensorRow> Items = new(); }
public sealed class SensorRow { public string N = ""; public string T = ""; public double? V, Min, Max; public string U = ""; }

public sealed class StatusInfo { public string Level = "ok"; public List<ActiveAlert> Active = new(); }
public sealed class ActiveAlert { public string Key = ""; public string Level = ""; public string Title = ""; public string Message = ""; }
public sealed class AlertEvent { public DateTime Time; public string Level = ""; public string Key = ""; public string Title = ""; public string Message = ""; }
