using System.Diagnostics;
using System.Security;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32;

namespace DragonControlCenter;

/// <summary>
/// Démarrage avec Windows. Installé dans Program Files et en administrateur : tâche planifiée « plus hauts
/// privilèges » (tous les capteurs, sans fenêtre UAC). Sinon : clé Run de l'utilisateur, en mode standard.
/// La tâche ne doit jamais viser un exe hors de Program Files : un autre programme pourrait le remplacer.
/// </summary>
static class Startup
{
    const string TaskName = "Dragon Control Center"; // nom d'origine : les PC déjà installés ont cette tâche
    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    const string RunValue = "DragonControlCenter";

    static string Exe => Environment.ProcessPath!;
    static string RunCommand => $"\"{Exe}\" --tray --standard";
    static string SchTasksExe => Path.Combine(Environment.SystemDirectory, "schtasks.exe");

    public static bool IsEnabled() => TaskExists() || RunEntryExists();

    /// <summary>La tâche planifiée existe et lance bien cet exe-ci (pas un ancien emplacement).</summary>
    public static bool TaskTargetsThisExe() => TaskTargets(Exe);

    public static bool TaskTargets(string exe)
    {
        var (code, xml) = SchTasksOutput($"/Query /TN \"{TaskName}\" /XML");
        var m = System.Text.RegularExpressions.Regex.Match(xml, "<Command>(.*?)</Command>");
        return code == 0 && m.Success
               && string.Equals(System.Net.WebUtility.HtmlDecode(m.Groups[1].Value), exe, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Lance la tâche planifiée maintenant (démarre l'appli en administrateur, sans UAC).</summary>
    public static bool RunTask() => SchTasks($"/Run /TN \"{TaskName}\"") == 0;

    /// <summary>
    /// Corrige un démarrage auto qui vise un ancien emplacement, et retire la tâche administrateur
    /// si le logiciel n'est pas installé dans Program Files. Renvoie true si une correction a été faite.
    /// </summary>
    public static bool RepairIfMoved()
    {
        lock (RepairLock) return Repair();
    }

    static readonly object RepairLock = new();

    static bool Repair()
    {
#if DEBUG
        return false; // un build de développement ne doit jamais prendre la place de l'exe publié
#endif
        try
        {
            bool fixedSomething = false;
            using (var k = Registry.CurrentUser.OpenSubKey(RunKey, writable: true))
            {
                if (k?.GetValue(RunValue) is string cmd && !cmd.Contains(Exe, StringComparison.OrdinalIgnoreCase))
                {
                    k.SetValue(RunValue, RunCommand);
                    fixedSomething = true;
                }
            }
            if (!HardwareService.IsAdmin || !TaskExists()) return fixedSomething;
            if (Installer.IsInstalled ? !TaskTargetsThisExe() : !(File.Exists(Installer.InstalledExe) && TaskTargets(Installer.InstalledExe)))
                fixedSomething |= Set(true) == null;
            return fixedSomething;
        }
        catch { return false; }
    }

    /// <returns>Message d'erreur, ou null si tout s'est bien passé.</returns>
    public static string? Set(bool on)
    {
        try
        {
            if (on)
            {
                if (HardwareService.IsAdmin && Installer.IsInstalled)
                {
                    // Dans Program Files : personne ne peut modifier ce fichier avant sa lecture.
                    var xml = Path.Combine(Installer.InstallDir, "task.xml");
                    File.WriteAllText(xml, TaskXml(), Encoding.Unicode);
                    var code = SchTasks($"/Create /TN \"{TaskName}\" /XML \"{xml}\" /F");
                    File.Delete(xml);
                    if (code != 0) return "Impossible de créer la tâche planifiée.";
                    DeleteRunEntry();
                }
                else
                {
                    if (TaskExists() && SchTasks($"/Delete /TN \"{TaskName}\" /F") != 0)
                        return "Relancez l'application en administrateur pour modifier le démarrage automatique.";
                    using var k = Registry.CurrentUser.CreateSubKey(RunKey);
                    k.SetValue(RunValue, RunCommand);
                }
            }
            else
            {
                DeleteRunEntry();
                if (TaskExists() && SchTasks($"/Delete /TN \"{TaskName}\" /F") != 0)
                    return "Relancez l'application en administrateur pour désactiver le démarrage automatique.";
            }
            return null;
        }
        catch (Exception ex) { return ex.Message; }
    }

    static bool TaskExists() => SchTasks($"/Query /TN \"{TaskName}\"") == 0;

    static bool RunEntryExists()
    {
        using var k = Registry.CurrentUser.OpenSubKey(RunKey);
        return k?.GetValue(RunValue) != null;
    }

    static void DeleteRunEntry()
    {
        using var k = Registry.CurrentUser.OpenSubKey(RunKey, writable: true);
        k?.DeleteValue(RunValue, throwOnMissingValue: false);
    }

    static (int code, string output) SchTasksOutput(string args)
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo(SchTasksExe, args)
            {
                CreateNoWindow = true,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            })!;
            var output = p.StandardOutput.ReadToEnd();
            p.WaitForExit(10000);
            return (p.ExitCode, output);
        }
        catch { return (-1, ""); }
    }

    static int SchTasks(string args)
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo(SchTasksExe, args)
            {
                CreateNoWindow = true,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            })!;
            p.WaitForExit(10000);
            return p.ExitCode;
        }
        catch { return -1; }
    }

    static string TaskXml()
    {
        var user = SecurityElement.Escape(WindowsIdentity.GetCurrent().Name);
        var exe = SecurityElement.Escape(Exe);
        return $"""
<?xml version="1.0" encoding="UTF-16"?>
<Task version="1.2" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
  <RegistrationInfo><Description>Lance Sentinel à l'ouverture de session.</Description></RegistrationInfo>
  <Triggers>
    <LogonTrigger><Enabled>true</Enabled><UserId>{user}</UserId><Delay>PT10S</Delay></LogonTrigger>
  </Triggers>
  <Principals>
    <Principal id="Author"><UserId>{user}</UserId><LogonType>InteractiveToken</LogonType><RunLevel>HighestAvailable</RunLevel></Principal>
  </Principals>
  <Settings>
    <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
    <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
    <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
    <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>
    <Priority>7</Priority>
  </Settings>
  <Actions Context="Author">
    <Exec><Command>{exe}</Command><Arguments>--tray</Arguments></Exec>
  </Actions>
</Task>
""";
    }
}
