using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Globalization;
using System.Runtime.InteropServices;

namespace Sentinel;

/// <summary>
/// Mini-fenêtre de jeu : toujours au premier plan, ne prend jamais le focus (le jeu ne se réduit pas)
/// et laisse passer les clics. Dessinée directement (pas de WebView2) pour rester très légère.
/// </summary>
public sealed class OverlayForm : Form
{
    static readonly CultureInfo Fr = CultureInfo.GetCultureInfo("fr-FR");
    static readonly Color Bg = Color.FromArgb(14, 17, 24);
    static readonly Color Line = Color.FromArgb(35, 42, 55);
    static readonly Color Tile = Color.FromArgb(28, 34, 48);
    static readonly Color Txt = Color.FromArgb(230, 233, 239);
    static readonly Color Mut = Color.FromArgb(138, 147, 166);
    static readonly Color Dim = Color.FromArgb(91, 100, 118);
    static readonly Color Acc = Color.FromArgb(255, 90, 54);
    static readonly Color Ok = Color.FromArgb(61, 220, 151);
    static readonly Color Warn = Color.FromArgb(255, 193, 69);
    static readonly Color Hot = Color.FromArgb(255, 77, 94);
    static readonly Color Cool = Color.FromArgb(76, 195, 255);

    /// <summary>Ligne principale (CPU / GPU) : température colorée, charge et barre de charge.</summary>
    record Main(string Label, string Model, string Temp, Color TempColor, double? TempVal, string Max, string Load, double? LoadPct);
    /// <summary>Petite tuile du bas (hotspot, RAM, ping).</summary>
    record TileInfo(string Label, string Value, Color Color);

    Snapshot? _s;
    Settings _c = new();
    List<Main> _main = new();
    string _info = "";
    List<TileInfo> _tiles = new();
    ActiveAlert? _alert;
    string _alertTitle = "";
    string _net = "";
    List<BatteryInfo> _bat = new();
    List<BatteryInfo>? _low; // version réduite : seulement ces appareils à recharger

    /// <summary>Octets par seconde vers « 12,4 Mb/s ».</summary>
    static string Mbps(double? bytesPerSec)
    {
        double mb = (bytesPerSec ?? 0) * 8 / 1_000_000;
        return (mb >= 100 ? mb.ToString("0", Fr) : mb.ToString("0.0", Fr)) + " Mb/s";
    }

    const float HeaderH = 32, GaugeD = 66, GaugeBlock = 114, NetH = 22, InfoH = 20, TilesH = 42, StatusH = 22, AlertH = 30, BottomPad = 8, LowRowH = 49;

    public OverlayForm()
    {
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        TopMost = true;
        StartPosition = FormStartPosition.Manual;
        BackColor = Bg;
        DoubleBuffered = true;
        AutoScaleMode = AutoScaleMode.None;
        Text = "Sentinel — mini-fenêtre";
    }

    protected override bool ShowWithoutActivation => true;

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            const int WS_EX_TOPMOST = 0x8, WS_EX_TRANSPARENT = 0x20, WS_EX_TOOLWINDOW = 0x80,
                      WS_EX_LAYERED = 0x80000, WS_EX_NOACTIVATE = 0x08000000;
            cp.ExStyle |= WS_EX_TOPMOST | WS_EX_TRANSPARENT | WS_EX_TOOLWINDOW | WS_EX_LAYERED | WS_EX_NOACTIVATE;
            return cp;
        }
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        int round = 2; // coins arrondis Windows 11
        try { DwmSetWindowAttribute(Handle, 33, ref round, sizeof(int)); } catch { }
        ApplyAlpha();
    }

    /// <summary>
    /// Transparence gérée directement par Windows : la propriété Opacity de WinForms n'applique rien
    /// à 100 %, ce qui laisse une fenêtre « layered » sans fond visible.
    /// </summary>
    void ApplyAlpha()
    {
        if (!IsHandleCreated) return;
        byte alpha = (byte)Math.Round(Math.Clamp(_c.OverlayOpacity, 0.3, 1.0) * 255);
        const uint LWA_ALPHA = 0x2;
        SetLayeredWindowAttributes(Handle, 0, alpha, LWA_ALPHA);
    }

    [DllImport("user32.dll")] static extern bool SetLayeredWindowAttributes(IntPtr hwnd, uint key, byte alpha, uint flags);

    float S => DeviceDpi / 96f * (float)Math.Clamp(_c.OverlayScale, 0.8, 2.5);

    public void UpdateData(Snapshot? s, Settings c)
    {
        _s = s;
        _c = c;
        BuildContent();
        Apply();
    }

    /// <summary>Version réduite, ouverte toute seule quand une batterie est faible.</summary>
    public void UpdateLow(List<BatteryInfo> low, Settings c)
    {
        _low = low;
        _c = c;
        Apply();
    }

    void Apply()
    {
        ApplyAlpha();
        Relayout();
        Invalidate();
        if (Visible) SetWindowPos(Handle, new IntPtr(-1), 0, 0, 0, 0, 0x1 | 0x2 | 0x10); // reste au-dessus du jeu
    }

    void BuildContent()
    {
        var s = _s;
        string N(double? v, string fmt = "0") => v is double d ? d.ToString(fmt, Fr) : "—";
        Color Heat(double? t, double warn, double crit) => t is not double v ? Dim : v >= crit ? Hot : v >= warn ? Warn : Ok;

        var main = new List<Main>();
        if (s?.Cpu is { } cpu)
            main.Add(new("CPU", ShortName(cpu.Name), cpu.Temp != null ? $"{N(cpu.Temp)}°" : "—", Heat(cpu.Temp, _c.CpuWarn, _c.CpuCrit), cpu.Temp, s.CpuTempMax != null ? $"max {N(s.CpuTempMax)}°" : "", $"{N(cpu.Load)} %", cpu.Load));
        if (s?.Gpu is { } gpu)
            main.Add(new("GPU", ShortName(gpu.Name), gpu.Temp != null ? $"{N(gpu.Temp)}°" : "—", Heat(gpu.Temp, _c.GpuWarn, _c.GpuCrit), gpu.Temp, s.GpuTempMax != null ? $"max {N(s.GpuTempMax)}°" : "", $"{N(gpu.Load)} %", gpu.Load));

        var info = new List<string>();
        if (s?.Gpu is { VramTotal: > 0 } g2)
            info.Add($"VRAM {N(g2.VramUsed / 1024, "0.0")} / {N(g2.VramTotal / 1024)} Go");
        if (s?.TotalPower != null)
            info.Add($"{N(s.TotalPower)} W");

        var tiles = new List<TileInfo>();
        tiles.Add(new("FPS", s?.Fps is double fps ? N(fps) : "—", s?.Fps != null ? Acc : Dim));
        if (s?.Gpu?.Hotspot is double hs)
            tiles.Add(new("Hotspot", $"{N(hs)}°", Heat(hs, _c.HotspotWarn, _c.HotspotCrit)));
        if (s?.Ram is { } ram)
            tiles.Add(new("RAM", $"{N(ram.Load)} %", ram.AlertPct >= _c.RamWarn ? Warn : Txt));
        if (s?.Net is { Connected: true } net)
            tiles.Add(new("Ping", net.Ping != null ? $"{N(net.Ping)} ms" : "—", net.Ping >= _c.PingWarn ? Warn : Cool));

        _main = main;
        _info = string.Join("|", info);
        _tiles = tiles;
        _net = s?.Net is { Connected: true } nt && (nt.Down != null || nt.Up != null)
            ? $"↓ {Mbps(nt.Down)}   ↑ {Mbps(nt.Up)}" : "";
        _bat = (s?.Batteries.Take(3).ToList()) ?? new(); // au-delà, la ligne déborderait
        // Une batterie faible passe après les vrais problèmes du PC
        _alert = s?.Status?.Active.Where(a => a.Level is "critical" or "warning").OrderBy(a => a.Key.StartsWith("battery.")).FirstOrDefault();
        _alertTitle = _alert?.Title ?? "";
        if (s?.Batteries.FirstOrDefault(b => "battery." + b.Name == _alert?.Key) is { } low)
            _alertTitle = $"{low.Label()} : batterie à {N(low.Pct)} %";
    }

    /// <summary>Nom court du composant : « Intel Core i5-10600K » devient « i5-10600K », « NVIDIA GeForce RTX 3060 » devient « RTX 3060 ».</summary>
    static string ShortName(string name)
    {
        var n = (name ?? "").Trim();
        foreach (var p in new[] { "Intel(R) Core(TM) ", "Intel Core ", "Intel ", "AMD ", "NVIDIA GeForce ", "NVIDIA ", "GeForce ", "Radeon " })
            if (n.StartsWith(p, StringComparison.OrdinalIgnoreCase)) n = n[p.Length..];
        var at = n.IndexOf(" @", StringComparison.Ordinal);
        if (at > 0) n = n[..at];
        n = n.Replace(" Processor", "").Replace(" CPU", "").Replace(" Graphics", "").Trim();
        return n.Length > 16 ? n[..16].TrimEnd() : n;
    }

    float ContentHeight()
    {
        if (_low != null) return HeaderH + LowRowH * _low.Count + AlertH + BottomPad;
        float h = HeaderH + (_main.Count > 0 ? GaugeBlock : 0);
        if (_info.Length > 0) h += InfoH;
        if (_tiles.Count > 0) h += TilesH + 6;
        if (_net.Length > 0) h += NetH;
        if (_bat.Count > 0) h += NetH;
        h += _alert != null ? AlertH : StatusH;
        return h + BottomPad;
    }

    void Relayout()
    {
        float sc = S;
        int w = (int)(230 * sc);
        int h = (int)(ContentHeight() * sc);
        var area = (Screen.PrimaryScreen ?? Screen.AllScreens[0]).Bounds;
        int m = (int)(14 * sc);
        int x = _c.OverlayCorner.EndsWith("left") ? area.Left + m : area.Right - w - m;
        int y = _c.OverlayCorner.StartsWith("bottom") ? area.Bottom - h - m - (int)(48 * sc) : area.Top + m;
        if (Bounds != new Rectangle(x, y, w, h)) SetBounds(x, y, w, h);
    }

    static GraphicsPath RoundRect(RectangleF r, float rad)
    {
        var p = new GraphicsPath();
        float d = Math.Min(rad * 2, Math.Min(r.Width, r.Height));
        if (d <= 0) { p.AddRectangle(r); return p; }
        p.AddArc(r.X, r.Y, d, d, 180, 90);
        p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        p.CloseFigure();
        return p;
    }

    static void FillRound(Graphics g, Color c, RectangleF r, float rad)
    {
        using var b = new SolidBrush(c);
        using var p = RoundRect(r, rad);
        g.FillPath(b, p);
    }

    Color BatteryColor(BatteryInfo b) => b.Charging ? Cool : b.Pct < _c.BatteryWarn ? Hot : b.Pct < 30 ? Warn : Ok;

    /// <summary>Petit dessin de l'appareil (souris, casque, manette… sinon une pile), dans un carré de 12.</summary>
    static void DrawDevice(Graphics g, string kind, Color col, float x, float y, float sc)
    {
        using var p = new Pen(col, 1.3f * sc) { StartCap = LineCap.Round, EndCap = LineCap.Round };
        void Box(float bx, float by, float w, float h, float r)
        {
            using var path = RoundRect(new RectangleF(x + bx * sc, y + by * sc, w * sc, h * sc), r * sc);
            g.DrawPath(p, path);
        }
        switch (kind)
        {
            case "mouse":
                Box(2, 0, 8, 12, 4);
                g.DrawLine(p, x + 6 * sc, y + 2.6f * sc, x + 6 * sc, y + 4.6f * sc);
                break;
            case "keyboard":
                Box(0, 2.5f, 12, 7.5f, 1.5f);
                g.DrawLine(p, x + 3.5f * sc, y + 7.3f * sc, x + 8.5f * sc, y + 7.3f * sc);
                break;
            case "headset":
                g.DrawArc(p, x + 0.5f * sc, y + 0.5f * sc, 11 * sc, 12 * sc, 180, 180);
                FillRound(g, col, new RectangleF(x - 0.3f * sc, y + 6.5f * sc, 3 * sc, 5.5f * sc), 1.3f * sc);
                FillRound(g, col, new RectangleF(x + 9.3f * sc, y + 6.5f * sc, 3 * sc, 5.5f * sc), 1.3f * sc);
                break;
            case "earbuds":
                foreach (float ex in new[] { 1f, 7f })
                {
                    using (var b = new SolidBrush(col)) g.FillEllipse(b, x + ex * sc, y + 0.5f * sc, 4 * sc, 4.5f * sc);
                    float sx = ex < 5 ? ex + 3.2f : ex + 0.8f;
                    g.DrawLine(p, x + sx * sc, y + 4 * sc, x + sx * sc, y + 11 * sc);
                }
                break;
            case "gamepad":
                Box(0, 2.5f, 12, 7, 3.4f);
                g.DrawLine(p, x + 2.6f * sc, y + 6 * sc, x + 5 * sc, y + 6 * sc);
                g.DrawLine(p, x + 3.8f * sc, y + 4.8f * sc, x + 3.8f * sc, y + 7.2f * sc);
                using (var b = new SolidBrush(col)) g.FillEllipse(b, x + 7.8f * sc, y + 5.1f * sc, 1.8f * sc, 1.8f * sc);
                break;
            case "speaker":
                Box(2, 0, 8, 12, 2);
                g.DrawEllipse(p, x + 4 * sc, y + 5 * sc, 4 * sc, 4 * sc);
                break;
            case "phone":
                Box(2.5f, 0, 7, 12, 1.8f);
                g.DrawLine(p, x + 5.3f * sc, y + 9.7f * sc, x + 6.7f * sc, y + 9.7f * sc);
                break;
            default:
                Box(0, 3, 10, 6.5f, 1.5f);
                g.DrawLine(p, x + 12 * sc, y + 5.3f * sc, x + 12 * sc, y + 7.2f * sc);
                break;
        }
    }

    /// <summary>Une ligne par appareil (dessin, nom, pourcentage, barre, temps restant), puis le bandeau.</summary>
    static void PaintLow(Graphics g, List<BatteryInfo> low, float sc, float pad, float y, float right, bool charged)
    {
        using var fName = new Font("Segoe UI Semibold", 11.5f * sc, FontStyle.Regular, GraphicsUnit.Pixel);
        using var fPct = new Font("Segoe UI Semibold", 15f * sc, FontStyle.Regular, GraphicsUnit.Pixel);
        using var fSmall = new Font("Segoe UI", 10.5f * sc, FontStyle.Regular, GraphicsUnit.Pixel);
        using var fBand = new Font("Segoe UI", 11.5f * sc, FontStyle.Regular, GraphicsUnit.Pixel);
        using var bMut = new SolidBrush(Mut);
        using var bTxt = new SolidBrush(Txt);
        using var sf = new StringFormat { Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap, LineAlignment = StringAlignment.Center };
        foreach (var b in low)
        {
            var col = b.Charging ? Cool : Hot;
            DrawDevice(g, b.Kind, col, pad + 1 * sc, y + 10 * sc, sc * 1.8f);
            float x = pad + 32 * sc, w = right - x;
            var pct = b.Pct.ToString("0", Fr) + " %";
            float pw = g.MeasureString(pct, fPct).Width;
            using (var bc = new SolidBrush(col)) g.DrawString(pct, fPct, bc, right - pw + 2 * sc, y);
            g.DrawString(b.Name, fName, bTxt, new RectangleF(x - 2 * sc, y + 2 * sc, w - pw, 18 * sc), sf);
            var bar = new RectangleF(x, y + 21 * sc, w, 5 * sc);
            FillRound(g, Tile, bar, 2.5f * sc);
            FillRound(g, col, bar with { Width = Math.Max((float)(w * Math.Clamp(b.Pct, 0, 100) / 100), 5 * sc) }, 2.5f * sc);
            var info = b.Charging ? "En charge" : b.HoursLeft is not double h ? "Sur batterie" : h < 1 ? "Moins d'une heure restante" : $"Environ {Math.Round(h)} h restantes";
            g.DrawString(info, fSmall, bMut, x - 2 * sc, y + 28 * sc);
            y += LowRowH * sc;
        }

        var weak = low.Where(b => !b.Charging).ToList();
        var text = charged ? "⚡ En charge"
            : weak.Any(b => b.Pct <= LowBattery.LastPct) ? "⚠ Presque vide : à brancher"
            : weak.Count > 1 ? "⚠ Batteries faibles : à recharger" : "⚠ Batterie faible : à recharger";
        var band = charged ? Cool : Hot;
        var rect = new RectangleF(pad - 4 * sc, y + 3 * sc, right - pad + 8 * sc, 23 * sc);
        using (var b = new SolidBrush(Color.FromArgb(40, band))) g.FillRectangle(b, rect);
        using (var b = new SolidBrush(band)) g.DrawString(text, fBand, b, new RectangleF(rect.X + 6 * sc, rect.Y, rect.Width - 8 * sc, rect.Height), sf);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        float sc = S;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;

        using var fTitle = new Font("Segoe UI", 10.5f * sc, FontStyle.Bold, GraphicsUnit.Pixel);
        using var fLabel = new Font("Segoe UI", 12.5f * sc, FontStyle.Regular, GraphicsUnit.Pixel);
        using var fValue = new Font("Segoe UI Semibold", 13.5f * sc, FontStyle.Regular, GraphicsUnit.Pixel);
        using var fSmall = new Font("Segoe UI", 11.5f * sc, FontStyle.Regular, GraphicsUnit.Pixel);
        using var fTileL = new Font("Segoe UI", 10f * sc, FontStyle.Regular, GraphicsUnit.Pixel);
        using var fTileV = new Font("Segoe UI Semibold", 13f * sc, FontStyle.Regular, GraphicsUnit.Pixel);
        using var bMut = new SolidBrush(Mut);
        using var bDim = new SolidBrush(Dim);
        using var bTxt = new SolidBrush(Txt);

        // Liseré gauche à la couleur de l'état
        var level = _s?.Status?.Level ?? "ok";
        bool charged = _low != null && _low.All(b => b.Charging);
        using (var b = new SolidBrush(charged ? Cool : _low != null || level == "critical" ? Hot : level == "warning" ? Warn : Acc))
            g.FillRectangle(b, 0, 0, 3 * sc, Height);

        float pad = 14 * sc, y = 10 * sc, right = Width - pad, inner = right - pad;
        float logo = 18 * sc;
        var oldInterp = g.InterpolationMode;
        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
        g.DrawImage(IconFactory.Logo, pad - 1 * sc, y - 2 * sc, logo, logo);
        g.InterpolationMode = oldInterp;
        using (var fName = new Font(IconFactory.NameFont, 10f * sc, FontStyle.Regular, GraphicsUnit.Pixel))
        using (var b = new SolidBrush(Acc)) g.DrawString("SENTINEL", fName, b, pad + logo + 3 * sc, y);
        var clock = DateTime.Now.ToString("HH:mm", Fr);
        var csz = g.MeasureString(clock, fTitle);
        g.DrawString(clock, fTitle, bDim, right - csz.Width, y);
        y += 22 * sc;
        using (var p = new Pen(Line, 1)) g.DrawLine(p, pad, y - 4 * sc, right, y - 4 * sc);

        if (_low != null) { PaintLow(g, _low, sc, pad, y, right, charged); return; }

        // CPU / GPU : roue de température, nom du composant, petite barre d'utilisation
        if (_main.Count > 0)
        {
            using var fGauge = new Font("Segoe UI Semibold", 15f * sc, FontStyle.Regular, GraphicsUnit.Pixel);
            using var fName = new Font("Segoe UI", 12f * sc, FontStyle.Regular, GraphicsUnit.Pixel);
            using var fPct = new Font("Segoe UI", 10.5f * sc, FontStyle.Regular, GraphicsUnit.Pixel);
            using var center = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
            float colW = inner / _main.Count, d = GaugeD * sc, st = 6 * sc, top = y + 4 * sc;
            for (int i = 0; i < _main.Count; i++)
            {
                var r = _main[i];
                float cx = pad + colW * i + colW / 2;
                var arc = new RectangleF(cx - d / 2 + st / 2, top + st / 2, d - st, d - st);
                using (var pt = new Pen(Line, st) { StartCap = LineCap.Round, EndCap = LineCap.Round })
                    g.DrawArc(pt, arc, 135, 270);
                if (r.TempVal is double tv && tv > 0)
                    using (var pv = new Pen(r.TempColor, st) { StartCap = LineCap.Round, EndCap = LineCap.Round })
                        g.DrawArc(pv, arc, 135, (float)(270 * Math.Clamp(tv, 0, 100) / 100));
                if (r.Max.Length > 0)
                {
                    g.DrawString(r.Temp, fGauge, bTxt, new RectangleF(cx - d / 2, top + d / 2 - 16 * sc, d, 24 * sc), center);
                    g.DrawString(r.Max, fPct, bMut, new RectangleF(cx - d / 2, top + d / 2 + 4 * sc, d, 16 * sc), center);
                }
                else g.DrawString(r.Temp, fGauge, bTxt, new RectangleF(cx - d / 2, top, d, d), center);

                var lbl = r.Label + " ";
                float lw = g.MeasureString(lbl, fName).Width, nw = r.Model.Length > 0 ? g.MeasureString(r.Model, fName).Width : 0;
                float lx = cx - (lw + nw + 4 * sc) / 2, ly = top + d - 2 * sc;
                g.DrawString(lbl, fName, bMut, lx, ly);
                if (r.Model.Length > 0) g.DrawString(r.Model, fName, bTxt, lx + lw + 1 * sc, ly);

                float by = ly + 25 * sc, bx0 = cx - colW / 2 + 8 * sc, bx1 = cx + colW / 2 - 38 * sc, bh = 5 * sc;
                FillRound(g, Tile, new RectangleF(bx0, by, bx1 - bx0, bh), bh / 2);
                if (r.LoadPct is double pct && pct > 0)
                    FillRound(g, Acc, new RectangleF(bx0, by, Math.Max((float)((bx1 - bx0) * Math.Clamp(pct, 0, 100) / 100), bh), bh), bh / 2);
                g.DrawString(r.Load, fPct, bMut, bx1 + 3 * sc, by - 6 * sc);
            }
            y += GaugeBlock * sc;
        }
        // VRAM à gauche, puissance à droite
        if (_info.Length > 0)
        {
            var parts = _info.Split('|');
            g.DrawString(parts[0], fSmall, bMut, pad, y);
            if (parts.Length > 1)
            {
                var ps = g.MeasureString(parts[^1], fSmall);
                g.DrawString(parts[^1], fSmall, bMut, right - ps.Width, y);
            }
            y += InfoH * sc;
        }

        // Tuiles du bas
        if (_tiles.Count > 0)
        {
            y += 2 * sc;
            float gap = 5 * sc, tw = (inner - gap * (_tiles.Count - 1)) / _tiles.Count, th = TilesH * sc;
            using var center = new StringFormat { Alignment = StringAlignment.Center, FormatFlags = StringFormatFlags.NoWrap, Trimming = StringTrimming.EllipsisCharacter };
            for (int i = 0; i < _tiles.Count; i++)
            {
                var t = _tiles[i];
                var rect = new RectangleF(pad + i * (tw + gap), y, tw, th);
                FillRound(g, Tile, rect, 6 * sc);
                g.DrawString(t.Label, fTileL, bMut, new RectangleF(rect.X, rect.Y + 4 * sc, rect.Width, 14 * sc), center);
                using var bv = new SolidBrush(t.Color);
                g.DrawString(t.Value, fTileV, bv, new RectangleF(rect.X, rect.Y + 18 * sc, rect.Width, 20 * sc), center);
            }
            y += th + 4 * sc;
        }

        // Débit internet
        if (_net.Length > 0)
        {
            y += 3 * sc;
            g.DrawString("Internet", fSmall, bMut, pad, y);
            var ns = g.MeasureString(_net, fSmall);
            g.DrawString(_net, fSmall, bTxt, right - ns.Width, y);
            y += (NetH - 3) * sc;
        }

        // Batteries des appareils sans fil, alignées à droite
        if (_bat.Count > 0)
        {
            y += 3 * sc;
            if (_bat.Count < 3) g.DrawString("Batteries", fSmall, bMut, pad, y); // à trois, les icônes prennent toute la ligne
            float x = right;
            foreach (var b in Enumerable.Reverse(_bat))
            {
                var col = BatteryColor(b);
                var txt = (b.Charging ? "⚡" : "") + b.Pct.ToString("0", Fr) + " %";
                x -= g.MeasureString(txt, fSmall).Width;
                using (var bv = new SolidBrush(col)) g.DrawString(txt, fSmall, bv, x, y);
                x -= 13 * sc;
                DrawDevice(g, b.Kind, col, x, y + 2.5f * sc, sc);
                x -= 7 * sc;
            }
            y += (NetH - 3) * sc;
        }

        // Ligne d'état : alerte en cours, sinon « Tout est normal »
        using (var p = new Pen(Line, 1)) g.DrawLine(p, pad, y + 2 * sc, right, y + 2 * sc);
        if (_alert != null)
        {
            var col = _alert.Level == "critical" || _alert.Key.StartsWith("battery.") ? Hot : Warn;
            var rect = new RectangleF(pad - 4 * sc, y + 5 * sc, inner + 8 * sc, 23 * sc);
            using (var b = new SolidBrush(Color.FromArgb(40, col))) g.FillRectangle(b, rect);
            using var bt = new SolidBrush(col);
            using var sf = new StringFormat { Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap, LineAlignment = StringAlignment.Center };
            g.DrawString("⚠ " + _alertTitle, fSmall, bt, new RectangleF(rect.X + 6 * sc, rect.Y, rect.Width - 10 * sc, rect.Height), sf);
        }
        else if (_s != null)
        {
            using var bo = new SolidBrush(Ok);
            g.DrawString("Tout est normal", fSmall, bo, pad, y + 5 * sc);
        }
    }

    [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);
    [DllImport("user32.dll")] static extern bool SetWindowPos(IntPtr hWnd, IntPtr after, int x, int y, int cx, int cy, uint flags);
}
