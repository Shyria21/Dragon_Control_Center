using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;

namespace Sentinel;

/// <summary>
/// Icône de la zone de notification : la tête du dragon sur fond bleu foncé, avec une pastille jaune (attention)
/// ou rouge (critique) en bas à droite quand quelque chose ne va pas.
/// </summary>
static class IconFactory
{
    public static readonly Color Ok = Color.FromArgb(255, 90, 54);
    public static readonly Color Warn = Color.FromArgb(255, 193, 69);
    public static readonly Color Crit = Color.FromArgb(255, 77, 94);

    static Image? _logo, _tray;

    /// <summary>Tête du dragon sans fond (mini-fenêtre).</summary>
    public static Image Logo => _logo ??= Load("dragon.png");

    /// <summary>La même tête sur fond bleu foncé, visible sur une barre des tâches claire ou sombre.</summary>
    static Image Tray => _tray ??= Load("tray.png");

    static System.Drawing.Text.PrivateFontCollection? _name;

    /// <summary>Police du nom (Orbitron, réduite aux lettres de SENTINEL).</summary>
    public static FontFamily NameFont
    {
        get
        {
            if (_name != null) return _name.Families[0];
            using var s = typeof(IconFactory).Assembly.GetManifestResourceStream("nom.ttf")!;
            var data = ReadAll(s);
            var mem = System.Runtime.InteropServices.Marshal.AllocCoTaskMem(data.Length); // doit rester en mémoire tant que la police sert
            System.Runtime.InteropServices.Marshal.Copy(data, 0, mem, data.Length);
            var fonts = new System.Drawing.Text.PrivateFontCollection();
            fonts.AddMemoryFont(mem, data.Length);
            _name = fonts;
            return fonts.Families[0];
        }
    }

    static Image Load(string name)
    {
        using var s = typeof(IconFactory).Assembly.GetManifestResourceStream(name)!;
        return Image.FromStream(new MemoryStream(ReadAll(s)));
    }

    static byte[] ReadAll(Stream s) { using var m = new MemoryStream(); s.CopyTo(m); return m.ToArray(); }

    public static Bitmap Draw(Color state, int size)
    {
        var bmp = new Bitmap(size, size);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        g.DrawImage(Tray, 0, 0, size, size);

        if (state != Ok)
        {
            float d = size * 0.46f, x = size - d - 0.5f, y = size - d - 0.5f;
            using var ring = new SolidBrush(Color.FromArgb(11, 13, 18));
            g.FillEllipse(ring, x - size * 0.06f, y - size * 0.06f, d + size * 0.12f, d + size * 0.12f);
            using var dot = new SolidBrush(state);
            g.FillEllipse(dot, x, y, d, d);
        }
        return bmp;
    }

    public static Icon Make(Color state, int size = 32)
    {
        using var bmp = Draw(state, size);
        var h = bmp.GetHicon();
        var icon = (Icon)Icon.FromHandle(h).Clone();
        DestroyIcon(h);
        return icon;
    }

    [DllImport("user32.dll")] static extern bool DestroyIcon(IntPtr handle);
}
