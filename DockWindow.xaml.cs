using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace ParallaxDock;

/// <summary>
/// Док: стеклянная панель с закреплёнными ярлыками внизу экрана.
/// Лежит на «уровне рабочего стола» (как заборы) или поверх окон — по настройке.
/// </summary>
public partial class DockWindow : Window
{
    private const string DragFormat = "ParallaxDock.DockItem";

    private const double PadX = 12;       // отступ внутри панели слева и справа
    private const double PadY = 10;       // отступ внутри панели сверху и снизу
    private const double Gap = 10;        // расстояние между значками
    private const double MaxScale = 1.55; // во сколько раз растёт значок под курсором
    private const double LiftRoom = 20;   // запас сверху под «прыжок» значка при запуске

    private sealed class ItemView
    {
        public string Path = "";
        public Border Host = null!;
        public ScaleTransform Scale = null!;
        public TranslateTransform Lift = null!;
        public double Current = 1;
    }

    private readonly List<ItemView> _views = new();
    private bool _loaded, _closing, _mouseIn, _rendering;
    private ItemView? _pressed;
    private Point _pressPoint;
    private bool _dragging;

    private static DockConfig Cfg => ConfigStore.Config.Settings.Dock;
    private static bool AnimOn => ConfigStore.Config.Settings.Animations;
    private double IconPx => Math.Clamp(Cfg.IconSize, 32, 96);

    public IntPtr Handle => new WindowInteropHelper(this).Handle;

    public DockWindow()
    {
        InitializeComponent();

        AppTheme.Changed += OnThemeChanged;
        Closed += (s, e) => AppTheme.Changed -= OnThemeChanged;

        Rebuild();
    }

    private void OnThemeChanged() => Dispatcher.BeginInvoke(new Action(() =>
    {
        if (_closing) return;
        ApplyLook();
    }));

    // =====================================================================
    //  Окно: прозрачность, «уровень рабочего стола», видимость
    // =====================================================================

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);

        var source = HwndSource.FromHwnd(Handle);
        if (source?.CompositionTarget != null)
            source.CompositionTarget.BackgroundColor = Colors.Transparent;
        source?.AddHook(WndProc);

        NativeMethods.MakeNoActivateTool(Handle);
        _loaded = true;
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == NativeMethods.WM_WINDOWPOSCHANGING && !Cfg.OnTop)
            NativeMethods.ForceBottom(lParam);

        return IntPtr.Zero;
    }

    /// <summary>Win+D: если Windows свернула или спрятала док — возвращаем (вызывает общий таймер).</summary>
    public void EnsureVisible()
    {
        if (_closing || !_loaded || !IsVisible) return;

        IntPtr h = Handle;
        if (NativeMethods.IsIconic(h))
            NativeMethods.ShowWindow(h, 9 /* SW_RESTORE */);
        else if (!NativeMethods.IsWindowVisible(h))
            NativeMethods.ShowWindow(h, 4 /* SW_SHOWNOACTIVATE */);
    }

    /// <summary>Peek: на время подъёма заборов док тоже выходит наверх.</summary>
    public void SetPeek(bool on)
    {
        if (!_loaded) return;

        if (on)
        {
            Topmost = true;
        }
        else
        {
            Topmost = Cfg.OnTop;
            if (!Cfg.OnTop) NativeMethods.SendToBottom(Handle);
        }
    }

    public void ShowDock()
    {
        Opacity = AnimOn ? 0 : 1;
        Show();
        if (AnimOn) BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(220)));
    }

    public void CloseDock()
    {
        _closing = true;
        StopRendering();
        Close();
    }

    // =====================================================================
    //  Сборка значков и внешний вид
    // =====================================================================

    /// <summary>Пересобирает значки из настроек (добавили, убрали, сменили размер).</summary>
    public void Rebuild()
    {
        StopRendering();
        Row.Children.Clear();
        _views.Clear();

        double px = IconPx;
        int iconPx = px <= 40 ? 48 : 96;

        foreach (string path in Cfg.Items.ToList())
            _views.Add(MakeItem(path, px, iconPx));

        foreach (var v in _views) Row.Children.Add(v.Host);

        bool empty = _views.Count == 0;
        Row.Visibility = empty ? Visibility.Collapsed : Visibility.Visible;
        EmptyHint.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
        Panel.MinHeight = px + 2 * PadY + 2;
        Panel.MinWidth = empty ? 320 : 0;

        ApplyLook();
        LayoutWindow();
    }

    private ItemView MakeItem(string path, double px, int iconPx)
    {
        var view = new ItemView
        {
            Path = path,
            Scale = new ScaleTransform(1, 1),
            Lift = new TranslateTransform()
        };

        UIElement content;
        var src = IconProvider.Get(path, iconPx);
        if (src != null)
        {
            var img = new Image { Source = src, Stretch = Stretch.Uniform };
            RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.HighQuality);
            content = img;
        }
        else
        {
            content = new TextBlock
            {
                Text = "?",
                FontSize = px * 0.5,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
        }

        string? name;
        if (ShellItems.IsVirtual(path))
            name = ShellItems.DisplayName(path);
        else
            name = Directory.Exists(path) ? System.IO.Path.GetFileName(path.TrimEnd('\\', '/'))
                                          : System.IO.Path.GetFileNameWithoutExtension(path);
        if (string.IsNullOrEmpty(name)) name = path;

        var host = new Border
        {
            Width = px,
            Height = px,
            Margin = new Thickness(Gap / 2, 0, Gap / 2, 0),
            VerticalAlignment = VerticalAlignment.Bottom,
            Background = Brushes.Transparent,
            CornerRadius = new CornerRadius(Math.Max(6, px * 0.22)),
            Cursor = Cursors.Hand,
            LayoutTransform = view.Scale,
            RenderTransform = view.Lift,
            RenderTransformOrigin = new Point(0.5, 1),
            Child = content,
            ToolTip = name,
            Tag = view
        };
        ToolTipService.SetPlacement(host, System.Windows.Controls.Primitives.PlacementMode.Top);
        ToolTipService.SetInitialShowDelay(host, 350);

        host.MouseLeftButtonDown += Item_Down;
        host.MouseMove += Item_Move;
        host.MouseLeftButtonUp += Item_Up;
        host.ContextMenu = BuildItemMenu(view);

        host.MouseEnter += (s, e) =>
        {
            if (!Cfg.Magnify) host.SetResourceReference(Border.BackgroundProperty, "ControlHoverBrush");
        };
        host.MouseLeave += (s, e) => host.Background = Brushes.Transparent;

        view.Host = host;
        return view;
    }

    /// <summary>Перекрашивает панель (прозрачность, скругление) без пересборки значков.</summary>
    public void RefreshLook()
    {
        if (!_closing) ApplyLook();
    }

    /// <summary>Стеклянный фон и рамка панели: цвета берутся из схемы приложения.</summary>
    private void ApplyLook()
    {
        double a = Math.Clamp(Cfg.Opacity, 20, 100) / 100.0;

        AppTheme.ToHsv(AppTheme.Accent, out double h, out double s, out _);
        double tint = Math.Clamp(s * 0.55, 0, 0.5);

        var top = AppTheme.FromHsv(h, tint, 0.24, (byte)Math.Round(a * 0.85 * 255));
        var bottom = AppTheme.FromHsv(h, tint, 0.11, (byte)Math.Round(a * 255));
        Panel.Background = new LinearGradientBrush(top, bottom, 90);

        var acc = AppTheme.Accent;
        Panel.BorderBrush = new LinearGradientBrush(
            Color.FromArgb(0x80, acc.R, acc.G, acc.B),
            Color.FromArgb(0x30, acc.R, acc.G, acc.B), 90);

        double maxRadius = (IconPx + 2 * PadY) / 2;
        Panel.CornerRadius = new CornerRadius(Math.Clamp(Cfg.CornerRadius, 0, 36) * Math.Min(1, maxRadius / 28));

        Topmost = Cfg.OnTop || App.PeekActive;
    }

    /// <summary>Размер окна с запасом под увеличение значков и положение у нижнего края монитора.</summary>
    public void LayoutWindow()
    {
        if (_closing) return;

        double px = IconPx;
        int n = _views.Count;

        double baseWidth = n == 0 ? 320 : 2 * (1 + PadX) + n * (px + Gap);
        double bulgeW = Cfg.Magnify ? px * (MaxScale - 1) * 3.2 + 24 : 24;
        double bulgeH = Cfg.Magnify ? px * (MaxScale - 1) : 0;

        var wa = TargetMonitor().WorkArea;

        Width = Math.Min(baseWidth + bulgeW, wa.Width);
        Height = px + 2 * PadY + 2 + bulgeH + LiftRoom;

        Left = wa.Left + (wa.Width - Width) / 2;
        Top = wa.Bottom - Height - 4;
    }

    /// <summary>Вызывается при смене мониторов и в настройках: ставит док на выбранный экран.</summary>
    public void Reposition() => LayoutWindow();

    private static MonitorInfo TargetMonitor()
    {
        var mons = Displays.Current();
        return mons.FirstOrDefault(m => m.Key == Cfg.Monitor) ?? Displays.Primary(mons);
    }

    // =====================================================================
    //  Увеличение значков при наведении (как на macOS)
    // =====================================================================

    private double BaseWidth() => 2 * (1 + PadX) + _views.Count * (IconPx + Gap);

    private double[] _targets = Array.Empty<double>();

    private void UpdateTargets()
    {
        if (_targets.Length != _views.Count) _targets = new double[_views.Count];

        double px = IconPx;
        double baseLeft = (ActualWidth - BaseWidth()) / 2;
        double mx = Mouse.GetPosition(this).X - baseLeft;
        double sigma = (px + Gap) * 0.95;

        for (int i = 0; i < _views.Count; i++)
        {
            double center = 1 + PadX + i * (px + Gap) + Gap / 2 + px / 2;
            double d = mx - center;
            _targets[i] = 1 + (MaxScale - 1) * Math.Exp(-(d * d) / (2 * sigma * sigma));
        }
    }

    private void Panel_MouseEnter(object sender, MouseEventArgs e)
    {
        _mouseIn = true;
        if (Cfg.Magnify) StartRendering();
    }

    private void Panel_MouseMove(object sender, MouseEventArgs e)
    {
        if (!Cfg.Magnify || _dragging) return;
        _mouseIn = true;
        UpdateTargets();
        StartRendering();
    }

    private void Panel_MouseLeave(object sender, MouseEventArgs e)
    {
        _mouseIn = false;
        if (_views.Any(v => Math.Abs(v.Current - 1) > 0.002)) StartRendering();
    }

    private void StartRendering()
    {
        if (_rendering) return;
        _rendering = true;
        CompositionTarget.Rendering += OnRender;
    }

    private void StopRendering()
    {
        if (!_rendering) return;
        _rendering = false;
        CompositionTarget.Rendering -= OnRender;
    }

    /// <summary>Плавно подтягивает размеры значков к целевым; когда всё улеглось — отписывается (нет лишней нагрузки).</summary>
    private void OnRender(object? sender, EventArgs e)
    {
        bool moving = false;

        for (int i = 0; i < _views.Count; i++)
        {
            var v = _views[i];
            double target = _mouseIn && Cfg.Magnify && i < _targets.Length ? _targets[i] : 1;
            double d = target - v.Current;

            if (Math.Abs(d) > 0.002)
            {
                v.Current += d * 0.32;
                moving = true;
            }
            else
            {
                v.Current = target;
            }

            v.Scale.ScaleX = v.Scale.ScaleY = v.Current;
        }

        if (!moving && !_mouseIn) StopRendering();
    }

    // =====================================================================
    //  Запуск, перетаскивание, меню
    // =====================================================================

    private void Item_Down(object sender, MouseButtonEventArgs e)
    {
        _pressed = (sender as FrameworkElement)?.Tag as ItemView;
        _pressPoint = e.GetPosition(this);
        _dragging = false;
    }

    private void Item_Move(object sender, MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed || _pressed == null || _dragging) return;

        var p = e.GetPosition(this);
        if (Math.Abs(p.X - _pressPoint.X) < SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(p.Y - _pressPoint.Y) < SystemParameters.MinimumVerticalDragDistance)
            return;

        _dragging = true;
        var view = _pressed;
        int index = _views.IndexOf(view);
        if (index < 0) return;

        var data = new DataObject(DragFormat, index);
        var result = DragDrop.DoDragDrop(view.Host, data, DragDropEffects.Move);

        // Утащили за пределы дока и отпустили «в пустоту» — открепляем (как на Mac).
        if (result == DragDropEffects.None && CursorOutside())
            RemoveItem(view.Path);

        _dragging = false;
        _pressed = null;
    }

    private bool CursorOutside()
    {
        try
        {
            NativeMethods.GetCursorPos(out var pt);
            NativeMethods.GetWindowRect(Handle, out var r);
            return pt.X < r.Left || pt.X > r.Right || pt.Y < r.Top || pt.Y > r.Bottom;
        }
        catch
        {
            return false;
        }
    }

    private void Item_Up(object sender, MouseButtonEventArgs e)
    {
        var view = (sender as FrameworkElement)?.Tag as ItemView;
        bool click = !_dragging && view != null && view == _pressed;
        _pressed = null;
        _dragging = false;

        if (click) Launch(view!);
    }

    private void Launch(ItemView view)
    {
        if (AnimOn)
        {
            var bounce = new DoubleAnimation(0, -16, TimeSpan.FromMilliseconds(170))
            {
                AutoReverse = true,
                RepeatBehavior = new RepeatBehavior(2),
                EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut }
            };
            view.Lift.BeginAnimation(TranslateTransform.YProperty, bounce);
        }

        try
        {
            if (!ShellItems.Exists(view.Path))
            {
                MessageBox.Show("Не нашёл «" + view.Path + "». Возможно, файл переместили или удалили.\nУбрать его из дока можно правым кликом.",
                    "Parallax Dock", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            if (ShellItems.IsVirtual(view.Path))
                ShellItems.Open(view.Path);
            else
                Process.Start(new ProcessStartInfo(view.Path) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            ConfigStore.Log(ex);
            MessageBox.Show("Не удалось открыть:\n" + view.Path + "\n\n" + ex.Message, "Parallax Dock");
        }
    }

    private ContextMenu BuildItemMenu(ItemView view)
    {
        var menu = new ContextMenu();

        var open = new MenuItem { Header = "Открыть" };
        open.Click += (s, e) => Launch(view);
        menu.Items.Add(open);

        var show = new MenuItem
        {
            Header = "Показать в папке",
            IsEnabled = !ShellItems.IsVirtual(view.Path) && !FileOps.IsIn(view.Path, FileOps.DockRoot)
        };
        show.Click += (s, e) =>
        {
            try
            {
                if (!ShellItems.IsVirtual(view.Path) && (File.Exists(view.Path) || Directory.Exists(view.Path)))
                    Process.Start(new ProcessStartInfo("explorer.exe", "/select,\"" + view.Path + "\"") { UseShellExecute = true });
            }
            catch (Exception ex) { ConfigStore.Log(ex); }
        };
        menu.Items.Add(show);

        menu.Items.Add(new Separator());

        var remove = new MenuItem { Header = "Убрать из дока" };
        remove.Click += (s, e) => RemoveItem(view.Path);
        menu.Items.Add(remove);

        return menu;
    }

    private void Panel_RightClick(object sender, MouseButtonEventArgs e)
    {
        // Значки показывают своё меню; здесь — клик по самой панели.
        if (e.OriginalSource is DependencyObject d && FindItem(d) != null) return;

        var menu = new ContextMenu();

        var settings = new MenuItem { Header = "Настройки дока…" };
        settings.Click += (s, a) => ((App)Application.Current).ShowSettings("Dock");
        menu.Items.Add(settings);

        var hide = new MenuItem { Header = "Скрыть док" };
        hide.Click += (s, a) => ((App)Application.Current).SetDockEnabled(false);
        menu.Items.Add(hide);

        menu.IsOpen = true;
        e.Handled = true;
    }

    private static ItemView? FindItem(DependencyObject d)
    {
        while (d != null)
        {
            if (d is FrameworkElement fe && fe.Tag is ItemView v) return v;
            d = VisualTreeHelper.GetParent(d);
        }
        return null;
    }

    // =====================================================================
    //  Закрепление: перетащить файл на док, порядок, открепление
    // =====================================================================

    private void Panel_DragOver(object sender, DragEventArgs e)
    {
        if (e.Data.GetDataPresent(DragFormat))
        {
            e.Effects = DragDropEffects.Move;
        }
        else if (ShellItems.CanAccept(e.Data))
        {
            // Берём только то, что источник разрешает, и никогда «Переместить»:
            // иначе Проводник решит, что файл забрали, и удалит его с рабочего стола.
            var allowed = e.AllowedEffects;
            e.Effects = (allowed & DragDropEffects.Link) != 0 ? DragDropEffects.Link
                      : (allowed & DragDropEffects.Copy) != 0 ? DragDropEffects.Copy
                      : DragDropEffects.None;
        }
        else
        {
            e.Effects = DragDropEffects.None;
        }
        e.Handled = true;
    }

    /// <summary>Номер места, куда вставить значок, по горизонтальной позиции курсора.</summary>
    private int InsertIndex(double mouseX)
    {
        double px = IconPx;
        double baseLeft = (ActualWidth - BaseWidth()) / 2;
        double v = (mouseX - baseLeft - (1 + PadX)) / (px + Gap);
        return Math.Clamp((int)Math.Floor(v + 0.5), 0, _views.Count);
    }

    private void Panel_Drop(object sender, DragEventArgs e)
    {
        int at = InsertIndex(e.GetPosition(this).X);
        var items = Cfg.Items;

        if (e.Data.GetDataPresent(DragFormat))
        {
            int from = (int)e.Data.GetData(DragFormat)!;
            if (from >= 0 && from < items.Count)
            {
                string path = items[from];
                items.RemoveAt(from);
                if (at > from) at--;
                items.Insert(Math.Clamp(at, 0, items.Count), path);
                Commit();
            }
        }
        else if (ShellItems.CanAccept(e.Data))
        {
            var files = ShellItems.FromDataObject(e.Data);
            bool changed = false;
            bool desktopTouched = false;

            using (UndoLog.Begin("В док: " + files.Count + " шт."))
            {
                foreach (string src in files)
                {
                    if (!ShellItems.Exists(src)) continue;
                    if (items.Any(x => string.Equals(x, src, StringComparison.OrdinalIgnoreCase))) continue;

                    string f = Adopt(src, ref desktopTouched);
                    items.Insert(Math.Clamp(at, 0, items.Count), f);
                    at++;
                    changed = true;
                }
            }

            if (desktopTouched) DesktopIcons.Refresh();
            if (changed) Commit();
        }

        e.Handled = true;
    }

    /// <summary>
    /// Закрепляя значок, док делает свою копию: ярлыки (.lnk, .url) копируются в папку дока, поэтому
    /// оригинал остаётся на рабочем столе (или в заборе) и его можно спокойно убрать в папку — док
    /// продолжит работать. Остальное (программы, папки на дисках, корзина) закрепляется ссылкой.
    /// </summary>
    private string Adopt(string path, ref bool desktopTouched)
    {
        try
        {
            if (ShellItems.IsVirtual(path) || FileOps.IsIn(path, FileOps.DockRoot)) return path;

            string ext = Path.GetExtension(path);
            bool isShortcut = File.Exists(path) &&
                (ext.Equals(".lnk", StringComparison.OrdinalIgnoreCase) ||
                 ext.Equals(".url", StringComparison.OrdinalIgnoreCase));
            if (!isShortcut) return path;

            Directory.CreateDirectory(FileOps.DockRoot);
            string dest = FileOps.UniquePath(Path.Combine(FileOps.DockRoot, Path.GetFileName(path)));
            File.Copy(path, dest, false);
            return dest;
        }
        catch (Exception ex)
        {
            // Не вышло скопировать — просто закрепим ссылкой на оригинал.
            ConfigStore.Log(ex);
            return path;
        }
    }

    private void RemoveItem(string path)
    {
        try
        {
            // Копию ярлыка, которую док хранил у себя, убираем; оригинал на рабочем столе не трогаем.
            if (!ShellItems.IsVirtual(path) && FileOps.IsIn(path, FileOps.DockRoot) && File.Exists(path))
                File.Delete(path);

            // Совместимость с версией 1.4.2: там значки Корзины и т.п. прятались с рабочего стола.
            string? iconId = ShellItems.DesktopIconId(path);
            if (iconId != null && Cfg.HiddenIcons.Remove(iconId))
            {
                ShellItems.SetDesktopIconHidden(iconId, false);
                DesktopIcons.Refresh();
            }
        }
        catch (Exception ex)
        {
            ConfigStore.Log(ex);
        }

        int removed = Cfg.Items.RemoveAll(x => string.Equals(x, path, StringComparison.OrdinalIgnoreCase));
        if (removed > 0) Commit();
    }

    private void Commit()
    {
        ConfigStore.Save();
        Dispatcher.BeginInvoke(new Action(Rebuild), DispatcherPriority.Background);
        ((App)Application.Current).NotifyDockChanged();
    }
}
