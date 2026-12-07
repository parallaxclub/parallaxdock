using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using Microsoft.Win32;

namespace ParallaxDock;

/// <summary>
/// Элементы Windows без обычного пути к файлу: Корзина, «Этот компьютер», Панель управления и т. п.
/// В доке они хранятся как «адрес оболочки» (например, ::{645FF040-5081-101B-9F08-00AA002F954E}).
/// </summary>
internal static class ShellItems
{
    public const string IdListFormat = "Shell IDList Array";

    private const int SIGDN_NORMALDISPLAY = 0;
    private const int SIGDN_DESKTOPABSOLUTEPARSING = unchecked((int)0x80028000);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHParseDisplayName(string name, IntPtr pbc, out IntPtr ppidl,
        uint sfgaoIn, out uint psfgaoOut);

    [DllImport("shell32.dll")]
    private static extern int SHGetNameFromIDList(IntPtr pidl, int sigdnName, out IntPtr ppszName);

    [DllImport("shell32.dll")]
    private static extern IntPtr ILCombine(IntPtr pidl1, IntPtr pidl2);

    [DllImport("shell32.dll")]
    private static extern void ILFree(IntPtr pidl);

    [DllImport("ole32.dll")]
    private static extern void CoTaskMemFree(IntPtr pv);

    public static bool IsVirtual(string path) =>
        path.StartsWith("::", StringComparison.Ordinal) ||
        path.StartsWith("shell:", StringComparison.OrdinalIgnoreCase);

    // Системные значки, которые Windows умеет показывать на рабочем столе, и ветки реестра,
    // где «Параметры значков рабочего стола» хранят, видны они или нет.
    private static readonly string[] DesktopIconIds =
    {
        "{645FF040-5081-101B-9F08-00AA002F954E}", // Корзина
        "{20D04FE0-3AEA-1069-A2D8-08002B30309D}", // Этот компьютер
        "{59031A47-3F72-44A7-89C5-5595FE6B30EE}", // Папка пользователя
        "{F02C1A0D-BE21-4350-88B0-7367FC96EF3C}", // Сеть
        "{5399E694-6CE5-4D6C-8FCE-1D8870FDCBA0}"  // Панель управления
    };

    private static readonly string[] HideKeys =
    {
        @"Software\Microsoft\Windows\CurrentVersion\Explorer\HideDesktopIcons\NewStartPanel",
        @"Software\Microsoft\Windows\CurrentVersion\Explorer\HideDesktopIcons\ClassicStartMenu"
    };

    /// <summary>Если это системный значок рабочего стола — его идентификатор в фигурных скобках.</summary>
    public static string? DesktopIconId(string path)
    {
        if (!path.StartsWith("::", StringComparison.Ordinal)) return null;
        string id = path.Substring(2).ToUpperInvariant();
        return Array.IndexOf(DesktopIconIds, id) >= 0 ? id : null;
    }

    /// <summary>
    /// Прячет или возвращает системный значок на рабочем столе.
    /// Возвращает true, если состояние реально поменялось (значок был виден / скрыт).
    /// </summary>
    public static bool SetDesktopIconHidden(string id, bool hidden)
    {
        bool changed = false;
        try
        {
            foreach (string keyPath in HideKeys)
            {
                using var key = Registry.CurrentUser.CreateSubKey(keyPath);
                if (key == null) continue;

                int now = key.GetValue(id) is int v ? v : 0;
                int want = hidden ? 1 : 0;
                if (now == want) continue;

                key.SetValue(id, want, RegistryValueKind.DWord);
                changed = true;
            }
        }
        catch (Exception ex)
        {
            ConfigStore.Log(ex);
        }
        return changed;
    }

    /// <summary>Есть ли такой элемент: обычный файл или папка, либо элемент оболочки.</summary>
    public static bool Exists(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        if (IsVirtual(path))
        {
            IntPtr pidl = ParsePidl(path);
            if (pidl == IntPtr.Zero) return false;
            Free(pidl);
            return true;
        }
        return File.Exists(path) || Directory.Exists(path);
    }

    /// <summary>Внутренний идентификатор элемента оболочки. Освобождать через <see cref="Free"/>.</summary>
    public static IntPtr ParsePidl(string parsingName)
    {
        try
        {
            return SHParseDisplayName(parsingName, IntPtr.Zero, out IntPtr pidl, 0, out _) == 0
                ? pidl
                : IntPtr.Zero;
        }
        catch
        {
            return IntPtr.Zero;
        }
    }

    public static void Free(IntPtr pidl)
    {
        if (pidl != IntPtr.Zero) ILFree(pidl);
    }

    private static string? GetName(IntPtr pidl, int sigdn)
    {
        try
        {
            if (SHGetNameFromIDList(pidl, sigdn, out IntPtr psz) != 0 || psz == IntPtr.Zero) return null;
            try { return Marshal.PtrToStringUni(psz); }
            finally { CoTaskMemFree(psz); }
        }
        catch
        {
            return null;
        }
    }

    /// <summary>Имя, как его показывает Проводник («Корзина», «Этот компьютер»…).</summary>
    public static string? DisplayName(string path)
    {
        IntPtr pidl = ParsePidl(path);
        if (pidl == IntPtr.Zero) return null;
        try { return GetName(pidl, SIGDN_NORMALDISPLAY); }
        finally { Free(pidl); }
    }

    public static void Open(string path)
    {
        string arg = path.StartsWith("::", StringComparison.Ordinal) ? "shell:" + path : path;
        Process.Start(new ProcessStartInfo("explorer.exe", arg) { UseShellExecute = true });
    }

    /// <summary>
    /// Что именно перетащили: обычные файлы и папки (пути) либо элементы оболочки вроде Корзины.
    /// </summary>
    public static List<string> FromDataObject(IDataObject data)
    {
        var result = new List<string>();

        try
        {
            if (data.GetDataPresent(DataFormats.FileDrop) && data.GetData(DataFormats.FileDrop) is string[] files)
            {
                result.AddRange(files);
                return result;
            }

            if (data.GetDataPresent(IdListFormat) && data.GetData(IdListFormat) is MemoryStream ms)
                ReadIdList(ms.ToArray(), result);
        }
        catch (Exception ex)
        {
            ConfigStore.Log(ex);
        }

        return result;
    }

    public static bool CanAccept(IDataObject data)
    {
        try
        {
            return data.GetDataPresent(DataFormats.FileDrop) || data.GetDataPresent(IdListFormat);
        }
        catch
        {
            return false;
        }
    }

    // Формат CIDA: число элементов, смещения (первое — папка-родитель), затем сами идентификаторы.
    private static void ReadIdList(byte[] b, List<string> result)
    {
        if (b.Length < 12) return;

        int count = BitConverter.ToInt32(b, 0);
        if (count <= 0 || b.Length < 8 + 4 * count) return;

        IntPtr mem = Marshal.AllocHGlobal(b.Length);
        try
        {
            Marshal.Copy(b, 0, mem, b.Length);
            IntPtr parent = mem + BitConverter.ToInt32(b, 4);

            for (int i = 0; i < count; i++)
            {
                int off = BitConverter.ToInt32(b, 8 + 4 * i);
                if (off <= 0 || off >= b.Length) continue;

                IntPtr full = ILCombine(parent, mem + off);
                if (full == IntPtr.Zero) continue;

                try
                {
                    string? name = GetName(full, SIGDN_DESKTOPABSOLUTEPARSING);
                    if (!string.IsNullOrEmpty(name)) result.Add(name);
                }
                finally
                {
                    ILFree(full);
                }
            }
        }
        finally
        {
            Marshal.FreeHGlobal(mem);
        }
    }
}
