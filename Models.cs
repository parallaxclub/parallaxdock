using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Windows.Threading;

namespace ParallaxDock;

public enum BlurMode
{
    None,           // обычная прозрачность (работает всегда)
    AccentBlur,     // размытие через SetWindowCompositionAttribute (blur behind)
    AccentAcrylic,  // акрил через SetWindowCompositionAttribute
    SystemAcrylic,  // системный акрил Windows 11 (DWMWA_SYSTEMBACKDROP_TYPE)
    Mica            // Mica Windows 11
}

public class FenceRules
{
    public List<string> Categories { get; set; } = new();
    public string Extensions { get; set; } = "";
    public string NameMask { get; set; } = "";

    [JsonIgnore]
    public bool IsEmpty =>
        Categories.Count == 0 &&
        string.IsNullOrWhiteSpace(Extensions) &&
        string.IsNullOrWhiteSpace(NameMask);
}

/// <summary>Одна вкладка забора = своя папка + свои правила автосортировки.</summary>
public class TabConfig
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Title { get; set; } = "Новый забор";
    public string FolderPath { get; set; } = "";
    public FenceRules Rules { get; set; } = new();

    [JsonIgnore]
    public bool IsInternal =>
        FolderPath.StartsWith(ConfigStore.FencesRoot, StringComparison.OrdinalIgnoreCase);

    public void EnsureFolder()
    {
        if (string.IsNullOrWhiteSpace(FolderPath))
            FolderPath = Path.Combine(ConfigStore.FencesRoot, Id);
        try { Directory.CreateDirectory(FolderPath); }
        catch (Exception ex) { ConfigStore.Log(ex); }
    }
}

public class FenceConfig
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public double Left { get; set; } = 100;
    public double Top { get; set; } = 100;
    public double Width { get; set; } = 360;
    public double Height { get; set; } = 240;
    public bool RolledUp { get; set; }
    public string TintColor { get; set; } = "#000000";
    public double Opacity { get; set; } = 0.45;

    // Оформление заголовка — отдельно от фона забора.
    public string TitleColor { get; set; } = "#FFFFFF";
    public double TitleOpacity { get; set; } = 0.15;

    // Форма и значки.
    public double CornerRadius { get; set; } = 8;
    public bool ShowNames { get; set; } = true;
    public int IconSize { get; set; } = 32;
    public bool ShowBorder { get; set; } = true;

    /// <summary>true: свёрнутый забор раскрывается, когда на него наводят курсор (а не двойным кликом).</summary>
    public bool OpenOnHover { get; set; }

    /// <summary>Наведение с задержкой: забор раскрывается, только если курсор задержался на нём (защита от случайных касаний).</summary>
    public bool HoverCareful { get; set; }

    /// <summary>Забор спрятан галочкой в окне настроек.</summary>
    public bool Hidden { get; set; }

    // «Родной» монитор и положение относительно него (см. Displays). Left/Top остаются запасным вариантом.
    public string? Monitor { get; set; }
    public double RelLeft { get; set; }
    public double RelTop { get; set; }

    public List<TabConfig> Tabs { get; set; } = new();
    public int ActiveTab { get; set; }

    // Старый формат (до вкладок). Нужен только для миграции старого config.json.
    public string? Title { get; set; }
    public string? FolderPath { get; set; }

    [JsonIgnore]
    public TabConfig Current
    {
        get
        {
            EnsureTabs();
            if (ActiveTab < 0 || ActiveTab >= Tabs.Count) ActiveTab = 0;
            return Tabs[ActiveTab];
        }
    }

    public void EnsureTabs()
    {
        if (Tabs.Count > 0) return;
        Tabs.Add(new TabConfig
        {
            Title = Title ?? "Новый забор",
            FolderPath = FolderPath ?? ""
        });
        Title = null;
        FolderPath = null;
    }

    public static FenceConfig Create(string title, double left, double top)
    {
        var cfg = new FenceConfig { Left = left, Top = top };
        cfg.Tabs.Add(new TabConfig { Title = title });
        ConfigStore.Config.Settings.NewFenceStyle?.ApplyTo(cfg);
        return cfg;
    }
}

/// <summary>Набор внешнего вида забора: им можно оформить сразу все заборы или новые.</summary>
public class FenceStyle
{
    public string TintColor { get; set; } = "#000000";
    public double Opacity { get; set; } = 0.45;
    public string TitleColor { get; set; } = "#FFFFFF";
    public double TitleOpacity { get; set; } = 0.15;
    public double CornerRadius { get; set; } = 8;
    public bool ShowNames { get; set; } = true;
    public int IconSize { get; set; } = 32;
    public bool ShowBorder { get; set; } = true;
    public bool OpenOnHover { get; set; }
    public bool HoverCareful { get; set; }

    public static FenceStyle From(FenceConfig c) => new()
    {
        TintColor = c.TintColor,
        Opacity = c.Opacity,
        TitleColor = c.TitleColor,
        TitleOpacity = c.TitleOpacity,
        CornerRadius = c.CornerRadius,
        ShowNames = c.ShowNames,
        IconSize = c.IconSize,
        ShowBorder = c.ShowBorder,
        OpenOnHover = c.OpenOnHover,
        HoverCareful = c.HoverCareful
    };

    public void ApplyTo(FenceConfig c)
    {
        c.TintColor = TintColor;
        c.Opacity = Opacity;
        c.TitleColor = TitleColor;
        c.TitleOpacity = TitleOpacity;
        c.CornerRadius = CornerRadius;
        c.ShowNames = ShowNames;
        c.IconSize = IconSize;
        c.ShowBorder = ShowBorder;
        c.OpenOnHover = OpenOnHover;
        c.HoverCareful = HoverCareful;
    }
}

/// <summary>Док: панель с закреплёнными ярлыками внизу экрана.</summary>
public class DockConfig
{
    public bool Enabled { get; set; }

    /// <summary>Пути к закреплённым файлам, папкам и ярлыкам (по порядку слева направо).</summary>
    public List<string> Items { get; set; } = new();

    /// <summary>
    /// Системные значки рабочего стола (Корзина и т. п.), которые док спрятал с рабочего стола
    /// при закреплении. Вернутся на место, когда значок уберут из дока.
    /// </summary>
    public List<string> HiddenIcons { get; set; } = new();

    public int IconSize { get; set; } = 48;
    public bool Magnify { get; set; } = true;
    public double CornerRadius { get; set; } = 22;

    /// <summary>Насыщенность стеклянного фона панели, % (20–100).</summary>
    public int Opacity { get; set; } = 70;

    /// <summary>false — док лежит на уровне рабочего стола (как заборы), true — поверх окон.</summary>
    public bool OnTop { get; set; }

    /// <summary>Ключ монитора (см. Displays); пусто — основной.</summary>
    public string Monitor { get; set; } = "";
}

public class AppSettings
{
    private DockConfig _dock = new();
    public DockConfig Dock
    {
        get => _dock;
        set => _dock = value ?? new DockConfig();
    }

    public BlurMode BlurMode { get; set; } = BlurMode.None;
    public bool AutoSortDesktop { get; set; }
    public bool HideDesktopIcons { get; set; }
    public bool Animations { get; set; } = true;
    public bool SnapToEdges { get; set; } = true;
    public int GridSize { get; set; }

    /// <summary>Цвет-акцент самого приложения (окно настроек). На заборы не влияет.</summary>
    public string AccentColor { get; set; } = AppTheme.DefaultAccent;

    /// <summary>Оформление, с которым создаются новые заборы (null — стандартное).</summary>
    public FenceStyle? NewFenceStyle { get; set; }

    /// <summary>Вид окна программы: "Monolith" (сплошной цвет) или "Glass" (прозрачное стекло с размытием).</summary>
    public string AppGlass { get; set; } = "Monolith";

    /// <summary>Прозрачность стекла, % (0 — непрозрачное, 100 — полностью прозрачное).</summary>
    public int AppGlassTransparency { get; set; } = 40;

    /// <summary>Размывать ли рабочий стол за стеклянным окном (по умолчанию нет — виден чистый рабочий стол).</summary>
    public bool AppGlassBlur { get; set; } = false;

    /// <summary>Чёткость стекла, % — насколько плотно подложены карточки, меню и заголовок, чтобы текст читался на любом фоне.</summary>
    public int AppGlassContrast { get; set; } = 65;

    /// <summary>Виджеты на рабочем столе (часы, погода).</summary>
    public List<WidgetConfig> Widgets { get; set; } = new();
}

/// <summary>Один виджет на рабочем столе. Вид («clock» или «weather») задаёт Kind.</summary>
public class WidgetConfig
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");

    /// <summary>"clock" или "weather".</summary>
    public string Kind { get; set; } = "clock";

    public double Left { get; set; } = 140;
    public double Top { get; set; } = 140;

    /// <summary>Размер: 0.8 мелкий, 1 обычный, 1.3 крупный, 1.7 огромный.</summary>
    public double Scale { get; set; } = 1.0;

    public string TintColor { get; set; } = "#000000";
    public double Opacity { get; set; } = 0.45;
    public double CornerRadius { get; set; } = 16;

    // Часы
    public bool Use24h { get; set; } = true;
    public bool ShowSeconds { get; set; }
    public bool ShowDate { get; set; } = true;

    // Погода
    public string City { get; set; } = "";
    public double Latitude { get; set; }
    public double Longitude { get; set; }
    public bool ShowForecast { get; set; } = true;
}

public class FenceLayout
{
    public string Id { get; set; } = "";
    public double Left { get; set; }
    public double Top { get; set; }
    public double Width { get; set; }
    public double Height { get; set; }
    public bool RolledUp { get; set; }
}

public class Snapshot
{
    public string Name { get; set; } = "";
    public List<FenceLayout> Fences { get; set; } = new();
}

public class AppConfig
{
    public List<FenceConfig> Fences { get; set; } = new();
    public AppSettings Settings { get; set; } = new();
    public List<Snapshot> Snapshots { get; set; } = new();
}

public static class ConfigStore
{
    private static readonly string AppData =
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);

    public static readonly string Dir = Path.Combine(AppData, "ParallaxDock");

    public static readonly string FencesRoot = Path.Combine(Dir, "Fences");
    private static readonly string ConfigFile = Path.Combine(Dir, "config.json");

    internal static string ConfigPath => ConfigFile;
    private static readonly string LogFile = Path.Combine(Dir, "log.txt");

    private static readonly JsonSerializerOptions JsonOptions = CreateOptions();

    private static JsonSerializerOptions CreateOptions()
    {
        var o = new JsonSerializerOptions
        {
            WriteIndented = true,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
        };
        o.Converters.Add(new JsonStringEnumConverter());
        return o;
    }

    private static DispatcherTimer? _saveTimer;

    public static AppConfig Config { get; private set; } = new();

    public static void Load()
    {
        Directory.CreateDirectory(Dir);
        Directory.CreateDirectory(FencesRoot);

        bool recovered = false;

        if (File.Exists(ConfigFile))
        {
            if (TryRead(ConfigFile, out var loaded))
            {
                Config = loaded!;
            }
            else
            {
                // Файл пустой или повреждён (например, ПК выключился в момент записи).
                // Не начинаем с нуля, пока есть из чего восстановить.
                try { File.Copy(ConfigFile, ConfigFile + ".broken", true); } catch { /* ignore */ }

                var (rec, from) = FindRecovery();
                if (rec != null)
                {
                    Config = rec;
                    RecoveredFrom = from;
                    recovered = true;
                }
                else
                {
                    Config = new AppConfig();
                }
            }
        }

        foreach (var f in Config.Fences) Prepare(f);

        if (recovered) Save();
    }

    /// <summary>Если настройки пришлось восстанавливать из копии — откуда именно (иначе null).</summary>
    public static string? RecoveredFrom { get; private set; }

    /// <summary>Читает файл настроек. false — файл пустой, повреждён или его нет.</summary>
    private static bool TryRead(string path, out AppConfig? cfg)
    {
        cfg = null;
        try
        {
            if (!File.Exists(path) || new FileInfo(path).Length < 2) return false;

            string json = File.ReadAllText(path);
            if (string.IsNullOrWhiteSpace(json)) return false;

            cfg = JsonSerializer.Deserialize<AppConfig>(json, JsonOptions);
            return cfg != null;
        }
        catch (Exception ex)
        {
            Log(ex);
            return false;
        }
    }

    /// <summary>Ищет последнюю целую копию: сначала .bak рядом с файлом, затем автокопии по свежести.</summary>
    private static (AppConfig?, string?) FindRecovery()
    {
        if (TryRead(ConfigFile + ".bak", out var bak))
            return (bak, "предыдущей копии настроек");

        try
        {
            string dir = Backup.Dir;
            if (Directory.Exists(dir))
            {
                foreach (var f in new DirectoryInfo(dir).GetFiles("*.json").OrderByDescending(x => x.LastWriteTime))
                {
                    if (TryRead(f.FullName, out var c))
                        return (c, "автокопии от " + f.LastWriteTime.ToString("dd.MM.yyyy HH:mm"));
                }
            }
        }
        catch (Exception ex)
        {
            Log(ex);
        }

        return (null, null);
    }

    /// <summary>Миграция старого формата + создание папок вкладок.</summary>
    public static void Prepare(FenceConfig cfg)
    {
        cfg.EnsureTabs();
        foreach (var t in cfg.Tabs) t.EnsureFolder();
    }

    public static AppConfig? Parse(string json)
    {
        try
        {
            return JsonSerializer.Deserialize<AppConfig>(json, JsonOptions);
        }
        catch (Exception ex)
        {
            Log(ex);
            return null;
        }
    }

    /// <summary>Подменяет текущие настройки импортированными (пути папок заборов пересчитываются).</summary>
    public static void Replace(AppConfig cfg, string? originalFencesRoot)
    {
        string Rebase(string path)
        {
            if (!string.IsNullOrEmpty(originalFencesRoot) &&
                path.StartsWith(originalFencesRoot, StringComparison.OrdinalIgnoreCase))
                return FencesRoot + path.Substring(originalFencesRoot.Length);
            return path;
        }

        foreach (var f in cfg.Fences)
        {
            if (f.FolderPath != null) f.FolderPath = Rebase(f.FolderPath);
            foreach (var t in f.Tabs) t.FolderPath = Rebase(t.FolderPath);
        }

        foreach (var f in cfg.Fences) Prepare(f);

        Config = cfg;
        Save();
    }

    private static readonly object SaveGate = new();

    /// <summary>Окна могут на миг поправить временное состояние (например, забор раскрыт наведением) на время записи.</summary>
    public static event Action? Saving;
    public static event Action? Saved;

    /// <summary>
    /// Пишет настройки безопасно: сначала во временный файл (с принудительной записью на диск),
    /// потом подменой. Если ПК выключится посреди записи, останется целый прежний файл.
    /// </summary>
    public static void Save()
    {
        lock (SaveGate)
        {
            try
            {
                Directory.CreateDirectory(Dir);

                string json;
                try
                {
                    Saving?.Invoke();
                    json = JsonSerializer.Serialize(Config, JsonOptions);
                }
                finally
                {
                    Saved?.Invoke();
                }
                if (string.IsNullOrWhiteSpace(json)) return;

                string tmp = ConfigFile + ".tmp";
                using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    var bytes = new UTF8Encoding(false).GetBytes(json);
                    fs.Write(bytes, 0, bytes.Length);
                    fs.Flush(true);
                }

                if (File.Exists(ConfigFile))
                {
                    // Прежняя целая версия остаётся рядом как .bak (пустой файл за копию не считаем).
                    string? backup = new FileInfo(ConfigFile).Length >= 2 ? ConfigFile + ".bak" : null;
                    File.Replace(tmp, ConfigFile, backup, true);
                }
                else
                {
                    File.Move(tmp, ConfigFile);
                }
            }
            catch (Exception ex)
            {
                Log(ex);
            }
        }
    }

    /// <summary>Отложенное сохранение (чтобы не писать файл на каждый пиксель перетаскивания).</summary>
    public static void ScheduleSave()
    {
        if (_saveTimer == null)
        {
            _saveTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
            _saveTimer.Tick += (s, e) =>
            {
                _saveTimer!.Stop();
                Save();
            };
        }
        _saveTimer.Stop();
        _saveTimer.Start();
    }

    public static void Log(Exception ex)
    {
        try
        {
            Directory.CreateDirectory(Dir);
            File.AppendAllText(LogFile, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {ex}\n\n");
        }
        catch
        {
            // логирование не должно ронять программу
        }
    }
}
