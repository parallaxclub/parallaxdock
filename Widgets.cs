using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Threading;

namespace ParallaxDock;

// =========================================================================
//  Виджеты рабочего стола: часы и погода.
//  Окна лежат на «уровне рабочего стола» (как заборы), перетаскиваются мышкой,
//  запоминают положение. Настройки — в окне настроек, страница «Виджеты».
// =========================================================================

/// <summary>Общая основа виджета: прозрачное окно без рамки, фон, перетаскивание, меню.</summary>
internal abstract class WidgetWindow : Window
{
    public WidgetConfig Config { get; }

    protected readonly Border Card = new();
    private bool _loaded, _closing;

    public IntPtr Handle => new WindowInteropHelper(this).Handle;

    protected WidgetWindow(WidgetConfig cfg)
    {
        Config = cfg;

        Title = "Parallax Dock — виджет";
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ShowInTaskbar = false;
        ShowActivated = false;
        ResizeMode = ResizeMode.NoResize;
        SizeToContent = SizeToContent.WidthAndHeight;
        WindowStartupLocation = WindowStartupLocation.Manual;
        UseLayoutRounding = true;
        SnapsToDevicePixels = true;
        Focusable = false;
        Topmost = false;
        FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI");

        Content = Card;
        Card.MouseLeftButtonDown += Card_MouseLeftButtonDown;
        Card.MouseRightButtonUp += Card_MouseRightButtonUp;

        var pos = Resolve(cfg);
        Left = pos.X;
        Top = pos.Y;
    }

    /// <summary>Положение с учётом мониторов: если место ушло за экран, ставим в видимую область.</summary>
    private static Point Resolve(WidgetConfig c)
    {
        var mons = Displays.Current();
        if (mons.Count == 0) return new Point(c.Left, c.Top);

        if (mons.Any(m => m.Bounds.Contains(c.Left + 40, c.Top + 20)))
            return new Point(c.Left, c.Top);

        var wa = Displays.Primary(mons).WorkArea;
        return new Point(wa.Left + 60, wa.Top + 60);
    }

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
        if (msg == NativeMethods.WM_WINDOWPOSCHANGING)
        {
            NativeMethods.ForceBottom(lParam);
        }
        else if (msg == NativeMethods.WM_MOVING)
        {
            var s = ConfigStore.Config.Settings;
            if ((s.SnapToEdges || s.GridSize > 0) && !NativeMethods.IsAltDown())
            {
                if (NativeMethods.SnapMoving(lParam, Array.Empty<RECT>(), s.SnapToEdges, s.GridSize))
                {
                    handled = true;
                    return new IntPtr(1);
                }
            }
        }
        return IntPtr.Zero;
    }

    protected override void OnLocationChanged(EventArgs e)
    {
        base.OnLocationChanged(e);
        if (!_loaded || _closing) return;

        Config.Left = Left;
        Config.Top = Top;
        ConfigStore.ScheduleSave();
    }

    private void Card_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount > 1) return;

        try { DragMove(); }
        catch (InvalidOperationException) { /* кнопку уже отпустили */ }
    }

    private void Card_MouseRightButtonUp(object sender, MouseButtonEventArgs e)
    {
        var menu = new ContextMenu();
        AddMenuItems(menu);

        var settings = new MenuItem { Header = "Настроить…" };
        settings.Click += (s, a) => ((App)Application.Current).ShowSettings("Widgets");
        menu.Items.Add(settings);

        var remove = new MenuItem { Header = "Убрать виджет" };
        remove.Click += (s, a) => ((App)Application.Current).RemoveWidget(Config);
        menu.Items.Add(remove);

        menu.IsOpen = true;
        e.Handled = true;
    }

    /// <summary>Пункты меню конкретного виджета (идут перед «Настроить…»).</summary>
    protected virtual void AddMenuItems(ContextMenu menu) { }

    protected static SolidColorBrush MakeBrush(string hex, double opacity, Color fallback)
    {
        Color c = fallback;
        try { c = (Color)ColorConverter.ConvertFromString(hex); }
        catch { /* запасной цвет */ }

        byte alpha = (byte)Math.Round(Math.Clamp(opacity, 0.0, 1.0) * 255);
        var brush = new SolidColorBrush(Color.FromArgb(alpha, c.R, c.G, c.B));
        brush.Freeze();
        return brush;
    }

    /// <summary>Применяет фон, скругление и размер (общая часть для всех виджетов).</summary>
    public virtual void ApplyConfig()
    {
        double scale = Math.Clamp(Config.Scale, 0.5, 3.0);
        double radius = Math.Clamp(Config.CornerRadius, 0, 30);

        Card.CornerRadius = new CornerRadius(radius);
        Card.Background = MakeBrush(Config.TintColor, Config.Opacity, Colors.Black);
        Card.BorderBrush = Config.Opacity > 0.05
            ? new SolidColorBrush(Color.FromArgb(0x26, 255, 255, 255))
            : Brushes.Transparent;
        Card.BorderThickness = new Thickness(1);
        Card.Padding = new Thickness(18, 12, 18, 14);
        Card.LayoutTransform = new ScaleTransform(scale, scale);

        // Без фона текст нужно подпереть тенью, иначе он теряется на светлых обоях.
        Card.Effect = null;
        TextShadow = Config.Opacity < 0.2
            ? new DropShadowEffect { BlurRadius = 6, ShadowDepth = 1, Opacity = 0.8, Color = Colors.Black }
            : null;
    }

    /// <summary>Тень для текста, когда у виджета нет фона (null — не нужна).</summary>
    protected DropShadowEffect? TextShadow { get; private set; }

    protected TextBlock Text(string text, double size, Color? color = null,
        FontWeight? weight = null, string? family = null)
    {
        var tb = new TextBlock
        {
            Text = text,
            FontSize = size,
            Foreground = new SolidColorBrush(color ?? Colors.White),
            FontWeight = weight ?? FontWeights.Normal,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        if (family != null) tb.FontFamily = new FontFamily(family);
        if (TextShadow != null) tb.Effect = TextShadow;
        return tb;
    }

    protected static readonly Color Dim = Color.FromArgb(0xC8, 255, 255, 255);

    /// <summary>Win+D: если Windows спрятала виджет — возвращаем (вызывает общий таймер приложения).</summary>
    public void EnsureVisible()
    {
        if (_closing || !_loaded || !IsVisible) return;

        IntPtr h = Handle;
        if (NativeMethods.IsIconic(h))
            NativeMethods.ShowWindow(h, 9 /* SW_RESTORE */);
        else if (!NativeMethods.IsWindowVisible(h))
            NativeMethods.ShowWindow(h, 4 /* SW_SHOWNOACTIVATE */);
    }

    public void SetPeek(bool on)
    {
        if (!_loaded) return;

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

    public void Reposition()
    {
        if (_closing) return;

        var p = Resolve(Config);
        if (Math.Abs(p.X - Left) < 1 && Math.Abs(p.Y - Top) < 1) return;
        Left = p.X;
        Top = p.Y;
    }

    public void CloseWidget()
    {
        _closing = true;
        OnClosingWidget();
        Close();
    }

    protected virtual void OnClosingWidget() { }
}

// =========================================================================
//  Часы
// =========================================================================

internal sealed class ClockWidgetWindow : WidgetWindow
{
    private static readonly CultureInfo Ru = CultureInfo.GetCultureInfo("ru-RU");

    private readonly DispatcherTimer _timer = new();
    private TextBlock _time = null!;
    private TextBlock? _date;

    public ClockWidgetWindow(WidgetConfig cfg) : base(cfg)
    {
        _timer.Tick += (s, e) => Tick();
        ApplyConfig();
    }

    public override void ApplyConfig()
    {
        base.ApplyConfig();

        var stack = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center };

        _time = Text("00:00", 54, Colors.White, FontWeights.Light, "Segoe UI Variable Display, Segoe UI Light, Segoe UI");
        _time.HorizontalAlignment = HorizontalAlignment.Center;
        System.Windows.Documents.Typography.SetNumeralAlignment(_time, FontNumeralAlignment.Tabular);
        stack.Children.Add(_time);

        if (Config.ShowDate)
        {
            _date = Text("", 15, Dim);
            _date.HorizontalAlignment = HorizontalAlignment.Center;
            _date.Margin = new Thickness(0, -2, 0, 0);
            stack.Children.Add(_date);
        }
        else
        {
            _date = null;
        }

        Card.Child = stack;
        Tick();
    }

    private void Tick()
    {
        _timer.Stop();

        var now = DateTime.Now;
        var c = Config;

        string format = c.Use24h
            ? (c.ShowSeconds ? "HH:mm:ss" : "HH:mm")
            : (c.ShowSeconds ? "h:mm:ss tt" : "h:mm tt");
        _time.Text = now.ToString(format, CultureInfo.InvariantCulture);

        if (_date != null)
        {
            string d = now.ToString("dddd, d MMMM", Ru);
            _date.Text = d.Length > 0 ? char.ToUpper(d[0], Ru) + d.Substring(1) : d;
        }

        // Следующее обновление — ровно на границе секунды или минуты, а не по частому таймеру.
        int ms = c.ShowSeconds
            ? 1000 - now.Millisecond
            : 60000 - (now.Second * 1000 + now.Millisecond);
        _timer.Interval = TimeSpan.FromMilliseconds(Math.Max(50, ms) + 15);
        _timer.Start();
    }

    protected override void OnClosingWidget() => _timer.Stop();
}

// =========================================================================
//  Погода (Open-Meteo: бесплатно, без ключа)
// =========================================================================

internal sealed class WeatherWidgetWindow : WidgetWindow
{
    private static readonly CultureInfo Ru = CultureInfo.GetCultureInfo("ru-RU");

    private readonly DispatcherTimer _timer = new();
    private WeatherData? _data;
    private string? _error;
    private bool _closed;

    public WeatherWidgetWindow(WidgetConfig cfg) : base(cfg)
    {
        _timer.Tick += (s, e) => Reload();
        Loaded += (s, e) => Reload();
        ApplyConfig();
    }

    protected override void AddMenuItems(ContextMenu menu)
    {
        var refresh = new MenuItem { Header = "Обновить погоду" };
        refresh.Click += (s, a) => Reload();
        menu.Items.Add(refresh);
    }

    public override void ApplyConfig()
    {
        base.ApplyConfig();
        Render();
    }

    /// <summary>Запрашивает свежую погоду (при старте, по таймеру, после смены города).</summary>
    public async void Reload()
    {
        if (_closed) return;

        _timer.Stop();
        var c = Config;

        if (string.IsNullOrWhiteSpace(c.City) || (c.Latitude == 0 && c.Longitude == 0))
        {
            Render();
            return;
        }

        double lat = c.Latitude, lon = c.Longitude;
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var data = await WeatherService.FetchAsync(lat, lon, cts.Token);
            if (_closed) return;

            // Пока шёл запрос, город могли сменить — тогда ответ уже не нужен.
            if (lat != c.Latitude || lon != c.Longitude) return;

            _data = data;
            _error = null;
            _timer.Interval = TimeSpan.FromMinutes(20);
        }
        catch (Exception)
        {
            if (_closed) return;
            if (lat != c.Latitude || lon != c.Longitude) return;

            _error = "Нет связи с сервисом погоды";
            _timer.Interval = TimeSpan.FromMinutes(1);
        }

        Render();
        _timer.Start();
    }

    private static string Temp(double v)
    {
        int r = (int)Math.Round(v, MidpointRounding.AwayFromZero);
        if (r > 0) return "+" + r.ToString(CultureInfo.InvariantCulture) + "°";
        if (r < 0) return "−" + Math.Abs(r).ToString(CultureInfo.InvariantCulture) + "°";
        return "0°";
    }

    private void Render()
    {
        var c = Config;
        var root = new StackPanel { MinWidth = 200 };

        if (string.IsNullOrWhiteSpace(c.City) || (c.Latitude == 0 && c.Longitude == 0))
        {
            root.Children.Add(Text("Погода", 17, Colors.White, FontWeights.SemiBold));
            var hint = Text("Укажи город: Настройки → Виджеты", 12.5, Dim);
            hint.Margin = new Thickness(0, 4, 0, 0);
            root.Children.Add(hint);
            Card.Child = root;
            return;
        }

        root.Children.Add(Text(c.City, 13, Dim));

        var d = _data;
        if (d == null)
        {
            var wait = Text(_error ?? "Загружаю…", 14, Colors.White);
            wait.Margin = new Thickness(0, 8, 0, 0);
            root.Children.Add(wait);
            Card.Child = root;
            return;
        }

        var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 4, 0, 0) };
        row.Children.Add(WeatherInfo.CreateIcon(d.Code, d.IsDay, 48));

        var col = new StackPanel { Margin = new Thickness(12, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        col.Children.Add(Text(Temp(d.Temp), 38, Colors.White, FontWeights.Light,
            "Segoe UI Variable Display, Segoe UI Light, Segoe UI"));
        col.Children.Add(Text(WeatherInfo.Describe(d.Code), 13, Dim));
        row.Children.Add(col);
        root.Children.Add(row);

        var more = Text($"Ощущается как {Temp(d.Feels)}  ·  ветер {Math.Round(d.Wind):0} м/с", 12, Dim);
        more.Margin = new Thickness(0, 6, 0, 0);
        root.Children.Add(more);

        if (c.ShowForecast && d.Days.Count > 1)
        {
            var grid = new UniformGrid { Rows = 1, Margin = new Thickness(0, 10, 0, 0) };
            foreach (var day in d.Days.Skip(1).Take(3))
            {
                var cell = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center };

                string name = Ru.DateTimeFormat.GetAbbreviatedDayName(day.Date.DayOfWeek);
                if (name.Length > 0) name = char.ToUpper(name[0], Ru) + name.Substring(1);

                var nameText = Text(name, 12, Dim);
                nameText.HorizontalAlignment = HorizontalAlignment.Center;
                cell.Children.Add(nameText);

                var icon = WeatherInfo.CreateIcon(day.Code, true, 26);
                icon.HorizontalAlignment = HorizontalAlignment.Center;
                icon.Margin = new Thickness(0, 3, 0, 3);
                cell.Children.Add(icon);

                var hi = Text(Temp(day.Max), 13, Colors.White, FontWeights.SemiBold);
                hi.HorizontalAlignment = HorizontalAlignment.Center;
                cell.Children.Add(hi);

                var lo = Text(Temp(day.Min), 12, Dim);
                lo.HorizontalAlignment = HorizontalAlignment.Center;
                cell.Children.Add(lo);

                grid.Children.Add(cell);
            }
            root.Children.Add(grid);
        }

        if (_error != null)
        {
            var stale = Text($"Нет связи. Данные на {d.Time:HH:mm}", 11, Dim);
            stale.Margin = new Thickness(0, 8, 0, 0);
            root.Children.Add(stale);
        }

        Card.Child = root;
    }

    protected override void OnClosingWidget()
    {
        _closed = true;
        _timer.Stop();
    }
}

// =========================================================================
//  Данные о погоде: запросы к Open-Meteo и расшифровка кодов
// =========================================================================

internal sealed class WeatherDay
{
    public DateTime Date;
    public int Code;
    public double Max, Min;
}

internal sealed class WeatherData
{
    public double Temp, Feels, Wind;
    public int Code;
    public bool IsDay = true;
    public DateTime Time = DateTime.Now;
    public List<WeatherDay> Days = new();
}

internal sealed class GeoPlace
{
    public string Name = "";
    public string Region = "";
    public string Country = "";
    public double Lat, Lon;

    public string Label =>
        string.Join(", ", new[] { Name, Region, Country }.Where(x => !string.IsNullOrWhiteSpace(x)).Distinct());
}

internal static class WeatherService
{
    private static readonly HttpClient Http = CreateClient();

    private static HttpClient CreateClient()
    {
        var h = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
        h.DefaultRequestHeaders.UserAgent.ParseAdd("ParallaxDock/1.5");
        return h;
    }

    private static string Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";

    private static double Num(JsonElement e) =>
        e.ValueKind == JsonValueKind.Number ? e.GetDouble() : 0;

    /// <summary>Ищет город по названию (до 6 вариантов).</summary>
    public static async Task<List<GeoPlace>> SearchAsync(string query, CancellationToken ct)
    {
        string url = "https://geocoding-api.open-meteo.com/v1/search?count=6&language=ru&format=json&name=" +
                     Uri.EscapeDataString(query);

        using var resp = await Http.GetAsync(url, ct);
        resp.EnsureSuccessStatusCode();
        string json = await resp.Content.ReadAsStringAsync(ct);

        var list = new List<GeoPlace>();
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.TryGetProperty("results", out var arr) && arr.ValueKind == JsonValueKind.Array)
        {
            foreach (var r in arr.EnumerateArray())
            {
                if (!r.TryGetProperty("latitude", out var la) || !r.TryGetProperty("longitude", out var lo)) continue;
                list.Add(new GeoPlace
                {
                    Name = Str(r, "name"),
                    Region = Str(r, "admin1"),
                    Country = Str(r, "country"),
                    Lat = Num(la),
                    Lon = Num(lo)
                });
            }
        }
        return list;
    }

    /// <summary>Текущая погода и прогноз на ближайшие дни.</summary>
    public static async Task<WeatherData> FetchAsync(double lat, double lon, CancellationToken ct)
    {
        string url = string.Format(CultureInfo.InvariantCulture,
            "https://api.open-meteo.com/v1/forecast?latitude={0:0.####}&longitude={1:0.####}" +
            "&current=temperature_2m,apparent_temperature,weather_code,wind_speed_10m,is_day" +
            "&daily=weather_code,temperature_2m_max,temperature_2m_min" +
            "&timezone=auto&forecast_days=4&wind_speed_unit=ms",
            lat, lon);

        using var resp = await Http.GetAsync(url, ct);
        resp.EnsureSuccessStatusCode();
        string json = await resp.Content.ReadAsStringAsync(ct);

        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        var cur = root.GetProperty("current");

        var data = new WeatherData
        {
            Temp = Num(cur.GetProperty("temperature_2m")),
            Feels = Num(cur.GetProperty("apparent_temperature")),
            Wind = Num(cur.GetProperty("wind_speed_10m")),
            Code = (int)Num(cur.GetProperty("weather_code")),
            IsDay = (int)Num(cur.GetProperty("is_day")) != 0,
            Time = DateTime.Now
        };

        if (root.TryGetProperty("daily", out var daily))
        {
            var times = daily.GetProperty("time");
            var codes = daily.GetProperty("weather_code");
            var max = daily.GetProperty("temperature_2m_max");
            var min = daily.GetProperty("temperature_2m_min");

            int n = times.GetArrayLength();
            for (int i = 0; i < n; i++)
            {
                if (!DateTime.TryParseExact(times[i].GetString(), "yyyy-MM-dd",
                        CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
                    continue;

                data.Days.Add(new WeatherDay
                {
                    Date = date,
                    Code = (int)Num(codes[i]),
                    Max = Num(max[i]),
                    Min = Num(min[i])
                });
            }
        }

        return data;
    }
}

internal static class WeatherInfo
{
    /// <summary>Расшифровка кодов погоды WMO, которые отдаёт Open-Meteo.</summary>
    public static string Describe(int code) => code switch
    {
        0 => "Ясно",
        1 => "Малооблачно",
        2 => "Переменная облачность",
        3 => "Пасмурно",
        45 or 48 => "Туман",
        51 or 53 or 55 => "Морось",
        56 or 57 => "Ледяная морось",
        61 => "Небольшой дождь",
        63 => "Дождь",
        65 => "Сильный дождь",
        66 or 67 => "Ледяной дождь",
        71 => "Небольшой снег",
        73 => "Снег",
        75 => "Сильный снег",
        77 => "Снежная крупа",
        80 => "Небольшой ливень",
        81 => "Ливень",
        82 => "Сильный ливень",
        85 or 86 => "Снегопад",
        95 => "Гроза",
        96 or 99 => "Гроза с градом",
        _ => "—"
    };

    private enum Kind { Sun, Moon, PartlyDay, PartlyNight, Cloud, Fog, Rain, Snow, Thunder }

    private static Kind KindFor(int code, bool day) => code switch
    {
        0 or 1 => day ? Kind.Sun : Kind.Moon,
        2 => day ? Kind.PartlyDay : Kind.PartlyNight,
        3 => Kind.Cloud,
        45 or 48 => Kind.Fog,
        51 or 53 or 55 or 56 or 57 or 61 or 63 or 65 or 66 or 67 or 80 or 81 or 82 => Kind.Rain,
        71 or 73 or 75 or 77 or 85 or 86 => Kind.Snow,
        95 or 96 or 99 => Kind.Thunder,
        _ => Kind.Cloud
    };

    // Контурные значки на сетке 24×24 (линии белым, скруглённые концы).
    private const string Sun = "M12,8 A4,4 0 1 1 12,16 A4,4 0 1 1 12,8 Z " +
                               "M12,2 V4 M12,20 V22 M2,12 H4 M20,12 H22 M4.9,4.9 L6.3,6.3 M17.7,17.7 L19.1,19.1 M4.9,19.1 L6.3,17.7 M17.7,6.3 L19.1,4.9";
    private const string Moon = "M21,12.79 A9,9 0 1 1 11.21,3 A7,7 0 0 0 21,12.79 Z";
    private const string Cloud = "M18,10 H16.74 A8,8 0 1 0 9,20 H18 A5,5 0 0 0 18,10 Z";
    private const string RainCloud = "M20,16.58 A5,5 0 0 0 18,7 H16.74 A8,8 0 1 0 4,15.25";
    private const string RainDrops = "M16,13 V21 M8,13 V21 M12,15 V23";
    private const string SnowDots = "M8,16 H8.01 M8,20 H8.01 M12,18 H12.01 M12,22 H12.01 M16,16 H16.01 M16,20 H16.01";
    private const string SnowCloud = "M20,17.58 A5,5 0 0 0 18,9 H16.74 A8,8 0 1 0 4,16.25";
    private const string ThunderCloud = "M19,16.9 A5,5 0 0 0 18,8 H16.74 A8,8 0 1 0 5.12,17";
    private const string Bolt = "M13,11 L9,17 H15 L11,23";
    private const string Fog = "M3,8 H17 M7,12 H21 M3,16 H17 M7,20 H21";
    private const string SmallSun = "M8,5.5 A2.5,2.5 0 1 1 8,10.5 A2.5,2.5 0 1 1 8,5.5 Z " +
                                    "M8,1 V2.4 M2.4,8 H3.8 M3.8,3.8 L4.8,4.8 M12.2,3.8 L11.2,4.8";

    /// <summary>Значок погоды заданного размера (в пикселях).</summary>
    public static FrameworkElement CreateIcon(int code, bool day, double size)
    {
        var canvas = new Canvas { Width = 24, Height = 24 };

        void Add(string data, double scale = 1, double dx = 0, double dy = 0, double thickness = 1.6)
        {
            var path = new System.Windows.Shapes.Path
            {
                Data = Geometry.Parse(data),
                Stroke = Brushes.White,
                StrokeThickness = thickness,
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round,
                StrokeLineJoin = PenLineJoin.Round
            };

            if (scale != 1 || dx != 0 || dy != 0)
            {
                var group = new TransformGroup();
                group.Children.Add(new ScaleTransform(scale, scale));
                group.Children.Add(new TranslateTransform(dx, dy));
                path.RenderTransform = group;
            }
            canvas.Children.Add(path);
        }

        switch (KindFor(code, day))
        {
            case Kind.Sun:
                Add(Sun);
                break;
            case Kind.Moon:
                Add(Moon);
                break;
            case Kind.PartlyDay:
                Add(SmallSun, 1, 0, 0, 1.5);
                Add(Cloud, 0.75, 7, 7, 1.9);
                break;
            case Kind.PartlyNight:
                Add(Moon, 0.5, 1, 0.5, 2.2);
                Add(Cloud, 0.75, 7, 7, 1.9);
                break;
            case Kind.Cloud:
                Add(Cloud);
                break;
            case Kind.Fog:
                Add(Fog);
                break;
            case Kind.Rain:
                Add(RainCloud);
                Add(RainDrops);
                break;
            case Kind.Snow:
                Add(SnowCloud);
                Add(SnowDots, 1, 0, 0, 2.2);
                break;
            case Kind.Thunder:
                Add(ThunderCloud);
                Add(Bolt);
                break;
        }

        return new Viewbox { Width = size, Height = size, Child = canvas };
    }
}
