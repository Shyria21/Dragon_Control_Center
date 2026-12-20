using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text.RegularExpressions;
using LibreHardwareMonitor.Hardware;

namespace DragonControlCenter;

/// <summary>Lit tous les capteurs via LibreHardwareMonitor et produit un <see cref="Snapshot"/>.</summary>
public sealed class HardwareService : IDisposable
{
    public static bool IsAdmin { get; } =
        new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator);

    readonly Computer _pc;
    readonly UpdateVisitor _visitor = new();
    readonly HashSet<string> _fansSeen = new();

    // Réseau
    string? _netId;
    long _rx, _tx, _netTicks;
    double? _ping;
    long _lastPing;
    int _pinging;

    public HardwareService()
    {
        _pc = new Computer
        {
            IsCpuEnabled = true,
            IsGpuEnabled = true,
            IsMemoryEnabled = true,
            IsMotherboardEnabled = true,
            IsStorageEnabled = true,
            IsControllerEnabled = true,
            IsPsuEnabled = true,
            IsNetworkEnabled = false, // géré directement via NetworkInterface
        };
        _pc.Open();
    }

    public Snapshot Read()
    {
        _pc.Accept(_visitor);
        var hws = _pc.Hardware.ToList();
        var s = new Snapshot
        {
            Ts = DateTimeOffset.Now.ToUnixTimeMilliseconds(),
            IsAdmin = IsAdmin,
            UptimeSec = Environment.TickCount64 / 1000,
        };

        var board = hws.FirstOrDefault(h => h.HardwareType == HardwareType.Motherboard);
        var boardSensors = board != null ? All(board).ToList() : new List<ISensor>();

        s.Cpu = ReadCpu(hws.FirstOrDefault(h => h.HardwareType == HardwareType.Cpu), boardSensors);
        s.Gpu = ReadGpu(hws.FirstOrDefault(h => h.HardwareType is HardwareType.GpuNvidia or HardwareType.GpuAmd)
                        ?? hws.FirstOrDefault(h => h.HardwareType == HardwareType.GpuIntel));
        s.Ram = ReadRam(hws.Where(h => h.HardwareType == HardwareType.Memory).ToList());
        s.Board = board != null ? ReadBoard(board, boardSensors) : null;
        s.Disks = hws.Where(h => h.HardwareType == HardwareType.Storage).Select(ReadDisk).ToList();
        s.Volumes = ReadVolumes();
        s.Net = ReadNet();

        if (s.Cpu?.Power != null || s.Gpu?.Power != null)
            s.TotalPower = Math.Round((s.Cpu?.Power ?? 0) + (s.Gpu?.Power ?? 0), 1);

        foreach (var h in hws) AddGroups(h, s.Sensors);
        s.SensorCount = s.Sensors.Sum(g => g.Items.Count);
        return s;
    }

    // ---------- Composants ----------

    static CpuInfo? ReadCpu(IHardware? cpu, List<ISensor> boardSensors)
    {
        if (cpu == null) return null;
        var ss = All(cpu).ToList();
        var clocks = ss.Where(x => x.SensorType == SensorType.Clock && Regex.IsMatch(x.Name, @"^(CPU )?Core #\d+$"))
                       .Select(Val).Where(v => v > 0).Select(v => v!.Value).ToList();

        var threads = ss.Where(x => x.SensorType == SensorType.Load && Regex.IsMatch(x.Name, @"^CPU Core #\d+ Thread #\d+$")).ToList();
        var cores = ss.Where(x => x.SensorType == SensorType.Load && Regex.IsMatch(x.Name, @"^CPU Core #\d+$")).ToList();

        return new CpuInfo
        {
            Name = cpu.Name,
            Temp = Val(Find(ss, SensorType.Temperature, "CPU Package", "Core (Tctl/Tdie)", "Core (Tctl)", "Core Max", "Core Average")),
            Load = Val(Find(ss, SensorType.Load, "CPU Total")),
            Power = Val(Find(ss, SensorType.Power, "CPU Package", "Package")) is > 0 and var pw ? pw : null, // 0 = non lisible
            Voltage = Val(Find(ss, SensorType.Voltage, "CPU Core", "Core (SVI2 TFN)", "Core #1"))
                      ?? Val(Find(boardSensors, SensorType.Voltage, "Vcore", "CPU Core", "CPU Vcore")),
            Clock = clocks.Count > 0 ? Math.Round(clocks.Average()) : null,
            ClockMax = clocks.Count > 0 ? Math.Round(clocks.Max()) : null,
            Cores = (threads.Count > 0 ? threads : cores).Select(x => new NV { N = CoreLabel(x.Name), V = Val(x) }).ToList(),
            CoreTemps = ss.Where(x => x.SensorType == SensorType.Temperature && Regex.IsMatch(x.Name, @"^(CPU )?Core #\d+$"))
                          .Select(x => new NV { N = CoreLabel(x.Name), V = Val(x) }).ToList(),
        };
    }

    static GpuInfo? ReadGpu(IHardware? gpu)
    {
        if (gpu == null) return null;
        var ss = All(gpu).ToList();
        var controls = ss.Where(x => x.SensorType == SensorType.Control).ToList();
        return new GpuInfo
        {
            Name = gpu.Name,
            Temp = Val(Find(ss, SensorType.Temperature, "GPU Core")),
            Hotspot = Val(Find(ss, SensorType.Temperature, "GPU Hot Spot", "GPU Hotspot")),
            MemTemp = Val(Find(ss, SensorType.Temperature, "GPU Memory Junction", "GPU Memory")),
            Load = Val(Find(ss, SensorType.Load, "GPU Core", "D3D 3D")),
            Clock = Val(Find(ss, SensorType.Clock, "GPU Core")),
            MemClock = Val(Find(ss, SensorType.Clock, "GPU Memory")),
            Power = Val(Find(ss, SensorType.Power, "GPU Package", "GPU Power", "GPU Board Power", "GPU Core")),
            VramUsed = Val(Find(ss, SensorType.SmallData, "GPU Memory Used", "D3D Dedicated Memory Used")),
            VramTotal = Val(Find(ss, SensorType.SmallData, "GPU Memory Total", "D3D Dedicated Memory Total")),
            Fans = ss.Where(x => x.SensorType == SensorType.Fan && Val(x) != null).Select(x => new FanInfo
            {
                N = x.Name,
                Rpm = Val(x),
                Pct = Val(controls.FirstOrDefault(c => c.Name == x.Name)),
            }).ToList(),
        };
    }

    [StructLayout(LayoutKind.Sequential)]
    struct PerformanceInfo
    {
        public uint cb;
        public UIntPtr CommitTotal, CommitLimit, CommitPeak, PhysicalTotal, PhysicalAvailable, SystemCache, KernelTotal, KernelPaged, KernelNonpaged, PageSize;
        public uint HandleCount, ProcessCount, ThreadCount;
    }
    [DllImport("psapi.dll", SetLastError = true)] static extern bool GetPerformanceInfo(ref PerformanceInfo pi, uint cb);

    static RamInfo? ReadRam(List<IHardware> mem)
    {
        if (mem.Count == 0) return null;
        var main = mem.FirstOrDefault(h => !h.Name.Contains("Virtual", StringComparison.OrdinalIgnoreCase)
                                          && All(h).Any(x => x.Name == "Memory Used")) ?? mem[0];
        var ss = All(main).ToList();
        var used = Val(Find(ss, SensorType.Data, "Memory Used"));
        var avail = Val(Find(ss, SensorType.Data, "Memory Available"));
        var temps = mem.SelectMany(All).Where(x => x.SensorType == SensorType.Temperature).Select(Val).Where(v => v > 0).ToList();
        // Mémoire réservée par les programmes (« validée » dans le Gestionnaire des tâches) : sans les fichiers
        // que les jeux gardent en mémoire pour charger plus vite, que Windows reprend quand il en a besoin.
        double? committed = null, commitPct = null;
        var pi = new PerformanceInfo { cb = (uint)Marshal.SizeOf<PerformanceInfo>() };
        if (GetPerformanceInfo(ref pi, pi.cb))
        {
            double page = (double)pi.PageSize, gb = 1024.0 * 1024 * 1024;
            committed = Math.Round(pi.CommitTotal * page / gb, 1);
            double phys = pi.PhysicalTotal * page / gb;
            if (phys > 0) commitPct = Math.Round(Math.Min(100, committed.Value / phys * 100), 1);
        }
        return new RamInfo
        {
            Committed = committed,
            CommitPct = commitPct,
            Used = used,
            Available = avail,
            Total = used != null && avail != null ? Math.Round(used.Value + avail.Value, 1) : null,
            Load = Val(Find(ss, SensorType.Load, "Memory")),
            Temp = temps.Count > 0 ? temps.Max() : null,
        };
    }

    BoardInfo ReadBoard(IHardware board, List<ISensor> ss)
    {
        var temps = ss.Where(x => x.SensorType == SensorType.Temperature && Val(x) is > 0 and < 150).ToList();
        foreach (var f in ss.Where(x => x.SensorType == SensorType.Fan && Val(x) > 0)) _fansSeen.Add(f.Identifier.ToString());
        var controls = ss.Where(x => x.SensorType == SensorType.Control).ToList();

        var info = new BoardInfo
        {
            Name = board.Name,
            Temps = temps.Select(x => new NV { N = x.Name, V = Val(x) }).ToList(),
            Vrm = Val(temps.FirstOrDefault(x => x.Name.Contains("VRM", StringComparison.OrdinalIgnoreCase)
                                             || x.Name.Contains("MOS", StringComparison.OrdinalIgnoreCase))),
            Fans = ss.Where(x => x.SensorType == SensorType.Fan && _fansSeen.Contains(x.Identifier.ToString()))
                     .Select(x => new FanInfo
                     {
                         N = x.Name,
                         Rpm = Val(x) ?? 0,
                         Pct = Val(controls.FirstOrDefault(c => c.Name == x.Name)),
                     }).ToList(),
            Volts = ss.Where(x => x.SensorType == SensorType.Voltage && Val(x) is > 0)
                      .Select(x => new NV { N = x.Name, V = Val(x) }).ToList(),
        };
        info.Psu = PsuInfo.From(info.Volts);
        return info;
    }

    static DiskInfo ReadDisk(IHardware d)
    {
        var ss = All(d).ToList();
        var pctUsed = Val(Find(ss, SensorType.Level, "Percentage Used"));
        return new DiskInfo
        {
            Name = d.Name,
            Temp = Val(ss.FirstOrDefault(x => x.SensorType == SensorType.Temperature && Val(x) is > 0 and < 120)),
            Used = Val(Find(ss, SensorType.Load, "Used Space")),
            Read = Val(Find(ss, SensorType.Throughput, "Read Rate")),
            Write = Val(Find(ss, SensorType.Throughput, "Write Rate")),
            Activity = Val(Find(ss, SensorType.Load, "Total Activity")),
            Health = pctUsed != null ? Math.Max(0, 100 - pctUsed.Value) : Val(Find(ss, SensorType.Level, "Remaining Life")),
        };
    }

    static List<VolumeInfo> ReadVolumes()
    {
        var list = new List<VolumeInfo>();
        foreach (var d in DriveInfo.GetDrives())
        {
            try
            {
                if (d.DriveType != DriveType.Fixed || !d.IsReady || d.TotalSize == 0) continue;
                double total = d.TotalSize / 1e9, free = d.TotalFreeSpace / 1e9;
                list.Add(new VolumeInfo
                {
                    Letter = d.Name.TrimEnd('\\'),
                    Label = d.VolumeLabel,
                    TotalGb = Math.Round(total, 1),
                    FreeGb = Math.Round(free, 1),
                    UsedPct = Math.Round((total - free) / total * 100, 1),
                });
            }
            catch { }
        }
        return list;
    }

    NetInfo ReadNet()
    {
        NetworkInterface? nic = null;
        try
        {
            nic = NetworkInterface.GetAllNetworkInterfaces()
                .Where(n => n.OperationalStatus == OperationalStatus.Up
                            && n.NetworkInterfaceType is not (NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel)
                            && n.GetIPProperties().GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork
                                                                            && !g.Address.Equals(IPAddress.Any)))
                .OrderByDescending(n => n.GetIPStatistics().BytesReceived)
                .FirstOrDefault();
        }
        catch { }

        var ni = new NetInfo { Connected = nic != null };
        long now = Stopwatch.GetTimestamp();
        if (nic != null)
        {
            var st = nic.GetIPStatistics();
            if (_netTicks != 0 && _netId == nic.Id)
            {
                double dt = (now - _netTicks) / (double)Stopwatch.Frequency;
                if (dt > 0)
                {
                    ni.Down = Math.Round(Math.Max(0, (st.BytesReceived - _rx) / dt));
                    ni.Up = Math.Round(Math.Max(0, (st.BytesSent - _tx) / dt));
                }
            }
            _rx = st.BytesReceived; _tx = st.BytesSent; _netTicks = now; _netId = nic.Id;
            ni.Name = nic.Name;
            ni.SpeedMbps = nic.Speed > 0 ? nic.Speed / 1_000_000.0 : null;
            ni.Ip = nic.GetIPProperties().UnicastAddresses
                       .FirstOrDefault(a => a.Address.AddressFamily == AddressFamily.InterNetwork)?.Address.ToString() ?? "";
        }

        // Latence Internet, mesurée toutes les 3 s en arrière-plan.
        if (Stopwatch.GetElapsedTime(_lastPing).TotalSeconds >= 3 && Interlocked.Exchange(ref _pinging, 1) == 0)
        {
            _lastPing = now;
            _ = Task.Run(async () =>
            {
                try
                {
                    using var p = new Ping();
                    var r = await p.SendPingAsync("1.1.1.1", 1500);
                    _ping = r.Status == IPStatus.Success ? r.RoundtripTime : null;
                }
                catch { _ping = null; }
                finally { Interlocked.Exchange(ref _pinging, 0); }
            });
        }
        ni.Ping = nic != null ? _ping : null;
        return ni;
    }

    // ---------- Liste complète des capteurs ----------

    static void AddGroups(IHardware h, List<SensorGroup> groups)
    {
        var g = new SensorGroup { Hw = h.Name, Type = h.HardwareType.ToString() };
        foreach (var x in h.Sensors)
        {
            var v = Val(x);
            if (v == null) continue;
            g.Items.Add(new SensorRow { N = x.Name, T = x.SensorType.ToString(), V = v, Min = Val(x.Min), Max = Val(x.Max), U = Unit(x.SensorType) });
        }
        if (g.Items.Count > 0) groups.Add(g);
        foreach (var sub in h.SubHardware) AddGroups(sub, groups);
    }

    static string Unit(SensorType t) => t.ToString() switch
    {
        "Voltage" => "V", "Current" => "A", "Power" => "W", "Clock" => "MHz", "Temperature" => "°C",
        "Load" => "%", "Control" => "%", "Level" => "%", "Humidity" => "%", "Frequency" => "Hz",
        "Fan" => "tr/min", "Flow" => "L/h", "Data" => "Go", "SmallData" => "Mo", "Throughput" => "o/s",
        "TimeSpan" => "s", "Energy" => "mWh", "Noise" => "dBA", _ => "",
    };

    // ---------- Outils ----------

    static IEnumerable<ISensor> All(IHardware h) => h.Sensors.Concat(h.SubHardware.SelectMany(All));

    static double? Val(ISensor? s) => s == null ? null : Val(s.Value);
    static double? Val(float? f) => f is float v && float.IsFinite(v) ? Math.Round(v, 2) : null;

    static ISensor? Find(IEnumerable<ISensor> ss, SensorType t, params string[] names)
    {
        foreach (var n in names)
        {
            var s = ss.FirstOrDefault(x => x.SensorType == t && x.Name.Equals(n, StringComparison.OrdinalIgnoreCase) && Val(x) != null);
            if (s != null) return s;
        }
        return null;
    }

    static string CoreLabel(string name)
    {
        var m = Regex.Match(name, @"#(\d+)(?: Thread #(\d+))?");
        if (!m.Success) return name;
        return m.Groups[2].Success ? $"{m.Groups[1].Value}.{m.Groups[2].Value}" : $"C{m.Groups[1].Value}";
    }

    public void Dispose() => _pc.Close();

    sealed class UpdateVisitor : IVisitor
    {
        public void VisitComputer(IComputer computer) => computer.Traverse(this);
        public void VisitHardware(IHardware hardware)
        {
            hardware.Update();
            foreach (var sub in hardware.SubHardware) sub.Accept(this);
        }
        public void VisitSensor(ISensor sensor) { }
        public void VisitParameter(IParameter parameter) { }
    }
}
