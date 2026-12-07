using System;
using System.IO;
using Microsoft.Win32;

namespace ParallaxDock;

internal static class FileOps
{
    public static string DesktopDir =>
        Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);

    public static string PublicDesktopDir =>
        Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory);

    /// <summary>Папка, где лежат ярлыки, перенесённые в док.</summary>
    public static string DockRoot => Path.Combine(ConfigStore.Dir, "Dock");

    /// <summary>Лежит ли элемент прямо в папке root (или в её подпапке, если deep).</summary>
    public static bool IsIn(string path, string root, bool deep = false)
    {
        if (string.IsNullOrEmpty(root)) return false;

        string clean = path.TrimEnd('\\', '/');
        string r = root.TrimEnd('\\', '/');

        string? parent = Path.GetDirectoryName(clean);
        if (parent == null) return false;
        if (string.Equals(parent, r, StringComparison.OrdinalIgnoreCase)) return true;

        return deep && parent.StartsWith(r + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Переносит файл или папку в destDir. Возвращает новый путь.</summary>
    public static string MoveInto(string source, string destDir, bool record = true)
    {
        source = source.TrimEnd('\\', '/');
        string? sourceParent = Path.GetDirectoryName(source);

        // Уже лежит в этой папке — ничего не делаем.
        if (string.Equals(sourceParent, destDir.TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase))
            return source;

        string dest = UniquePath(Path.Combine(destDir, Path.GetFileName(source)));

        if (Directory.Exists(source))
            Directory.Move(source, dest);
        else
            File.Move(source, dest);

        if (record) UndoLog.Record(source, dest);
        return dest;
    }

    internal static string UniquePath(string path)
    {
        if (!File.Exists(path) && !Directory.Exists(path)) return path;

        string dir = Path.GetDirectoryName(path)!;
        string name = Path.GetFileNameWithoutExtension(path);
        string ext = Path.GetExtension(path);

        for (int i = 2; ; i++)
        {
            string candidate = Path.Combine(dir, $"{name} ({i}){ext}");
            if (!File.Exists(candidate) && !Directory.Exists(candidate)) return candidate;
        }
    }

    public static void Recycle(string path)
    {
        if (Directory.Exists(path))
        {
            Microsoft.VisualBasic.FileIO.FileSystem.DeleteDirectory(
                path,
                Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs,
                Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin);
        }
        else
        {
            Microsoft.VisualBasic.FileIO.FileSystem.DeleteFile(
                path,
                Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs,
                Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin);
        }
    }
}

internal static class Autostart
{
    private const string KeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "ParallaxDock";

    public static bool IsEnabled()
    {
        using var key = Registry.CurrentUser.OpenSubKey(KeyPath);
        return key?.GetValue(ValueName) != null;
    }

    public static void Set(bool enabled)
    {
        using var key = Registry.CurrentUser.OpenSubKey(KeyPath, true);
        if (key == null) return;

        if (enabled)
            key.SetValue(ValueName, "\"" + Environment.ProcessPath + "\"");
        else
            key.DeleteValue(ValueName, false);
    }
}
