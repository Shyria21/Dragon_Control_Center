using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;

namespace Sentinel;

/// <summary>
/// Batteries des appareils Bluetooth de toutes marques, telles que Windows les connaît (page « Bluetooth » de ses paramètres).
/// Lecture seule : aucune connexion n'est ouverte vers les appareils. Un appareil qui ne donne pas sa batterie n'est pas listé.
/// </summary>
public sealed class BluetoothBatteries : IDisposable
{
    static readonly TimeSpan Every = TimeSpan.FromSeconds(3);

    /// <summary>Un élément du gestionnaire de périphériques. Un même appareil en a plusieurs, réunis par Container.</summary>
    public sealed class Node
    {
        public string Id = "";
        public Guid Container;
        public string? Name;
        public byte? Battery;
        public bool? Connected;
        public uint? Class;               // type annoncé par l'appareil (Bluetooth classique)
        public List<string> Hid = new();  // usages (souris, clavier, manette), pour les appareils Bluetooth LE
    }

    readonly CancellationTokenSource _cts = new();
    volatile List<BatteryInfo> _current = new();

    public List<BatteryInfo> Current => _current;
    public void Start() => _ = Task.Run(Loop);
    public void Dispose() => _cts.Cancel();

    async Task Loop()
    {
        try
        {
            while (true)
            {
                try { _current = Build(ReadNodes()); } catch { _current = new(); }
                await Task.Delay(Every, _cts.Token);
            }
        }
        catch (OperationCanceledException) { }
    }

    /// <summary>Réunit les éléments de chaque appareil connecté dont la batterie est connue.</summary>
    public static List<BatteryInfo> Build(List<Node> nodes)
    {
        var found = new List<BatteryInfo>();
        foreach (var g in nodes.GroupBy(n => n.Container))
        {
            // Un appareil éteint garde sa dernière valeur dans Windows : il faut qu'il soit connecté
            var bat = g.FirstOrDefault(n => n.Battery is > 0 and <= 100 && n.Connected != false);
            var dev = g.FirstOrDefault(n => IsDevice(n.Id));
            if (bat == null || dev?.Connected == false) continue;
            var name = (dev?.Name ?? bat.Name ?? "Bluetooth").Replace(" Hands-Free AG", "").Trim();
            if (name.Length == 0) name = "Bluetooth";
            if (name.Length > 40) name = name[..40];
            found.Add(new BatteryInfo
            {
                Name = name, Pct = bat.Battery!.Value, Bluetooth = true,
                Kind = Kind(name, dev?.Class ?? bat.Class, g.SelectMany(n => n.Hid)),
            });
        }
        return found.OrderBy(b => b.Name, StringComparer.CurrentCulture).ToList();
    }

    /// <summary>G HUB d'abord (il sait aussi la charge et le temps restant), puis les appareils Bluetooth qu'il ne connaît pas.</summary>
    public static List<BatteryInfo> Merge(List<BatteryInfo> ghub, List<BatteryInfo> bluetooth)
    {
        if (bluetooth.Count == 0) return ghub;
        static string Key(string s) => new(s.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray());
        var all = new List<BatteryInfo>(ghub);
        foreach (var b in bluetooth)
        {
            var k = Key(b.Name);
            if (ghub.Any(x => Key(x.Name) is { Length: > 2 } y && (k == y || k.Length > 2 && (k.Contains(y) || y.Contains(k))))) continue;
            int same = all.Count(x => x.Name == b.Name || x.Name.StartsWith(b.Name + " ("));
            all.Add(same == 0 ? b : new BatteryInfo { Name = $"{b.Name} ({same + 1})", Kind = b.Kind, Pct = b.Pct, Bluetooth = true });
        }
        return all;
    }

    static bool IsDevice(string id) => id.Contains(@"\DEV_", StringComparison.OrdinalIgnoreCase);

    static string Kind(string name, uint? cod, IEnumerable<string> hid)
    {
        var byName = BatteryInfo.KindFromName(name);
        if (byName is "earbuds" or "gamepad") return byName; // plus précis que le type annoncé
        if (cod is uint c)
        {
            uint major = c >> 8 & 0x1F, minor = c >> 2 & 0x3F;
            if (major == 2) return "phone";
            if (major == 4 && minor is 1 or 2 or 6) return "headset";
            if (major == 4 && minor is 5 or 7) return "speaker";
            if (major == 5 && (minor & 0xF) is 1 or 2) return "gamepad";
            if (major == 5 && (minor & 0x10) != 0) return "keyboard";
            if (major == 5 && (minor & 0x20) != 0) return "mouse";
        }
        bool Has(string usage) => hid.Any(h => h.Contains("UP:0001_U:" + usage, StringComparison.OrdinalIgnoreCase));
        return Has("0005") || Has("0004") ? "gamepad" : byName != "other" ? byName : Has("0002") ? "mouse" : Has("0006") ? "keyboard" : "other";
    }

    // ---------- Lecture dans Windows ----------

    static List<Node> ReadNodes()
    {
#if DEBUG
        // Essais : appareils décrits dans un fichier
        if (Environment.GetEnvironmentVariable("DCC_TEST_BT") is { Length: > 0 } f)
            return System.Text.Json.JsonSerializer.Deserialize<List<Node>>(File.ReadAllText(f), Json.Options) ?? new();
#endif
        return ReadWindows();
    }

    public static List<Node> ReadWindows()
    {
        var nodes = new List<Node>();
        foreach (var bus in new[] { "BTHENUM", "BTHLE", "BTHLEDEVICE", "BTHHFENUM" })
            foreach (var id in Ids(bus))
            {
                if (CM_Locate_DevNodeW(out uint dev, id, 0) != 0) continue;
                if (Get(dev, ContainerId) is not { Length: 16 } cont) continue;
                var n = new Node { Id = id, Container = new Guid(cont), Connected = Flag(dev, IsConnected) };
                if (Get(dev, BatteryLevel) is { Length: 1 } b) n.Battery = b[0];
                n.Name = Str(dev, FriendlyName) ?? Str(dev, DisplayName);
                if (Get(dev, ClassOfDevice) is { Length: 4 } c) n.Class = BitConverter.ToUInt32(c);
                if (n.Connected != false && bus == "BTHENUM" && Regex.Match(id, @"\\DEV_([0-9A-F]{12})", RegexOptions.IgnoreCase) is { Success: true } m)
                    n.Connected = ClassicConnected(Convert.ToUInt64(m.Groups[1].Value, 16)) ?? n.Connected;
                nodes.Add(n);
            }

        // Usages HID : utiles seulement pour un appareil avec batterie qui n'annonce pas son type
        var unknown = nodes.GroupBy(n => n.Container).Where(g => g.Any(n => n.Battery != null) && g.All(n => n.Class == null)).ToDictionary(g => g.Key, g => g.First());
        if (unknown.Count > 0)
            foreach (var id in Ids("HID"))
                if (CM_Locate_DevNodeW(out uint dev, id, 0) == 0 && Get(dev, ContainerId) is { Length: 16 } cont
                    && unknown.TryGetValue(new Guid(cont), out var n) && Str(dev, HardwareIds) is { } hw)
                    n.Hid.Add(hw);
        return nodes;
    }

    /// <summary>Éléments présents sous un bus (« BTHENUM », « HID »…).</summary>
    static string[] Ids(string bus)
    {
        const uint ByEnumerator = 0x1, Present = 0x100;
        if (CM_Get_Device_ID_List_SizeW(out uint len, bus, ByEnumerator | Present) != 0 || len <= 1) return [];
        var buf = new char[len];
        return CM_Get_Device_ID_ListW(bus, buf, len, ByEnumerator | Present) != 0 ? []
            : new string(buf).Split('\0', StringSplitOptions.RemoveEmptyEntries);
    }

    static byte[]? Get(uint dev, PropKey key)
    {
        uint size = 0;
        const int BufferTooSmall = 0x1A;
        if (CM_Get_DevNode_PropertyW(dev, key, out _, null, ref size, 0) != BufferTooSmall || size is 0 or > 65536) return null;
        var buf = new byte[size];
        return CM_Get_DevNode_PropertyW(dev, key, out _, buf, ref size, 0) == 0 ? buf : null;
    }

    static string? Str(uint dev, PropKey key)
        => Get(dev, key) is { } b && Encoding.Unicode.GetString(b).Replace('\0', ' ').Trim() is { Length: > 0 } s ? s : null;

    static bool? Flag(uint dev, PropKey key) => Get(dev, key) is { Length: 1 } b ? b[0] != 0 : null;

    static bool? ClassicConnected(ulong address)
    {
        try
        {
            var i = new BtInfo { Address = address };
            i.Size = (uint)Marshal.SizeOf<BtInfo>();
            return BluetoothGetDeviceInfo(IntPtr.Zero, ref i) == 0 ? i.Connected != 0 : null;
        }
        catch { return null; }
    }

    [StructLayout(LayoutKind.Sequential)]
    readonly struct PropKey(string guid, uint id) { readonly Guid _guid = new(guid); readonly uint _id = id; }

    static readonly PropKey
        BatteryLevel = new("104EA319-6EE2-4701-BD47-8DDBF425BBE5", 2),
        IsConnected = new("83DA6326-97A6-4088-9453-A1923F573B29", 15),
        ContainerId = new("8C7ED206-3F8A-4827-B3AB-AE9E1FAEFC6C", 2),
        ClassOfDevice = new("2BD67D8B-8BEB-48D5-87E0-6CDA3428040A", 10),
        HardwareIds = new("A45C254E-DF1C-4EFD-8020-67D146A850E0", 3),
        FriendlyName = new("A45C254E-DF1C-4EFD-8020-67D146A850E0", 14),
        DisplayName = new("B725F130-47EF-101A-A5F1-02608C9EEBAC", 10);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct BtInfo
    {
        public uint Size;
        public ulong Address;
        public uint Class;
        public int Connected, Remembered, Authenticated;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 8)] public ushort[] LastSeen;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 8)] public ushort[] LastUsed;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 248)] public string Name;
    }

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)] static extern int CM_Get_Device_ID_List_SizeW(out uint len, string filter, uint flags);
    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)] static extern int CM_Get_Device_ID_ListW(string filter, [Out] char[] buffer, uint len, uint flags);
    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)] static extern int CM_Locate_DevNodeW(out uint dev, string id, uint flags);
    [DllImport("cfgmgr32.dll")] static extern int CM_Get_DevNode_PropertyW(uint dev, in PropKey key, out uint type, [Out] byte[]? buffer, ref uint size, uint flags);
    [DllImport("bthprops.cpl", CharSet = CharSet.Unicode)] static extern uint BluetoothGetDeviceInfo(IntPtr radio, ref BtInfo info);
}
