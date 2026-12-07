using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows;
using WinForms = System.Windows.Forms;

namespace ParallaxDock;

/// <summary>Один монитор: границы и рабочая область в единицах WPF (DIP).</summary>
internal sealed class MonitorInfo
{
    /// <summary>Имя устройства + разрешение: по нему находим «родной» монитор забора.</summary>
    public string Key { get; init; } = "";
    public string Label { get; init; } = "";
    public Rect Bounds { get; init; }
    public Rect WorkArea { get; init; }
    public bool Primary { get; init; }
}

/// <summary>
/// Работа с несколькими мониторами. Забор помнит «родной» монитор и своё положение относительно него:
/// отключили монитор — забор временно переезжает на видимый экран, подключили снова — возвращается.
/// </summary>
internal static class Displays
{
    [DllImport("user32.dll")]
    private static extern uint GetDpiForSystem();

    private static double Scale()
    {
        try
        {
            uint dpi = GetDpiForSystem();
            return dpi > 0 ? dpi / 96.0 : 1.0;
        }
        catch
        {
            return 1.0;
        }
    }

    public static List<MonitorInfo> Current()
    {
        double k = Scale();
        var list = new List<MonitorInfo>();

        foreach (var s in WinForms.Screen.AllScreens)
        {
            list.Add(new MonitorInfo
            {
                Key = $"{s.DeviceName}|{s.Bounds.Width}x{s.Bounds.Height}",
                Label = $"{s.Bounds.Width}×{s.Bounds.Height}" + (s.Primary ? " (основной)" : ""),
                Bounds = ToRect(s.Bounds, k),
                WorkArea = ToRect(s.WorkingArea, k),
                Primary = s.Primary
            });
        }

        return list;
    }

    private static Rect ToRect(System.Drawing.Rectangle r, double k) =>
        new Rect(r.X / k, r.Y / k, r.Width / k, r.Height / k);

    public static MonitorInfo Primary(List<MonitorInfo> mons) =>
        mons.FirstOrDefault(m => m.Primary) ?? mons[0];

    private static double Dist2(Rect r, double x, double y)
    {
        double dx = Math.Max(Math.Max(r.Left - x, 0), x - r.Right);
        double dy = Math.Max(Math.Max(r.Top - y, 0), y - r.Bottom);
        return dx * dx + dy * dy;
    }

    /// <summary>Монитор, в котором лежит точка, а если такого нет — ближайший.</summary>
    public static MonitorInfo? Containing(List<MonitorInfo> mons, double x, double y)
    {
        var hit = mons.FirstOrDefault(m => m.Bounds.Contains(x, y));
        return hit ?? mons.OrderBy(m => Dist2(m.Bounds, x, y)).FirstOrDefault();
    }

    /// <summary>Где забор должен стоять сейчас (с учётом подключённых мониторов).</summary>
    public static Point Resolve(FenceConfig cfg)
    {
        var mons = Current();
        if (mons.Count == 0) return new Point(cfg.Left, cfg.Top);

        double x = cfg.Left, y = cfg.Top;
        bool homeFound = false;

        if (!string.IsNullOrEmpty(cfg.Monitor))
        {
            var home = mons.FirstOrDefault(m => m.Key == cfg.Monitor);
            if (home != null)
            {
                x = home.Bounds.Left + cfg.RelLeft;
                y = home.Bounds.Top + cfg.RelTop;
                homeFound = true;
            }
        }

        // Точка в заголовке забора: если она не попадает ни в один монитор — забор «потерялся».
        double px = x + Math.Min(cfg.Width, 120) / 2;
        double py = y + 14;

        if (!mons.Any(m => m.Bounds.Contains(px, py)))
        {
            var target = homeFound ? Containing(mons, px, py)! : Primary(mons);
            var wa = target.WorkArea;
            x = Math.Clamp(x, wa.Left, Math.Max(wa.Left, wa.Right - cfg.Width));
            y = Math.Clamp(y, wa.Top, Math.Max(wa.Top, wa.Bottom - 40));
        }

        return new Point(x, y);
    }

    /// <summary>Размер забора не может быть больше экрана: возвращаем разумный, если в настройках «весь экран».</summary>
    public static void Sanitize(FenceConfig cfg)
    {
        var mons = Current();
        if (mons.Count == 0) return;

        MonitorInfo? home = null;
        if (!string.IsNullOrEmpty(cfg.Monitor)) home = mons.FirstOrDefault(m => m.Key == cfg.Monitor);
        home ??= Containing(mons, cfg.Left + 60, cfg.Top + 14) ?? Primary(mons);

        var wa = home.WorkArea;
        if (cfg.Width > wa.Width - 24) cfg.Width = Math.Min(420, wa.Width / 2);
        if (cfg.Height > wa.Height - 24) cfg.Height = Math.Min(320, wa.Height / 2);
    }

    /// <summary>Запоминает «родной» монитор и положение относительно него.</summary>
    public static void StoreHome(FenceConfig cfg, double left, double top, double width)
    {
        var mons = Current();
        if (mons.Count == 0) return;

        var m = Containing(mons, left + Math.Min(width, 120) / 2, top + 14);
        if (m == null) return;

        cfg.Monitor = m.Key;
        cfg.RelLeft = left - m.Bounds.Left;
        cfg.RelTop = top - m.Bounds.Top;
    }

    /// <summary>Строка-«отпечаток» конфигурации мониторов — чтобы замечать реальные изменения.</summary>
    public static string Signature() =>
        string.Join(";", Current().Select(m => $"{m.Key}@{m.Bounds}"));
}
