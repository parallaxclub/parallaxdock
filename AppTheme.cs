using System;
using System.Globalization;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Media;

namespace ParallaxDock;

/// <summary>
/// Цветовая схема самого приложения (окно настроек и диалоги). Из одного цвета-акцента
/// получает все остальные: фон, карточки, кнопки, текст. На заборы на рабочем столе не влияет.
/// Всё кладётся в Application.Resources, а разметка ссылается на это через DynamicResource.
/// </summary>
public static class AppTheme
{
    public const string DefaultAccent = "#8B5CF6";

    public static readonly (string Name, string Hex)[] Presets =
    {
        ("Фиолетовый", "#8B5CF6"),
        ("Синий",      "#3B82F6"),
        ("Бирюзовый",  "#14B8A6"),
        ("Зелёный",    "#22C55E"),
        ("Янтарный",   "#F59E0B"),
        ("Оранжевый",  "#F97316"),
        ("Красный",    "#EF4444"),
        ("Розовый",    "#EC4899"),
    };

    private static readonly Regex HexRx = new("^#[0-9A-Fa-f]{6}$", RegexOptions.Compiled);

    /// <summary>Последний применённый акцент в виде #RRGGBB.</summary>
    public static string CurrentHex { get; private set; } = DefaultAccent;

    public static Color Accent => Parse(CurrentHex);

    /// <summary>Срабатывает после каждой смены цвета: окна, нарисованные кодом, перекрашиваются сами.</summary>
    public static event Action? Changed;

    public static bool TryParse(string? hex, out Color color)
    {
        color = default;
        if (string.IsNullOrWhiteSpace(hex)) return false;
        string t = hex.Trim();
        if (!t.StartsWith('#')) t = "#" + t;
        if (!HexRx.IsMatch(t)) return false;
        color = Color.FromRgb(
            byte.Parse(t.Substring(1, 2), NumberStyles.HexNumber),
            byte.Parse(t.Substring(3, 2), NumberStyles.HexNumber),
            byte.Parse(t.Substring(5, 2), NumberStyles.HexNumber));
        return true;
    }

    public static Color Parse(string? hex)
        => TryParse(hex, out var c) ? c : Parse(DefaultAccent);

    public static string ToHex(Color c) => $"#{c.R:X2}{c.G:X2}{c.B:X2}";

    // ---------------------------------------------------------------- HSV

    public static void ToHsv(Color c, out double h, out double s, out double v)
    {
        double r = c.R / 255.0, g = c.G / 255.0, b = c.B / 255.0;
        double max = Math.Max(r, Math.Max(g, b)), min = Math.Min(r, Math.Min(g, b));
        double d = max - min;
        v = max;
        s = max <= 0 ? 0 : d / max;
        if (d <= 0) h = 0;
        else if (max == r) h = 60 * (((g - b) / d) % 6);
        else if (max == g) h = 60 * (((b - r) / d) + 2);
        else h = 60 * (((r - g) / d) + 4);
        if (h < 0) h += 360;
    }

    public static Color FromHsv(double h, double s, double v, byte a = 255)
    {
        h = ((h % 360) + 360) % 360;
        s = Math.Clamp(s, 0, 1);
        v = Math.Clamp(v, 0, 1);
        double c = v * s;
        double x = c * (1 - Math.Abs((h / 60) % 2 - 1));
        double m = v - c;
        double r, g, b;
        if (h < 60) { r = c; g = x; b = 0; }
        else if (h < 120) { r = x; g = c; b = 0; }
        else if (h < 180) { r = 0; g = c; b = x; }
        else if (h < 240) { r = 0; g = x; b = c; }
        else if (h < 300) { r = x; g = 0; b = c; }
        else { r = c; g = 0; b = x; }
        return Color.FromArgb(a,
            (byte)Math.Round((r + m) * 255),
            (byte)Math.Round((g + m) * 255),
            (byte)Math.Round((b + m) * 255));
    }

    // ---------------------------------------------------------------- применение

    private static void SetBrush(ResourceDictionary res, string key, Color c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        res[key + "Brush"] = b;
    }

    private static void SetColor(ResourceDictionary res, string key, Color c) => res[key + "Color"] = c;

    /// <summary>Пересчитывает все цвета приложения от акцента и кладёт их в ресурсы.</summary>
    public static void Apply(string? hex)
    {
        var app = Application.Current;
        if (app == null) return;

        var picked = Parse(hex);
        CurrentHex = ToHex(picked);

        ToHsv(picked, out double h, out double s, out double v);
        v = Math.Max(v, 0.62);                    // слишком тёмный акцент на тёмном фоне не виден
        double bgS = Math.Clamp(s * 0.85, 0, 0.62); // насколько фон «подкрашен» акцентом

        var accent = FromHsv(h, s, v);
        var res = app.Resources;

        // Акцент
        SetColor(res, "Accent", accent);
        SetBrush(res, "Accent", accent);
        SetBrush(res, "AccentHover", FromHsv(h, s * 0.85, Math.Min(1, v + 0.08)));
        SetBrush(res, "AccentPressed", FromHsv(h, s, v * 0.8));
        SetBrush(res, "AccentText", FromHsv(h, s * 0.45, 1.0));
        SetBrush(res, "AccentSoft", Color.FromArgb(0x3A, accent.R, accent.G, accent.B));
        SetBrush(res, "AccentLine", Color.FromArgb(0x99, accent.R, accent.G, accent.B));
        SetColor(res, "AccentGlow", Color.FromArgb(0x58, accent.R, accent.G, accent.B));
        SetColor(res, "GlowClear", Color.FromArgb(0x00, accent.R, accent.G, accent.B));

        // Главная кнопка: насыщенная и чуть темнее акцента
        double ps = Math.Min(1, s + 0.1);
        SetBrush(res, "Primary", FromHsv(h, ps, v * 0.78));
        SetBrush(res, "PrimaryHover", FromHsv(h, ps, v * 0.90));
        SetBrush(res, "PrimaryPressed", FromHsv(h, ps, v * 0.64));
        SetBrush(res, "PrimaryBorder", Color.FromArgb(0xC8, accent.R, accent.G, accent.B));

        // Фон окна
        SetColor(res, "BgTop", FromHsv(h, bgS, 0.125));
        SetColor(res, "BgBottom", FromHsv(h, bgS, 0.065));
        SetBrush(res, "WindowBg", FromHsv(h, bgS, 0.10));
        var side = FromHsv(h, bgS, 0.045);
        SetColor(res, "Sidebar", Color.FromArgb(0xB0, side.R, side.G, side.B));
        SetColor(res, "SidebarEdge", Color.FromArgb(0x00, side.R, side.G, side.B));
        SetColor(res, "Divider", Color.FromArgb(0x4A, accent.R, accent.G, accent.B));
        SetColor(res, "DividerClear", Color.FromArgb(0x00, accent.R, accent.G, accent.B));

        // Карточки и элементы управления: лёгкое «стекло»
        var glass = FromHsv(h, bgS * 0.55, 0.85);
        SetBrush(res, "Card", Color.FromArgb(0x16, glass.R, glass.G, glass.B));
        SetBrush(res, "CardBorder", Color.FromArgb(0x2E, accent.R, accent.G, accent.B));
        SetBrush(res, "Control", Color.FromArgb(0x1C, glass.R, glass.G, glass.B));
        SetBrush(res, "ControlHover", Color.FromArgb(0x34, glass.R, glass.G, glass.B));
        SetBrush(res, "ControlPressed", Color.FromArgb(0x10, glass.R, glass.G, glass.B));
        SetBrush(res, "ControlBorder", Color.FromArgb(0x30, accent.R, accent.G, accent.B));
        SetBrush(res, "Field", Color.FromArgb(0x66, 0, 0, 0));
        SetBrush(res, "Track", Color.FromArgb(0x48, glass.R, glass.G, glass.B));

        // Текст
        SetBrush(res, "Text", FromHsv(h, 0.05, 0.97));
        SetBrush(res, "Subtle", FromHsv(h, 0.10, 0.72));
        SetBrush(res, "Faint", FromHsv(h, 0.10, 0.52));

        Changed?.Invoke();
    }
}
