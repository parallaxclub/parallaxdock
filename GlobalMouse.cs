using System;
using System.Runtime.InteropServices;

namespace ParallaxDock;

/// <summary>
/// Глобальный перехват нажатий кнопок мыши (в любом окне). Нужен, чтобы заборы могли снять выделение,
/// когда кликнули по рабочему столу или другому окну: сами заборы фокус не забирают и об этом не узнают.
/// </summary>
internal static class GlobalMouse
{
    public static event Action<int, int>? ButtonDown;

    private delegate IntPtr HookProc(int nCode, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct MsLlHookStruct
    {
        public int X;
        public int Y;
        public uint MouseData;
        public uint Flags;
        public uint Time;
        public IntPtr ExtraInfo;
    }

    private const int WH_MOUSE_LL = 14;
    private const int WM_LBUTTONDOWN = 0x0201;
    private const int WM_RBUTTONDOWN = 0x0204;
    private const int WM_MBUTTONDOWN = 0x0207;

    private static HookProc? _proc;   // держим ссылку, иначе сборщик мусора удалит делегат
    private static IntPtr _hook;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetWindowsHookEx(int idHook, HookProc lpfn, IntPtr hMod, uint dwThreadId);

    [DllImport("user32.dll")]
    private static extern bool UnhookWindowsHookEx(IntPtr hhk);

    [DllImport("user32.dll")]
    private static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandle(string? lpModuleName);

    public static void Start()
    {
        if (_hook != IntPtr.Zero) return;
        try
        {
            _proc = Callback;
            _hook = SetWindowsHookEx(WH_MOUSE_LL, _proc, GetModuleHandle(null), 0);
        }
        catch (Exception ex)
        {
            ConfigStore.Log(ex);
        }
    }

    public static void Stop()
    {
        if (_hook == IntPtr.Zero) return;
        UnhookWindowsHookEx(_hook);
        _hook = IntPtr.Zero;
    }

    private static IntPtr Callback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0)
        {
            int m = wParam.ToInt32();
            if (m == WM_LBUTTONDOWN || m == WM_RBUTTONDOWN || m == WM_MBUTTONDOWN)
            {
                try
                {
                    var info = Marshal.PtrToStructure<MsLlHookStruct>(lParam);
                    ButtonDown?.Invoke(info.X, info.Y);
                }
                catch { }
            }
        }
        return CallNextHookEx(_hook, nCode, wParam, lParam);
    }
}
