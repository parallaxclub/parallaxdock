using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace ParallaxDock;

internal static class RuleCategories
{
    public static readonly (string Key, string Name, string[] Exts)[] All =
    {
        ("shortcuts", "Ярлыки", new[] { ".lnk", ".url" }),
        ("folders", "Папки", Array.Empty<string>()),
        ("apps", "Программы", new[] { ".exe", ".msi", ".bat", ".cmd", ".ps1", ".jar" }),
        ("docs", "Документы", new[] { ".doc", ".docx", ".pdf", ".txt", ".rtf", ".odt", ".xls", ".xlsx", ".ppt", ".pptx", ".csv", ".md" }),
        ("images", "Изображения", new[] { ".png", ".jpg", ".jpeg", ".gif", ".bmp", ".webp", ".svg", ".ico", ".tif", ".tiff", ".heic" }),
        ("video", "Видео", new[] { ".mp4", ".mkv", ".avi", ".mov", ".wmv", ".webm", ".flv" }),
        ("audio", "Музыка", new[] { ".mp3", ".wav", ".flac", ".ogg", ".m4a", ".aac" }),
        ("archives", "Архивы", new[] { ".zip", ".rar", ".7z", ".tar", ".gz", ".iso" }),
    };

    public static bool Matches(FenceRules rules, string path, bool isDir)
    {
        if (rules.IsEmpty) return false;

        string name = Path.GetFileName(path);
        string ext = Path.GetExtension(path).ToLowerInvariant();

        foreach (var key in rules.Categories)
        {
            var cat = All.FirstOrDefault(c => c.Key == key);
            if (cat.Key == null) continue;

            if (key == "folders")
            {
                if (isDir) return true;
                continue;
            }
            if (!isDir && cat.Exts.Contains(ext)) return true;
        }

        if (!isDir && !string.IsNullOrWhiteSpace(rules.Extensions))
        {
            var parts = rules.Extensions.Split(new[] { ' ', ',', ';' }, StringSplitOptions.RemoveEmptyEntries);
            foreach (var raw in parts)
            {
                string e = raw.StartsWith('.') ? raw : "." + raw;
                if (e.Equals(ext, StringComparison.OrdinalIgnoreCase)) return true;
            }
        }

        if (!string.IsNullOrWhiteSpace(rules.NameMask))
        {
            var masks = rules.NameMask.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            foreach (var mask in masks)
            {
                string pattern = "^" + Regex.Escape(mask).Replace("\\*", ".*").Replace("\\?", ".") + "$";
                if (Regex.IsMatch(name, pattern, RegexOptions.IgnoreCase)) return true;
            }
        }

        return false;
    }
}
