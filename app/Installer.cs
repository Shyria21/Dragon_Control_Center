using System.ComponentModel;
using System.Diagnostics;
using System.Reflection;
using Microsoft.Win32;

namespace Sentinel;

/// <summary>
/// Installation dans Program Files. Seul un administrateur peut y modifier l'exe : c'est ce qui permet
/// de le lancer en administrateur au démarrage sans qu'un autre programme puisse prendre sa place.
/// </summary>
static class Installer
{
    const string AppName = "Sentinel";
    const string DirName = "Sentinel Control Center", ExeName = "Sentinel.exe";
    /// <summary>Nom des raccourcis avant la version 1.6.</summary>
    const string OldName = "Dragon Control Center";
    const string LoaderName = "WebView2Loader.dll";
    const string UninstallKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\DragonControlCenter"; // nom d'origine, inscrit sur les PC déjà installés

#if DEBUG
    // Essais sans droits administrateur : tout est placé dans ce dossier, et le registre dans HKCU.
    static readonly string? TestRoot = Environment.GetEnvironmentVariable("DCC_TEST_ROOT");
#else
    const string? TestRoot = null;
#endif

    /// <summary>Essai de développement : ne pas toucher au vrai démarrage de Windows.</summary>
    public static bool Testing => TestRoot != null;
    static bool CanWrite => TestRoot != null || HardwareService.IsAdmin;
    static RegistryKey Hive => TestRoot != null ? Registry.CurrentUser : Registry.LocalMachine;
    internal static string Folder(Environment.SpecialFolder f) =>
        TestRoot != null ? Directory.CreateDirectory(Path.Combine(TestRoot, f.ToString())).FullName : Environment.GetFolderPath(f);

    static string NewDir => Path.Combine(Folder(Environment.SpecialFolder.ProgramFiles), DirName);
    static string NewExe => Path.Combine(NewDir, ExeName);
    /// <summary>Anciens emplacements, du plus récent au plus ancien : version 1.6.1, puis avant. Voir Migrate.</summary>
    static string[] OldExes => new[] { @"Sentinel\Sentinel.exe", @"Dragon Control Center\DragonControlCenter.exe" }
        .Select(p => Path.Combine(Folder(Environment.SpecialFolder.ProgramFiles), p)).ToArray();

    /// <summary>Ce programme est encore à un ancien endroit. Si le déménagement échoue, il continue d'y fonctionner.</summary>
    static bool IsOld => OldExes.Any(o => SamePath(Exe, o));
    public static string InstalledExe => OldExes.FirstOrDefault(o => SamePath(Exe, o)) ?? NewExe;
    public static string InstallDir => Path.GetDirectoryName(InstalledExe)!;
    static bool SamePath(string a, string b) => string.Equals(Path.GetFullPath(a), b, StringComparison.OrdinalIgnoreCase);
    static string[] Links(string name) => new[]
    {
        Path.Combine(Folder(Environment.SpecialFolder.CommonPrograms), name + ".lnk"),
        Path.Combine(Folder(Environment.SpecialFolder.CommonDesktopDirectory), name + ".lnk"),
    };
    static string[] Shortcuts => Links(AppName);

    static string Exe => Environment.ProcessPath!;
    static string System32(string exe) => Path.Combine(Environment.SystemDirectory, exe);

    /// <summary>Ce programme est celui de Program Files.</summary>
    public static bool IsInstalled => SamePath(Exe, InstalledExe);

    // ---------- Déménagement (versions installées avant la 1.6.2) ----------

    /// <summary>Le nouveau dossier appartient à un autre logiciel du même nom : on n'y touche pas.</summary>
    static bool Taken => Directory.Exists(NewDir) && Directory.EnumerateFileSystemEntries(NewDir).Any() && !IsOurs(NewExe);

    static bool IsOurs(string exe)
    {
        try
        {
            if (!File.Exists(exe)) return false;
            var v = FileVersionInfo.GetVersionInfo(exe); // d'autres logiciels s'appellent Sentinel : l'auteur compte aussi
            return v.InternalName == "DragonControlCenter.dll" /* avant la 1.6.3 */ || v.InternalName == "Sentinel.dll" && v.CompanyName == "Shyria";
        }
        catch { return false; }
    }

    /// <summary>
    /// Copie le logiciel d'un ancien dossier vers « Sentinel Control Center » et lance cette copie, qui corrige les raccourcis,
    /// le démarrage et le pare-feu puis supprime l'ancien dossier (RemoveOld). true = cette instance doit se fermer.
    /// </summary>
    public static bool Migrate(string[] args)
    {
        if (!IsOld || !CanWrite) return false;
        bool copied = false;
        try
        {
            if (Taken) return false;
            Directory.CreateDirectory(NewDir);
            if (!(FileVersion(NewExe) > FileVersion(Exe))) // jamais à la place d'une version plus récente
            {
                var temp = Path.ChangeExtension(NewExe, ".update.exe"); // une copie interrompue ne laisse pas un exe incomplet
                copied = true;
                File.Copy(Exe, temp, overwrite: true);
                File.Move(temp, NewExe, overwrite: true);
            }
            WriteLoader(NewDir);
            var psi = new ProcessStartInfo(NewExe) { UseShellExecute = false, WorkingDirectory = NewDir };
            foreach (var a in args.Where(a => a != "--relaunch").Append("--relaunch")) psi.ArgumentList.Add(a);
            using var p = Process.Start(psi);
            return p != null;
        }
        catch
        {
            if (copied) DeleteFiles(NewDir, ExeName);
            return false;
        }
    }

    /// <summary>Supprime les anciens dossiers, quand plus rien ne démarre depuis eux.</summary>
    static void RemoveOld()
    {
        if (IsOld) return;
        foreach (var old in OldExes.Where(IsOurs)) // jamais le dossier d'un autre logiciel nommé Sentinel
        {
            if (!TestingOrStartupMoved(old)) continue;
            for (int i = 0; i < 20 && !DeleteFiles(Path.GetDirectoryName(old)!, Path.GetFileName(old)); i++) Thread.Sleep(500); // l'ancienne instance finit de se fermer
        }
    }

    static bool TestingOrStartupMoved(string old)
    {
        if (Testing) return true;
        Startup.RepairIfMoved();
        return !Startup.TaskTargets(old);
    }

    /// <summary>Nos fichiers seulement, puis le dossier s'il est vide (un fichier ajouté par l'utilisateur est gardé).</summary>
    /// <returns>false = un de nos fichiers est encore ouvert.</returns>
    static bool DeleteFiles(string dir, string exeName)
    {
        try
        {
            if (!Directory.Exists(dir)) return true;
            bool done = true;
            var exe = Path.Combine(dir, exeName);
            foreach (var f in OurFiles(dir, exe).Where(f => f != exe))
                try { File.Delete(f); } catch { done = false; }
            if (!done) return false;
            File.Delete(exe); // en dernier : c'est lui qui montre que le dossier est à nous (IsOurs)
            if (!Directory.EnumerateFileSystemEntries(dir).Any()) Directory.Delete(dir);
            return true;
        }
        catch { return false; }
    }

    static IEnumerable<string> OurFiles(string dir, string exe) =>
        new[] { exe, Path.ChangeExtension(exe, ".old.exe"), Path.ChangeExtension(exe, ".update.exe"), Path.Combine(dir, LoaderName), Path.Combine(dir, "task.xml") }
            .Concat(Directory.GetFiles(dir, "logo-*.ico"));

    // ---------- Installation ----------

    /// <summary>Demande l'installation depuis l'interface. true = l'installation est faite, cette instance doit se fermer.</summary>
    /// <exception cref="InvalidOperationException">Installation impossible (message à afficher).</exception>
    public static async Task<bool> RequestAsync(bool startup)
    {
        var psi = new ProcessStartInfo(Exe) { UseShellExecute = !CanWrite, WorkingDirectory = Environment.SystemDirectory };
        psi.ArgumentList.Add("--install");
        if (startup) psi.ArgumentList.Add("--startup");
        if (!CanWrite) psi.Verb = "runas";
        try
        {
            using var p = Process.Start(psi) ?? throw new InvalidOperationException("L'installation n'a pas pu démarrer.");
            await p.WaitForExitAsync();
            if (p.ExitCode == 0) return true;
            throw new InvalidOperationException("Les fichiers n'ont pas pu être copiés dans Program Files.");
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223) { return false; } // confirmation Windows refusée
    }

    /// <summary>« --install » : copie le logiciel, crée les raccourcis puis lance la version installée.</summary>
    public static int Install(bool startup)
    {
        if (!CanWrite || IsInstalled) return 1;
        if (Taken) return 2;
        string old = Path.ChangeExtension(InstalledExe, null) + ".old.exe";
        try
        {
            Directory.CreateDirectory(InstallDir);
            bool replaced = File.Exists(InstalledExe);
            if (replaced) File.Move(InstalledExe, old, overwrite: true); // possible même s'il est ouvert
            try { File.Copy(Exe, InstalledExe); }
            catch
            {
                if (replaced) File.Move(old, InstalledExe, overwrite: true);
                throw;
            }
            // Marque « vient d'Internet » : l'utilisateur vient d'accepter ce fichier.
            try { File.Delete(InstalledExe + ":Zone.Identifier"); } catch { }
            WriteLoader(InstallDir);
        }
        catch { return 2; }

        string? icon = null;
        try { icon = WriteIcon(); } catch { }
        try { RenameShortcuts(); } catch { }
        foreach (var lnk in Shortcuts) try { CreateShortcut(lnk, icon); } catch { }
        try { Register(); } catch { }

        var psi = new ProcessStartInfo(InstalledExe) { UseShellExecute = false, WorkingDirectory = InstallDir };
        psi.ArgumentList.Add("--relaunch");
        psi.ArgumentList.Add("--installed");
        if (startup) psi.ArgumentList.Add("--startup");
#if DEBUG
        if (TestRoot != null) { psi.ArgumentList.Add("--test"); psi.ArgumentList.Add("--standard"); }
#endif
        try { Process.Start(psi)?.Dispose(); } catch { return 3; }
        return 0;
    }

    static void CreateShortcut(string path, string? icon)
    {
        var type = Type.GetTypeFromProgID("WScript.Shell")!;
        dynamic shell = Activator.CreateInstance(type)!;
        dynamic lnk = shell.CreateShortcut(path);
        string location = (icon ?? InstalledExe) + ",0";
        if (File.Exists(path) && lnk.IconLocation == location && lnk.TargetPath == InstalledExe) return; // déjà bon
        lnk.IconLocation = location;
        lnk.TargetPath = InstalledExe;
        lnk.WorkingDirectory = InstallDir;
        lnk.Description = "Surveillance du PC";
        lnk.Save();
        SHChangeNotify(0x2000 /* élément modifié */, 0x1005 /* chemin, tout de suite */, path, IntPtr.Zero);
    }

    /// <summary>Inscrit (ou met à jour) le logiciel dans Paramètres Windows → Applications.</summary>
    static void Register()
    {
        using var k = Hive.CreateSubKey(UninstallKey);
        k.SetValue("DisplayName", AppName);
        k.SetValue("DisplayVersion", FileVersion(InstalledExe)?.ToString() ?? "");
        k.SetValue("Publisher", "Shyria");
        k.SetValue("DisplayIcon", InstalledExe);
        k.SetValue("InstallLocation", InstallDir);
        k.SetValue("UninstallString", $"\"{InstalledExe}\" --uninstall");
        k.SetValue("EstimatedSize", (int)(new FileInfo(InstalledExe).Length / 1024), RegistryValueKind.DWord);
        k.SetValue("NoModify", 1, RegistryValueKind.DWord);
        k.SetValue("NoRepair", 1, RegistryValueKind.DWord);
    }

    /// <summary>À chaque démarrage du logiciel installé : version affichée par Windows et icône des raccourcis.</summary>
    public static void Refresh()
    {
        if (!IsInstalled || !CanWrite) return;
        try { Register(); } catch { }
        try { RenameShortcuts(); } catch { }
        try { RefreshIcons(); } catch { }
        try { RemoveOld(); } catch { }
    }

    /// <summary>Les raccourcis créés sous l'ancien nom prennent le nouveau. Un raccourci supprimé n'est pas recréé.</summary>
    static void RenameShortcuts()
    {
        foreach (var (old, now) in Links(OldName).Zip(Shortcuts))
            if (File.Exists(old)) File.Move(old, now, overwrite: true);
    }

    /// <summary>
    /// Windows garde une copie de l'icône d'un exe même quand il est remplacé, et le prévenir ne suffit pas.
    /// Les raccourcis utilisent donc un fichier dont le nom change avec le logo : Windows ne l'a jamais en mémoire.
    /// </summary>
    static void RefreshIcons()
    {
        var icon = WriteIcon();
        foreach (var lnk in Shortcuts.Where(File.Exists)) // un raccourci supprimé par l'utilisateur n'est pas recréé
            try { CreateShortcut(lnk, icon); } catch { }
        foreach (var f in Directory.GetFiles(InstallDir, "logo-*.ico"))
            if (!string.Equals(f, icon, StringComparison.OrdinalIgnoreCase)) try { File.Delete(f); } catch { }
    }

    static string WriteIcon()
    {
        using var s = Assembly.GetExecutingAssembly().GetManifestResourceStream("icon.ico")!;
        var data = new byte[s.Length];
        s.ReadExactly(data);
        var file = Path.Combine(InstallDir, $"logo-{Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(data))[..8]}.ico");
        if (!File.Exists(file) || new FileInfo(file).Length != data.Length) File.WriteAllBytes(file, data);
        return file;
    }

    [System.Runtime.InteropServices.DllImport("shell32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    static extern void SHChangeNotify(int eventId, uint flags, string? item1, IntPtr item2);

    static Version? FileVersion(string exe)
    {
        try
        {
            var v = FileVersionInfo.GetVersionInfo(exe);
            return new Version(v.FileMajorPart, v.FileMinorPart, v.FileBuildPart);
        }
        catch { return null; }
    }

    /// <summary>Un autre exemplaire est déjà installé et au moins aussi récent : c'est lui qu'il faut ouvrir.</summary>
    public static bool OpenInstalledInstead(string[] args)
    {
        var exe = OldExes.Prepend(NewExe).FirstOrDefault(IsOurs);
        if (exe == null || SamePath(Exe, exe) || !(FileVersion(exe) >= FileVersion(Exe))) return false;
        try
        {
            var psi = new ProcessStartInfo(exe) { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(exe)! };
            foreach (var a in args) psi.ArgumentList.Add(a);
            using var p = Process.Start(psi);
            return p != null;
        }
        catch { return false; }
    }

    // ---------- Fichier WebView2 ----------

    /// <summary>
    /// Dossier de WebView2Loader.dll. Il n'est plus extrait dans le dossier temporaire, que n'importe quel
    /// programme peut modifier : une fois installé, il se trouve à côté de l'exe, dans Program Files.
    /// </summary>
    public static string LoaderFolder()
    {
        var dir = IsInstalled ? InstallDir : Path.Combine(Settings.Dir, "bin");
        WriteLoader(dir);
        return dir;
    }

    static void WriteLoader(string dir)
    {
        using var s = Assembly.GetExecutingAssembly().GetManifestResourceStream(LoaderName)!;
        var data = new byte[s.Length];
        s.ReadExactly(data);
        var file = Path.Combine(dir, LoaderName);
        try
        {
            if (File.Exists(file) && File.ReadAllBytes(file).AsSpan().SequenceEqual(data)) return;
            Directory.CreateDirectory(dir);
            File.WriteAllBytes(file, data);
        }
        catch when (File.Exists(file)) { } // mode standard ou déjà utilisé : on garde celui en place
    }

    // ---------- Désinstallation ----------

    /// <summary>« --uninstall » : lancé par Paramètres Windows → Applications.</summary>
    public static int Uninstall(bool quiet)
    {
        if (!IsInstalled) return 1;
        if (!CanWrite)
        {
            try { Process.Start(new ProcessStartInfo(Exe, "--uninstall") { UseShellExecute = true, Verb = "runas" })?.Dispose(); return 0; }
            catch (Win32Exception) { return 1; }
        }
        if (!quiet && MessageBox.Show("Désinstaller Sentinel ?\n\nVos réglages et vos rapports de parties sont gardés.",
                AppName, MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return 1;

        // Ferme uniquement le logiciel installé, pas un autre programme du même nom.
        foreach (var p in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(InstalledExe)))
            using (p)
                try
                {
                    if (p.Id == Environment.ProcessId || !string.Equals(p.MainModule?.FileName, InstalledExe, StringComparison.OrdinalIgnoreCase)) continue;
                    p.Kill();
                    p.WaitForExit(5000);
                }
                catch { }

        if (TestRoot == null) { Startup.Set(false); Firewall.Remove(); }
        foreach (var lnk in Shortcuts.Concat(Links(OldName))) try { File.Delete(lnk); } catch { }
        try { Hive.DeleteSubKeyTree(UninstallKey, throwOnMissingSubKey: false); } catch { }

        // Cet exe est encore ouvert : nos fichiers sont supprimés juste après la fermeture, puis le dossier s'il est vide.
        var files = string.Join(" ", OurFiles(InstallDir, InstalledExe).Select(f => $"\"{f}\""));
        try
        {
            Process.Start(new ProcessStartInfo(System32("cmd.exe"),
                $"/d /c \"\"{System32("ping.exe")}\" -n 4 127.0.0.1 >nul & del /f /q {files} & rd \"{InstallDir}\"\"")
            {
                CreateNoWindow = true,
                UseShellExecute = false,
                WorkingDirectory = Environment.SystemDirectory,
            })?.Dispose();
        }
        catch { return 2; }
        if (!quiet) MessageBox.Show("Sentinel est désinstallé.", AppName, MessageBoxButtons.OK, MessageBoxIcon.Information);
        return 0;
    }
}
