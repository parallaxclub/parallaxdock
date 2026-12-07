using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace ParallaxDock;

public sealed class UndoEntry
{
    public string From { get; set; } = "";
    public string To { get; set; } = "";
}

/// <summary>Одно действие пользователя (например, перенос 5 файлов в забор) — отменяется целиком.</summary>
public sealed class UndoBatch
{
    public string Title { get; set; } = "";
    public DateTime Time { get; set; } = DateTime.Now;
    public List<UndoEntry> Entries { get; set; } = new();

    [JsonIgnore]
    public string ShortTitle => Title.Length > 38 ? Title.Substring(0, 37) + "…" : Title;
}

/// <summary>Журнал перемещений файлов. Хранится в undo.json, переживает перезапуск.</summary>
internal static class UndoLog
{
    private const int MaxBatches = 20;

    private static readonly object Gate = new();
    private static List<UndoBatch> _batches = new();
    private static UndoBatch? _open;
    private static int _depth;
    private static bool _loaded;

    private static string FilePath => Path.Combine(ConfigStore.Dir, "undo.json");

    private static void EnsureLoaded()
    {
        if (_loaded) return;
        _loaded = true;

        try
        {
            if (File.Exists(FilePath))
                _batches = JsonSerializer.Deserialize<List<UndoBatch>>(File.ReadAllText(FilePath)) ?? new();
        }
        catch (Exception ex)
        {
            ConfigStore.Log(ex);
            _batches = new();
        }
    }

    private static void Save()
    {
        try
        {
            Directory.CreateDirectory(ConfigStore.Dir);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(_batches));
        }
        catch (Exception ex)
        {
            ConfigStore.Log(ex);
        }
    }

    private static void Push(UndoBatch batch)
    {
        _batches.Add(batch);
        while (_batches.Count > MaxBatches) _batches.RemoveAt(0);
        Save();
    }

    public static UndoBatch? Last
    {
        get
        {
            lock (Gate)
            {
                EnsureLoaded();
                return _batches.Count > 0 ? _batches[^1] : null;
            }
        }
    }

    /// <summary>Все перемещения внутри using-блока попадут в одну запись журнала.</summary>
    public static IDisposable Begin(string title)
    {
        lock (Gate)
        {
            EnsureLoaded();
            if (_depth == 0) _open = new UndoBatch { Title = title };
            _depth++;
        }
        return new Scope();
    }

    private sealed class Scope : IDisposable
    {
        private bool _done;

        public void Dispose()
        {
            if (_done) return;
            _done = true;

            lock (Gate)
            {
                if (--_depth > 0) return;

                var batch = _open;
                _open = null;
                if (batch != null && batch.Entries.Count > 0) Push(batch);
            }
        }
    }

    public static void Record(string from, string to)
    {
        lock (Gate)
        {
            EnsureLoaded();

            var entry = new UndoEntry { From = from, To = to };
            if (_open != null)
            {
                _open.Entries.Add(entry);
                return;
            }

            var single = new UndoBatch { Title = $"Перемещение «{Path.GetFileName(to)}»" };
            single.Entries.Add(entry);
            Push(single);
        }
    }

    /// <summary>Возвращает последнюю запись на прежние места. Сама отмена в журнал не пишется.</summary>
    public static (int Restored, int Skipped) UndoLast()
    {
        UndoBatch batch;
        lock (Gate)
        {
            EnsureLoaded();
            if (_batches.Count == 0) return (0, 0);

            batch = _batches[^1];
            _batches.RemoveAt(_batches.Count - 1);
            Save();
        }

        int restored = 0, skipped = 0;
        foreach (var e in Enumerable.Reverse(batch.Entries))
        {
            try
            {
                bool isDir = Directory.Exists(e.To);
                if (!isDir && !File.Exists(e.To))
                {
                    skipped++; // файл уже переехал или удалён
                    continue;
                }

                string? parent = Path.GetDirectoryName(e.From);
                if (parent == null)
                {
                    skipped++;
                    continue;
                }

                Directory.CreateDirectory(parent);
                string dest = FileOps.UniquePath(e.From);

                if (isDir) Directory.Move(e.To, dest);
                else File.Move(e.To, dest);

                restored++;
            }
            catch (Exception ex)
            {
                skipped++;
                ConfigStore.Log(ex);
            }
        }

        return (restored, skipped);
    }
}
