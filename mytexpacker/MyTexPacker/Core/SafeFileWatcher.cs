using System.Collections.Concurrent;
using System.IO;

namespace MyTexPacker.Core;

public enum FileChangeType
{
    Modified,
    Created,
    Deleted
}

public record FileChangeBatch(
    IReadOnlyList<string> ModifiedFiles,
    IReadOnlyList<string> CreatedFiles,
    IReadOnlyList<string> DeletedFiles);

/// <summary>
/// Debounced, coalesced FileSystemWatcher designed specifically to handle rapid batch exports
/// (such as Blender re-rendering animation frames) without blocking the UI thread or causing file-lock storms.
/// </summary>
public sealed class SafeFileWatcher : IDisposable
{
    private readonly object _sync = new();
    private readonly Dictionary<string, FileSystemWatcher> _watchers = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _watchedFolders = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, FileChangeType> _pendingChanges = new(StringComparer.OrdinalIgnoreCase);
    private readonly System.Timers.Timer _debounceTimer;
    private bool _disposed;
    private bool _enabled = true;

    public event Action<FileChangeBatch>? ChangesReady;

    public bool Enabled
    {
        get => _enabled;
        set
        {
            _enabled = value;
            lock (_sync)
            {
                foreach (var w in _watchers.Values)
                {
                    try { w.EnableRaisingEvents = value; } catch { }
                }
            }
        }
    }

    public SafeFileWatcher(double debounceMs = 400)
    {
        _debounceTimer = new System.Timers.Timer(debounceMs)
        {
            AutoReset = false
        };
        _debounceTimer.Elapsed += (_, _) => FlushChanges();
    }

    public void UpdateWatchTargets(IEnumerable<string> spriteFilePaths, IEnumerable<string> explicitFolders)
    {
        lock (_sync)
        {
            if (_disposed) return;

            var neededDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            _watchedFolders.Clear();

            foreach (var folder in explicitFolders)
            {
                if (!string.IsNullOrWhiteSpace(folder) && Directory.Exists(folder))
                {
                    var full = Path.GetFullPath(folder);
                    _watchedFolders.Add(full);
                    neededDirs.Add(full);
                }
            }

            foreach (var file in spriteFilePaths)
            {
                var dir = Path.GetDirectoryName(file);
                if (!string.IsNullOrWhiteSpace(dir) && Directory.Exists(dir))
                {
                    var full = Path.GetFullPath(dir);
                    bool coveredByRecursive = _watchedFolders.Any(f =>
                        full.StartsWith(f, StringComparison.OrdinalIgnoreCase) &&
                        (full.Length == f.Length || full[f.Length] == Path.DirectorySeparatorChar));
                    if (!coveredByRecursive)
                    {
                        neededDirs.Add(full);
                    }
                }
            }

            var toRemove = _watchers.Keys.Where(k => !neededDirs.Contains(k)).ToList();
            foreach (var dir in toRemove)
            {
                try
                {
                    _watchers[dir].EnableRaisingEvents = false;
                    _watchers[dir].Dispose();
                }
                catch { }
                _watchers.Remove(dir);
            }

            foreach (var dir in neededDirs)
            {
                bool recursive = _watchedFolders.Contains(dir);
                if (_watchers.TryGetValue(dir, out var existing))
                {
                    existing.IncludeSubdirectories = recursive;
                    continue;
                }

                try
                {
                    var fsw = new FileSystemWatcher(dir)
                    {
                        IncludeSubdirectories = recursive,
                        InternalBufferSize = 65536,
                        NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.Size | NotifyFilters.CreationTime
                    };

                    fsw.Changed += (_, e) => EnqueueChange(e.FullPath, FileChangeType.Modified);
                    fsw.Created += (_, e) => EnqueueChange(e.FullPath, FileChangeType.Created);
                    fsw.Deleted += (_, e) => EnqueueChange(e.FullPath, FileChangeType.Deleted);
                    fsw.Renamed += (_, e) =>
                    {
                        EnqueueChange(e.OldFullPath, FileChangeType.Deleted);
                        EnqueueChange(e.FullPath, FileChangeType.Created);
                    };
                    fsw.Error += (_, _) => { };

                    fsw.EnableRaisingEvents = _enabled;
                    _watchers[dir] = fsw;
                }
                catch
                {
                    // Ignore inaccessible directories
                }
            }
        }
    }

    private void EnqueueChange(string? fullPath, FileChangeType changeType)
    {
        if (!_enabled || _disposed || string.IsNullOrWhiteSpace(fullPath))
            return;

        if (!ImageProcessor.IsSupportedImage(fullPath))
            return;

        _pendingChanges.AddOrUpdate(
            fullPath,
            changeType,
            (_, existing) =>
            {
                if (changeType == FileChangeType.Deleted) return FileChangeType.Deleted;
                if (existing == FileChangeType.Created && changeType == FileChangeType.Modified) return FileChangeType.Created;
                return changeType;
            });

        try
        {
            _debounceTimer.Stop();
            _debounceTimer.Start();
        }
        catch { }
    }

    private void FlushChanges()
    {
        if (_disposed || _pendingChanges.IsEmpty)
            return;

        var modified = new List<string>();
        var created = new List<string>();
        var deleted = new List<string>();

        foreach (var key in _pendingChanges.Keys.ToList())
        {
            if (_pendingChanges.TryRemove(key, out var kind))
            {
                switch (kind)
                {
                    case FileChangeType.Modified:
                        modified.Add(key);
                        break;
                    case FileChangeType.Created:
                        created.Add(key);
                        break;
                    case FileChangeType.Deleted:
                        deleted.Add(key);
                        break;
                }
            }
        }

        if (modified.Count > 0 || created.Count > 0 || deleted.Count > 0)
        {
            ChangesReady?.Invoke(new FileChangeBatch(modified, created, deleted));
        }
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed) return;
            _disposed = true;
            _debounceTimer.Stop();
            _debounceTimer.Dispose();

            foreach (var w in _watchers.Values)
            {
                try
                {
                    w.EnableRaisingEvents = false;
                    w.Dispose();
                }
                catch { }
            }
            _watchers.Clear();
        }
    }
}
