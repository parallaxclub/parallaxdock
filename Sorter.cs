using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows.Threading;

namespace ParallaxDock;

/// <summary>
/// Следит за рабочим столом и раскладывает файлы по вкладкам заборов согласно их правилам.
/// Первое подходящее правило побеждает (в порядке заборов и вкладок).
/// </summary>
internal sealed class DesktopSorter : IDisposable
{
    private FileSystemWatcher? _watcher;
    private readonly DispatcherTimer _timer;
    private readonly Dispatcher _dispatcher;
    private int _retries;

    public DesktopSorter()
    {
        _dispatcher = Dispatcher.CurrentDispatcher;
        _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        _timer.Tick += (s, e) =>
        {
            _timer.Stop();
            RunAuto();
        };
    }

    public void Start(bool sweepNow)
    {
        Stop();
        try
        {
            _watcher = new FileSystemWatcher(FileOps.DesktopDir)
            {
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName,
                EnableRaisingEvents = true
            };
            FileSystemEventHandler handler = (s, e) => Schedule();
            _watcher.Created += handler;
            _watcher.Renamed += (s, e) => Schedule();
        }
        catch (Exception ex)
        {
            ConfigStore.Log(ex);
        }

        if (sweepNow) Schedule();
    }

    public void Stop()
    {
        _timer.Stop();
        _watcher?.Dispose();
        _watcher = null;
    }

    public void Dispose() => Stop();

    private void Schedule()
    {
        _dispatcher.BeginInvoke(new Action(() =>
        {
            _timer.Stop();
            _timer.Start();
        }));
    }

    private void RunAuto()
    {
        var plan = Plan();
        if (plan.Count == 0) { _retries = 0; return; }

        var (_, failed) = Execute(plan);
        if (failed > 0 && _retries < 5)
        {
            // Файл мог быть занят (например, ещё скачивается) — пробуем позже.
            _retries++;
            _timer.Start();
        }
        else
        {
            _retries = 0;
        }
    }

    /// <summary>Что и куда будет перемещено (без самого перемещения).</summary>
    public List<(string Path, bool IsDir, TabConfig Tab)> Plan()
    {
        var result = new List<(string Path, bool IsDir, TabConfig Tab)>();
        string desktop = FileOps.DesktopDir;
        if (!Directory.Exists(desktop)) return result;

        var allTabs = ConfigStore.Config.Fences.SelectMany(f => f.Tabs).ToList();
        var ruleTabs = allTabs
            .Where(t => !t.Rules.IsEmpty &&
                        !string.Equals(t.FolderPath.TrimEnd('\\'), desktop.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (ruleTabs.Count == 0) return result;

        // Папки, которые показывают вкладки, трогать нельзя (иначе забор «съест» собственную папку).
        var protectedPaths = new HashSet<string>(
            allTabs.Select(t => t.FolderPath.TrimEnd('\\')), StringComparer.OrdinalIgnoreCase);

        foreach (var path in Directory.EnumerateFileSystemEntries(desktop))
        {
            try
            {
                if (protectedPaths.Contains(path.TrimEnd('\\'))) continue;
                if (string.Equals(Path.GetFileName(path), "desktop.ini", StringComparison.OrdinalIgnoreCase)) continue;

                var attr = File.GetAttributes(path);
                if ((attr & (FileAttributes.Hidden | FileAttributes.System)) != 0) continue;

                bool isDir = (attr & FileAttributes.Directory) != 0;
                var tab = ruleTabs.FirstOrDefault(t => RuleCategories.Matches(t.Rules, path, isDir));
                if (tab != null) result.Add((path, isDir, tab));
            }
            catch (Exception ex)
            {
                ConfigStore.Log(ex);
            }
        }

        return result;
    }

    public (int Moved, int Failed) Execute(List<(string Path, bool IsDir, TabConfig Tab)> plan)
    {
        int moved = 0, failed = 0;
        using var undoScope = UndoLog.Begin($"Автосортировка: {plan.Count} шт.");
        foreach (var item in plan)
        {
            try
            {
                FileOps.MoveInto(item.Path, item.Tab.FolderPath);
                moved++;
            }
            catch (Exception ex)
            {
                failed++;
                ConfigStore.Log(ex);
            }
        }
        return (moved, failed);
    }
}
