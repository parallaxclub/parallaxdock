using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using WinForms = System.Windows.Forms;
using Drawing = System.Drawing;

namespace ParallaxDock;

public partial class App : Application
{
    private const int HotkeyPeek = 1;

    /// <summary>false, когда заборы спрятаны через трей (чтобы таймер не возвращал их обратно).</summary>
    public static bool FencesVisible = true;

    public static bool PeekActive { get; private set; }

    public static AppSettings Settings => ConfigStore.Config.Settings;

    private Mutex? _mutex;
    private WinForms.NotifyIcon? _tray;
    private HwndSource? _msgSource;
    private DesktopSorter? _sorter;
    private SettingsWindow? _settings;
    private DispatcherTimer? _displayTimer;
    private string _displaySig = "";
    private DispatcherTimer? _keepTimer;
    private DispatcherTimer? _trimTimer;
    private DockWindow? _dock;
    private readonly List<FenceWindow> _windows = new();
    private readonly List<WidgetWindow> _widgets = new();

    // =====================================================================
    //  Запуск и выход
    // =====================================================================

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        _mutex = new Mutex(true, "ParallaxDock.SingleInstance.Mutex", out bool isNewInstance);
        if (!isNewInstance)
        {
            Shutdown();
            return;
        }

        DispatcherUnhandledException += (s, args) =>
        {
            ConfigStore.Log(args.Exception);
            args.Handled = true;
        };

        // Лёгкий фоновый процесс: не мешаем играм и тяжёлым программам.
        try { Process.GetCurrentProcess().PriorityClass = ProcessPriorityClass.BelowNormal; }
        catch { /* не критично */ }

        ConfigStore.Load();
        AppTheme.Apply(ConfigStore.Config.Settings.AccentColor);
        Backup.Auto(); // страховочная копия настроек (не чаще раза в 6 часов)

        if (ConfigStore.RecoveredFrom != null)
        {
            string from = ConfigStore.RecoveredFrom;
            Dispatcher.BeginInvoke(new Action(() =>
                MessageBox.Show(
                    "Файл настроек оказался повреждён (скорее всего, компьютер выключился во время записи).\n\n" +
                    "Заборы и настройки восстановлены из " + from + ". Самые свежие правки могли не успеть сохраниться.",
                    "Parallax Dock", MessageBoxButton.OK, MessageBoxImage.Information)),
                DispatcherPriority.ApplicationIdle);
        }

        if (ConfigStore.Config.Fences.Count == 0)
        {
            var first = FenceConfig.Create("Мой первый забор", 80, 80);
            ConfigStore.Prepare(first);
            ConfigStore.Config.Fences.Add(first);
        }

        foreach (var cfg in ConfigStore.Config.Fences.ToList())
            OpenWindow(cfg);

        BuildTray();
        InitHotkey();

        // Мониторы подключили/отключили или сменили разрешение — заборы встают на положенные места.
        _displaySig = Displays.Signature();
        Microsoft.Win32.SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;

        _sorter = new DesktopSorter();
        if (Settings.AutoSortDesktop) _sorter.Start(true);

        if (Settings.HideDesktopIcons) DesktopIcons.SetHidden(true);

        if (Settings.Dock.Enabled) OpenDock();

        foreach (var wc in Settings.Widgets.ToList()) OpenWidget(wc);

        // Один общий таймер вместо отдельного на каждый забор (Win+D сворачивает окна).
        _keepTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1500) };
        _keepTimer.Tick += (s, args) =>
        {
            foreach (var w in _windows.ToList()) w.EnsureVisible();
            _dock?.EnsureVisible();
            foreach (var wd in _widgets.ToList()) wd.EnsureVisible();
        };
        _keepTimer.Start();

        // Периодически возвращаем системе неиспользуемую память.
        _trimTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(8) };
        _trimTimer.Tick += (s, args) =>
        {
            NativeMethods.TrimWorkingSet();
            _trimTimer!.Interval = TimeSpan.FromMinutes(5);
        };
        _trimTimer.Start();

        ConfigStore.Save();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        Microsoft.Win32.SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged;
        _keepTimer?.Stop();
        _trimTimer?.Stop();
        _displayTimer?.Stop();

        // Иконки рабочего стола всегда возвращаем, чтобы не оставить пользователя с пустым столом.
        try { DesktopIcons.SetHidden(false); } catch { /* ignore */ }

        try { _sorter?.Dispose(); } catch { /* ignore */ }

        if (_msgSource != null)
        {
            NativeMethods.UnregisterHotKey(_msgSource.Handle, HotkeyPeek);
            _msgSource.Dispose();
        }

        if (_tray != null)
        {
            _tray.Visible = false;
            _tray.Dispose();
        }

        ConfigStore.Save();
        _mutex?.Dispose();
        GlobalMouse.Stop();
        base.OnExit(e);
    }

    public void QuitApp() => Shutdown();

    // =====================================================================
    //  Окно настроек
    // =====================================================================

    public void ShowSettings(string? page = null)
    {
        if (_settings == null)
        {
            _settings = new SettingsWindow();
            _settings.Closed += (s, e) => _settings = null;
            _settings.Show();
        }
        else if (_settings.WindowState == WindowState.Minimized)
        {
            _settings.WindowState = WindowState.Normal;
        }

        _settings.Activate();
        if (page != null) _settings.SelectPage(page);
    }

    private void NotifySettings() => _settings?.RefreshAll();

    // =====================================================================
    //  Док (панель с закреплёнными ярлыками внизу экрана)
    // =====================================================================

    private void OpenDock()
    {
        if (_dock != null) return;

        try
        {
            var dock = new DockWindow();
            dock.Closed += (s, e) => { if (ReferenceEquals(_dock, dock)) _dock = null; };
            _dock = dock;
            dock.ShowDock();
        }
        catch (Exception ex)
        {
            _dock = null;
            ConfigStore.Log(ex);
        }
    }

    public void SetDockEnabled(bool on)
    {
        Settings.Dock.Enabled = on;
        ConfigStore.Save();

        if (on)
        {
            OpenDock();
        }
        else
        {
            var dock = _dock;
            _dock = null;
            dock?.CloseDock();
        }

        _settings?.RefreshDockUi();
    }

    public void ToggleDock() => SetDockEnabled(!Settings.Dock.Enabled);

    /// <summary>Поменяли размер, увеличение, скругление и т. п. — док перерисовывается на месте.</summary>
    public void ApplyDockSettings()
    {
        ConfigStore.ScheduleSave();
        _dock?.Rebuild();
    }

    /// <summary>Поменяли только вид панели (скругление, плотность) — без пересборки значков.</summary>
    public void ApplyDockLook()
    {
        ConfigStore.ScheduleSave();
        _dock?.RefreshLook();
    }

    public void NotifyDockChanged() => _settings?.RefreshDockUi();

    // =====================================================================
    //  Виджеты (часы, погода)
    // =====================================================================

    private void OpenWidget(WidgetConfig cfg)
    {
        try
        {
            WidgetWindow w = cfg.Kind == "weather"
                ? new WeatherWidgetWindow(cfg)
                : new ClockWidgetWindow(cfg);

            w.Closed += (s, e) => _widgets.Remove(w);
            _widgets.Add(w);
            w.Show();
        }
        catch (Exception ex)
        {
            ConfigStore.Log(ex);
        }
    }

    /// <summary>Добавляет виджет ("clock" или "weather") в свободное место справа на основном мониторе.</summary>
    public void AddWidget(string kind)
    {
        var mons = Displays.Current();
        double left = 200, top = 120;
        if (mons.Count > 0)
        {
            var wa = Displays.Primary(mons).WorkArea;
            int n = Settings.Widgets.Count;
            left = wa.Right - 300 - (n % 3) * 24;
            top = wa.Top + 50 + (n % 5) * 170;
        }

        var cfg = new WidgetConfig { Kind = kind, Left = left, Top = top };
        Settings.Widgets.Add(cfg);
        ConfigStore.Save();

        OpenWidget(cfg);
        NotifySettings();
    }

    public void RemoveWidget(WidgetConfig cfg)
    {
        Settings.Widgets.Remove(cfg);
        ConfigStore.Save();

        var w = _widgets.FirstOrDefault(x => x.Config == cfg);
        w?.CloseWidget();
        NotifySettings();
    }

    /// <summary>Настройки виджета поменяли: перерисовываем его на месте (и заново грузим погоду, если сменили город).</summary>
    public void ApplyWidget(WidgetConfig cfg, bool reloadWeather = false)
    {
        ConfigStore.ScheduleSave();

        var w = _widgets.FirstOrDefault(x => x.Config == cfg);
        if (w == null) return;

        w.ApplyConfig();
        if (reloadWeather && w is WeatherWidgetWindow ww) ww.Reload();
    }

    // =====================================================================
    //  Окна-заборы
    // =====================================================================

    private void OpenWindow(FenceConfig cfg)
    {
        var w = new FenceWindow(cfg);
        _windows.Add(w);
        if (!cfg.Hidden) w.ShowAnimated();
    }

    private FenceWindow? FindWindow(FenceConfig cfg) => _windows.FirstOrDefault(w => w.Config == cfg);

    public void CreateFence()
    {
        if (!FencesVisible) ToggleFences();

        int n = _windows.Count;
        var cfg = FenceConfig.Create("Новый забор", 120 + 30 * (n % 8), 120 + 30 * (n % 8));
        ConfigStore.Prepare(cfg);
        ConfigStore.Config.Fences.Add(cfg);
        OpenWindow(cfg);
        ConfigStore.Save();
        NotifySettings();
    }

    /// <summary>Пересоздаёт все окна (нужно при смене режима размытия).</summary>
    private void RecreateWindows()
    {
        foreach (var w in _windows.ToList()) w.CloseFence();
        _windows.Clear();

        FencesVisible = true;
        foreach (var cfg in ConfigStore.Config.Fences.ToList())
            OpenWindow(cfg);

        NotifySettings();
    }

    private static void ReleaseTabFiles(TabConfig tab)
    {
        if (!tab.IsInternal || !Directory.Exists(tab.FolderPath)) return;

        foreach (var entry in Directory.EnumerateFileSystemEntries(tab.FolderPath).ToList())
        {
            try { FileOps.MoveInto(entry, FileOps.DesktopDir, record: false); }
            catch (Exception ex) { ConfigStore.Log(ex); }
        }

        // Удалится только если папка пуста — чтобы ничего не потерять.
        try { Directory.Delete(tab.FolderPath); } catch { /* остались файлы — оставляем папку */ }
    }

    public void DeleteFence(FenceConfig cfg)
    {
        var w = FindWindow(cfg);
        if (w != null) DeleteFence(w);
    }

    public void DeleteFence(FenceWindow w)
    {
        var cfg = w.Config;
        bool anyInternal = cfg.Tabs.Any(t => t.IsInternal);

        string text = anyInternal
            ? "Удалить этот забор?\nФайлы из него вернутся на рабочий стол."
            : "Удалить этот забор?\nПапки и файлы в них останутся на месте.";

        if (MessageBox.Show(text, "Parallax Dock", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
            return;

        foreach (var tab in cfg.Tabs) ReleaseTabFiles(tab);

        w.CloseFence();
        _windows.Remove(w);
        ConfigStore.Config.Fences.Remove(cfg);
        ConfigStore.Save();
        NotifySettings();
    }

    public void DeleteTab(FenceWindow w, TabConfig tab)
    {
        if (w.Config.Tabs.Count <= 1)
        {
            DeleteFence(w);
            return;
        }

        string text = tab.IsInternal
            ? $"Удалить вкладку «{tab.Title}»?\nФайлы из неё вернутся на рабочий стол."
            : $"Удалить вкладку «{tab.Title}»?\nПапка и файлы в ней останутся на месте.";

        if (MessageBox.Show(text, "Parallax Dock", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
            return;

        ReleaseTabFiles(tab);
        w.Config.Tabs.Remove(tab);
        w.AfterTabsChanged();
        ConfigStore.Save();
        NotifySettings();
    }

    public void DetachTab(FenceWindow w, TabConfig tab)
    {
        if (w.Config.Tabs.Count <= 1) return;

        w.Config.Tabs.Remove(tab);

        var cfg = new FenceConfig
        {
            Left = w.Config.Left + 40,
            Top = w.Config.Top + 40,
            Width = w.Config.Width,
            Height = w.Config.Height,
            TintColor = w.Config.TintColor,
            Opacity = w.Config.Opacity,
            TitleColor = w.Config.TitleColor,
            TitleOpacity = w.Config.TitleOpacity,
            CornerRadius = w.Config.CornerRadius,
            ShowNames = w.Config.ShowNames,
            IconSize = w.Config.IconSize,
            ShowBorder = w.Config.ShowBorder
        };
        cfg.Tabs.Add(tab);

        ConfigStore.Config.Fences.Add(cfg);
        OpenWindow(cfg);
        w.AfterTabsChanged();
        ConfigStore.Save();
        NotifySettings();
    }

    /// <summary>Отпустили заголовок забора над заголовком другого — объединяем во вкладки.</summary>
    public void TryMergeAt(FenceWindow source, int x, int y)
    {
        foreach (var target in _windows.ToList())
        {
            if (target == source || !target.IsVisible) continue;
            if (!NativeMethods.GetWindowRect(target.Handle, out var r)) continue;

            bool inTitle = x >= r.Left && x < r.Right && y >= r.Top && y < r.Top + (int)target.TitleHeightPx;
            if (!inTitle) continue;

            target.AdoptTabs(source);
            source.CloseFence();
            _windows.Remove(source);
            ConfigStore.Config.Fences.Remove(source.Config);
            ConfigStore.Save();
            NotifySettings();
            return;
        }
    }

    internal List<RECT> GetOtherRects(FenceWindow self)
    {
        var list = new List<RECT>();
        foreach (var w in _windows)
        {
            if (w == self) continue;
            IntPtr h = w.Handle;
            if (h == IntPtr.Zero || !NativeMethods.IsWindowVisible(h)) continue;
            if (NativeMethods.GetWindowRect(h, out var r)) list.Add(r);
        }
        return list;
    }

    public bool IsFenceWindowHandle(IntPtr hwnd) => _windows.Any(w => w.Handle == hwnd);

    public void ToggleFences()
    {
        FencesVisible = !FencesVisible;
        foreach (var w in _windows.ToList())
        {
            if (w.Config.Hidden) continue;
            if (FencesVisible) w.ShowAnimated();
            else w.HideAnimated();
        }
    }

    // ----- Мониторы -----

    private void OnDisplaySettingsChanged(object? sender, EventArgs e)
    {
        // Событие приходит из служебного потока, а сообщения о смене экранов идут пачкой — ждём тишины.
        Dispatcher.BeginInvoke(new Action(() =>
        {
            if (_displayTimer == null)
            {
                _displayTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1200) };
                _displayTimer.Tick += (s, a) =>
                {
                    _displayTimer!.Stop();

                    string sig = Displays.Signature();
                    if (sig == _displaySig) return;
                    _displaySig = sig;

                    foreach (var w in _windows.ToList()) w.Reposition();
                    _dock?.Reposition();
                    foreach (var wd in _widgets.ToList()) wd.Reposition();
                    NotifySettings();
                };
            }

            _displayTimer.Stop();
            _displayTimer.Start();
        }));
    }

    /// <summary>Собирает все заборы на основном мониторе (кнопка в настройках).</summary>
    public void GatherToPrimary()
    {
        var mons = Displays.Current();
        if (mons.Count == 0) return;

        var wa = Displays.Primary(mons).WorkArea;
        int i = 0;
        foreach (var w in _windows.ToList())
        {
            w.MoveTo(wa.Left + 40 + 30 * (i % 10), wa.Top + 40 + 30 * (i % 10));
            i++;
        }

        ConfigStore.Save();
    }

    // ----- Отмена перемещений -----

    public void UndoLastMove()
    {
        if (UndoLog.Last == null) return;

        var (restored, skipped) = UndoLog.UndoLast();

        string msg = skipped == 0
            ? $"Возвращено: {restored}"
            : $"Возвращено: {restored}, пропущено: {skipped} (уже перемещены или удалены)";
        if (Settings.AutoSortDesktop && restored > 0)
            msg += "\nАвтосортировка включена: файлы могут снова уехать в заборы.";

        _tray?.ShowBalloonTip(3000, "Parallax Dock", msg, WinForms.ToolTipIcon.Info);
        NotifySettings();
    }

    // ----- Резервные копии -----

    public void ExportBackup(bool withFiles, Window owner)
    {
        var dlg = new Microsoft.Win32.SaveFileDialog
        {
            Title = "Сохранить резервную копию",
            Filter = "Резервная копия Parallax Dock (*.zip)|*.zip",
            FileName = $"ParallaxDock-{(withFiles ? "full" : "settings")}-{DateTime.Now:yyyyMMdd-HHmm}.zip"
        };
        if (dlg.ShowDialog(owner) != true) return;

        try
        {
            var (files, skipped) = Backup.Export(dlg.FileName, withFiles);
            string text = withFiles
                ? $"Копия сохранена. Файлов из заборов: {files}" + (skipped > 0 ? $", пропущено: {skipped}" : "") + "."
                : "Копия настроек сохранена.";
            MessageBox.Show(owner, text, "Parallax Dock", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            ConfigStore.Log(ex);
            MessageBox.Show(owner, "Не удалось сохранить копию:\n" + ex.Message, "Parallax Dock");
        }
    }

    public void ImportBackup(Window owner)
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Выбери резервную копию",
            Filter = "Резервная копия Parallax Dock (*.zip)|*.zip"
        };
        if (dlg.ShowDialog(owner) != true) return;

        var answer = MessageBox.Show(owner,
            "Текущие заборы и настройки будут заменены данными из копии.\n\n" +
            "Файлы, которые уже лежат в заборах, останутся нетронутыми. " +
            "Перед заменой текущие настройки сохранятся в папку автокопий.\n\nПродолжить?",
            "Parallax Dock", MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (answer != MessageBoxResult.Yes) return;

        string? error = Backup.Import(dlg.FileName);
        if (error != null)
        {
            MessageBox.Show(owner, "Не удалось восстановить копию:\n" + error, "Parallax Dock");
            return;
        }

        // Применяем восстановленные параметры рабочего стола и пересоздаём заборы.
        if (Settings.HideDesktopIcons != DesktopIcons.IsHidden()) DesktopIcons.SetHidden(Settings.HideDesktopIcons);
        if (Settings.AutoSortDesktop) _sorter?.Start(false);
        else _sorter?.Stop();

        RecreateWindows();
    }

    // ----- Действия из окна настроек -----

    public void SetFenceHidden(FenceConfig cfg, bool hidden)
    {
        cfg.Hidden = hidden;
        var w = FindWindow(cfg);
        if (w != null)
        {
            if (hidden) w.HideAnimated();
            else if (FencesVisible) w.ShowAnimated();
        }
        ConfigStore.Save();
    }

    public void LocateFence(FenceConfig cfg)
    {
        if (!FencesVisible) ToggleFences();
        FindWindow(cfg)?.Locate();
    }

    /// <summary>Оформляет все остальные заборы так же, как выбранный.</summary>
    public void ApplyStyleToAll(FenceConfig source)
    {
        var style = FenceStyle.From(source);
        foreach (var w in _windows.ToList())
        {
            if (w.Config == source) continue;
            style.ApplyTo(w.Config);
            w.RefreshLook();
        }
        ConfigStore.Save();
        NotifySettings();
    }

    /// <summary>Новые заборы будут создаваться с оформлением выбранного.</summary>
    public void SetNewFenceStyle(FenceConfig source)
    {
        Settings.NewFenceStyle = FenceStyle.From(source);
        ConfigStore.Save();
    }

    public void OpenFenceAppearance(FenceConfig cfg, Window owner)
    {
        FindWindow(cfg)?.OpenAppearance(owner);
    }

    // =====================================================================
    //  Peek (Ctrl+Alt+Space): временно показать заборы поверх всех окон
    // =====================================================================

    private void InitHotkey()
    {
        try
        {
            var p = new HwndSourceParameters("ParallaxDockMessageWindow")
            {
                ParentWindow = new IntPtr(-3), // HWND_MESSAGE: окно только для сообщений
                WindowStyle = 0
            };
            _msgSource = new HwndSource(p);
            _msgSource.AddHook(MessageHook);

            bool ok = NativeMethods.RegisterHotKey(
                _msgSource.Handle, HotkeyPeek,
                NativeMethods.MOD_CONTROL | NativeMethods.MOD_ALT | NativeMethods.MOD_NOREPEAT,
                0x20 /* VK_SPACE */);

            if (!ok) ConfigStore.Log(new InvalidOperationException("Не удалось зарегистрировать Ctrl+Alt+Space"));
        }
        catch (Exception ex)
        {
            ConfigStore.Log(ex);
        }
    }

    private IntPtr MessageHook(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == NativeMethods.WM_HOTKEY && wParam.ToInt32() == HotkeyPeek)
        {
            TogglePeek();
            handled = true;
        }
        return IntPtr.Zero;
    }

    public void TogglePeek()
    {
        if (PeekActive) EndPeek();
        else StartPeek();
    }

    private void StartPeek()
    {
        if (!FencesVisible) ToggleFences();

        PeekActive = true;
        NativeMethods.AllowZOrder = true;

        var visible = _windows.Where(w => !w.Config.Hidden).ToList();
        foreach (var w in visible) w.SetPeek(true);
        _dock?.SetPeek(true);
        foreach (var wd in _widgets) wd.SetPeek(true);

        // Активируем один из заборов, чтобы поймать момент, когда пользователь кликнет в другое окно.
        visible.FirstOrDefault()?.Activate();
    }

    public void EndPeek()
    {
        if (!PeekActive) return;

        foreach (var w in _windows) w.SetPeek(false);
        NativeMethods.AllowZOrder = false;
        PeekActive = false;
        _dock?.SetPeek(false);
        foreach (var wd in _widgets) wd.SetPeek(false);
    }

    // =====================================================================
    //  Настройки: иконки рабочего стола, автосортировка, привязка и т.д.
    // =====================================================================

    public bool SetHideDesktopIcons(bool hide)
    {
        if (hide && !DesktopIcons.Available)
        {
            MessageBox.Show("Не удалось найти список иконок рабочего стола.", "Parallax Dock");
            return false;
        }

        DesktopIcons.SetHidden(hide);
        Settings.HideDesktopIcons = hide;
        ConfigStore.Save();
        return hide;
    }

    /// <summary>Включает/выключает автосортировку. Возвращает итоговое состояние (включение можно отменить в диалоге).</summary>
    public bool SetAutoSort(bool on)
    {
        if (on)
        {
            var answer = MessageBox.Show(
                "Новые файлы и папки, появляющиеся на рабочем столе, будут автоматически " +
                "переноситься во вкладки заборов по их правилам.\n\n" +
                "Правила задаются правым кликом по забору → «Правила автосортировки…».\n\nВключить?",
                "Parallax Dock", MessageBoxButton.YesNo, MessageBoxImage.Question);
            if (answer != MessageBoxResult.Yes) return false;

            Settings.AutoSortDesktop = true;
            _sorter?.Start(false);
        }
        else
        {
            Settings.AutoSortDesktop = false;
            _sorter?.Stop();
        }

        ConfigStore.Save();
        return Settings.AutoSortDesktop;
    }

    public void SortNow()
    {
        if (_sorter == null) return;

        var plan = _sorter.Plan();
        if (plan.Count == 0)
        {
            MessageBox.Show(
                "Нечего раскладывать: на рабочем столе нет файлов, подходящих под правила вкладок.\n\n" +
                "Правила задаются правым кликом по забору → «Правила автосортировки…».",
                "Parallax Dock");
            return;
        }

        string list = string.Join("\n", plan.Take(8).Select(p => $"• {Path.GetFileName(p.Path)}  →  {p.Tab.Title}"));
        if (plan.Count > 8) list += $"\n… и ещё {plan.Count - 8}";

        var answer = MessageBox.Show(
            $"Переместить с рабочего стола {plan.Count} шт.?\n\n{list}",
            "Parallax Dock", MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (answer != MessageBoxResult.Yes) return;

        var (moved, failed) = _sorter.Execute(plan);
        if (failed > 0)
            MessageBox.Show($"Перемещено: {moved}. Не удалось: {failed} (подробности в log.txt).", "Parallax Dock");
    }

    /// <summary>Цвет оформления приложения (только окна настроек, заборы не затрагивает).</summary>
    public void SetAccent(string hex)
    {
        Settings.AccentColor = hex;
        AppTheme.Apply(hex);
        ConfigStore.ScheduleSave();
    }

    public void SetSnapToEdges(bool on)
    {
        Settings.SnapToEdges = on;
        ConfigStore.Save();
    }

    public void SetGridSize(int size)
    {
        Settings.GridSize = size;
        ConfigStore.Save();
    }

    public void SetAnimations(bool on)
    {
        Settings.Animations = on;
        ConfigStore.Save();
    }

    public void SetBlurMode(BlurMode mode)
    {
        if (Settings.BlurMode == mode) return;
        Settings.BlurMode = mode;
        ConfigStore.Save();
        RecreateWindows();
    }

    public static bool IsAutostart => Autostart.IsEnabled();
    public static void SetAutostart(bool on) => Autostart.Set(on);

    // =====================================================================
    //  Раскладки (снимки расположения заборов)
    // =====================================================================

    public void SaveSnapshot()
    {
        string defaultName = "Раскладка " + (ConfigStore.Config.Snapshots.Count + 1);
        string name = Microsoft.VisualBasic.Interaction.InputBox("Название раскладки:", "Parallax Dock", defaultName);
        if (string.IsNullOrWhiteSpace(name)) return;

        var snap = new Snapshot { Name = name.Trim() };
        foreach (var f in ConfigStore.Config.Fences)
        {
            snap.Fences.Add(new FenceLayout
            {
                Id = f.Id,
                Left = f.Left,
                Top = f.Top,
                Width = f.Width,
                Height = f.Height,
                RolledUp = f.RolledUp
            });
        }

        ConfigStore.Config.Snapshots.Add(snap);
        ConfigStore.Save();
        NotifySettings();
    }

    public void ApplySnapshot(Snapshot snap)
    {
        foreach (var layout in snap.Fences)
        {
            var w = _windows.FirstOrDefault(x => x.Config.Id == layout.Id);
            w?.ApplyLayout(layout);
        }
        ConfigStore.Save();
    }

    public void DeleteSnapshot(Snapshot snap)
    {
        ConfigStore.Config.Snapshots.Remove(snap);
        ConfigStore.Save();
        NotifySettings();
    }

    // =====================================================================
    //  Иконка в трее: левый клик — настройки, правый — короткое меню
    // =====================================================================

    private static Drawing.Icon LoadAppIcon()
    {
        try
        {
            string? path = Environment.ProcessPath;
            if (path != null)
            {
                var icon = Drawing.Icon.ExtractAssociatedIcon(path);
                if (icon != null) return icon;
            }
        }
        catch
        {
            // используем стандартную
        }
        return Drawing.SystemIcons.Application;
    }

    private void BuildTray()
    {
        _tray = new WinForms.NotifyIcon
        {
            Icon = LoadAppIcon(),
            Text = "Parallax Dock",
            Visible = true
        };

        var menu = new WinForms.ContextMenuStrip();

        var settings = new WinForms.ToolStripMenuItem("Настройки…");
        settings.Font = new Drawing.Font(settings.Font, Drawing.FontStyle.Bold);
        settings.Click += (s, e) => ShowSettings();
        menu.Items.Add(settings);

        menu.Items.Add("Новый забор", null, (s, e) => CreateFence());

        var undo = new WinForms.ToolStripMenuItem("Отменить последнее перемещение");
        undo.Click += (s, e) => UndoLastMove();
        menu.Items.Add(undo);
        menu.Opening += (s, e) =>
        {
            var last = UndoLog.Last;
            undo.Enabled = last != null;
            undo.Text = last == null ? "Отменить последнее перемещение" : "Отменить: " + last.ShortTitle;
        };

        menu.Items.Add("Показать / скрыть заборы", null, (s, e) => ToggleFences());
        menu.Items.Add("Показать / скрыть док", null, (s, e) => ToggleDock());
        menu.Items.Add("Виджеты…", null, (s, e) => ShowSettings("Widgets"));
        menu.Items.Add("Peek (Ctrl+Alt+Space)", null, (s, e) => TogglePeek());
        menu.Items.Add(new WinForms.ToolStripSeparator());
        menu.Items.Add("Выход", null, (s, e) => QuitApp());

        _tray.ContextMenuStrip = menu;
        _tray.MouseClick += (s, e) =>
        {
            if (e.Button == WinForms.MouseButtons.Left) ShowSettings();
        };
    }
}
