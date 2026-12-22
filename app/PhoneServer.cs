using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using QRCoder;

namespace Sentinel;

/// <summary>
/// Affichage sur téléphone Android. Lecture seule : un téléphone accepté reçoit les valeurs, il ne peut rien commander.
/// Seuls les appareils du même réseau local reçoivent une réponse, et rien ne passe par Internet.
/// </summary>
public sealed class PhoneServer : IDisposable
{
    public const int Port = 47810;
    const int MaxConnections = 24, MaxPending = 5;
    static readonly TimeSpan CodeLife = TimeSpan.FromMinutes(15);

    sealed class Phone
    {
        public string Id = "", Name = "", KeyHash = "", App = "";
        public int AppCode;
        internal DateTime Seen;
        internal string? Push; // mise à jour demandée, à annoncer au téléphone
        internal bool Sent;
    }
    sealed class Store { public string PcId = ""; public List<Phone> Phones = new(); }
    sealed class Request { public string Name = "", Ip = ""; public DateTime Seen; public bool? Answer; }
    sealed record PairBody(string? Id, string? Name, bool Quiet);

    readonly object _lock = new();
    readonly Store _store;
    readonly Dictionary<string, Request> _pending = new();
    readonly Dictionary<string, DateTime> _scanned = new(); // adresses qui ont ouvert le code affiché sur ce PC
    CancellationTokenSource? _cts;
    byte[] _data = "{}"u8.ToArray();
    string? _code;
    DateTime _codeEnd;
    int _connections;
    string? _error;
    bool _firewall = true;

    static readonly byte[] Apk = Resource("telephone.apk");
    /// <summary>Version de l'appli contenue dans ce logiciel : « numéro nom ».</summary>
    static readonly string[] ApkVersion = Encoding.UTF8.GetString(Resource("telephone.txt")).Trim().Split(' ');
    static int ApkCode => int.Parse(ApkVersion[0]);

#if DEBUG
    // Essais : visible de ce PC seulement, donc aucune question du pare-feu Windows.
    static readonly bool Local = Environment.GetCommandLineArgs().Contains("--test");
#else
    const bool Local = false;
#endif

    static string FilePath => Path.Combine(Settings.Dir, Local ? "telephones-test.json" : "telephones.json");

    public PhoneServer()
    {
        Store? s = null;
        try { if (File.Exists(FilePath)) s = JsonSerializer.Deserialize<Store>(File.ReadAllText(FilePath), Json.Options); } catch { }
        _store = s ?? new();
        if (_store.PcId == "") _store.PcId = Convert.ToHexString(RandomNumberGenerator.GetBytes(8));
    }

    void Save() { try { File.WriteAllText(FilePath, JsonSerializer.Serialize(_store, Json.Indented)); } catch { } }

    static byte[] Resource(string name)
    {
        using var s = Assembly.GetExecutingAssembly().GetManifestResourceStream(name)!;
        var b = new byte[s.Length];
        s.ReadExactly(b);
        return b;
    }

    // ---------- Marche / arrêt ----------

    public bool Running => _cts != null;

    public void Start()
    {
        if (_cts != null) return;
        _error = null;
        var ip = Local ? IPAddress.Loopback : IPAddress.Any;
        TcpListener? tcp = null;
        UdpClient? udp = null;
        try
        {
            tcp = new TcpListener(ip, Port);
            tcp.Start();
            udp = new UdpClient(new IPEndPoint(ip, Port));
        }
        catch (SocketException)
        {
            tcp?.Stop();
            udp?.Dispose();
            _error = $"Le port {Port} est déjà utilisé par un autre programme.";
            return;
        }
        var cts = _cts = new CancellationTokenSource();
        cts.Token.Register(() => { tcp.Stop(); udp.Dispose(); });
        _ = Task.Run(() => AcceptLoop(tcp, cts.Token));
        _ = Task.Run(() => DiscoveryLoop(udp, cts.Token));
        if (!Local) _ = Task.Run(() => _firewall = Firewall.Allow());
    }

    public void Stop(bool closeFirewall)
    {
        _cts?.Cancel();
        _cts = null;
        lock (_lock) { _code = null; _pending.Clear(); _scanned.Clear(); foreach (var p in _store.Phones) p.Seen = default; }
        if (closeFirewall && !Local) _ = Task.Run(Firewall.Remove);
    }

    public void Dispose() => Stop(closeFirewall: false);

    // ---------- Valeurs envoyées ----------

    public void Publish(Snapshot s, Settings c)
    {
        if (!Running) return;
        var fans = s.Board?.Fans.Where(f => IsPump(f.N) || f.N.Trim().Replace(" ", "").StartsWith("CPUFan", StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(f => IsPump(f.N)).Select(f => new { n = IsPump(f.N) ? "Pompe" : "Ventilateurs du radiateur", f.Rpm, f.Pct, pump = IsPump(f.N) });
        _data = JsonSerializer.SerializeToUtf8Bytes(new
        {
            pc = Environment.MachineName, theme = c.Theme, keepOn = c.PhoneKeepOn,
            cpu = s.Cpu == null ? null : new { s.Cpu.Name, s.Cpu.Temp, s.Cpu.Load, s.Cpu.Clock, s.Cpu.Power, s.Cpu.Voltage, s.Cpu.Cores },
            gpu = s.Gpu, ram = s.Ram, net = s.Net, cooler = fans, coolerName = c.CoolerName,
            limits = new { c.CpuWarn, c.CpuCrit, c.GpuWarn, c.GpuCrit, c.HotspotWarn, c.HotspotCrit, c.RamWarn },
        }, Json.Options);
    }

    static bool IsPump(string n) => new[] { "pump", "pompe", "aio" }.Any(w => n.Contains(w, StringComparison.OrdinalIgnoreCase));

    // ---------- Commandes de la page « Téléphone » ----------

    public void ShowCode()
    {
        // 40 bits au hasard, valables 15 minutes : impossible à deviner à temps.
        lock (_lock) { _code = Convert.ToHexString(RandomNumberGenerator.GetBytes(5)); _codeEnd = DateTime.UtcNow + CodeLife; }
    }

    public void HideCode() { lock (_lock) { _code = null; _scanned.Clear(); } }

    public void Answer(string id, bool ok) { lock (_lock) if (_pending.TryGetValue(id, out var r)) r.Answer = ok; }

    public void Forget(string id) { lock (_lock) { _store.Phones.RemoveAll(p => p.Id == id); Save(); } }

    public void SendUpdate(string id)
    {
        lock (_lock)
            if (_store.Phones.Find(p => p.Id == id) is { } p) { p.Push = Convert.ToHexString(RandomNumberGenerator.GetBytes(4)); p.Sent = false; }
    }

    public object State(bool enabled, bool keepOn, string? ip)
    {
        lock (_lock)
        {
            var now = DateTime.UtcNow;
            if (now > _codeEnd) _code = null;
            foreach (var k in _pending.Where(p => now - p.Value.Seen > TimeSpan.FromSeconds(12)).Select(p => p.Key).ToList()) _pending.Remove(k);
            string host = Local ? "127.0.0.1" : ip ?? "";
            string? url = _code == null || host == "" ? null : $"http://{host}:{Port}/i/{_code}";
            return new
            {
                enabled, keepOn, error = _error, firewall = _firewall, network = host != "", appName = ApkVersion[1],
                qr = url == null ? null : Qr(url), url,
                phones = _store.Phones.Select(p => new
                {
                    p.Id, p.Name, p.App, connected = now - p.Seen < TimeSpan.FromSeconds(5),
                    update = p.AppCode < ApkCode, sending = p.Push != null, sent = p.Sent,
                }).ToArray(),
                pending = _pending.Where(p => p.Value.Answer == null).Select(p => new { id = p.Key, p.Value.Name, p.Value.Ip }).ToArray(),
            };
        }
    }

    static string _qrUrl = "";
    static object _qr = new();

    /// <summary>Code à scanner, dessiné en SVG par la page : taille et tracé.</summary>
    static object Qr(string url)
    {
        if (url == _qrUrl) return _qr;
        using var g = new QRCodeGenerator();
        using var d = g.CreateQrCode(url, QRCodeGenerator.ECCLevel.M);
        var sb = new StringBuilder();
        for (int y = 0; y < d.ModuleMatrix.Count; y++)
            for (int x = 0; x < d.ModuleMatrix[y].Count; x++)
                if (d.ModuleMatrix[y][x]) sb.Append($"M{x} {y}h1v1h-1z");
        _qrUrl = url;
        return _qr = new { size = d.ModuleMatrix.Count, path = sb.ToString() };
    }

    // ---------- Réseau ----------

    /// <summary>L'adresse appartient au même réseau local que ce PC (pas Internet, pas un VPN).</summary>
    static bool IsNeighbour(IPAddress a)
    {
        if (a.IsIPv4MappedToIPv6) a = a.MapToIPv4();
        if (IPAddress.IsLoopback(a)) return true;
        if (a.AddressFamily != AddressFamily.InterNetwork) return false;
        uint ip = Bits(a);
        bool home = ip >> 24 == 10 || ip >> 20 == 0xAC1 || ip >> 16 == 0xC0A8;
        if (!home) return false;
        try
        {
            return NetworkInterface.GetAllNetworkInterfaces()
                .Where(n => n.OperationalStatus == OperationalStatus.Up)
                .SelectMany(n => n.GetIPProperties().UnicastAddresses)
                .Any(u => u.Address.AddressFamily == AddressFamily.InterNetwork && u.PrefixLength is > 0 and < 32
                          && (Bits(u.Address) ^ ip) >> (32 - u.PrefixLength) == 0);
        }
        catch { return false; }

        static uint Bits(IPAddress x) { var b = x.GetAddressBytes(); return (uint)(b[0] << 24 | b[1] << 16 | b[2] << 8 | b[3]); }
    }

    /// <summary>Le téléphone demande « y a-t-il un PC ? » : on donne notre nom, rien d'autre.</summary>
    async Task DiscoveryLoop(UdpClient udp, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
            try
            {
                var r = await udp.ReceiveAsync(ct);
                if (r.Buffer.Length > 32 || !r.Buffer.AsSpan().StartsWith("DCC?1"u8) || !IsNeighbour(r.RemoteEndPoint.Address)) continue;
                var reply = JsonSerializer.SerializeToUtf8Bytes(new { dcc = 1, id = _store.PcId, name = Environment.MachineName, port = Port });
                await udp.SendAsync(reply, r.RemoteEndPoint, ct);
            }
            catch (SocketException) { } // un téléphone est parti : Windows le signale ici
            catch (Exception) when (ct.IsCancellationRequested) { }
            catch (ObjectDisposedException) { return; }
    }

    async Task AcceptLoop(TcpListener tcp, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
            try
            {
                var c = await tcp.AcceptTcpClientAsync(ct);
                var from = ((IPEndPoint)c.Client.RemoteEndPoint!).Address;
                if (_connections >= MaxConnections || !IsNeighbour(from)) { c.Dispose(); continue; }
                Interlocked.Increment(ref _connections);
                _ = Task.Run(async () =>
                {
                    try { using (c) await Serve(c, from.ToString(), ct); }
                    catch { } // téléphone parti
                    finally { Interlocked.Decrement(ref _connections); }
                }, CancellationToken.None);
            }
            catch (SocketException) { }
            catch (Exception) when (ct.IsCancellationRequested) { }
            catch (ObjectDisposedException) { return; }
    }

    async Task Serve(TcpClient c, string ip, CancellationToken ct)
    {
        c.NoDelay = true;
        var s = c.GetStream();
        var buf = new byte[8192];
        int len = 0;
        while (true)
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(TimeSpan.FromSeconds(15));
            int end;
            while ((end = buf.AsSpan(0, len).IndexOf("\r\n\r\n"u8)) < 0)
            {
                if (len == buf.Length) return;
                int n = await s.ReadAsync(buf.AsMemory(len), limit.Token);
                if (n == 0) return;
                len += n;
            }
            var lines = Encoding.ASCII.GetString(buf, 0, end).Split("\r\n");
            var first = lines[0].Split(' ');
            if (first.Length != 3) return;
            var h = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var l in lines.Skip(1)) { int i = l.IndexOf(':'); if (i > 0) h[l[..i]] = l[(i + 1)..].Trim(); }

            int body = 0;
            if (h.ContainsKey("Transfer-Encoding") || h.TryGetValue("Content-Length", out var cl) && !int.TryParse(cl, out body)) return;
            int total = end + 4 + body;
            if (body < 0 || total > buf.Length) return;
            while (len < total)
            {
                int n = await s.ReadAsync(buf.AsMemory(len), limit.Token);
                if (n == 0) return;
                len += n;
            }
            var a = Handle(first[0], first[1], h, buf.AsSpan(end + 4, body), ip);
            Buffer.BlockCopy(buf, total, buf, 0, len -= total);

            var head = $"HTTP/1.1 {a.Status} {(HttpStatusCode)a.Status}\r\nContent-Type: {a.Type}\r\nContent-Length: {a.Body.Length}\r\nCache-Control: no-store\r\nX-Content-Type-Options: nosniff\r\nReferrer-Policy: no-referrer\r\n{a.Extra}\r\n";
            await s.WriteAsync(Encoding.ASCII.GetBytes(head), limit.Token);
            if (first[0] != "HEAD") await s.WriteAsync(a.Body, limit.Token);
        }
    }

    readonly record struct Reply(int Status, string Type, byte[] Body, string Extra = "");
    static Reply JsonReply(int status, object o) => new(status, "application/json", JsonSerializer.SerializeToUtf8Bytes(o));
    static Reply Page(int status, string html) => new(status, "text/html; charset=utf-8", Encoding.UTF8.GetBytes(html));
    static Reply ApkReply() => new(200, "application/vnd.android.package-archive", Apk, "Content-Disposition: attachment; filename=\"Sentinel.apk\"\r\n");

    Reply Handle(string method, string path, Dictionary<string, string> h, ReadOnlySpan<byte> body, string ip)
    {
        bool get = method is "GET" or "HEAD";
        if (method == "POST" && path == "/pair") return Pair(body, ip);
        if (!get) return JsonReply(405, new { });

        if (path.StartsWith("/i/"))
        {
            var parts = path.Split('/');
            bool ok;
            lock (_lock)
            {
                ok = _code != null && DateTime.UtcNow < _codeEnd && parts[2] == _code;
                if (ok) _scanned[ip] = _codeEnd; // ce téléphone est devant l'écran du PC : il sera accepté sans question
            }
            if (!ok) return Page(404, InstallPage("<p>Ce code n'est plus valable.</p><p class=m>Sur le PC, page « Téléphone », affichez un nouveau code puis scannez-le.</p>"));
            if (parts.Length > 3) return ApkReply();
            return Page(200, InstallPage($"""
                <a class=b href="/i/{parts[2]}/Sentinel.apk">Télécharger l'appli</a>
                <ol><li>Ouvrez le fichier téléchargé.<li>Si Android le demande, autorisez le navigateur à installer des applis, puis revenez en arrière.<li>Touchez « Installer ».</ol>
                <a class="b g" href="intent://pc?h={h.GetValueOrDefault("Host", "").Split(':')[0].Where(x => char.IsAsciiDigit(x) || x == '.').Aggregate("", (t, x) => t + x)}#Intent;scheme=dragoncc;package=fr.dragon.control;end">Appli installée : l'ouvrir</a>
                """));
        }

        // Tout le reste demande la clé reçue par le téléphone quand il a été accepté.
        var auth = h.GetValueOrDefault("Authorization", "");
        string hash = Hash(auth.StartsWith("Bearer ") ? auth[7..] : "");
        lock (_lock)
        {
            var p = _store.Phones.Find(x => x.KeyHash == hash);
            if (p == null) return JsonReply(401, new { });
            p.Seen = DateTime.UtcNow;
            var v = h.GetValueOrDefault("X-App", "").Split(' ', 2);
            if (v.Length == 2 && int.TryParse(v[0], out int code) && (code != p.AppCode || Clean(v[1], 12) != p.App))
            {
                p.AppCode = code; p.App = Clean(v[1], 12); p.Sent = false;
                Save();
            }
            if (path == "/data") return new(200, "application/json", _data, p.Push == null ? "" : $"X-Update: {p.Push}\r\n");
            if (path == "/apk") { p.Push = null; p.Sent = true; return ApkReply(); }
        }
        return JsonReply(404, new { });
    }

    static string Hash(string key) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)));
    static string Clean(string s, int max) { s = new string(s.Where(c => !char.IsControl(c)).ToArray()).Trim(); return s.Length > max ? s[..max] : s; }

    /// <summary>Accepté tout de suite si ce téléphone vient de scanner le code, sinon il faut cliquer « Accepter » sur le PC.</summary>
    Reply Pair(ReadOnlySpan<byte> body, string ip)
    {
        PairBody? b = null;
        try { b = JsonSerializer.Deserialize<PairBody>(body, Json.Options); } catch (JsonException) { }
        if (b?.Id is not { Length: 32 } id || !id.All(char.IsAsciiHexDigit)) return JsonReply(400, new { });
        string name = Clean(b.Name ?? "", 40);
        if (name == "") name = "Téléphone Android";
        lock (_lock)
        {
            bool scanned = _scanned.TryGetValue(ip, out var until) && DateTime.UtcNow < until;
            if (!scanned)
            {
                if (!_pending.TryGetValue(id, out var r))
                {
                    if (b.Quiet) return JsonReply(200, new { s = "unknown" });
                    if (_pending.Count >= MaxPending) return JsonReply(429, new { });
                    _pending[id] = r = new Request();
                }
                r.Name = name; r.Ip = ip; r.Seen = DateTime.UtcNow;
                if (r.Answer == null) return JsonReply(200, new { s = "wait" });
                _pending.Remove(id);
                if (r.Answer == false) return JsonReply(200, new { s = "refused" });
            }
            else { _pending.Remove(id); _scanned.Remove(ip); _code = null; }

            string key = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
            _store.Phones.RemoveAll(p => p.Id == id);
            _store.Phones.Add(new Phone { Id = id, Name = name, KeyHash = Hash(key), Seen = DateTime.UtcNow, AppCode = ApkCode, App = ApkVersion[1] });
            Save();
            return JsonReply(200, new { s = "ok", key });
        }
    }

    static string InstallPage(string content) => $$"""
        <!DOCTYPE html><html lang=fr><meta charset=utf-8><meta name=viewport content="width=device-width,initial-scale=1"><title>Sentinel</title>
        <style>body{margin:0;min-height:100vh;box-sizing:border-box;padding:40px 24px;background:#0b0d12;color:#e6e9ef;font:17px/1.5 system-ui,sans-serif;display:flex;flex-direction:column;align-items:center;text-align:center}
        img{width:130px}h1{font-size:23px;margin:14px 0 26px}.b{display:block;box-sizing:border-box;width:100%;max-width:360px;background:#ff5a36;color:#fff;text-decoration:none;font-weight:600;border-radius:12px;padding:15px}
        .g{background:#171c26;border:1px solid #232a37}ol{max-width:330px;text-align:left;color:#aab3c5;padding-left:22px;margin:24px 0}li{margin:8px 0}.m{color:#8a93a6}</style>
        <img alt="" src="data:image/png;base64,{{Convert.ToBase64String(Resource("dragon.png"))}}"><style>@font-face{font-family:Nom;src:url(data:font/ttf;base64,{{Convert.ToBase64String(Resource("nom.ttf"))}})}</style><h1 style="font-family:Nom,sans-serif">SENTINEL</h1>{{content}}</html>
        """;
}

/// <summary>Autorisation dans le pare-feu Windows : ce logiciel, ce port, et seulement les appareils du réseau local.</summary>
static class Firewall
{
    const string Rule = "Sentinel - telephone", OldRule = "Dragon Control Center - telephone";

    public static bool Allow()
    {
        if (!HardwareService.IsAdmin) return Netsh("show", "rule", "name=" + Rule); // déjà autorisé par un lancement précédent ?
        Remove();
        bool Add(string protocol) => Netsh("add", "rule", "name=" + Rule, "dir=in", "action=allow", "protocol=" + protocol, "localport=" + PhoneServer.Port,
            "remoteip=localsubnet", "profile=any", "program=" + Environment.ProcessPath); // « any » : Windows classe souvent la maison en réseau public
        return Add("TCP") & Add("UDP");
    }

    public static void Remove() { if (HardwareService.IsAdmin) foreach (var r in new[] { Rule, OldRule }) Netsh("delete", "rule", "name=" + r); }

    static bool Netsh(params string[] args)
    {
        try
        {
            var psi = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "netsh.exe")) { CreateNoWindow = true, UseShellExecute = false };
            foreach (var a in new[] { "advfirewall", "firewall" }.Concat(args)) psi.ArgumentList.Add(a);
            using var p = Process.Start(psi)!;
            return p.WaitForExit(10000) && p.ExitCode == 0;
        }
        catch { return false; }
    }
}
