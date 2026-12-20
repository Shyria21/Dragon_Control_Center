using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;

namespace DragonControlCenter;

/// <summary>
/// Icône de la zone de notification : le logo dragon, avec une pastille jaune (attention)
/// ou rouge (critique) en bas à droite quand quelque chose ne va pas.
/// </summary>
static class IconFactory
{
    public static readonly Color Ok = Color.FromArgb(255, 90, 54);
    public static readonly Color Warn = Color.FromArgb(255, 193, 69);
    public static readonly Color Crit = Color.FromArgb(255, 77, 94);

    static Image? _logo;

    /// <summary>Logo dragon embarqué dans l'exe.</summary>
    public static Image Logo
    {
        get
        {
            if (_logo != null) return _logo;
            using var s = typeof(IconFactory).Assembly.GetManifestResourceStream("dragon.png")!;
            _logo = Image.FromStream(new MemoryStream(ReadAll(s)));
            return _logo;
        }
    }

    static byte[] ReadAll(Stream s) { using var m = new MemoryStream(); s.CopyTo(m); return m.ToArray(); }

    public static Bitmap Draw(Color state, int size)
    {
        var bmp = new Bitmap(size, size);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        g.DrawImage(Logo, 0, 0, size, size);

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
