using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace Sentinel;

static class Program
{
    // Noms d'origine : une ancienne et une nouvelle version ne doivent pas tourner ensemble.
    public const string ShowEventName = "DragonControlCenter_Show";
    const string MutexName = "DragonControlCenter_SingleInstance";

    /// <summary>
    /// Fichier « demande d'affichage » : permet à un lancement en mode standard de demander
    /// à l'instance administrateur (qui ne peut pas recevoir de signal d'un processus non admin) de s'afficher.
    /// </summary>
    public static string ShowFlagPath => Path.Combine(Settings.Dir, "show.flag");

    [STAThread]
    static int Main(string[] args)
    {
        // Mode diagnostic : écrit un relevé complet des capteurs dans un fichier puis quitte.
        if (args.Length >= 2 && args[0] == "--dump")
        {
            using var hw = new HardwareService();
            hw.Read();
            Thread.Sleep(1500);
            File.WriteAllText(args[1], JsonSerializer.Serialize(hw.Read(), Json.Indented));
            return 0;
        }

        // Lancé par l'ancienne version après téléchargement : prend sa place puis la relance.
        if (args.Length >= 1 && args[0] == "--apply-update") return Updater.Apply(args);

        if (args.Contains("--install")) return Installer.Install(args.Contains("--startup"));
        if (args.Contains("--uninstall")) return Installer.Uninstall(args.Contains("--quiet"));

        bool tray = args.Contains("--tray");

#if !DEBUG
        // Déjà installé dans Program Files : on ouvre cette version-là, pas une copie restée ailleurs.
        if (Installer.OpenInstalledInstead(args)) return 0;
#endif

        // Toujours en administrateur (sauf --standard) : c'est indispensable pour lire tous les capteurs.
        if (!HardwareService.IsAdmin && !args.Contains("--standard") && TryElevate(tray, args))
            return 0;

        // Une seule instance : si l'appli tourne déjà, on lui demande de s'afficher.
        Mutex? mutex = null;
        bool first;
        try { mutex = new Mutex(true, MutexName, out first); }
        catch (UnauthorizedAccessException) { first = false; } // instance déjà lancée en administrateur

        if (!first && mutex != null && args.Contains("--relaunch"))
        {
            try { first = mutex.WaitOne(TimeSpan.FromSeconds(10)); }
            catch (AbandonedMutexException) { first = true; }
        }

#if DEBUG
        if (args.Contains("--test")) first = true; // développement : instance de test à côté de l'instance normale
#endif
        if (!first)
        {
            if (!tray) RequestShow();
            return 0;
        }

        if (Installer.Migrate(args)) return 0; // versions installées sous l'ancien nom

#if DEBUG
        if (!args.Contains("--test") || Installer.Testing) // un essai ne renomme pas le vrai dossier
#endif
        Settings.RenameDir();

        ApplicationConfiguration.Initialize();
        Application.Run(new MainForm(startHidden: tray));
        GC.KeepAlive(mutex);
        return 0;
    }

    /// <returns>true si une instance administrateur a pris le relais (ce processus doit quitter).</returns>
    static bool TryElevate(bool tray, string[] args)
    {
        // Une instance administrateur tourne déjà : on lui demande juste de s'afficher.
        if (ElevatedInstanceRunning())
        {
            if (!tray) RequestShow();
            return true;
        }

        if (!tray) RequestShow(); // la nouvelle instance admin s'affichera en voyant cette demande

        // 1) Tâche planifiée « plus hauts privilèges » : admin sans fenêtre de confirmation.
        if (Startup.TaskTargetsThisExe() && Startup.RunTask())
            return true;

        // 2) Sinon, demande classique (fenêtre UAC).
        try
        {
            var rest = string.Join(" ", args.Where(a => a != "--relaunch").Select(a => $"\"{a}\""));
            Process.Start(new ProcessStartInfo(Environment.ProcessPath!, (rest + " --relaunch").Trim())
            {
                UseShellExecute = true,
                Verb = "runas",
            });
            return true;
        }
        catch (Win32Exception)
        {
            // UAC refusé : on continue en mode standard.
            try { File.Delete(ShowFlagPath); } catch { }
            return false;
        }
    }

    static bool ElevatedInstanceRunning()
    {
        try { using var m = Mutex.OpenExisting(MutexName); return false; } // instance standard (accessible)
        catch (UnauthorizedAccessException) { return true; }               // instance admin
        catch { return false; }                                            // aucune instance
    }

    public static void RequestShow()
    {
        AllowSetForegroundWindow(-1); // l'instance admin a le droit de passer au premier plan
        try { File.WriteAllText(ShowFlagPath, DateTime.Now.ToString("O")); } catch { }
        try { EventWaitHandle.OpenExisting(ShowEventName).Set(); } catch { }
    }

    [DllImport("user32.dll")] static extern bool AllowSetForegroundWindow(int processId);
}

static class Json
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web) { IncludeFields = true };
    public static readonly JsonSerializerOptions Indented = new(Options) { WriteIndented = true };
}
