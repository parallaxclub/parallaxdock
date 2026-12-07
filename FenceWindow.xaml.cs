using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shell;
using System.Windows.Threading;
using Microsoft.Win32;

namespace ParallaxDock;

public partial class FenceWindow : Window
{
    private const double TitleHeight = 28;

    private Brush _titleFg = Brushes.White;
    private Brush _tabActiveBg = new SolidColorBrush(Color.FromArgb(0x50, 255, 255, 255));
    private bool _applyingRoll;
    private bool _rollAnimating;

    private readonly FenceConfig _cfg;
    private readonly BlurMode _blurMode;
    private readonly ObservableCollection<FenceItem> _items = new();
    private readonly DispatcherTimer _reloadTimer;
    private FileSystemWatcher? _watcher;

    private Point _dragStart;
    private FenceItem? _dragItem;
    private bool _loaded;
    private bool _renaming;
    private bool _closing;
    private double _innerRadius = 7;
    private int _iconPx = 32;       // размер значков, который сейчас нужен
    private int _listIconPx = 32;   // размер значков, с которым собран текущий список
    private DateTime _placingUntil = DateTime.MinValue;
    private TabConfig? _renameTarget;

    public FenceConfig Config => _cfg;
    public IntPtr Handle => new WindowInteropHelper(this).Handle;
    public double TitleHeightPx => TitleHeight * VisualTreeHelper.GetDpi(this).DpiScaleY;

    private TabConfig Tab => _cfg.Current;

    public FenceWindow(FenceConfig cfg)
    {
        _cfg = cfg;
        _blurMode = ConfigStore.Config.Settings.BlurMode;

        // Свойство нужно задать до создания окна: прозрачное окно (layered) или обычное под DWM-размытие.
        AllowsTransparency = _blurMode == BlurMode.None;

        InitializeComponent();

        MouseEnter += Fence_MouseEnter;
        MouseLeave += Fence_MouseLeave;
        DragEnter += Fence_DragEnter;
        DragLeave += Fence_DragLeave;
        ConfigStore.Saving += OnConfigSaving;
        ConfigStore.Saved += OnConfigSaved;

        _iconPx = _listIconPx = Math.Clamp(cfg.IconSize, 16, 96);
        UpdateItemResources();

        if (_blurMode != BlurMode.None)
        {
            try
            {
                var chrome = WindowChrome.GetWindowChrome(this);
                if (chrome != null) chrome.GlassFrameThickness = new Thickness(-1);
            }
            catch (Exception ex)
            {
                ConfigStore.Log(ex);
            }
        }

        ConfigStore.Prepare(_cfg);

        Displays.Sanitize(_cfg); // чинит забор, «растянутый на весь экран» в настройках

        // Положение с учётом мониторов: «родной» монитор отключён — временно показываем на видимом экране.
        var pos = Displays.Resolve(_cfg);
        _placingUntil = DateTime.UtcNow.AddMilliseconds(1500);
        Left = pos.X;
        Top = pos.Y;
        if (string.IsNullOrEmpty(_cfg.Monitor)) Displays.StoreHome(_cfg, pos.X, pos.Y, _cfg.Width);
        Width = _cfg.Width;
        Height = _cfg.Height;

        ItemsList.ItemsSource = _items;

        _reloadTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        _reloadTimer.Tick += (s, e) =>
        {
            _reloadTimer.Stop();
            Reload();
        };

        UpdateTitleArea();
        if (_cfg.RolledUp) SetRolledUp(true);

        StartWatcher();
        Reload();
    }

    // =====================================================================
    //  Окно: инициализация, прозрачность, «уровень рабочего стола», привязка
    // =====================================================================

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);

        IntPtr hwnd = Handle;
        var source = HwndSource.FromHwnd(hwnd);
        if (source?.CompositionTarget != null)
            source.CompositionTarget.BackgroundColor = Colors.Transparent;
        source?.AddHook(WndProc);

        GlobalMouse.Start();
        GlobalMouse.ButtonDown += OnGlobalMouseDown;

        NativeMethods.MakeToolWindow(hwnd);
        NativeMethods.DisableMaximize(hwnd);

        if (_blurMode != BlurMode.None)
        {
            NativeMethods.RoundCorners(hwnd);
            NativeMethods.ApplyBackdrop(hwnd, _blurMode);
        }

        ApplyAppearance();
        _loaded = true;
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == NativeMethods.WM_WINDOWPOSCHANGING)
        {
            NativeMethods.ForceBottom(lParam);
        }
        else if (msg == NativeMethods.WM_SYSCOMMAND && (wParam.ToInt64() & 0xFFF0) == NativeMethods.SC_MAXIMIZE)
        {
            handled = true; // забор нельзя развернуть на весь экран
            return IntPtr.Zero;
        }
        else if (msg == 0x0231) // WM_ENTERSIZEMOVE
        {
            _sizeMoving = true;
        }
        else if (msg == 0x0232) // WM_EXITSIZEMOVE
        {
            _sizeMoving = false;
            if (_hoverOpened) StartHover(false, 600);
        }
        else if (msg == NativeMethods.WM_MOVING)
        {
            var s = ConfigStore.Config.Settings;
            if ((s.SnapToEdges || s.GridSize > 0) && !NativeMethods.IsAltDown())
            {
                var others = ((App)Application.Current).GetOtherRects(this);
                if (NativeMethods.SnapMoving(lParam, others, s.SnapToEdges, s.GridSize))
                {
                    handled = true;
                    return new IntPtr(1);
                }
            }
        }
        return IntPtr.Zero;
    }

    private static SolidColorBrush MakeBrush(string hex, double opacity, Color fallback)
    {
        Color c = fallback;
        try { c = (Color)ColorConverter.ConvertFromString(hex); }
        catch { /* оставляем запасной цвет */ }

        byte alpha = (byte)Math.Round(Math.Clamp(opacity, 0.02, 1.0) * 255);
        var brush = new SolidColorBrush(Color.FromArgb(alpha, c.R, c.G, c.B));
        brush.Freeze();
        return brush;
    }

    /// <summary>Применяет цвет и прозрачность: отдельно фон забора и отдельно заголовок.</summary>
    private void ApplyAppearance()
    {
        BodyBg.Background = MakeBrush(_cfg.TintColor, _cfg.Opacity, Colors.Black);
        TitleBar.Background = MakeBrush(_cfg.TitleColor, _cfg.TitleOpacity, Colors.White);

        // Читаемость: на светлом и плотном заголовке текст делаем тёмным.
        Color titleColor = Colors.White;
        try { titleColor = (Color)ColorConverter.ConvertFromString(_cfg.TitleColor); }
        catch { /* белый */ }

        double luminance = 0.2126 * titleColor.R + 0.7152 * titleColor.G + 0.0722 * titleColor.B;
        bool darkText = _cfg.TitleOpacity > 0.55 && luminance > 150;

        _titleFg = darkText ? new SolidColorBrush(Color.FromRgb(0x15, 0x15, 0x15)) : Brushes.White;
        _tabActiveBg = new SolidColorBrush(darkText
            ? Color.FromArgb(0x40, 0, 0, 0)
            : Color.FromArgb(0x50, 255, 255, 255));

        // Форма: скругление углов и рамка. В режимах размытия углы задаёт сама Windows.
        double radius = _blurMode == BlurMode.None ? Math.Clamp(_cfg.CornerRadius, 0, 24) : 8;
        double border = _cfg.ShowBorder ? 1 : 0;
        RootBorder.BorderThickness = new Thickness(border);
        RootBorder.CornerRadius = new CornerRadius(radius);
        _innerRadius = Math.Max(0, radius - border);
        ApplyShape();

        double inset = Math.Min(radius / 3, 8);
        ItemsList.Margin = new Thickness(inset, 2, inset, inset);

        // Значки: размер и подписи.
        int px = Math.Clamp(_cfg.IconSize, 16, 96);
        if (px != _iconPx)
        {
            _iconPx = px;
            ScheduleReload();
        }
        UpdateItemResources();

        if (!_renaming) UpdateTitleArea();

        // Наведение выключили, пока забор раскрыт им: пусть остаётся раскрытым.
        if (!_cfg.OpenOnHover && _hoverOpened)
        {
            _hoverOpened = false;
            _hoverTimer?.Stop();
        }
    }

    /// <summary>Скругление заголовка и фона зависит от того, свёрнут ли забор.</summary>
    private void ApplyShape()
    {
        double r = _innerRadius;
        BodyBg.CornerRadius = new CornerRadius(0, 0, r, r);
        TitleBar.CornerRadius = _cfg.RolledUp ? new CornerRadius(r) : new CornerRadius(r, r, 0, 0);
    }

    /// <summary>Размеры и видимость подписей берутся шаблоном значков из ресурсов окна.</summary>
    private void UpdateItemResources()
    {
        int px = Math.Clamp(_cfg.IconSize, 16, 96);
        Resources["ItemIconSize"] = (double)px;
        Resources["ItemWidth"] = _cfg.ShowNames ? Math.Max(72.0, px + 36.0) : px + 18.0;
        Resources["NameVisibility"] = _cfg.ShowNames ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>Оформление забора поменяли снаружи (например, «применить ко всем»).</summary>
    public void RefreshLook() => ApplyAppearance();

    private void Window_LocationChanged(object? sender, EventArgs e)
    {
        // Программные перестановки (смена мониторов) не должны затирать «родное» положение.
        if (!_loaded || DateTime.UtcNow < _placingUntil) return;

        _cfg.Left = Left;
        _cfg.Top = Top;
        Displays.StoreHome(_cfg, Left, Top, ActualWidth);
        ConfigStore.ScheduleSave();
    }

    private void Window_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        // В развёрнутом/свёрнутом состоянии размер забором не считается — иначе он запомнится «на весь экран».
        if (!_loaded || WindowState != WindowState.Normal) return;
        _cfg.Width = ActualWidth;
        if (!_cfg.RolledUp && !_applyingRoll) _cfg.Height = ActualHeight;
        ConfigStore.ScheduleSave();
    }

    private void Window_StateChanged(object? sender, EventArgs e)
    {
        if (_closing || WindowState == WindowState.Normal) return;

        // Свернули (Win+D) или Windows развернула забор на весь экран (Aero Snap) — возвращаем как было.
        Dispatcher.BeginInvoke(new Action(() =>
        {
            if (_closing) return;
            WindowState = WindowState.Normal;
            NativeMethods.SendToBottom(Handle);
        }));
    }

    /// <summary>Изменились мониторы: ставим забор туда, где ему сейчас положено быть.</summary>
    public void Reposition()
    {
        if (_closing) return;

        var p = Displays.Resolve(_cfg);
        if (Math.Abs(p.X - Left) < 1 && Math.Abs(p.Y - Top) < 1) return;

        _placingUntil = DateTime.UtcNow.AddMilliseconds(1500);
        Left = p.X;
        Top = p.Y;
    }

    /// <summary>Перенос по команде пользователя: новое положение становится «родным».</summary>
    public void MoveTo(double left, double top)
    {
        _placingUntil = DateTime.MinValue;
        Left = left;
        Top = top;
    }

    /// <summary>Win+D: если Windows свернула/спрятала окно — возвращаем его (вызывает общий таймер приложения).</summary>
    public void EnsureVisible()
    {
        if (_closing || !_loaded || !App.FencesVisible || _cfg.Hidden || !IsVisible) return;

        IntPtr h = Handle;
        if (NativeMethods.IsIconic(h))
            NativeMethods.ShowWindow(h, 9 /* SW_RESTORE */);
        else if (!NativeMethods.IsWindowVisible(h))
            NativeMethods.ShowWindow(h, 4 /* SW_SHOWNOACTIVATE */);
    }

    private void Window_Deactivated(object? sender, EventArgs e)
    {
        if (!App.PeekActive) return;

        // Peek заканчивается, когда фокус ушёл из заборов в другое окно.
        Dispatcher.BeginInvoke(new Action(() =>
        {
            var app = (App)Application.Current;
            if (!app.IsFenceWindowHandle(NativeMethods.GetForegroundWindow()))
                app.EndPeek();
        }), DispatcherPriority.Background);
    }

    public void SetPeek(bool on)
    {
        if (on)
        {
            Topmost = true;
        }
        else
        {
            Topmost = false;
            NativeMethods.SendToBottom(Handle);
        }
    }

    // =====================================================================
    //  Открытие наведением («Оформление» → «Открывать наведением»)
    // =====================================================================

    private DispatcherTimer? _hoverTimer;
    private bool _hoverOpened;    // забор сейчас раскрыт наведением (в настройках он остаётся свёрнутым)
    private bool _hoverCall;      // раскрытие/сворачивание идёт от самого наведения, а не от пользователя
    private bool _hoverWantOpen;  // что ждёт таймер: открыть (true) или закрыть (false)
    private bool _dragOver;       // над забором тащат файлы
    private bool _dragging;       // файл тащат из этого забора
    private bool _menuOpen;       // открыто контекстное меню
    private bool _sizeMoving;     // забор двигают или растягивают
    private bool _rolledPatched;  // на время записи конфига подставили «свёрнут»

    private bool PointerHere => IsMouseOver || _dragOver;

    // «Сразу» — почти мгновенно; «с задержкой» — курсор должен задержаться, а закрытие чуть позже.
    private int HoverOpenMs => _cfg.HoverCareful ? 600 : 20;
    private int HoverCloseMs => _cfg.HoverCareful ? 800 : 300;

    private void StartHover(bool open, int ms)
    {
        _hoverWantOpen = open;
        if (_hoverTimer == null)
        {
            var t = new DispatcherTimer();
            t.Tick += (s, e) =>
            {
                t.Stop();
                HoverTick();
            };
            _hoverTimer = t;
        }

        _hoverTimer.Stop();
        _hoverTimer.Interval = TimeSpan.FromMilliseconds(ms);
        _hoverTimer.Start();
    }

    private void HoverTick()
    {
        if (_closing || !_loaded) return;

        // Прошлая анимация ещё идёт — подождём и повторим.
        if (_rollAnimating)
        {
            StartHover(_hoverWantOpen, 120);
            return;
        }

        if (_hoverWantOpen)
        {
            if (!_cfg.OpenOnHover || !_cfg.RolledUp || _renaming || !PointerHere) return;

            _hoverCall = true;
            try { SetRolledUp(false, true); }
            finally { _hoverCall = false; }
            _hoverOpened = true;
            return;
        }

        if (!_hoverOpened) return;
        if (PointerHere) return; // курсор вернулся: закроем, когда он уйдёт снова

        bool busy = _dragging || _menuOpen || _renaming || _sizeMoving ||
                    System.Windows.Interop.ComponentDispatcher.IsThreadModal;
        if (busy)
        {
            StartHover(false, 600); // забор чем-то занят — проверим позже
            return;
        }

        _hoverCall = true;
        try { SetRolledUp(true, true); }
        finally { _hoverCall = false; }
        _hoverOpened = false;
    }

    private void Fence_MouseEnter(object sender, MouseEventArgs e)
    {
        if (_closing || !_cfg.OpenOnHover) return;

        if (_hoverOpened) _hoverTimer?.Stop();          // курсор вернулся — закрытие отменяем
        else if (_cfg.RolledUp) StartHover(true, HoverOpenMs);  // в режиме «с задержкой» курсор должен задержаться
    }

    private void Fence_MouseLeave(object sender, MouseEventArgs e)
    {
        if (_closing) return;

        if (_hoverOpened) StartHover(false, HoverCloseMs);
        else if (_hoverWantOpen) _hoverTimer?.Stop();   // курсор лишь задел забор — не открываем
    }

    private void Fence_DragEnter(object sender, DragEventArgs e)
    {
        _dragOver = true;
        if (_closing || !_cfg.OpenOnHover) return;

        if (_hoverOpened) _hoverTimer?.Stop();
        else if (_cfg.RolledUp) StartHover(true, 200);  // файл над свёрнутым забором — раскрываем, чтобы было куда бросить
    }

    private void Fence_DragLeave(object sender, DragEventArgs e)
    {
        _dragOver = false;
        if (_closing) return;

        if (_hoverOpened) StartHover(false, HoverCloseMs);
        else if (_hoverWantOpen) _hoverTimer?.Stop();
    }

    /// <summary>
    /// Забор, раскрытый наведением, в файле настроек остаётся свёрнутым
    /// (иначе после выключения ПК он открылся бы насовсем).
    /// </summary>
    private void OnConfigSaving()
    {
        try
        {
            if (_hoverOpened && !_cfg.RolledUp)
            {
                _cfg.RolledUp = true;
                _rolledPatched = true;
            }
        }
        catch { /* не критично */ }
    }

    private void OnConfigSaved()
    {
        try
        {
            if (_rolledPatched)
            {
                _cfg.RolledUp = false;
                _rolledPatched = false;
            }
        }
        catch { /* не критично */ }
    }

    // =====================================================================
    //  Заголовок и вкладки
    // =====================================================================

    private void TitleBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (_renaming) return;

        var tab = TabFrom(e.OriginalSource as DependencyObject);
        if (tab != null) SwitchTab(_cfg.Tabs.IndexOf(tab));

        if (e.ClickCount == 2)
        {
            if (_hoverOpened)
            {
                // Забор раскрыт наведением: двойной клик «закрепляет» его раскрытым.
                _hoverOpened = false;
                _hoverTimer?.Stop();
            }
            else
            {
                SetRolledUp(!_cfg.RolledUp, true);
            }
            e.Handled = true;
            return;
        }

        double left0 = Left, top0 = Top;
        try { DragMove(); }
        catch (InvalidOperationException) { /* кнопку уже отпустили */ }

        // Отпустили заголовок над заголовком другого забора — склеиваем во вкладки.
        if (Math.Abs(Left - left0) > 3 || Math.Abs(Top - top0) > 3)
        {
            if (NativeMethods.GetCursorPos(out var pt))
            {
                int x = pt.X, y = pt.Y;
                Dispatcher.BeginInvoke(new Action(() => ((App)Application.Current).TryMergeAt(this, x, y)));
            }
        }
    }

    private static TabConfig? TabFrom(DependencyObject? d)
    {
        while (d != null)
        {
            if (d is Border b && b.Tag is TabConfig t) return t;
            d = d is Visual ? VisualTreeHelper.GetParent(d) : LogicalTreeHelper.GetParent(d);
        }
        return null;
    }

    /// <summary>Перерисовывает заголовок: одно имя (одна вкладка) или полоску вкладок.</summary>
    private void UpdateTitleArea()
    {
        bool multi = _cfg.Tabs.Count > 1;

        TitleText.Text = Tab.Title;
        TitleText.Foreground = _titleFg;
        TitleText.Visibility = multi ? Visibility.Collapsed : Visibility.Visible;
        TabsPanel.Visibility = multi ? Visibility.Visible : Visibility.Collapsed;
        TabsPanel.Children.Clear();

        if (!multi) return;

        for (int i = 0; i < _cfg.Tabs.Count; i++)
        {
            var t = _cfg.Tabs[i];
            bool active = i == _cfg.ActiveTab;

            var label = new TextBlock
            {
                Text = t.Title,
                Foreground = _titleFg,
                FontSize = 12,
                FontWeight = active ? FontWeights.SemiBold : FontWeights.Normal,
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis,
                MaxWidth = 140,
                Margin = new Thickness(10, 0, 10, 0)
            };

            var tabBorder = new Border
            {
                Child = label,
                Tag = t,
                Height = 24,
                Background = active ? _tabActiveBg : Brushes.Transparent,
                CornerRadius = new CornerRadius(5, 5, 0, 0),
                Margin = new Thickness(0, 0, 2, 0)
            };

            TabsPanel.Children.Add(tabBorder);
        }
    }

    private void SwitchTab(int index)
    {
        if (index < 0 || index >= _cfg.Tabs.Count || index == _cfg.ActiveTab) return;

        _cfg.ActiveTab = index;
        UpdateTitleArea();
        StartWatcher();
        Reload();
        ConfigStore.ScheduleSave();
    }

    private void AddTab()
    {
        var tab = new TabConfig { Title = "Вкладка " + (_cfg.Tabs.Count + 1) };
        tab.EnsureFolder();
        _cfg.Tabs.Add(tab);
        _cfg.ActiveTab = _cfg.Tabs.Count - 1;

        UpdateTitleArea();
        StartWatcher();
        Reload();
        ConfigStore.ScheduleSave();
    }

    /// <summary>Вызывается приложением после того, как вкладки добавили/убрали снаружи.</summary>
    public void AfterTabsChanged()
    {
        if (_cfg.ActiveTab >= _cfg.Tabs.Count) _cfg.ActiveTab = 0;
        UpdateTitleArea();
        StartWatcher();
        Reload();
        ConfigStore.ScheduleSave();
    }

    /// <summary>Забираем все вкладки другого забора (перетащили его заголовок на наш).</summary>
    public void AdoptTabs(FenceWindow source)
    {
        int first = _cfg.Tabs.Count;
        _cfg.Tabs.AddRange(source.Config.Tabs);
        _cfg.ActiveTab = first;

        UpdateTitleArea();
        StartWatcher();
        Reload();
        ConfigStore.ScheduleSave();
    }

    public void ApplyLayout(FenceLayout layout)
    {
        _cfg.Width = layout.Width;
        _cfg.Height = layout.Height;

        Left = layout.Left;
        Top = layout.Top;
        Width = layout.Width;

        SetRolledUp(layout.RolledUp);
        if (!layout.RolledUp) Height = layout.Height;

        ConfigStore.ScheduleSave();
    }

    private void SetRolledUp(bool rolled, bool animate = false)
    {
        if (_rollAnimating) return;
        if (!_hoverCall) _hoverOpened = false; // любое ручное действие отменяет «раскрыт наведением»

        // Раскрытую высоту запоминаем ДО любых изменений размера: пока окно перестраивается,
        // оно на миг сжимается до минимума, и это значение нельзя принимать за настоящий размер.
        double expandedHeight = Math.Max(_cfg.Height, 80);
        bool useAnimation = animate && _loaded && IsVisible && ConfigStore.Config.Settings.Animations;

        _applyingRoll = true;
        _cfg.RolledUp = rolled;

        if (useAnimation)
        {
            double from = ActualHeight;

            if (rolled)
            {
                MinHeight = TitleHeight;
                MaxHeight = double.PositiveInfinity;
                AnimateHeight(from, TitleHeight, expandedHeight, () =>
                {
                    ItemsList.Visibility = Visibility.Collapsed;
                    BodyBg.Visibility = Visibility.Collapsed;
                    ApplyShape();
                    MaxHeight = TitleHeight;
                    Height = TitleHeight;
                });
            }
            else
            {
                ApplyShape();
                ItemsList.Visibility = Visibility.Visible;
                BodyBg.Visibility = Visibility.Visible;
                MaxHeight = double.PositiveInfinity;
                MinHeight = TitleHeight;
                AnimateHeight(from, expandedHeight, expandedHeight, () =>
                {
                    MinHeight = 80;
                    Height = expandedHeight;
                });
            }
            return;
        }

        SuspendScrollBar();
        try
        {
            if (rolled)
            {
                ItemsList.Visibility = Visibility.Collapsed;
                BodyBg.Visibility = Visibility.Collapsed;
                ApplyShape();
                MinHeight = TitleHeight;
                MaxHeight = TitleHeight;
                Height = TitleHeight;
            }
            else
            {
                ApplyShape();
                MaxHeight = double.PositiveInfinity;
                MinHeight = 80;
                Height = expandedHeight;
                ItemsList.Visibility = Visibility.Visible;
                BodyBg.Visibility = Visibility.Visible;
            }
        }
        finally
        {
            _applyingRoll = false;
            ResumeScrollBar();
        }

        _cfg.Height = expandedHeight;
        if (_loaded) ConfigStore.ScheduleSave();
    }

    /// <summary>Пока высота забора меняется, полосу прокрутки прячем: иначе она мелькает при открытии и закрытии.</summary>
    private void SuspendScrollBar() =>
        ItemsList.SetValue(ScrollViewer.VerticalScrollBarVisibilityProperty, ScrollBarVisibility.Disabled);

    private void ResumeScrollBar() =>
        Dispatcher.BeginInvoke(new Action(() =>
        {
            if (!_closing)
                ItemsList.SetValue(ScrollViewer.VerticalScrollBarVisibilityProperty, ScrollBarVisibility.Auto);
        }), DispatcherPriority.Background);

    private void AnimateHeight(double from, double to, double expandedHeight, Action onDone)
    {
        _rollAnimating = true;
        SuspendScrollBar();

        var animation = new DoubleAnimation(from, to, TimeSpan.FromMilliseconds(200))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseInOut }
        };
        animation.Completed += (s, e) =>
        {
            onDone();                          // итоговые значения ставим, пока анимация ещё держит высоту
            BeginAnimation(HeightProperty, null); // и только потом снимаем анимацию — без мерцания

            _rollAnimating = false;
            _applyingRoll = false;
            _cfg.Height = expandedHeight;
            ConfigStore.ScheduleSave();
            ResumeScrollBar();
        };

        BeginAnimation(HeightProperty, animation);
    }

    // =====================================================================
    //  Анимации появления / скрытия / «найти»
    // =====================================================================

    public void PlayOpenAnimation()
    {
        if (!ConfigStore.Config.Settings.Animations) return;

        var scale = new ScaleTransform(0.94, 0.94);
        var move = new TranslateTransform(0, 10);
        var group = new TransformGroup();
        group.Children.Add(scale);
        group.Children.Add(move);

        RootBorder.RenderTransformOrigin = new Point(0.5, 0.5);
        RootBorder.RenderTransform = group;

        var duration = TimeSpan.FromMilliseconds(260);
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };

        var fade = new DoubleAnimation(0, 1, duration) { EasingFunction = ease };
        fade.Completed += (s, e) =>
        {
            RootBorder.BeginAnimation(OpacityProperty, null);
            RootBorder.Opacity = 1;
            RootBorder.RenderTransform = Transform.Identity;
        };

        RootBorder.BeginAnimation(OpacityProperty, fade);
        scale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(0.94, 1, duration) { EasingFunction = ease });
        scale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(0.94, 1, duration) { EasingFunction = ease });
        move.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(10, 0, duration) { EasingFunction = ease });
    }

    public void ShowAnimated()
    {
        if (IsVisible) return;
        Show();
        PlayOpenAnimation();
    }

    public void HideAnimated()
    {
        if (!IsVisible) return;

        if (!ConfigStore.Config.Settings.Animations)
        {
            Hide();
            return;
        }

        var fade = new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(160));
        fade.Completed += (s, e) =>
        {
            Hide();
            RootBorder.BeginAnimation(OpacityProperty, null);
            RootBorder.Opacity = 1;
        };
        RootBorder.BeginAnimation(OpacityProperty, fade);
    }

    /// <summary>Поднимает забор над окнами и подсвечивает рамку (кнопка «Найти» в настройках).</summary>
    public void Locate()
    {
        if (!IsVisible)
        {
            _cfg.Hidden = false;
            ConfigStore.ScheduleSave();
            ShowAnimated();
        }

        bool raise = !App.PeekActive;
        if (raise)
        {
            NativeMethods.AllowZOrder = true;
            Topmost = true;
        }

        var accent = new SolidColorBrush(Color.FromRgb(0x4C, 0xA8, 0xFF));
        RootBorder.BorderBrush = accent;
        RootBorder.BorderThickness = new Thickness(2);
        accent.BeginAnimation(SolidColorBrush.ColorProperty,
            new ColorAnimation(Color.FromRgb(0x4C, 0xA8, 0xFF), Color.FromArgb(0x30, 255, 255, 255),
                TimeSpan.FromMilliseconds(1800)));

        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1900) };
        timer.Tick += (s, e) =>
        {
            timer.Stop();
            RootBorder.BorderBrush = new SolidColorBrush(Color.FromArgb(0x30, 255, 255, 255));
            RootBorder.BorderThickness = new Thickness(1);

            if (raise && !App.PeekActive)
            {
                Topmost = false;
                NativeMethods.SendToBottom(Handle);
                NativeMethods.AllowZOrder = false;
            }
        };
        timer.Start();
    }

    // =====================================================================
    //  Переименование (заголовка или вкладки)
    // =====================================================================

    private void StartRename(TabConfig tab)
    {
        _renaming = true;
        _renameTarget = tab;

        TitleText.Visibility = Visibility.Collapsed;
        TabsPanel.Visibility = Visibility.Collapsed;
        TitleEdit.Text = tab.Title;
        TitleEdit.Visibility = Visibility.Visible;

        Dispatcher.BeginInvoke(new Action(() =>
        {
            TitleEdit.Focus();
            TitleEdit.SelectAll();
        }), DispatcherPriority.Input);
    }

    private void EndRename(bool commit)
    {
        if (!_renaming) return;
        _renaming = false;
        if (_hoverOpened) StartHover(false, 600);

        if (commit && _renameTarget != null)
        {
            string text = TitleEdit.Text.Trim();
            if (text.Length > 0)
            {
                _renameTarget.Title = text;
                ConfigStore.ScheduleSave();
            }
        }

        _renameTarget = null;
        TitleEdit.Visibility = Visibility.Collapsed;
        UpdateTitleArea();
    }

    private void TitleEdit_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) { EndRename(true); e.Handled = true; }
        else if (e.Key == Key.Escape) { EndRename(false); e.Handled = true; }
    }

    private void TitleEdit_LostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        EndRename(true);
    }

    // =====================================================================
    //  Содержимое: папка, список файлов, слежение за изменениями
    // =====================================================================

    private void StartWatcher()
    {
        _watcher?.Dispose();
        _watcher = null;

        string folder = Tab.FolderPath;
        if (!Directory.Exists(folder)) return;

        try
        {
            _watcher = new FileSystemWatcher(folder)
            {
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName,
                EnableRaisingEvents = true
            };
            FileSystemEventHandler handler = (s, e) => ScheduleReload();
            _watcher.Created += handler;
            _watcher.Deleted += handler;
            _watcher.Renamed += (s, e) => ScheduleReload();
        }
        catch (Exception ex)
        {
            ConfigStore.Log(ex);
        }
    }

    private void ScheduleReload()
    {
        if (_closing) return;
        Dispatcher.BeginInvoke(new Action(() =>
        {
            _reloadTimer.Stop();
            _reloadTimer.Start();
        }));
    }

    private void Reload()
    {
        var list = new List<FenceItem>();
        string folder = Tab.FolderPath;

        try
        {
            if (Directory.Exists(folder))
            {
                foreach (var path in Directory.EnumerateFileSystemEntries(folder))
                {
                    try
                    {
                        var attr = File.GetAttributes(path);
                        if ((attr & (FileAttributes.Hidden | FileAttributes.System)) != 0) continue;
                        bool isDir = (attr & FileAttributes.Directory) != 0;
                        list.Add(new FenceItem(path, isDir, _iconPx));
                    }
                    catch (Exception ex)
                    {
                        ConfigStore.Log(ex);
                    }
                }
            }
        }
        catch (Exception ex)
        {
            ConfigStore.Log(ex);
        }

        list.Sort((a, b) =>
        {
            if (a.IsDirectory != b.IsDirectory) return a.IsDirectory ? -1 : 1;
            return string.Compare(a.Name, b.Name, StringComparison.CurrentCultureIgnoreCase);
        });

        // Ничего не изменилось — не трогаем интерфейс (меньше нагрузки).
        if (_listIconPx == _iconPx && _items.Count == list.Count &&
            _items.Select(i => i.Path).SequenceEqual(list.Select(i => i.Path)))
            return;

        _listIconPx = _iconPx;
        _items.Clear();
        foreach (var item in list) _items.Add(item);
    }

    private static FenceItem? ItemFrom(DependencyObject? d)
    {
        while (d != null)
        {
            if (d is ListBoxItem lbi) return lbi.DataContext as FenceItem;
            d = d is Visual ? VisualTreeHelper.GetParent(d) : LogicalTreeHelper.GetParent(d);
        }
        return null;
    }

    private static void OpenPath(string path)
    {
        try
        {
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            ConfigStore.Log(ex);
            MessageBox.Show(ex.Message, "Parallax Dock");
        }
    }

    private void ItemsList_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        var item = ItemFrom(e.OriginalSource as DependencyObject);
        if (item == null) return;
        OpenPath(item.Path);
        // После запуска подсветка не должна «залипать».
        Dispatcher.BeginInvoke(new Action(() => ItemsList.UnselectAll()), DispatcherPriority.Background);
    }

    // =====================================================================
    //  Drag & Drop: внутрь забора (в том числе на заголовок вкладки) и наружу
    // =====================================================================

    private void Window_DragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Move : DragDropEffects.None;
        e.Handled = true;
    }

    private void Window_Drop(object sender, DragEventArgs e)
    {
        _dragOver = false;
        if (!e.Data.GetDataPresent(DataFormats.FileDrop)) return;

        // Если уронили на заголовок вкладки — файл идёт в неё, иначе в активную.
        var target = Tab;
        var tabUnderCursor = TabFrom(InputHitTest(e.GetPosition(this)) as DependencyObject);
        if (tabUnderCursor != null) target = tabUnderCursor;

        var files = (string[])e.Data.GetData(DataFormats.FileDrop);
        using var undoScope = UndoLog.Begin($"В «{target.Title}»: {files.Length} шт.");
        foreach (var f in files)
        {
            try
            {
                FileOps.MoveInto(f, target.FolderPath);
            }
            catch (Exception ex)
            {
                ConfigStore.Log(ex);
                MessageBox.Show(this, $"Не удалось переместить:\n{f}\n\n{ex.Message}", "Parallax Dock");
            }
        }
        e.Handled = true;
        ScheduleReload();
    }

    private void ItemsList_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        _dragStart = e.GetPosition(null);
        _dragItem = ItemFrom(e.OriginalSource as DependencyObject);

        // Клик по пустому месту забора снимает выделение (кроме полосы прокрутки).
        if (_dragItem == null && !IsOnScrollBar(e.OriginalSource as DependencyObject) &&
            (Keyboard.Modifiers & (ModifierKeys.Control | ModifierKeys.Shift)) == 0)
            ItemsList.UnselectAll();
    }

    private static bool IsOnScrollBar(DependencyObject? d)
    {
        while (d != null)
        {
            if (d is System.Windows.Controls.Primitives.ScrollBar) return true;
            d = d is Visual ? VisualTreeHelper.GetParent(d) : LogicalTreeHelper.GetParent(d);
        }
        return false;
    }

    // Забор не забирает фокус, поэтому клик по рабочему столу или другому окну
    // его не «деактивирует». Слушаем нажатия мыши глобально: клик вне забора
    // снимает выделение.
    private void ItemsList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
    }

    private void OnGlobalMouseDown(int x, int y)
    {
        if (_closing || ItemsList.SelectedItems.Count == 0) return;

        Dispatcher.BeginInvoke(new Action(() =>
        {
            if (_closing || ItemsList.SelectedItems.Count == 0) return;
            try
            {
                var p = PointFromScreen(new Point(x, y));
                bool inside = p.X >= 0 && p.Y >= 0 && p.X <= ActualWidth && p.Y <= ActualHeight;
                if (!inside) ItemsList.UnselectAll();
            }
            catch { }
        }), DispatcherPriority.Input);
    }

    private void ItemsList_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed || _dragItem == null) return;

        Vector delta = e.GetPosition(null) - _dragStart;
        if (Math.Abs(delta.X) < SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(delta.Y) < SystemParameters.MinimumVerticalDragDistance)
            return;

        var paths = ItemsList.SelectedItems.Contains(_dragItem)
            ? ItemsList.SelectedItems.Cast<FenceItem>().Select(i => i.Path).ToArray()
            : new[] { _dragItem.Path };

        _dragItem = null;
        var data = new DataObject(DataFormats.FileDrop, paths);
        _dragging = true;
        try
        {
            DragDrop.DoDragDrop(ItemsList, data, DragDropEffects.Move | DragDropEffects.Copy);
        }
        finally
        {
            _dragging = false;
            if (_hoverOpened) StartHover(false, HoverCloseMs);
        }
        ScheduleReload();
    }

    // =====================================================================
    //  Контекстные меню
    // =====================================================================

    private void Window_PreviewMouseRightButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (_renaming) return;

        var source = e.OriginalSource as DependencyObject;
        ContextMenu menu;

        var tab = TabFrom(source);
        var item = ItemFrom(source);

        if (tab != null)
        {
            SwitchTab(_cfg.Tabs.IndexOf(tab));
            menu = BuildTabMenu(tab);
        }
        else if (item != null)
        {
            if (!ItemsList.SelectedItems.Contains(item))
            {
                ItemsList.SelectedItems.Clear();
                ItemsList.SelectedItems.Add(item);
            }
            menu = BuildItemMenu(item);
        }
        else
        {
            menu = BuildFenceMenu();
        }

        menu.PlacementTarget = this;
        menu.Opened += (s, a) => _menuOpen = true;
        menu.Closed += (s, a) =>
        {
            _menuOpen = false;
            if (_hoverOpened) StartHover(false, 600);
        };
        menu.IsOpen = true;
        e.Handled = true;
    }

    private static MenuItem Mi(string header, Action action, bool isChecked = false)
    {
        var mi = new MenuItem { Header = header, IsChecked = isChecked };
        mi.Click += (s, e) => action();
        return mi;
    }

    private ContextMenu BuildItemMenu(FenceItem clicked)
    {
        var targets = ItemsList.SelectedItems.Cast<FenceItem>().ToList();
        var menu = new ContextMenu();

        menu.Items.Add(Mi("Открыть", () => OpenPath(clicked.Path)));
        menu.Items.Add(Mi("Показать в проводнике", () =>
        {
            try { Process.Start("explorer.exe", $"/select,\"{clicked.Path}\""); }
            catch (Exception ex) { ConfigStore.Log(ex); }
        }));
        menu.Items.Add(new Separator());
        menu.Items.Add(Mi("Вернуть на рабочий стол", () =>
        {
            using var undoScope = UndoLog.Begin($"На рабочий стол: {targets.Count} шт.");
            foreach (var t in targets)
            {
                try { FileOps.MoveInto(t.Path, FileOps.DesktopDir); }
                catch (Exception ex) { ConfigStore.Log(ex); MessageBox.Show(this, ex.Message, "Parallax Dock"); }
            }
            ScheduleReload();
        }));
        menu.Items.Add(Mi("Удалить в корзину", () =>
        {
            foreach (var t in targets)
            {
                try { FileOps.Recycle(t.Path); }
                catch (Exception ex) { ConfigStore.Log(ex); MessageBox.Show(this, ex.Message, "Parallax Dock"); }
            }
            ScheduleReload();
        }));

        return menu;
    }

    private ContextMenu BuildTabMenu(TabConfig tab)
    {
        var app = (App)Application.Current;
        var menu = new ContextMenu();

        menu.Items.Add(Mi("Переименовать вкладку", () => StartRename(tab)));
        menu.Items.Add(Mi("Правила автосортировки…", () => EditRules(tab)));

        if (_cfg.Tabs.Count > 1)
        {
            menu.Items.Add(new Separator());
            menu.Items.Add(Mi("Вынести в отдельный забор", () => app.DetachTab(this, tab)));
            menu.Items.Add(Mi("Удалить вкладку", () => app.DeleteTab(this, tab)));
        }

        return menu;
    }

    private ContextMenu BuildFenceMenu()
    {
        var app = (App)Application.Current;
        var menu = new ContextMenu();

        menu.Items.Add(Mi(_cfg.RolledUp ? "Развернуть" : "Свернуть", () => SetRolledUp(!_cfg.RolledUp, true)));
        menu.Items.Add(Mi("Переименовать", () => StartRename(Tab)));
        menu.Items.Add(Mi("Новая вкладка", AddTab));
        menu.Items.Add(Mi("Правила автосортировки…", () => EditRules(Tab)));

        menu.Items.Add(Mi("Оформление…", () => OpenAppearance()));

        menu.Items.Add(new Separator());
        menu.Items.Add(Mi("Показывать другую папку…", LinkToFolder));
        menu.Items.Add(Mi("Открыть папку в проводнике", () => OpenPath(Tab.FolderPath)));
        menu.Items.Add(new Separator());
        menu.Items.Add(Mi("Новый забор", app.CreateFence));
        menu.Items.Add(Mi(_cfg.Tabs.Count > 1 ? "Удалить забор (со всеми вкладками)" : "Удалить забор",
            () => app.DeleteFence(this)));
        menu.Items.Add(new Separator());
        menu.Items.Add(Mi("Выход из Parallax Dock", app.QuitApp));

        return menu;
    }

    public void OpenAppearance(Window? owner = null)
    {
        var dlg = new AppearanceWindow(_cfg, ApplyAppearance) { Owner = owner ?? this };
        dlg.ShowDialog();
        ConfigStore.ScheduleSave();
    }

    private void EditRules(TabConfig tab)
    {
        var dlg = new RulesWindow(tab.Rules, tab.Title) { Owner = this };
        if (dlg.ShowDialog() == true)
        {
            tab.Rules = dlg.Result;
            ConfigStore.Save();
        }
    }

    private void LinkToFolder()
    {
        var tab = Tab;

        if (tab.IsInternal && Directory.Exists(tab.FolderPath) &&
            Directory.EnumerateFileSystemEntries(tab.FolderPath).Any())
        {
            MessageBox.Show(this,
                "В этой вкладке есть файлы. Сначала верни их на рабочий стол или перенеси в другой забор — " +
                "потом можно переключить вкладку на другую папку.",
                "Parallax Dock");
            return;
        }

        var dlg = new OpenFolderDialog { Title = "Выбери папку, которую будет показывать забор" };
        if (dlg.ShowDialog(this) != true) return;

        string oldPath = tab.FolderPath;
        bool wasInternal = tab.IsInternal;

        tab.FolderPath = dlg.FolderName;
        StartWatcher();
        Reload();
        ConfigStore.ScheduleSave();

        if (wasInternal)
        {
            try { Directory.Delete(oldPath); } catch { /* не пустая — оставляем */ }
        }
    }

    // =====================================================================

    public void CloseFence()
    {
        _closing = true;
        GlobalMouse.ButtonDown -= OnGlobalMouseDown;
        ConfigStore.Saving -= OnConfigSaving;
        ConfigStore.Saved -= OnConfigSaved;
        _hoverTimer?.Stop();
        _reloadTimer.Stop();
        _watcher?.Dispose();
        _watcher = null;
        Close();
    }
}
