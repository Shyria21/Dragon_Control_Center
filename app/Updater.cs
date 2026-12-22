using System.Diagnostics;
using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;

namespace DragonControlCenter;

/// <summary>État de la mise à jour, envoyé tel quel à l'interface.</summary>
public sealed class UpdateState
{
    /// <summary>disabled, idle, checking, uptodate, available, downloading, installing, error</summary>
    public string State = "idle";
    public string? Version, Notes, Message;
    public int Pct;
}

/// <summary>
/// Mise à jour depuis la dernière « release » GitHub du projet.
/// L'adresse est inscrite dans l'exe à la compilation (voir UpdateUrl dans le .csproj).
/// </summary>
public sealed class Updater
{
    /// <summary>Le même fichier sous deux noms : les versions avant la 1.6.1 ne connaissent que le second.</summary>
    static readonly string[] AssetNames = { "Sentinel.exe", "DragonControlCenter.exe" };
    const long MaxBytes = 500L * 1024 * 1024;

    static readonly string Url = Assembly.GetExecutingAssembly().GetCustomAttributes<AssemblyMetadataAttribute>()
        .FirstOrDefault(a => a.Key == "UpdateUrl")?.Value ?? "";

    static string Exe => Environment.ProcessPath!;
    static string Sibling(string exe, string suffix) => Path.ChangeExtension(exe, null) + suffix;

    static readonly HttpClient Http = MakeClient();

    string? _assetUrl, _sha256;
    long _size;
    bool _busy;

    /// <summary>Heure (UTC) de la dernière recherche.</summary>
    public DateTime LastCheck { get; private set; } = DateTime.UtcNow;

    public UpdateState Current { get; private set; } = new() { State = Url == "" ? "disabled" : "idle" };
    public event Action? Changed;

    static HttpClient MakeClient()
    {
        var h = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
        h.DefaultRequestHeaders.UserAgent.ParseAdd("DragonControlCenter");
        return h;
    }

    static Version CurrentVersion => Normalize(Assembly.GetExecutingAssembly().GetName().Version!);
    static Version Normalize(Version v) => new(v.Major, v.Minor, Math.Max(v.Build, 0));

    void Set(UpdateState s) { Current = s; Changed?.Invoke(); }

    /// <param name="quiet">Vérification automatique : une panne de réseau n'affiche pas d'erreur.</param>
    /// <returns>false = GitHub n'a pas répondu, à réessayer bientôt.</returns>
    public async Task<bool> CheckAsync(bool quiet, CancellationToken ct)
    {
        if (Url == "" || _busy) return true;
        _busy = true;
        LastCheck = DateTime.UtcNow;
        var before = Current;
        try
        {
            if (!quiet) Set(new() { State = "checking" });
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(20));
            using var res = await Http.GetAsync(Url, cts.Token);
            if (res.StatusCode == HttpStatusCode.NotFound) { Set(new() { State = "uptodate" }); return true; } // aucune version publiée
            res.EnsureSuccessStatusCode();
            using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync(cts.Token));
            var root = doc.RootElement;

            if (!Version.TryParse(root.GetProperty("tag_name").GetString()?.TrimStart('v', 'V'), out var latest)
                || Normalize(latest) <= CurrentVersion)
            {
                Set(new() { State = "uptodate" });
                return true;
            }

            var assets = root.GetProperty("assets").EnumerateArray().ToList();
            var asset = AssetNames.Select(n => assets.Find(a => a.GetProperty("name").GetString() == n)).FirstOrDefault(a => a.ValueKind == JsonValueKind.Object);
            if (asset.ValueKind != JsonValueKind.Object) { Set(new() { State = "uptodate" }); return true; }

            _assetUrl = asset.GetProperty("browser_download_url").GetString();
            _size = asset.GetProperty("size").GetInt64();
            _sha256 = asset.TryGetProperty("digest", out var d) && d.GetString() is string dg && dg.StartsWith("sha256:") ? dg[7..] : null;
            Set(new()
            {
                State = "available",
                Version = Normalize(latest).ToString(),
                Notes = root.TryGetProperty("body", out var b) ? b.GetString() : null,
            });
            return true;
        }
        catch (Exception) when (ct.IsCancellationRequested) { return true; }
        catch (Exception ex)
        {
            Set(quiet ? before : new() { State = "error", Message = "Vérification impossible : " + Explain(ex) });
            return false;
        }
        finally { _busy = false; }
    }

    /// <summary>Télécharge et vérifie la nouvelle version, puis lance son installation. true = l'appli doit se fermer.</summary>
    public async Task<bool> InstallAsync(bool showWindow, CancellationToken ct)
    {
        if (_busy || _assetUrl == null || Current.Version == null) return false;
        _busy = true;
        string version = Current.Version;
        string? notes = Current.Notes;
        var file = Sibling(Exe, ".update.exe");
        try
        {
            // Le logiciel tourne en administrateur : on n'exécute que le fichier annoncé par GitHub, intact.
            if (_sha256 == null) throw new InvalidDataException("GitHub n'a pas fourni l'empreinte du fichier.");
            if (!IsTrusted(_assetUrl)) throw new InvalidDataException("adresse de téléchargement inattendue.");
            if (_size is <= 0 or > MaxBytes) throw new InvalidDataException("taille de fichier inattendue.");

            Set(new() { State = "downloading", Version = version, Notes = notes });
            await Download(_assetUrl, file, version, notes, ct);

            Set(new() { State = "installing", Version = version, Notes = notes, Pct = 100 });
            var psi = new ProcessStartInfo(file) { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(file)! };
            psi.ArgumentList.Add("--apply-update");
            psi.ArgumentList.Add(Environment.ProcessId.ToString());
            psi.ArgumentList.Add(Exe);
            if (!showWindow) psi.ArgumentList.Add("--tray");
            foreach (var keep in new[] { "--standard", "--test" })
                if (Environment.GetCommandLineArgs().Contains(keep)) psi.ArgumentList.Add(keep);
            using var p = Process.Start(psi);
            return p != null;
        }
        catch (Exception) when (ct.IsCancellationRequested) { TryDelete(file); return false; }
        catch (Exception ex)
        {
            TryDelete(file);
            Set(new() { State = "error", Version = version, Message = "Mise à jour impossible : " + Explain(ex) });
            return false;
        }
        finally { _busy = false; }
    }

    async Task Download(string url, string file, string version, string? notes, CancellationToken ct)
    {
        using var res = await Http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
        res.EnsureSuccessStatusCode();
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        long done = 0;
        int lastPct = 0;
        await using (var src = await res.Content.ReadAsStreamAsync(ct))
        await using (var dst = new FileStream(file, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            var buf = new byte[128 * 1024];
            while (true)
            {
                using var stall = CancellationTokenSource.CreateLinkedTokenSource(ct);
                stall.CancelAfter(TimeSpan.FromSeconds(30)); // connexion bloquée
                int n = await src.ReadAsync(buf, stall.Token);
                if (n == 0) break;
                done += n;
                if (done > _size) throw new InvalidDataException("fichier plus gros que prévu.");
                sha.AppendData(buf, 0, n);
                await dst.WriteAsync(buf.AsMemory(0, n), ct);
                int pct = (int)(done * 100 / _size);
                if (pct != lastPct) { lastPct = pct; Set(new() { State = "downloading", Version = version, Notes = notes, Pct = pct }); }
            }
        }
        if (done != _size || !Convert.ToHexString(sha.GetHashAndReset()).Equals(_sha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("le fichier reçu est incomplet ou modifié.");
    }

    static bool IsTrusted(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var u)) return false;
        if (u.Scheme == "https" && u.Host == "github.com") return true;
        return new Uri(Url).IsLoopback && u.IsLoopback; // essais sur ce PC
    }

    static string Explain(Exception ex) => ex switch
    {
        HttpRequestException or OperationCanceledException => "GitHub ne répond pas. Vérifiez la connexion Internet.",
        UnauthorizedAccessException => "relancez d'abord le logiciel en administrateur.",
        _ => ex.Message,
    };

    // ---------- Côté nouvelle version ----------

    /// <summary>
    /// Exécuté par le fichier téléchargé : attend la fermeture de l'ancienne version, prend sa place et la relance.
    /// Si le remplacement échoue, l'ancienne version est remise et relancée.
    /// </summary>
    public static int Apply(string[] args)
    {
        // --apply-update <pid> <exe à remplacer> [--tray] [--standard]
        if (args.Length < 3 || !int.TryParse(args[1], out int pid)) return 1;
        string target = args[2], backup = Sibling(target, ".old.exe");
        var rest = args.Skip(3).Append("--relaunch");

        try { using var p = Process.GetProcessById(pid); p.WaitForExit(30000); } catch (ArgumentException) { }

        bool ok = false;
        try
        {
            Retry(() => File.Move(target, backup, overwrite: true));
            try { Retry(() => File.Copy(Exe, target)); ok = true; }
            catch { Retry(() => File.Move(backup, target, overwrite: true)); }
        }
        catch { }

        var psi = new ProcessStartInfo(target) { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(target)! };
        foreach (var a in rest) psi.ArgumentList.Add(a);
        psi.ArgumentList.Add(ok ? "--updated" : "--update-failed");
        try { Process.Start(psi)?.Dispose(); } catch { return 1; }
        return ok ? 0 : 1;
    }

    /// <summary>Supprime les fichiers laissés par la mise à jour (le programme d'installation peut finir juste après nous).</summary>
    public static void CleanUp()
    {
        foreach (var f in new[] { Sibling(Exe, ".update.exe"), Sibling(Exe, ".old.exe") })
            try { if (File.Exists(f)) Retry(() => File.Delete(f)); } catch { }
    }

    static void Retry(Action a)
    {
        for (int i = 0; ; i++)
        {
            try { a(); return; }
            catch (Exception ex) when (i < 20 && (ex is IOException or UnauthorizedAccessException)) { Thread.Sleep(500); }
        }
    }

    static void TryDelete(string f) { try { File.Delete(f); } catch { } }
}
