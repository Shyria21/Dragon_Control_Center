using System.Text.Json;

namespace Sentinel;

/// <summary>Seuils d'alerte et préférences, enregistrés dans %APPDATA%\Sentinel Control Center\settings.json.</summary>
public sealed class Settings
{
    // Seuils (°C sauf mention)
    public double CpuWarn = 80, CpuCrit = 90;
    public double GpuWarn = 80, GpuCrit = 87;
    public double HotspotWarn = 95, HotspotCrit = 105;
    public double VrmWarn = 90, VrmCrit = 105;
    public double SsdWarn = 60, SsdCrit = 70;
    public double DiskWarn = 90;      // % d'espace utilisé
    public double HealthWarn = 80;    // % de santé restante
    public double RamWarn = 90;       // % utilisé
    public double CpuLoadInfo = 95;   // % pendant 30 s
    public double PingWarn = 150;     // ms

    // Notifications
    public bool NotifyInfo = true, NotifyWarning = true, NotifyCritical = true;
    public double CooldownMinutes = 5;

    /// <summary>Ventilateurs de la carte mère autorisés à s'arrêter (mode 0 tr/min) : pas d'alerte pour eux.</summary>
    public List<string> FansAllowedStop = new();

    // Mini-fenêtre de jeu (raccourci : modificateurs Alt=1 Ctrl=2 Maj=4 Win=8 + code de touche Windows)
    public int OverlayHotkeyMods = 6;          // Ctrl+Maj
    public int OverlayHotkeyKey = 0x44;        // D
    public string OverlayHotkeyLabel = "Ctrl+Maj+D";
    public string OverlayCorner = "top-right"; // top-left, top-right, bottom-left, bottom-right
    public double OverlayOpacity = 0.85;
    public double OverlayScale = 1.4;          // taille de la mini-fenêtre (1 = petite)
    public string CoolerName = ""; // nom du watercooling affiché sous le processeur (propre à chaque PC)

    // Design de la fenêtre : braise, braise-plus, carbone, jour, mosaique, console
    public string Theme = "braise";

    // Affichage sur téléphone (les téléphones acceptés sont dans telephones.json)
    public bool PhoneEnabled = false;
    public bool PhoneKeepOn = true; // l'écran du téléphone reste allumé

    // Démarrage
    public bool StartHidden = true;

    static string DataPath(string name) => Path.Combine(Installer.Folder(Environment.SpecialFolder.ApplicationData), name);
    static string NewDir => DataPath("Sentinel Control Center");
    /// <summary>Nom du dossier avant la version 1.6.5.</summary>
    static string OldDir => DataPath("DragonControlCenter");

    public static string Dir
    {
        get
        {
            // Tant que l'ancien dossier n'a pas pu être renommé, c'est lui qui contient les réglages.
            var d = !Directory.Exists(NewDir) && Directory.Exists(OldDir) ? OldDir : NewDir;
            Directory.CreateDirectory(d);
            return d;
        }
    }

    /// <summary>
    /// Renomme l'ancien dossier des réglages. À appeler par l'instance unique, avant d'ouvrir quoi que ce soit dedans.
    /// En cas d'échec, rien n'est perdu : l'ancien dossier reste utilisé et on réessaie au prochain démarrage.
    /// </summary>
    public static void RenameDir()
    {
        for (int i = 0; i < 20 && !Directory.Exists(NewDir) && Directory.Exists(OldDir); i++)
        {
            try { Directory.Move(OldDir, NewDir); return; }
            catch { Thread.Sleep(300); } // après une mise à jour, l'ancienne instance finit de fermer ses fichiers
        }
    }

    static string FilePath => Path.Combine(Dir, "settings.json");

    public static Settings Load()
    {
        try
        {
            if (File.Exists(FilePath))
                return JsonSerializer.Deserialize<Settings>(File.ReadAllText(FilePath), Json.Options) ?? new();
        }
        catch { }
        return new();
    }

    public void Save()
    {
        try { File.WriteAllText(FilePath, JsonSerializer.Serialize(this, Json.Indented)); } catch { }
    }
}
