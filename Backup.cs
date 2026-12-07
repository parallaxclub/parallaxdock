using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text.Json;

namespace ParallaxDock;

/// <summary>Резервные копии: автоматические (config.json) и ручные (zip, с файлами заборов или без).</summary>
internal static class Backup
{
    private const int KeepAuto = 10;

    public static string Dir => Path.Combine(ConfigStore.Dir, "Backups");

    private sealed class BackupMeta
    {
        public string App { get; set; } = "";
        public string FencesRoot { get; set; } = "";
        public bool WithFiles { get; set; }
        public string Created { get; set; } = "";
    }

    /// <summary>Копия config.json при запуске (не чаще раза в 6 часов). Хранится последние 10.</summary>
    public static void Auto(string prefix = "config", bool force = false)
    {
        try
        {
            string cfg = ConfigStore.ConfigPath;
            if (!File.Exists(cfg)) return;

            // Пустой или битый файл копировать нельзя: он вытеснил бы хорошие копии.
            if (new FileInfo(cfg).Length < 2) return;
            using (JsonDocument.Parse(File.ReadAllText(cfg))) { }

            Directory.CreateDirectory(Dir);
            var existing = new DirectoryInfo(Dir).GetFiles("*.json")
                .OrderByDescending(f => f.CreationTimeUtc).ToList();

            if (!force && existing.Count > 0 &&
                DateTime.UtcNow - existing[0].CreationTimeUtc < TimeSpan.FromHours(6))
                return;

            File.Copy(cfg, Path.Combine(Dir, $"{prefix}-{DateTime.Now:yyyyMMdd-HHmmss}.json"), true);

            foreach (var old in existing.Skip(KeepAuto - 1))
            {
                try { old.Delete(); } catch { /* не критично */ }
            }
        }
        catch (Exception ex)
        {
            ConfigStore.Log(ex);
        }
    }

    /// <summary>Сохраняет настройки (и, если нужно, файлы из заборов) в zip.</summary>
    public static (int Files, int Skipped) Export(string zipPath, bool withFiles)
    {
        ConfigStore.Save();
        if (File.Exists(zipPath)) File.Delete(zipPath);

        int files = 0, skipped = 0;
        using var zip = ZipFile.Open(zipPath, ZipArchiveMode.Create);

        zip.CreateEntryFromFile(ConfigStore.ConfigPath, "config.json", CompressionLevel.Optimal);

        var meta = new BackupMeta
        {
            App = "ParallaxDock",
            FencesRoot = ConfigStore.FencesRoot,
            WithFiles = withFiles,
            Created = DateTime.Now.ToString("s")
        };
        var metaEntry = zip.CreateEntry("backup.json");
        using (var writer = new StreamWriter(metaEntry.Open()))
            writer.Write(JsonSerializer.Serialize(meta));

        if (withFiles && Directory.Exists(ConfigStore.FencesRoot))
        {
            foreach (var path in Directory.EnumerateFiles(ConfigStore.FencesRoot, "*", SearchOption.AllDirectories))
            {
                try
                {
                    string rel = Path.GetRelativePath(ConfigStore.FencesRoot, path).Replace('\\', '/');
                    zip.CreateEntryFromFile(path, "Fences/" + rel, CompressionLevel.Optimal);
                    files++;
                }
                catch (Exception ex)
                {
                    skipped++;
                    ConfigStore.Log(ex);
                }
            }
        }

        return (files, skipped);
    }

    /// <summary>Восстанавливает настройки из zip. Возвращает текст ошибки или null.</summary>
    public static string? Import(string zipPath)
    {
        try
        {
            using var zip = ZipFile.OpenRead(zipPath);

            var cfgEntry = zip.GetEntry("config.json");
            if (cfgEntry == null) return "В архиве нет config.json — это не копия Parallax Dock.";

            string json;
            using (var reader = new StreamReader(cfgEntry.Open())) json = reader.ReadToEnd();

            var cfg = ConfigStore.Parse(json);
            if (cfg == null) return "Не удалось прочитать настройки из архива.";

            string? originalRoot = null;
            var metaEntry = zip.GetEntry("backup.json");
            if (metaEntry != null)
            {
                try
                {
                    using var reader = new StreamReader(metaEntry.Open());
                    originalRoot = JsonSerializer.Deserialize<BackupMeta>(reader.ReadToEnd())?.FencesRoot;
                }
                catch
                {
                    // без метаданных пути просто не пересчитываются
                }
            }

            // Страховка: текущие настройки сохраняем, прежде чем что-то менять.
            Auto("before-restore", force: true);

            const string prefix = "Fences/";
            string root = Path.GetFullPath(ConfigStore.FencesRoot) + Path.DirectorySeparatorChar;

            foreach (var entry in zip.Entries)
            {
                if (!entry.FullName.StartsWith(prefix, StringComparison.Ordinal) || entry.Name.Length == 0) continue;

                string target = Path.GetFullPath(Path.Combine(ConfigStore.FencesRoot, entry.FullName.Substring(prefix.Length)));
                if (!target.StartsWith(root, StringComparison.OrdinalIgnoreCase)) continue; // защита от «../»
                if (File.Exists(target)) continue; // существующие файлы не трогаем

                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                entry.ExtractToFile(target, false);
            }

            ConfigStore.Replace(cfg, originalRoot);
            return null;
        }
        catch (Exception ex)
        {
            ConfigStore.Log(ex);
            return ex.Message;
        }
    }
}
