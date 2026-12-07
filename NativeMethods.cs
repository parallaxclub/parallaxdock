using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace ParallaxDock;

public sealed class FenceItem
{
    public FenceItem(string path, bool isDirectory, int iconSize = 32)
    {
        Path = path;
        IsDirectory = isDirectory;

        string fileName = System.IO.Path.GetFileName(path);
        string ext = System.IO.Path.GetExtension(path).ToLowerInvariant();
        // Как на рабочем столе Windows: у ярлыков расширение не показываем.
        Name = (!isDirectory && (ext == ".lnk" || ext == ".url"))
            ? System.IO.Path.GetFileNameWithoutExtension(path)
            : fileName;

        Icon = IconProvider.Get(path, iconSize);
    }

    public string Path { get; }
    public string Name { get; }
    public bool IsDirectory { get; }
    public ImageSource? Icon { get; }
}

internal static class IconProvider
{
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct SHFILEINFO
    {
        public IntPtr hIcon;
        public int iIcon;
        public uint dwAttributes;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string szDisplayName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 80)]
        public string szTypeName;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr SHGetFileInfo(string pszPath, uint dwFileAttributes,
        ref SHFILEINFO psfi, uint cbFileInfo, uint uFlags);

    // Тот же вызов, но для элемента оболочки без пути (Корзина и т. п.) — по внутреннему идентификатору.
    [DllImport("shell32.dll", EntryPoint = "SHGetFileInfoW", CharSet = CharSet.Unicode)]
    private static extern IntPtr SHGetFileInfoPidl(IntPtr pidl, uint dwFileAttributes,
        ref SHFILEINFO psfi, uint cbFileInfo, uint uFlags);

    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(IntPtr hIcon);

    private const uint SHGFI_PIDL = 0x8;
    private const uint SHGFI_ICON = 0x100;
    private const uint SHGFI_LARGEICON = 0x0;
    private const uint SHGFI_SYSICONINDEX = 0x4000;
    private const uint SHGFI_OVERLAYINDEX = 0x40;
    private const int ILD_TRANSPARENT = 0x1;

    private static readonly Guid IID_IImageList = new("46EB5926-582E-4017-9FDF-E8998DAA0950");

    // Системный список иконок больших размеров (48 и 256 px).
    [ComImport, Guid("46EB5926-582E-4017-9FDF-E8998DAA0950"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IImageList
    {
        [PreserveSig] int Add(IntPtr hbmImage, IntPtr hbmMask, ref int pi);
        [PreserveSig] int ReplaceIcon(int i, IntPtr hicon, ref int pi);
        [PreserveSig] int SetOverlayImage(int iImage, int iOverlay);
        [PreserveSig] int Replace(int i, IntPtr hbmImage, IntPtr hbmMask);
        [PreserveSig] int AddMasked(IntPtr hbmImage, int crMask, ref int pi);
        [PreserveSig] int Draw(IntPtr pimldp);
        [PreserveSig] int Remove(int i);
        [PreserveSig] int GetIcon(int i, int flags, out IntPtr picon);
    }

    [DllImport("shell32.dll", EntryPoint = "#727")]
    private static extern int SHGetImageList(int iImageList, ref Guid riid, out IImageList ppv);

    // Кэш иконок: не дёргаем Shell на каждую перерисовку списка.
    private static readonly Dictionary<string, ImageSource?> Cache = new();

    public static ImageSource? Get(string path, int px = 32)
    {
        // Корзина меняет значок (пустая/полная), поэтому для элементов оболочки кэш не используем.
        if (ShellItems.IsVirtual(path)) return Load(path, px);

        string key = px + "|" + path;
        try
        {
            if (!Directory.Exists(path))
                key = px + "|" + path + "|" + File.GetLastWriteTimeUtc(path).Ticks;
        }
        catch
        {
            // ключ по одному пути
        }

        if (Cache.TryGetValue(key, out var cached)) return cached;

        var icon = Load(path, px);
        if (Cache.Count > 600) Cache.Clear();
        Cache[key] = icon;
        return icon;
    }

    /// <summary>Крупные иконки (больше 32 px): берём из системного списка нужного размера.</summary>
    private static ImageSource? LoadBig(string path, int px)
    {
        IntPtr hIcon = IntPtr.Zero;
        try
        {
            var info = new SHFILEINFO();
            IntPtr r = QueryInfo(path, ref info, SHGFI_SYSICONINDEX | SHGFI_OVERLAYINDEX);
            if (r == IntPtr.Zero) return null;

            int shil = px <= 48 ? 2 /* SHIL_EXTRALARGE: 48 px */ : 4 /* SHIL_JUMBO: 256 px */;
            Guid iid = IID_IImageList;
            if (SHGetImageList(shil, ref iid, out IImageList? list) != 0 || list == null) return null;

            int index = info.iIcon & 0xFFFFFF;
            int overlay = (info.iIcon >> 24) & 0xF; // стрелка на ярлыках
            if (list.GetIcon(index, ILD_TRANSPARENT | (overlay << 8), out hIcon) != 0 || hIcon == IntPtr.Zero)
                return null;

            var src = Imaging.CreateBitmapSourceFromHIcon(
                hIcon, Int32Rect.Empty, BitmapSizeOptions.FromWidthAndHeight(px, px));
            src.Freeze();
            return src;
        }
        catch (Exception ex)
        {
            ConfigStore.Log(ex);
            return null;
        }
        finally
        {
            if (hIcon != IntPtr.Zero) DestroyIcon(hIcon);
        }
    }

    /// <summary>SHGetFileInfo и для обычных путей, и для элементов оболочки.</summary>
    private static IntPtr QueryInfo(string path, ref SHFILEINFO info, uint flags)
    {
        uint size = (uint)Marshal.SizeOf<SHFILEINFO>();

        if (!ShellItems.IsVirtual(path))
            return SHGetFileInfo(path, 0, ref info, size, flags);

        IntPtr pidl = ShellItems.ParsePidl(path);
        if (pidl == IntPtr.Zero) return IntPtr.Zero;
        try
        {
            return SHGetFileInfoPidl(pidl, 0, ref info, size, flags | SHGFI_PIDL);
        }
        finally
        {
            ShellItems.Free(pidl);
        }
    }

    private static ImageSource? Load(string path, int px)
    {
        if (px > 32)
        {
            var big = LoadBig(path, px);
            if (big != null) return big;
        }

        try
        {
            var info = new SHFILEINFO();
            QueryInfo(path, ref info, SHGFI_ICON | SHGFI_LARGEICON);

            if (info.hIcon == IntPtr.Zero) return null;

            try
            {
                var src = Imaging.CreateBitmapSourceFromHIcon(
                    info.hIcon, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
                src.Freeze();
                return src;
            }
            finally
            {
                DestroyIcon(info.hIcon);
            }
        }
        catch (Exception ex)
        {
            ConfigStore.Log(ex);
            return null;
        }
    }
}

internal struct RECT
{
    public int Left, Top, Right, Bottom;
}

internal struct POINT
{
    public int X, Y;
}

[StructLayout(LayoutKind.Sequential)]
internal struct MONITORINFO
{
    public int cbSize;
    public RECT rcMonitor;
    public RECT rcWork;
    public uint dwFlags;
}

internal static class NativeMethods
{
    // ================= Окно: стиль, углы, размытие =================

    private const int GWL_EXSTYLE = -20;
    private const int WS_EX_TOOLWINDOW = 0x00000080;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern int GetWindowLong(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

    private const int GWL_STYLE = -16;
    private const int WS_MAXIMIZEBOX = 0x00010000;
    public const int WM_SYSCOMMAND = 0x0112;
    public const int SC_MAXIMIZE = 0xF030;

    /// <summary>
    /// Убирает у окна право «разворачиваться»: без этого Windows (Aero Snap) растягивает забор на весь экран,
    /// если дотащить его до верхнего края, а у свёрнутого забора это ломает размер.
    /// </summary>
    public static void DisableMaximize(IntPtr hwnd)
    {
        int style = GetWindowLong(hwnd, GWL_STYLE);
        SetWindowLong(hwnd, GWL_STYLE, style & ~WS_MAXIMIZEBOX);
    }

    /// <summary>Не показывать окно в Alt+Tab.</summary>
    public static void MakeToolWindow(IntPtr hwnd)
    {
        int ex = GetWindowLong(hwnd, GWL_EXSTYLE);
        SetWindowLong(hwnd, GWL_EXSTYLE, ex | WS_EX_TOOLWINDOW);
    }

    private const int WS_EX_NOACTIVATE = 0x08000000;

    /// <summary>Окно-панель: не в Alt+Tab и не забирает фокус при клике (как док).</summary>
    public static void MakeNoActivateTool(IntPtr hwnd)
    {
        int ex = GetWindowLong(hwnd, GWL_EXSTYLE);
        SetWindowLong(hwnd, GWL_EXSTYLE, ex | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE);
    }

    /// <summary>Тёмная рамка заголовка окна (Windows 10 1809+ / 11).</summary>
    public static void EnableDarkTitleBar(IntPtr hwnd)
    {
        int dark = 1;
        DwmSetWindowAttribute(hwnd, 20 /* DWMWA_USE_IMMERSIVE_DARK_MODE */, ref dark, sizeof(int));
    }

    [DllImport("kernel32.dll")]
    private static extern bool SetProcessWorkingSetSize(IntPtr process, IntPtr minSize, IntPtr maxSize);

    /// <summary>Сборка мусора и сброс рабочего набора: программа в простое занимает меньше памяти.</summary>
    public static void TrimWorkingSet()
    {
        try
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            SetProcessWorkingSetSize(
                System.Diagnostics.Process.GetCurrentProcess().Handle, new IntPtr(-1), new IntPtr(-1));
        }
        catch
        {
            // не критично
        }
    }

    /// <summary>Скруглённые углы Windows 11.</summary>
    public static void RoundCorners(IntPtr hwnd)
    {
        int round = 2; // DWMWCP_ROUND
        DwmSetWindowAttribute(hwnd, 33 /* DWMWA_WINDOW_CORNER_PREFERENCE */, ref round, sizeof(int));
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct AccentPolicy
    {
        public int AccentState;
        public int AccentFlags;
        public int GradientColor;
        public int AnimationId;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WindowCompositionAttributeData
    {
        public int Attribute;
        public IntPtr Data;
        public int SizeOfData;
    }

    [DllImport("user32.dll")]
    private static extern int SetWindowCompositionAttribute(IntPtr hwnd, ref WindowCompositionAttributeData data);

    private const int WCA_ACCENT_POLICY = 19;

    private static void SetAccent(IntPtr hwnd, int state)
    {
        var accent = new AccentPolicy
        {
            AccentState = state,
            AccentFlags = 2,
            GradientColor = 0x01000000 // почти прозрачный чёрный; основной тон рисуем сами поверх
        };

        int size = Marshal.SizeOf(accent);
        IntPtr ptr = Marshal.AllocHGlobal(size);
        try
        {
            Marshal.StructureToPtr(accent, ptr, false);
            var data = new WindowCompositionAttributeData
            {
                Attribute = WCA_ACCENT_POLICY,
                Data = ptr,
                SizeOfData = size
            };
            SetWindowCompositionAttribute(hwnd, ref data);
        }
        finally
        {
            Marshal.FreeHGlobal(ptr);
        }
    }

    private static void SetSystemBackdrop(IntPtr hwnd, int type)
    {
        int dark = 1;
        DwmSetWindowAttribute(hwnd, 20 /* DWMWA_USE_IMMERSIVE_DARK_MODE */, ref dark, sizeof(int));
        DwmSetWindowAttribute(hwnd, 38 /* DWMWA_SYSTEMBACKDROP_TYPE */, ref type, sizeof(int));
    }

    private const int WS_SYSMENU = 0x00080000;
    private const uint SWP_FRAMECHANGED = 0x0020;

    /// <summary>
    /// Прячет (или возвращает) стандартные кнопки заголовка Windows. На прозрачном окне они просвечивают
    /// «призраками» под нашими кнопками, поэтому для стекла их убираем.
    /// </summary>
    public static void SetNativeCaptionButtons(IntPtr hwnd, bool visible)
    {
        int style = GetWindowLong(hwnd, GWL_STYLE);
        int newStyle = visible ? (style | WS_SYSMENU) : (style & ~WS_SYSMENU);
        if (newStyle == style) return;

        SetWindowLong(hwnd, GWL_STYLE, newStyle);
        SetWindowPos(hwnd, IntPtr.Zero, 0, 0, 0, 0,
            SWP_NOMOVE | SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE | SWP_FRAMECHANGED);
    }

    /// <summary>Выключает любое размытие и системный фон окна.</summary>
    public static void ClearBackdrop(IntPtr hwnd)
    {
        SetAccent(hwnd, 0);
        SetSystemBackdrop(hwnd, 1 /* DWMSBT_NONE */);
    }

    /// <summary>Включает выбранный режим размытия (только для окон без AllowsTransparency).</summary>
    public static void ApplyBackdrop(IntPtr hwnd, BlurMode mode)
    {
        switch (mode)
        {
            case BlurMode.AccentBlur: SetAccent(hwnd, 3); break;
            case BlurMode.AccentAcrylic: SetAccent(hwnd, 4); break;
            case BlurMode.SystemAcrylic: SetSystemBackdrop(hwnd, 3); break;
            case BlurMode.Mica: SetSystemBackdrop(hwnd, 2); break;
        }
    }

    // ================= Окна: порядок, видимость, координаты =================

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter,
        int x, int y, int cx, int cy, uint flags);

    [DllImport("user32.dll")]
    public static extern bool IsIconic(IntPtr hWnd);

    [DllImport("user32.dll")]
    public static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll")]
    public static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    public static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    public static extern bool GetWindowRect(IntPtr hWnd, out RECT rect);

    [DllImport("user32.dll")]
    public static extern bool GetCursorPos(out POINT point);

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);

    public static bool IsAltDown() => (GetAsyncKeyState(0x12) & 0x8000) != 0;

    public const int WM_WINDOWPOSCHANGING = 0x0046;
    public const int WM_MOVING = 0x0216;
    private const uint SWP_NOSIZE = 0x0001;
    private const uint SWP_NOMOVE = 0x0002;
    private const uint SWP_NOZORDER = 0x0004;
    private const uint SWP_NOACTIVATE = 0x0010;
    private static readonly IntPtr HWND_BOTTOM = new IntPtr(1);

    /// <summary>true во время Peek: разрешаем окнам подниматься над остальными.</summary>
    public static bool AllowZOrder;

    [StructLayout(LayoutKind.Sequential)]
    private struct WINDOWPOS
    {
        public IntPtr hwnd;
        public IntPtr hwndInsertAfter;
        public int x;
        public int y;
        public int cx;
        public int cy;
        public uint flags;
    }

    /// <summary>Подменяет порядок окон так, чтобы забор всегда оставался внизу.</summary>
    public static void ForceBottom(IntPtr lParam)
    {
        if (AllowZOrder) return;

        var pos = Marshal.PtrToStructure<WINDOWPOS>(lParam);
        if ((pos.flags & SWP_NOZORDER) == 0)
        {
            pos.hwndInsertAfter = HWND_BOTTOM;
            Marshal.StructureToPtr(pos, lParam, false);
        }
    }

    public static void SendToBottom(IntPtr hwnd)
    {
        SetWindowPos(hwnd, HWND_BOTTOM, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
    }

    // ================= Привязка при перетаскивании (WM_MOVING) =================

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromRect(ref RECT rect, uint flags);

    [DllImport("user32.dll")]
    private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFO info);

    /// <summary>
    /// Двигает прямоугольник из lParam (WM_MOVING), чтобы он «прилипал» к краям экрана,
    /// другим заборам и (опционально) к сетке. Возвращает true, если прямоугольник изменён.
    /// </summary>
    public static bool SnapMoving(IntPtr lParam, IReadOnlyList<RECT> others, bool snapEdges, int grid)
    {
        const int Threshold = 12;

        var r = Marshal.PtrToStructure<RECT>(lParam);

        var mi = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
        IntPtr mon = MonitorFromRect(ref r, 2 /* MONITOR_DEFAULTTONEAREST */);
        bool haveWork = mon != IntPtr.Zero && GetMonitorInfo(mon, ref mi);
        RECT work = mi.rcWork;

        int dx = 0, dy = 0;
        int bestX = int.MaxValue, bestY = int.MaxValue;

        void CheckX(int mine, int target)
        {
            int d = target - mine;
            if (Math.Abs(d) <= Threshold && Math.Abs(d) < bestX) { bestX = Math.Abs(d); dx = d; }
        }

        void CheckY(int mine, int target)
        {
            int d = target - mine;
            if (Math.Abs(d) <= Threshold && Math.Abs(d) < bestY) { bestY = Math.Abs(d); dy = d; }
        }

        if (snapEdges)
        {
            if (haveWork)
            {
                CheckX(r.Left, work.Left);
                CheckX(r.Right, work.Right);
                CheckY(r.Top, work.Top);
                CheckY(r.Bottom, work.Bottom);
            }

            foreach (var o in others)
            {
                CheckX(r.Left, o.Right);
                CheckX(r.Right, o.Left);
                CheckX(r.Left, o.Left);
                CheckX(r.Right, o.Right);
                CheckY(r.Top, o.Bottom);
                CheckY(r.Bottom, o.Top);
                CheckY(r.Top, o.Top);
                CheckY(r.Bottom, o.Bottom);
            }
        }

        if (grid > 0 && haveWork)
        {
            if (bestX == int.MaxValue)
            {
                int rel = r.Left - work.Left;
                dx = (int)(Math.Round(rel / (double)grid) * grid) - rel;
            }
            if (bestY == int.MaxValue)
            {
                int rel = r.Top - work.Top;
                dy = (int)(Math.Round(rel / (double)grid) * grid) - rel;
            }
        }

        if (dx == 0 && dy == 0) return false;

        r.Left += dx;
        r.Right += dx;
        r.Top += dy;
        r.Bottom += dy;
        Marshal.StructureToPtr(r, lParam, false);
        return true;
    }

    // ================= Глобальная горячая клавиша =================

    public const uint MOD_ALT = 0x0001;
    public const uint MOD_CONTROL = 0x0002;
    public const uint MOD_NOREPEAT = 0x4000;
    public const int WM_HOTKEY = 0x0312;

    [DllImport("user32.dll")]
    public static extern bool RegisterHotKey(IntPtr hWnd, int id, uint modifiers, uint vk);

    [DllImport("user32.dll")]
    public static extern bool UnregisterHotKey(IntPtr hWnd, int id);
}

/// <summary>Показ/скрытие настоящих иконок рабочего стола Windows.</summary>
internal static class DesktopIcons
{
    private delegate bool EnumProc(IntPtr hWnd, IntPtr lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindow(string? className, string? windowName);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindowEx(IntPtr parent, IntPtr after, string? className, string? windowName);

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumProc proc, IntPtr lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr hWnd, StringBuilder text, int maxCount);

    private static IntPtr FindDefView()
    {
        IntPtr progman = FindWindow("Progman", null);
        if (progman != IntPtr.Zero)
        {
            IntPtr dv = FindWindowEx(progman, IntPtr.Zero, "SHELLDLL_DefView", null);
            if (dv != IntPtr.Zero) return dv;
        }

        // Иногда список иконок живёт внутри одного из окон WorkerW.
        IntPtr found = IntPtr.Zero;
        EnumWindows((h, l) =>
        {
            var sb = new StringBuilder(64);
            GetClassName(h, sb, sb.Capacity);
            if (sb.ToString() == "WorkerW")
            {
                IntPtr dv = FindWindowEx(h, IntPtr.Zero, "SHELLDLL_DefView", null);
                if (dv != IntPtr.Zero)
                {
                    found = dv;
                    return false;
                }
            }
            return true;
        }, IntPtr.Zero);
        return found;
    }

    private static IntPtr FindListView()
    {
        IntPtr defView = FindDefView();
        return defView == IntPtr.Zero
            ? IntPtr.Zero
            : FindWindowEx(defView, IntPtr.Zero, "SysListView32", null);
    }

    [DllImport("user32.dll", EntryPoint = "PostMessageW")]
    private static extern bool PostMsg(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    /// <summary>Просит Проводник перечитать рабочий стол (как клавиша F5).</summary>
    public static void Refresh()
    {
        try
        {
            IntPtr defView = FindDefView();
            if (defView != IntPtr.Zero)
                PostMsg(defView, 0x0111 /* WM_COMMAND */, (IntPtr)0x7103 /* обновить */, IntPtr.Zero);
        }
        catch (Exception ex)
        {
            ConfigStore.Log(ex);
        }
    }

    public static bool Available => FindListView() != IntPtr.Zero;

    public static bool IsHidden()
    {
        IntPtr lv = FindListView();
        return lv != IntPtr.Zero && !NativeMethods.IsWindowVisible(lv);
    }

    public static void SetHidden(bool hidden)
    {
        IntPtr lv = FindListView();
        if (lv == IntPtr.Zero) return;
        NativeMethods.ShowWindow(lv, hidden ? 0 /* SW_HIDE */ : 5 /* SW_SHOW */);
    }
}
