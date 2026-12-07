using System;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shell;

namespace ParallaxDock;

/// <summary>
/// Вид окна программы: «Монолит» (сплошной цвет) или «Стекло» (прозрачное окно с размытием рабочего стола).
/// </summary>
public partial class SettingsWindow
{
    private static bool IsGlass(string? mode) => mode == "Glass" || mode == "Soft"; // "Soft" — из ранней версии

    private Brush? _solidSidebarBg;

    private void SwGlassBlur_Click(object sender, RoutedEventArgs e)
    {
        if (!_ready) return;
        ConfigStore.Config.Settings.AppGlassBlur = SwGlassBlur.IsChecked == true;
        ConfigStore.ScheduleSave();
        ApplyGlass();
    }

    /// <summary>Переключатели и ползунок на странице «Параметры» показывают текущий режим.</summary>
    private void SyncGlassUi()
    {
        var s = ConfigStore.Config.Settings;
        bool glass = IsGlass(s.AppGlass);

        foreach (var chip in GlassChips.Children.OfType<RadioButton>())
            chip.IsChecked = chip.Tag is string t && (t == "Glass") == glass;

        GlassSlider.Value = Math.Clamp(s.AppGlassTransparency, 0, 100);
        GlassText.Text = $"{(int)GlassSlider.Value}%";
        SwGlassBlur.IsChecked = s.AppGlassBlur;
        GlassContrastSlider.Value = Math.Clamp(s.AppGlassContrast, 0, 100);
        GlassContrastText.Text = $"{(int)GlassContrastSlider.Value}%";

        GlassPanel.Visibility = glass ? Visibility.Visible : Visibility.Collapsed;
        MonolithPanel.Visibility = glass ? Visibility.Collapsed : Visibility.Visible;
    }

    private void GlassChip_Click(object sender, RoutedEventArgs e)
    {
        if (!_ready) return;
        if (sender is RadioButton rb && rb.Tag is string tag)
        {
            ConfigStore.Config.Settings.AppGlass = tag == "Glass" ? "Glass" : "Monolith";
            ConfigStore.ScheduleSave();
            SyncGlassUi();
            ApplyGlass();
        }
    }

    private void GlassSlider_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_ready) return;

        int v = (int)Math.Round(e.NewValue);
        GlassText.Text = $"{v}%";
        ConfigStore.Config.Settings.AppGlassTransparency = v;
        ConfigStore.ScheduleSave();
        ApplyGlassBrush();
    }

    private void GlassContrast_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_ready) return;

        int v = (int)Math.Round(e.NewValue);
        GlassContrastText.Text = $"{v}%";
        ConfigStore.Config.Settings.AppGlassContrast = v;
        ConfigStore.ScheduleSave();
        ApplyGlassBrush();
    }

    private void OnAppThemeChanged() => ApplyGlassBrush();

    private static readonly string[] GlassKeys =
    {
        "CardBrush", "CardBorderBrush", "ControlBrush", "ControlHoverBrush", "ControlPressedBrush",
        "ControlBorderBrush", "FieldBrush", "TrackBrush", "TextBrush", "SubtleBrush", "FaintBrush"
    };

    private static SolidColorBrush Frozen(byte a, byte r, byte g, byte b)
    {
        var br = new SolidColorBrush(Color.FromArgb(a, r, g, b));
        br.Freeze();
        return br;
    }

    /// <summary>
    /// Для стекла карточки, кнопки и текст получают свои, более плотные цвета: пустой фон окна почти исчезает,
    /// а всё, что нужно читать, остаётся чётким на любых обоях.
    /// </summary>
    private void ApplyGlassPalette(double k, Color dark)
    {
        byte A(double v) => (byte)Math.Clamp((int)Math.Round(v * 255), 0, 255);

        Resources["CardBrush"] = Frozen(A(0.16 + 0.58 * k), dark.R, dark.G, dark.B);
        Resources["CardBorderBrush"] = Frozen(A(0.14 + 0.16 * k), 255, 255, 255);
        Resources["ControlBrush"] = Frozen(A(0.10 + 0.14 * k), 255, 255, 255);
        Resources["ControlHoverBrush"] = Frozen(A(0.20 + 0.16 * k), 255, 255, 255);
        Resources["ControlPressedBrush"] = Frozen(A(0.06 + 0.06 * k), 255, 255, 255);
        Resources["ControlBorderBrush"] = Frozen(A(0.18 + 0.16 * k), 255, 255, 255);
        Resources["FieldBrush"] = Frozen(A(0.30 + 0.40 * k), 0, 0, 0);
        Resources["TrackBrush"] = Frozen(A(0.26 + 0.14 * k), 255, 255, 255);
        Resources["TextBrush"] = Frozen(255, 255, 255, 255);
        Resources["SubtleBrush"] = Frozen(255, 0xE2, 0xE5, 0xEE);
        Resources["FaintBrush"] = Frozen(255, 0xB8, 0xBD, 0xCB);
    }

    private void ClearGlassPalette()
    {
        foreach (var key in GlassKeys) Resources.Remove(key);
    }

    /// <summary>Включает «Стекло» или возвращает «Монолит»: размытие Windows за окном и прозрачный фон.</summary>
    private void ApplyGlass()
    {
        IntPtr hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return;

        bool glass = IsGlass(ConfigStore.Config.Settings.AppGlass);

        _solidSidebarBg ??= SidebarBorder.Background;
        NativeMethods.ClearBackdrop(hwnd);

        if (!glass)
        {
            ClearGlassPalette();
            SidebarBorder.Background = _solidSidebarBg;
            GlowTop.Opacity = 1;
            GlowBottom.Opacity = 0.7;
            RootBorder.SetResourceReference(Border.BorderBrushProperty, "AccentLineBrush");
            if (_solidBg != null) RootBorder.Background = _solidBg;
            return;
        }

        var source = HwndSource.FromHwnd(hwnd);
        if (source?.CompositionTarget != null)
            source.CompositionTarget.BackgroundColor = Colors.Transparent;

        // Окно «слоёное» (как виджеты): фон рисуем сами, и чем он прозрачнее, тем лучше виден рабочий стол.
        // Без размытия стол виден чётко.
        if (ConfigStore.Config.Settings.AppGlassBlur)
        {
            NativeMethods.RoundCorners(hwnd);
            NativeMethods.ApplyBackdrop(hwnd, BlurMode.AccentBlur);
        }

        // Тонкая светлая кромка, как у матового стекла.
        ApplyGlassBrush();
    }

    /// <summary>Фон окна: цвет оформления с прозрачностью — сквозь него виден размытый рабочий стол.</summary>
    private void ApplyGlassBrush()
    {
        var s = ConfigStore.Config.Settings;
        if (!IsGlass(s.AppGlass))
        {
            ClearGlassPalette();
            if (_solidBg != null) RootBorder.Background = _solidBg;
            if (_solidSidebarBg != null) SidebarBorder.Background = _solidSidebarBg;
            return;
        }

        if (TryFindResource("BgTopColor") is not Color top || TryFindResource("BgBottomColor") is not Color bottom)
            return;

        double transparency = Math.Clamp(s.AppGlassTransparency, 0, 100) / 100.0;
        // Не меньше 4: пиксели с нулевой прозрачностью пропускают клики сквозь окно.
        byte alpha = (byte)Math.Max(4, Math.Round((1.0 - transparency) * 255));
        GlowTop.Opacity = 1.0 - transparency;
        GlowBottom.Opacity = 0.7 * (1.0 - transparency);

        double k = Math.Clamp(s.AppGlassContrast, 0, 100) / 100.0;
        ApplyGlassPalette(k, bottom);

        // Верх окна чуть темнее, чтобы кнопки и название в заголовке были видны даже на светлых обоях.
        byte topAlpha = (byte)Math.Max(alpha, Math.Round(0.55 * k * 255));
        RootBorder.Background = new LinearGradientBrush(new GradientStopCollection
        {
            new GradientStop(Color.FromArgb(topAlpha, bottom.R, bottom.G, bottom.B), 0),
            new GradientStop(Color.FromArgb(alpha, top.R, top.G, top.B), 0.09),
            new GradientStop(Color.FromArgb(alpha, bottom.R, bottom.G, bottom.B), 1)
        }, new Point(0, 0), new Point(0, 1));

        // Кромка окна заметнее — стекло с чёткой гранью.
        RootBorder.BorderBrush = Frozen((byte)Math.Round((0.30 + 0.30 * k) * 255), 255, 255, 255);

        // Боковое меню прозрачнеет вместе с окном, иначе оно навсегда остаётся тёмной плашкой.
        if (TryFindResource("SidebarColor") is Color side)
        {
            byte sa = (byte)Math.Max(4, Math.Max(
                Math.Round(side.A * (1.0 - transparency)), Math.Round(0.38 * k * 255)));
            var c = Color.FromArgb(sa, side.R, side.G, side.B);
            SidebarBorder.Background = new LinearGradientBrush(
                new GradientStopCollection
                {
                    new GradientStop(c, 0), new GradientStop(c, 0.55),
                    new GradientStop(Color.FromArgb(0, side.R, side.G, side.B), 1)
                },
                new Point(0, 0), new Point(1, 0));
        }
    }
}
