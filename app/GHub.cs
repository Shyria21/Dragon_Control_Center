using System.Net.WebSockets;
using System.Text;
using System.Text.Json;

namespace Sentinel;

/// <summary>
/// Appareils Logitech et leur batterie, demandés à Logitech G HUB sur ce PC (rien ne sort du PC, rien n'est modifié).
/// Cet accès n'est pas documenté par Logitech : si G HUB est absent, fermé ou change, la liste est simplement vide.
/// </summary>
public sealed class GHub : IDisposable
{
    // Une lecture prend une dizaine de millisecondes : chaque seconde, pour voir tout de suite un appareil allumé ou branché.
    static readonly TimeSpan Every = TimeSpan.FromSeconds(1), Absent = TimeSpan.FromSeconds(5), Limit = TimeSpan.FromSeconds(10);
    const int MaxMessage = 4 * 1024 * 1024;

    readonly CancellationTokenSource _cts = new();
    volatile List<BatteryInfo> _current = new();

    /// <summary>Dernières valeurs lues (la liste n'est jamais modifiée après coup).</summary>
    public List<BatteryInfo> Current => _current;

    public void Start() => _ = Task.Run(Loop);

    public void Dispose() => _cts.Cancel();

    async Task Loop()
    {
        int port = 9010, failures = 0;
        ClientWebSocket? ws = null; // gardée ouverte entre deux lectures
#if DEBUG
        // Essais : faux G HUB sur un autre port
        if (int.TryParse(Environment.GetEnvironmentVariable("DCC_TEST_GHUB"), out var p)) port = p;
#endif
        try
        {
            while (true)
            {
                try
                {
                    using var limit = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
                    limit.CancelAfter(Limit);
                    ws ??= await ConnectAsync(port, limit.Token);
                    _current = await ReadAsync(ws, _current, limit.Token);
                    failures = 0;
                }
                catch when (!_cts.IsCancellationRequested)
                {
                    ws?.Dispose();
                    ws = null;
                    if (++failures >= 2) _current = new(); // un raté isolé ne fait pas clignoter l'affichage
                }
                await Task.Delay(failures >= 2 ? Absent : Every, _cts.Token);
            }
        }
        catch (OperationCanceledException) { }
        finally { ws?.Dispose(); }
    }

    static async Task<ClientWebSocket> ConnectAsync(int port, CancellationToken ct)
    {
        var ws = new ClientWebSocket();
        try
        {
            ws.Options.AddSubProtocol("json");
            ws.Options.SetRequestHeader("Origin", "file://");
            ws.Options.Proxy = null;
            await ws.ConnectAsync(new Uri($"ws://127.0.0.1:{port}"), ct);
            return ws;
        }
        catch { ws.Dispose(); throw; }
    }

    static async Task<List<BatteryInfo>> ReadAsync(ClientWebSocket ws, List<BatteryInfo> before, CancellationToken ct)
    {
        var found = new List<BatteryInfo>();
        using (var list = await GetAsync(ws, "/devices/list", ct))
        {
            foreach (var d in list.RootElement.GetProperty("payload").GetProperty("deviceInfos").EnumerateArray())
            {
                if (Text(d, "state") is { } state && state != "ACTIVE") continue; // éteint ou débranché
                if (Text(d, "id") is not { Length: > 0 } id) continue;

                var name = Text(d, "displayName") ?? Text(d, "extendedDisplayName") ?? "Logitech";
                if (name.Length > 40) name = name[..40];
                int same = found.Count(x => x.Name == name || x.Name.StartsWith(name + " ("));
                if (same > 0) name += $" ({same + 1})";
                var info = new BatteryInfo
                {
                    Name = name,
                    Kind = Text(d, "deviceType") switch { "MOUSE" => "mouse", "KEYBOARD" => "keyboard", "HEADSET" => "headset", _ => BatteryInfo.KindFromName(name + " " + Text(d, "deviceType") + " " + Text(d, "extendedDisplayName")) },
                    Usb = Text(d, "connectionType") == "USB",
                    HasBattery = d.TryGetProperty("capabilities", out var cap) && Yes(cap, "hasBatteryStatus"),
                };
                if (info.HasBattery)
                {
                    using var reply = await GetAsync(ws, $"/battery/{id}/state", ct);
                    if (reply.RootElement.TryGetProperty("payload", out var b) && b.ValueKind == JsonValueKind.Object
                        && Number(b, "percentage") is double pct && pct is > 0 and <= 100)
                    {
                        info.Pct = pct;
                        info.Full = Yes(b, "fullyCharged");
                        info.Charging = info.Full || Yes(b, "charging");
                        if (!info.Charging && Number(b, "mileage") is double h && h is > 0 and < 10000) info.HoursLeft = h;
                    }
                    // Batterie pas encore lue (appareil qui vient de s'allumer) : Pct reste à 0 et la page l'indique
                    else if (before.Find(x => x.Name == name && x.HasBattery) is { } old) info = old;
                }
                found.Add(info);
            }
        }
        return found.OrderBy(b => Array.IndexOf(new[] { "mouse", "keyboard", "headset" }, b.Kind) is >= 0 and var i ? i : 9).ToList();
    }

    /// <summary>Pose une question et attend sa réponse, en ignorant les autres messages de G HUB.</summary>
    static async Task<JsonDocument> GetAsync(ClientWebSocket ws, string path, CancellationToken ct)
    {
        await ws.SendAsync(JsonSerializer.SerializeToUtf8Bytes(new { msgId = "", verb = "GET", path }), WebSocketMessageType.Text, true, ct);
        var buf = new byte[16 * 1024];
        while (true)
        {
            using var ms = new MemoryStream();
            WebSocketReceiveResult r;
            do
            {
                r = await ws.ReceiveAsync(new ArraySegment<byte>(buf), ct);
                if (r.MessageType == WebSocketMessageType.Close || ms.Length + r.Count > MaxMessage) throw new IOException("Réponse de G HUB inattendue.");
                ms.Write(buf, 0, r.Count);
            } while (!r.EndOfMessage);

            JsonDocument doc;
            try { doc = JsonDocument.Parse(Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length)); }
            catch (JsonException) { continue; }
            if (doc.RootElement.ValueKind == JsonValueKind.Object && Text(doc.RootElement, "path") == path) return doc;
            doc.Dispose();
        }
    }

    static bool Yes(JsonElement e, string name)
        => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;

    static string? Text(JsonElement e, string name)
        => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    static double? Number(JsonElement e, string name)
        => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out var d) ? d : null;
}
