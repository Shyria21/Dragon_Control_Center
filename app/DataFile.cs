using System.Text;
using System.Text.Json;

namespace Sentinel;

/// <summary>
/// Lecture et enregistrement des données (réglages, parties, alertes, téléphones). Le nouveau fichier est écrit à côté
/// puis prend la place de l'ancien d'un seul coup : une coupure de courant ne laisse jamais un fichier à moitié écrit.
/// </summary>
static class DataFile
{
    static readonly object Lock = new();
    static string Backup(string path) => path + ".bak";

    /// <param name="backup">Garde la version précédente à côté (.bak), relue si le fichier est abîmé.</param>
    public static void Save<T>(string path, T data, JsonSerializerOptions options, bool backup = true)
    {
        try
        {
            var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(data, options));
            lock (Lock)
            {
                var temp = path + ".tmp";
                using (var f = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    f.Write(bytes);
                    f.Flush(flushToDisk: true); // vraiment sur le disque avant de remplacer l'ancien
                }
                if (backup && File.Exists(path))
                    try { File.Replace(temp, path, Backup(path), ignoreMetadataErrors: true); return; }
                    catch (IOException) when (File.Exists(temp)) { } // copie .bak impossible : on remplace quand même
                File.Move(temp, path, overwrite: true);
            }
        }
        catch { } // disque plein, fichier ouvert ailleurs… : l'ancien fichier reste en place
    }

    /// <returns>null si aucune version lisible n'existe.</returns>
    public static T? Load<T>(string path) where T : class
    {
        foreach (var file in new[] { path, Backup(path) })
            try
            {
                if (File.Exists(file) && JsonSerializer.Deserialize<T>(File.ReadAllText(file), Json.Options) is { } data) return data;
            }
            catch { }
        return null;
    }
}
