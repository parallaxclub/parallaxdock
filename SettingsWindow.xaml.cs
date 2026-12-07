using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shell;

namespace ParallaxDock;

/// <summary>Окно настроек, которое открывается из трея.</summary>
public partial class SettingsWindow : Window
{
    private readonly bool _ready;
    private Brush? _solidBg;

    private static App AppInstance => (App)Application.Current;

    public SettingsWindow()
    {
        InitializeComponent();

        var version = Assembly.GetExecutingAssembly().GetName().Version;
        string versionText = version != null ? $"v{version.ToString(3)}" : "";
        VersionText.Text = versionText;
        AboutVersion.Text = $"Parallax Dock {versionText}";
        AboutPaths.Text = $"Настройки: {ConfigStore.Dir}\nФайлы заборов: {ConfigStore.FencesRoot}";

        Activated += (s, e) => RefreshUndo();

        _solidBg = RootBorder.Background;
        AppTheme.Changed += OnAppThemeChanged;
        Closed += (s, e) => AppTheme.Changed -= OnAppThemeChanged;

        BuildSwatches();

        _ready = true;
        ShowPage("Fences", animate: false);
        RefreshAll();
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        NativeMethods.EnableDarkTitleBar(new WindowInteropHelper(this).Handle);
        ApplyGlass();
    }

    // =====================================================================
    //  Заголовок окна
    // =====================================================================

    private void BtnMin_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void BtnMax_Click(object sender, RoutedEventArgs e)
        => WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    private void BtnClose_Click(object sender, RoutedEventArgs e) => Close();

    private void Window_StateChanged(object? sender, EventArgs e)
    {
        bool max = WindowState == WindowState.Maximized;
        GlyphMax.Visibility = max ? Visibility.Collapsed : Visibility.Visible;
        GlyphRestore.Visibility = max ? Visibility.Visible : Visibility.Collapsed;
        BtnMax.ToolTip = max ? "Восстановить" : "Развернуть";

        // Окно с WindowChrome при разворачивании чуть выходит за экран на ширину рамки — компенсируем.
        RootBorder.Margin = max ? (Thickness)SystemParameters.WindowResizeBorderThickness : new Thickness(0);
        RootBorder.CornerRadius = new CornerRadius(max ? 0 : 8);
        RootBorder.BorderThickness = new Thickness(max ? 0 : 1);
    }

    // =====================================================================
    //  Навигация
    // =====================================================================

    /// <summary>Открывает страницу по её метке (например, «Dock» из меню самого дока).</summary>
    public void SelectPage(string tag)
    {
        foreach (var rb in NavPanel.Children.OfType<RadioButton>())
        {
            if (rb.Tag is string t && t == tag)
            {
                rb.IsChecked = true;
                break;
            }
        }
    }

    private void Nav_Checked(object sender, RoutedEventArgs e)
    {
        if (!_ready) return;
        if (sender is RadioButton rb && rb.Tag is string tag) ShowPage(tag, animate: true);
    }

    private void ShowPage(string tag, bool animate)
    {
        var pages = new (string Tag, FrameworkElement Page)[]
        {
            ("Fences", PageFences),
            ("Dock", PageDock),
            ("Widgets", PageWidgets),
            ("Desktop", PageDesktop),
            ("Layouts", PageLayouts),
            ("Options", PageOptions),
            ("About", PageAbout),
        };

        foreach (var (pageTag, page) in pages)
        {
            bool show = pageTag == tag;
            page.Visibility = show ? Visibility.Visible : Visibility.Collapsed;

            if (show && animate && ConfigStore.Config.Settings.Animations)
            {
                page.BeginAnimation(OpacityProperty,
                    new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(180)));
            }
        }

        if (tag == "Fences") RebuildFences();
        if (tag == "Layouts") RebuildLayouts();
        if (tag == "Widgets") RebuildWidgets();
    }

    // =====================================================================
    //  Обновление состояния
    // =====================================================================

    /// <summary>Перечитывает настройки и пересобирает списки (вызывается и приложением при изменениях).</summary>
    public void RefreshAll()
    {
        var s = ConfigStore.Config.Settings;

        SwHideIcons.IsChecked = DesktopIcons.IsHidden();
        SwAutoSort.IsChecked = s.AutoSortDesktop;
        SwAutostart.IsChecked = App.IsAutostart;
        SwAnimations.IsChecked = s.Animations;
        SwSnap.IsChecked = s.SnapToEdges;

        foreach (var chip in GridChips.Children.OfType<RadioButton>())
            chip.IsChecked = chip.Tag is string t && t == s.GridSize.ToString();

        foreach (var chip in BlurChips.Children.OfType<RadioButton>())
            chip.IsChecked = chip.Tag is string t && t == s.BlurMode.ToString();

        SyncGlassUi();

        RefreshUndo();
        RefreshMonitors();
        SyncAccentUi();
        RefreshDockUi();

        RebuildFences();
        RebuildLayouts();
        RebuildWidgets();
    }

    private void RefreshUndo()
    {
        var last = UndoLog.Last;
        UndoButton.IsEnabled = last != null;
        UndoText.Text = last == null
            ? "Пока нечего отменять. Сюда попадают перенос файлов в заборы, автосортировка и «Вернуть на рабочий стол»."
            : $"{last.Title}  ·  {last.Entries.Count} {Plural(last.Entries.Count, "объект", "объекта", "объектов")}  ·  {last.Time:dd.MM HH:mm}";
    }

    private void RefreshMonitors()
    {
        try
        {
            var mons = Displays.Current();
            MonitorsText.Text = mons.Count == 0
                ? "Мониторы не определены."
                : $"Найдено: {mons.Count}  ·  " + string.Join("  ·  ", mons.Select(m => m.Label));
        }
        catch (Exception ex)
        {
            ConfigStore.Log(ex);
            MonitorsText.Text = "Не удалось определить мониторы.";
        }
    }

    // =====================================================================
    //  Страница «Заборы»
    // =====================================================================

    /// <summary>Привязывает цвет текста к ресурсу темы, чтобы он менялся вместе с акцентом.</summary>
    private static TextBlock Dim(TextBlock tb, string brushKey)
    {
        tb.SetResourceReference(TextBlock.ForegroundProperty, brushKey);
        return tb;
    }

    private static string Plural(int n, string one, string few, string many)
    {
        int mod100 = n % 100, mod10 = n % 10;
        if (mod100 is >= 11 and <= 14) return many;
        return mod10 switch { 1 => one, 2 or 3 or 4 => few, _ => many };
    }

    private Button MakeButton(string text, string styleKey, Action onClick)
    {
        var b = new Button { Content = text, Style = (Style)FindResource(styleKey) };
        b.Click += (s, e) => onClick();
        return b;
    }

    private void RebuildFences()
    {
        FencesPanel.Children.Clear();
        var fences = ConfigStore.Config.Fences.ToList();

        if (fences.Count == 0)
        {
            FencesPanel.Children.Add(Dim(new TextBlock
            {
                Text = "Заборов пока нет. Нажми «+ Новый забор».",
                Margin = new Thickness(2, 8, 0, 0)
            }, "SubtleBrush"));
            return;
        }

        foreach (var cfg in fences)
        {
            var card = new Border { Style = (Style)FindResource("Card") };
            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var check = new CheckBox
            {
                Style = (Style)FindResource("CheckStyle"),
                IsChecked = !cfg.Hidden,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 16, 0),
                ToolTip = "Показывать этот забор на рабочем столе"
            };
            var fenceCfg = cfg;
            check.Click += (s, e) =>
            {
                AppInstance.SetFenceHidden(fenceCfg, check.IsChecked != true);
                RebuildFences();
            };
            grid.Children.Add(check);

            var preview = MiniPreview(cfg);
            Grid.SetColumn(preview, 1);
            grid.Children.Add(preview);

            string names = string.Join("  ·  ", cfg.Tabs.Select(t => t.Title));
            int tabCount = cfg.Tabs.Count;
            string info = $"{tabCount} {Plural(tabCount, "вкладка", "вкладки", "вкладок")}  ·  " +
                          $"{(int)cfg.Width}×{(int)cfg.Height}" +
                          (cfg.Hidden ? "  ·  скрыт" : "");

            var texts = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            texts.Children.Add(Dim(new TextBlock
            {
                Text = names,
                FontSize = 15,
                FontWeight = FontWeights.SemiBold,
                TextTrimming = TextTrimming.CharacterEllipsis
            }, cfg.Hidden ? "FaintBrush" : "TextBrush"));
            texts.Children.Add(Dim(new TextBlock
            {
                Text = info,
                FontSize = 12,
                Margin = new Thickness(0, 3, 0, 0)
            }, "SubtleBrush"));
            Grid.SetColumn(texts, 2);
            grid.Children.Add(texts);

            var buttons = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            buttons.Children.Add(MakeButton("Найти", "GhostButton", () => AppInstance.LocateFence(fenceCfg)));
            buttons.Children.Add(MakeButton("Оформление", "GhostButton", () =>
            {
                AppInstance.OpenFenceAppearance(fenceCfg, this);
                RebuildFences();
            }));
            buttons.Children.Add(MakeButton("Удалить", "DangerButton", () => AppInstance.DeleteFence(fenceCfg)));
            Grid.SetColumn(buttons, 3);
            grid.Children.Add(buttons);

            card.Child = grid;
            FencesPanel.Children.Add(card);
        }
    }

    private static SolidColorBrush TintBrush(string hex, double opacity)
    {
        Color c = Colors.Black;
        try { c = (Color)ColorConverter.ConvertFromString(hex); }
        catch { /* чёрный */ }
        return new SolidColorBrush(Color.FromArgb((byte)Math.Round(Math.Clamp(opacity, 0.02, 1.0) * 255), c.R, c.G, c.B));
    }

    /// <summary>«Обои» для мини-превью: градиент в тон акценту приложения.</summary>
    private static Brush WallBrush()
    {
        AppTheme.ToHsv(AppTheme.Accent, out double h, out double s, out _);
        double sat = Math.Clamp(Math.Max(s, 0.45), 0.45, 0.85);
        return new LinearGradientBrush(AppTheme.FromHsv(h - 18, sat, 0.72), AppTheme.FromHsv(h + 38, sat, 0.88), 40);
    }

    /// <summary>Маленький макет забора на «обоях»: видно цвет, прозрачность и скругление.</summary>
    private static FrameworkElement MiniPreview(FenceConfig cfg)
    {
        var wall = new Border
        {
            Width = 58,
            Height = 46,
            CornerRadius = new CornerRadius(9),
            Margin = new Thickness(0, 0, 16, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Background = WallBrush()
        };

        double r = Math.Min(Math.Clamp(cfg.CornerRadius, 0, 24), 24) * 0.45;
        var fence = new Border
        {
            Margin = new Thickness(7),
            CornerRadius = new CornerRadius(r),
            BorderBrush = new SolidColorBrush(Color.FromArgb(0x55, 255, 255, 255)),
            BorderThickness = new Thickness(cfg.ShowBorder ? 1 : 0)
        };

        var inner = new Grid();
        inner.RowDefinitions.Add(new RowDefinition { Height = new GridLength(8) });
        inner.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        inner.Children.Add(new Border
        {
            CornerRadius = new CornerRadius(r, r, 0, 0),
            Background = TintBrush(cfg.TitleColor, cfg.TitleOpacity)
        });

        var body = new Border
        {
            CornerRadius = new CornerRadius(0, 0, r, r),
            Background = TintBrush(cfg.TintColor, cfg.Opacity)
        };
        Grid.SetRow(body, 1);
        inner.Children.Add(body);

        fence.Child = inner;
        wall.Child = fence;
        return wall;
    }

    private void NewFence_Click(object sender, RoutedEventArgs e) => AppInstance.CreateFence();

    // =====================================================================
    //  Страница «Раскладки»
    // =====================================================================

    private void RebuildLayouts()
    {
        LayoutsPanel.Children.Clear();
        var snapshots = ConfigStore.Config.Snapshots.ToList();

        if (snapshots.Count == 0)
        {
            LayoutsPanel.Children.Add(Dim(new TextBlock
            {
                Text = "Раскладок пока нет. Расставь заборы как удобно и нажми «Сохранить текущую».",
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(2, 8, 0, 0)
            }, "SubtleBrush"));
            return;
        }

        foreach (var snap in snapshots)
        {
            var card = new Border { Style = (Style)FindResource("Card") };
            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var texts = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            texts.Children.Add(new TextBlock { Text = snap.Name, FontSize = 15, FontWeight = FontWeights.SemiBold });
            texts.Children.Add(Dim(new TextBlock
            {
                Text = $"{snap.Fences.Count} {Plural(snap.Fences.Count, "забор", "забора", "заборов")}",
                FontSize = 12,
                Margin = new Thickness(0, 3, 0, 0)
            }, "SubtleBrush"));
            grid.Children.Add(texts);

            var buttons = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            var captured = snap;
            buttons.Children.Add(MakeButton("Применить", "GhostButton", () => AppInstance.ApplySnapshot(captured)));
            buttons.Children.Add(MakeButton("Удалить", "DangerButton", () => AppInstance.DeleteSnapshot(captured)));
            Grid.SetColumn(buttons, 1);
            grid.Children.Add(buttons);

            card.Child = grid;
            LayoutsPanel.Children.Add(card);
        }
    }

    private void SaveLayout_Click(object sender, RoutedEventArgs e) => AppInstance.SaveSnapshot();

    // =====================================================================
    //  Страница «Док»
    // =====================================================================

    private bool _syncingDock;

    private static DockConfig Dock => ConfigStore.Config.Settings.Dock;

    /// <summary>Приводит элементы страницы «Док» в соответствие с настройками.</summary>
    public void RefreshDockUi()
    {
        if (!_ready && DockSizeChips == null) return;

        _syncingDock = true;
        try
        {
            var d = Dock;
            SwDock.IsChecked = d.Enabled;
            SwMagnify.IsChecked = d.Magnify;
            SwDockOnTop.IsChecked = d.OnTop;

            foreach (var chip in DockSizeChips.Children.OfType<RadioButton>())
                chip.IsChecked = chip.Tag is string t && t == d.IconSize.ToString();

            DockRadiusSlider.Value = Math.Clamp(d.CornerRadius, 0, 36);
            DockRadiusText.Text = ((int)DockRadiusSlider.Value).ToString();
            DockOpacitySlider.Value = Math.Clamp(d.Opacity, 20, 100);
            DockOpacityText.Text = ((int)DockOpacitySlider.Value) + "%";

            int n = d.Items.Count;
            DockCountText.Text = n == 0
                ? "Пока ничего не закреплено."
                : $"Закреплено: {n} {Plural(n, "значок", "значка", "значков")}.";

            DockMonitorChips.Children.Clear();
            var mons = Displays.Current();
            string current = mons.Any(m => m.Key == d.Monitor) ? d.Monitor : "";

            AddMonitorChip("Основной", "", current == "");
            if (mons.Count > 1)
            {
                foreach (var m in mons)
                    AddMonitorChip(m.Label, m.Key, current == m.Key);
            }
        }
        catch (Exception ex)
        {
            ConfigStore.Log(ex);
        }
        finally
        {
            _syncingDock = false;
        }
    }

    private void AddMonitorChip(string text, string key, bool isChecked)
    {
        var chip = new RadioButton
        {
            Style = (Style)FindResource("Chip"),
            Content = text,
            Tag = key,
            GroupName = "dockmonitor",
            IsChecked = isChecked
        };
        chip.Click += (s, e) =>
        {
            Dock.Monitor = key;
            AppInstance.ApplyDockSettings();
        };
        DockMonitorChips.Children.Add(chip);
    }

    private void SwDock_Click(object sender, RoutedEventArgs e)
        => AppInstance.SetDockEnabled(SwDock.IsChecked == true);

    private void DockSize_Click(object sender, RoutedEventArgs e)
    {
        if (sender is RadioButton rb && rb.Tag is string tag && int.TryParse(tag, out int size))
        {
            Dock.IconSize = size;
            AppInstance.ApplyDockSettings();
        }
    }

    private void SwMagnify_Click(object sender, RoutedEventArgs e)
    {
        Dock.Magnify = SwMagnify.IsChecked == true;
        AppInstance.ApplyDockSettings();
    }

    private void SwDockOnTop_Click(object sender, RoutedEventArgs e)
    {
        Dock.OnTop = SwDockOnTop.IsChecked == true;
        AppInstance.ApplyDockSettings();
    }

    private void DockRadius_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_ready || _syncingDock) return;
        Dock.CornerRadius = DockRadiusSlider.Value;
        DockRadiusText.Text = ((int)DockRadiusSlider.Value).ToString();
        AppInstance.ApplyDockLook();
    }

    private void DockOpacity_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_ready || _syncingDock) return;
        Dock.Opacity = (int)DockOpacitySlider.Value;
        DockOpacityText.Text = ((int)DockOpacitySlider.Value) + "%";
        AppInstance.ApplyDockLook();
    }

    // =====================================================================
    //  Страница «Рабочий стол»
    // =====================================================================

    private void SwHideIcons_Click(object sender, RoutedEventArgs e)
    {
        AppInstance.SetHideDesktopIcons(SwHideIcons.IsChecked == true);
        RefreshAll();
    }

    private void SwAutoSort_Click(object sender, RoutedEventArgs e)
    {
        AppInstance.SetAutoSort(SwAutoSort.IsChecked == true);
        RefreshAll();
    }

    private void SortNow_Click(object sender, RoutedEventArgs e) => AppInstance.SortNow();

    private void Undo_Click(object sender, RoutedEventArgs e)
    {
        AppInstance.UndoLastMove();
        RefreshUndo();
    }

    // =====================================================================
    //  Страница «Параметры»
    // =====================================================================

    private void SwAutostart_Click(object sender, RoutedEventArgs e)
    {
        try { App.SetAutostart(SwAutostart.IsChecked == true); }
        catch (Exception ex)
        {
            ConfigStore.Log(ex);
            MessageBox.Show(this, "Не удалось изменить автозапуск:\n" + ex.Message, "Parallax Dock");
        }
        RefreshAll();
    }

    private void SwAnimations_Click(object sender, RoutedEventArgs e)
    {
        AppInstance.SetAnimations(SwAnimations.IsChecked == true);
    }

    private void SwSnap_Click(object sender, RoutedEventArgs e)
    {
        AppInstance.SetSnapToEdges(SwSnap.IsChecked == true);
    }

    private void GridChip_Click(object sender, RoutedEventArgs e)
    {
        if (sender is RadioButton rb && rb.Tag is string tag && int.TryParse(tag, out int size))
            AppInstance.SetGridSize(size);
    }

    private void BlurChip_Click(object sender, RoutedEventArgs e)
    {
        if (sender is RadioButton rb && rb.Tag is string tag && Enum.TryParse(tag, out BlurMode mode))
            AppInstance.SetBlurMode(mode);
    }

    private void Peek_Click(object sender, RoutedEventArgs e) => AppInstance.TogglePeek();

    private void Gather_Click(object sender, RoutedEventArgs e) => AppInstance.GatherToPrimary();

    private void BackupSettings_Click(object sender, RoutedEventArgs e) => AppInstance.ExportBackup(false, this);

    private void BackupFull_Click(object sender, RoutedEventArgs e) => AppInstance.ExportBackup(true, this);

    private void Restore_Click(object sender, RoutedEventArgs e) => AppInstance.ImportBackup(this);

    private void OpenBackups_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Directory.CreateDirectory(Backup.Dir);
            Process.Start(new ProcessStartInfo(Backup.Dir) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            ConfigStore.Log(ex);
        }
    }

    // =====================================================================
    //  Страница «О программе»: цвет оформления приложения
    // =====================================================================

    private bool _syncingAccent;

    private void BuildSwatches()
    {
        foreach (var (name, hex) in AppTheme.Presets)
        {
            var swatch = new RadioButton
            {
                Style = (Style)FindResource("Swatch"),
                GroupName = "accent",
                Tag = hex,
                ToolTip = name,
                Background = new SolidColorBrush(AppTheme.Parse(hex))
            };
            string picked = hex;
            swatch.Click += (s, e) => ApplyAccent(picked);
            SwatchPanel.Children.Add(swatch);
        }
    }

    private void ApplyAccent(string hex)
    {
        AppInstance.SetAccent(hex);
        SyncAccentUi();
        RebuildFences();   // мини-превью «обоев» подстраиваются под акцент
    }

    /// <summary>Приводит образцы, ползунок и поле HEX в соответствие с текущим акцентом.</summary>
    private void SyncAccentUi()
    {
        _syncingAccent = true;
        try
        {
            string cur = AppTheme.CurrentHex;
            foreach (var rb in SwatchPanel.Children.OfType<RadioButton>())
                rb.IsChecked = string.Equals(rb.Tag as string, cur, StringComparison.OrdinalIgnoreCase);

            HexBox.Text = cur;
            AppTheme.ToHsv(AppTheme.Parse(cur), out double h, out _, out _);
            HueSlider.Value = h;
        }
        finally { _syncingAccent = false; }
    }

    private void Hue_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_ready || _syncingAccent) return;

        string hex = AppTheme.ToHex(AppTheme.FromHsv(HueSlider.Value, 0.65, 0.96));
        AppInstance.SetAccent(hex);

        _syncingAccent = true;
        try
        {
            HexBox.Text = hex;
            foreach (var rb in SwatchPanel.Children.OfType<RadioButton>())
                rb.IsChecked = string.Equals(rb.Tag as string, hex, StringComparison.OrdinalIgnoreCase);
        }
        finally { _syncingAccent = false; }
    }

    private void CommitHex()
    {
        if (AppTheme.TryParse(HexBox.Text, out var c)) ApplyAccent(AppTheme.ToHex(c));
        else SyncAccentUi();   // не разобрали — вернуть прежнее значение
    }

    private void HexBox_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == System.Windows.Input.Key.Enter)
        {
            CommitHex();
            e.Handled = true;
        }
    }

    private void HexBox_LostFocus(object sender, RoutedEventArgs e)
    {
        if (_ready && !_syncingAccent) CommitHex();
    }

    private void ResetAccent_Click(object sender, RoutedEventArgs e) => ApplyAccent(AppTheme.DefaultAccent);

    // =====================================================================
    //  Страница «О программе»
    // =====================================================================

    private void OpenFolder_Click(object sender, RoutedEventArgs e)
    {
        try { Process.Start(new ProcessStartInfo(ConfigStore.Dir) { UseShellExecute = true }); }
        catch (Exception ex) { ConfigStore.Log(ex); }
    }

    private void OpenLog_Click(object sender, RoutedEventArgs e)
    {
        string log = Path.Combine(ConfigStore.Dir, "log.txt");
        if (!File.Exists(log))
        {
            MessageBox.Show(this, "Журнал ошибок пуст — ошибок не было.", "Parallax Dock");
            return;
        }

        try { Process.Start(new ProcessStartInfo(log) { UseShellExecute = true }); }
        catch (Exception ex) { ConfigStore.Log(ex); }
    }

    private void Quit_Click(object sender, RoutedEventArgs e) => AppInstance.QuitApp();
}
