using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Threading;
using MyTexPacker.Core;
using MyTexPacker.Models;

namespace MyTexPacker.ViewModels;

public enum PreviewBackgroundMode
{
    Checkerboard,
    White,
    Magenta,
    Black
}

public sealed class MainViewModel : INotifyPropertyChanged, IDisposable
{
    private readonly Dispatcher _dispatcher;
    private readonly SafeFileWatcher _fileWatcher;
    private readonly HashSet<string> _addedFolders = new(StringComparer.OrdinalIgnoreCase);
    private CancellationTokenSource? _packCts;
    private CancellationTokenSource? _watchReloadCts;
    private System.Timers.Timer _repackDebounceTimer;

    private string? _projectFilePath;
    private bool _isDirty;
    private bool _suppressDirty;
    private PackOptions _options = new();
    private PackResult? _packResult;
    private int _selectedPageIndex;
    private PreviewBackgroundMode _backgroundMode = PreviewBackgroundMode.Checkerboard;
    private bool _showOutlines;
    private bool _showAllPages = true;
    private double _zoom = 1.0;
    private bool _isPacking;
    private bool _autoWatchEnabled = true;
    private string _statusMessage = string.Empty;
    private bool _isEnglish;

    public event PropertyChangedEventHandler? PropertyChanged;

    public ObservableCollection<SpriteItem> Sprites { get; } = new();
    public ObservableCollection<string> RecentProjects { get; } = new();

    public string[] TextureFormats { get; } = ["png", "jpg"];
    public string[] Filters { get; } = ["none", "grayscale", "mask"];
    public string[] Exporters { get; } = DataExporter.SupportedExporters;
    public string[] TrimModes { get; } = ["trim", "crop"];
    public string[] Packers { get; } = ["MaxRectsBin", "MaxRectsPacker", "OptimalPacker"];

    private string[] _packerMethods = TexturePackerEngine.GetMethodsForPacker("MaxRectsBin");
    public string[] PackerMethods
    {
        get => _packerMethods;
        private set
        {
            _packerMethods = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(IsPackerMethodEnabled));
        }
    }

    public bool IsPackerMethodEnabled => PackerMethods.Length > 1;

    public MainViewModel(Dispatcher dispatcher)
    {
        _dispatcher = dispatcher;
        _options.PropertyChanged += OnOptionChanged;

        foreach (var path in RecentProjectsStore.Load())
            RecentProjects.Add(path);

        _repackDebounceTimer = new System.Timers.Timer(120) { AutoReset = false };
        _repackDebounceTimer.Elapsed += (_, _) => _ = TriggerRepackAsync();

        _fileWatcher = new SafeFileWatcher(debounceMs: 400);
        _fileWatcher.ChangesReady += OnFilesChangedOnDisk;
    }

    public PackOptions Options
    {
        get => _options;
        set
        {
            if (_options == value) return;
            _options.PropertyChanged -= OnOptionChanged;
            _options = value;
            _options.PropertyChanged += OnOptionChanged;
            SyncPackerMethods(_options.Packer);
            OnPropertyChanged();
            ScheduleRepack();
        }
    }

    public string? ProjectFilePath
    {
        get => _projectFilePath;
        set
        {
            _projectFilePath = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(WindowTitle));
        }
    }

    public bool IsDirty
    {
        get => _isDirty;
        private set
        {
            if (_isDirty == value) return;
            _isDirty = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(WindowTitle));
        }
    }

    public string WindowTitle
    {
        get
        {
            string name = string.IsNullOrEmpty(ProjectFilePath)
                ? "untitled.ftpp"
                : Path.GetFileName(ProjectFilePath);
            string dirtyMark = IsDirty ? "*" : string.Empty;
            return $"{dirtyMark}{name} - Free texture packer";
        }
    }

    public bool ShowAllPages
    {
        get => _showAllPages;
        set
        {
            if (_showAllPages == value) return;
            _showAllPages = value;
            OnPropertyChanged();
        }
    }

    public void MarkDirty()
    {
        if (!_suppressDirty)
            IsDirty = true;
    }

    public void ResetNewProject()
    {
        _suppressDirty = true;
        try
        {
            ClearAll();
            Options = new PackOptions();
            ProjectFilePath = null;
            IsDirty = false;
        }
        finally
        {
            _suppressDirty = false;
        }
    }

    public PackResult? PackResult
    {
        get => _packResult;
        private set
        {
            _packResult = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(CurrentPage));
            OnPropertyChanged(nameof(PageCount));
            OnPropertyChanged(nameof(HasMultiplePages));
            OnPropertyChanged(nameof(AtlasInfoText));
        }
    }

    public int SelectedPageIndex
    {
        get => _selectedPageIndex;
        set
        {
            if (_selectedPageIndex == value) return;
            _selectedPageIndex = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(CurrentPage));
            OnPropertyChanged(nameof(AtlasInfoText));
        }
    }

    public PackedPage? CurrentPage =>
        PackResult != null && SelectedPageIndex >= 0 && SelectedPageIndex < PackResult.Pages.Count
            ? PackResult.Pages[SelectedPageIndex]
            : null;

    public int PageCount => PackResult?.Pages.Count ?? 0;
    public bool HasMultiplePages => PageCount > 1;

    public string AtlasInfoText
    {
        get
        {
            if (CurrentPage == null) return string.Empty;
            string dedup = PackResult!.DeduplicatedCount > 0
                ? (IsEnglish ? $" | {PackResult.DeduplicatedCount} identical" : $" | 相同合并 {PackResult.DeduplicatedCount}")
                : string.Empty;
            string unpacked = PackResult.UnpackedSprites.Count > 0
                ? (IsEnglish ? $" | {PackResult.UnpackedSprites.Count} skipped" : $" | {PackResult.UnpackedSprites.Count} 未装下")
                : string.Empty;
            return IsEnglish
                ? $"{CurrentPage.Width} × {CurrentPage.Height} | {PackResult.TotalSprites} sprites{dedup}{unpacked} | {PackResult.ElapsedMs:0} ms"
                : $"{CurrentPage.Width} × {CurrentPage.Height} | {PackResult.TotalSprites} 张图片{dedup}{unpacked} | {PackResult.ElapsedMs:0} ms";
        }
    }

    public PreviewBackgroundMode BackgroundMode
    {
        get => _backgroundMode;
        set { _backgroundMode = value; OnPropertyChanged(); }
    }

    public bool ShowOutlines
    {
        get => _showOutlines;
        set { _showOutlines = value; OnPropertyChanged(); }
    }

    public double Zoom
    {
        get => _zoom;
        set { _zoom = Math.Clamp(value, 0.1, 4.0); OnPropertyChanged(); }
    }

    public bool IsPacking
    {
        get => _isPacking;
        private set { _isPacking = value; OnPropertyChanged(); }
    }

    public bool AutoWatchEnabled
    {
        get => _autoWatchEnabled;
        set
        {
            _autoWatchEnabled = value;
            _fileWatcher.Enabled = value;
            OnPropertyChanged();
        }
    }

    public string StatusMessage
    {
        get => _statusMessage;
        set { _statusMessage = value; OnPropertyChanged(); }
    }

    public bool IsEnglish
    {
        get => _isEnglish;
        set
        {
            if (_isEnglish == value) return;
            _isEnglish = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(AtlasInfoText));
        }
    }

    private void SyncPackerMethods(string packer)
    {
        var methods = TexturePackerEngine.GetMethodsForPacker(packer);
        PackerMethods = methods;
        if (!methods.Contains(Options.PackerMethod, StringComparer.OrdinalIgnoreCase))
        {
            Options.PackerMethod = methods[0];
        }
    }

    private void OnOptionChanged(object? sender, PropertyChangedEventArgs e)
    {
        MarkDirty();

        if (e.PropertyName == nameof(PackOptions.Packer))
        {
            SyncPackerMethods(Options.Packer);
        }

        // Options that only affect export path / compression don't need full repack
        if (e.PropertyName is nameof(PackOptions.SavePath)
            or nameof(PackOptions.TextureName)
            or nameof(PackOptions.Tinify)
            or nameof(PackOptions.TinifyKey)
            or nameof(PackOptions.Base64Export)
            or nameof(PackOptions.Exporter))
        {
            return;
        }

        ScheduleRepack();
    }

    public void ScheduleRepack()
    {
        _repackDebounceTimer.Stop();
        _repackDebounceTimer.Start();
    }

    public async Task AddFilesAsync(IEnumerable<string> paths)
    {
        var fileList = new List<(string FilePath, string RelativeFolder)>();

        foreach (var rawPath in paths)
        {
            if (Directory.Exists(rawPath))
            {
                await AddFolderInternalCollectAsync(rawPath, fileList);
            }
            else if (File.Exists(rawPath) && ImageProcessor.IsSupportedImage(rawPath))
            {
                fileList.Add((Path.GetFullPath(rawPath), string.Empty));
            }
        }

        if (fileList.Count == 0) return;

        StatusMessage = IsEnglish ? $"Loading {fileList.Count} image(s)..." : $"正在加载 {fileList.Count} 张图片...";

        var existingPaths = new HashSet<string>(Sprites.Select(s => s.FilePath), StringComparer.OrdinalIgnoreCase);
        var loaded = new List<SpriteItem>();

        await Task.Run(async () =>
        {
            foreach (var (fp, relFolder) in fileList)
            {
                if (existingPaths.Contains(fp)) continue;
                var sprite = await ImageProcessor.LoadSpriteAsync(fp, relFolder);
                if (sprite != null)
                {
                    existingPaths.Add(fp);
                    loaded.Add(sprite);
                }
            }
        });

        if (loaded.Count > 0)
        {
            await _dispatcher.InvokeAsync(() =>
            {
                foreach (var sp in loaded)
                    Sprites.Add(sp);
            });

            MarkDirty();
            RefreshWatchers();
            await TriggerRepackAsync();
        }
        else
        {
            StatusMessage = string.Empty;
        }
    }

    private Task AddFolderInternalCollectAsync(string folderPath, List<(string FilePath, string RelativeFolder)> target)
    {
        var fullFolder = Path.GetFullPath(folderPath);
        _addedFolders.Add(fullFolder);
        string rootName = Path.GetFileName(fullFolder.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));

        return Task.Run(() =>
        {
            foreach (var file in Directory.EnumerateFiles(fullFolder, "*.*", SearchOption.AllDirectories))
            {
                if (!ImageProcessor.IsSupportedImage(file)) continue;
                string? dir = Path.GetDirectoryName(file);
                string rel = string.IsNullOrEmpty(dir)
                    ? rootName
                    : Path.GetRelativePath(fullFolder, dir);
                string folderPrefix = rel == "." ? rootName : $"{rootName}/{rel.Replace('\\', '/')}";
                target.Add((Path.GetFullPath(file), folderPrefix));
            }
        });
    }

    public void RemoveSprites(IEnumerable<SpriteItem> toRemove)
    {
        var list = toRemove.ToList();
        if (list.Count == 0) return;

        foreach (var item in list)
            Sprites.Remove(item);

        MarkDirty();
        RefreshWatchers();
        ScheduleRepack();
    }

    public void ClearAll()
    {
        bool hadItems = Sprites.Count > 0;
        Sprites.Clear();
        _addedFolders.Clear();
        RefreshWatchers();
        PackResult = null;
        StatusMessage = string.Empty;
        if (hadItems)
            MarkDirty();
    }

    public async Task ReloadAllSpritesAsync()
    {
        var snapshot = Sprites.ToList();
        if (snapshot.Count == 0) return;

        StatusMessage = IsEnglish ? "Reloading images..." : "正在重新加载图片...";

        int reloaded = 0;
        await Task.Run(async () =>
        {
            foreach (var item in snapshot)
            {
                if (await ImageProcessor.ReloadSpriteAsync(item))
                    reloaded++;
            }
        });

        StatusMessage = IsEnglish
            ? $"Reloaded {reloaded} image(s)"
            : $"已重新加载 {reloaded} 张图片";
        await TriggerRepackAsync();
    }

    private void RefreshWatchers()
    {
        _fileWatcher.UpdateWatchTargets(Sprites.Select(s => s.FilePath), _addedFolders);
    }

    /// <summary>
    /// Handles batched disk changes (e.g., Blender re-exporting PNGs) safely on a background thread.
    /// Never blocks the UI thread and retries gracefully while Blender is writing.
    /// </summary>
    private async void OnFilesChangedOnDisk(FileChangeBatch batch)
    {
        // Cancel any previous in-flight reload so rapid Blender saves coalesce cleanly
        _watchReloadCts?.Cancel();
        var cts = new CancellationTokenSource();
        _watchReloadCts = cts;
        var ct = cts.Token;

        try
        {
            List<SpriteItem> snapshot = await _dispatcher.InvokeAsync(() => Sprites.ToList());
            var byPath = snapshot.ToDictionary(s => s.FilePath, StringComparer.OrdinalIgnoreCase);

            bool anyChanged = false;
            int updatedCount = 0;

            await _dispatcher.InvokeAsync(() =>
                StatusMessage = IsEnglish ? "Detected file changes, reloading..." : "检测到图片更新，正在后台重新加载...");

            // 1. Reload modified files that are in our sprite list
            foreach (var path in batch.ModifiedFiles.Concat(batch.CreatedFiles).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                ct.ThrowIfCancellationRequested();
                if (byPath.TryGetValue(path, out var existing))
                {
                    if (await ImageProcessor.ReloadSpriteAsync(existing, ct))
                    {
                        anyChanged = true;
                        updatedCount++;
                    }
                }
                else
                {
                    // Check if newly created file belongs to an explicitly watched folder
                    string? matchedFolder = _addedFolders.FirstOrDefault(f =>
                        path.StartsWith(f, StringComparison.OrdinalIgnoreCase) &&
                        (path.Length == f.Length || path[f.Length] == Path.DirectorySeparatorChar));

                    if (matchedFolder != null && File.Exists(path))
                    {
                        string rootName = Path.GetFileName(matchedFolder.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
                        string? dir = Path.GetDirectoryName(path);
                        string rel = string.IsNullOrEmpty(dir) ? rootName : Path.GetRelativePath(matchedFolder, dir);
                        string folderPrefix = rel == "." ? rootName : $"{rootName}/{rel.Replace('\\', '/')}";

                        var loaded = await ImageProcessor.LoadSpriteAsync(path, folderPrefix, ct);
                        if (loaded != null)
                        {
                            await _dispatcher.InvokeAsync(() =>
                            {
                                if (!Sprites.Any(s => s.FilePath.Equals(path, StringComparison.OrdinalIgnoreCase)))
                                    Sprites.Add(loaded);
                            });
                            anyChanged = true;
                            updatedCount++;
                        }
                    }
                }
            }

            // 2. Handle deleted files (only remove if truly gone after a brief check, since Blender sometimes deletes+recreates)
            foreach (var deletedPath in batch.DeletedFiles)
            {
                ct.ThrowIfCancellationRequested();
                if (byPath.TryGetValue(deletedPath, out var existing))
                {
                    if (!File.Exists(deletedPath))
                    {
                        await _dispatcher.InvokeAsync(() => Sprites.Remove(existing));
                        anyChanged = true;
                    }
                    else
                    {
                        // File was replaced (delete + recreate) — reload it!
                        if (await ImageProcessor.ReloadSpriteAsync(existing, ct))
                        {
                            anyChanged = true;
                            updatedCount++;
                        }
                    }
                }
            }

            if (anyChanged)
            {
                await TriggerRepackAsync();
                await _dispatcher.InvokeAsync(() =>
                    StatusMessage = IsEnglish
                        ? $"Auto-reloaded {updatedCount} updated file(s) at {DateTime.Now:HH:mm:ss}"
                        : $"已自动更新 {updatedCount} 张图片 ({DateTime.Now:HH:mm:ss})");
            }
            else
            {
                await _dispatcher.InvokeAsync(() => StatusMessage = string.Empty);
            }
        }
        catch (OperationCanceledException)
        {
            // Superseded by newer file change batch — completely normal!
        }
        catch (Exception ex)
        {
            await _dispatcher.InvokeAsync(() =>
                StatusMessage = IsEnglish ? $"Reload warning: {ex.Message}" : $"重新加载警告: {ex.Message}");
        }
    }

    public async Task TriggerRepackAsync()
    {
        _packCts?.Cancel();
        var cts = new CancellationTokenSource();
        _packCts = cts;
        var ct = cts.Token;

        List<SpriteItem> snapshot = await _dispatcher.InvokeAsync(() => Sprites.ToList());
        var optionsSnapshot = Options.Clone();

        if (snapshot.Count == 0)
        {
            await _dispatcher.InvokeAsync(() =>
            {
                PackResult = null;
                IsPacking = false;
            });
            return;
        }

        await _dispatcher.InvokeAsync(() => IsPacking = true);

        try
        {
            var result = await Task.Run(() => TexturePackerEngine.Pack(snapshot, optionsSnapshot, ct), ct);
            ct.ThrowIfCancellationRequested();

            await _dispatcher.InvokeAsync(() =>
            {
                PackResult = result;
                if (SelectedPageIndex >= result.Pages.Count)
                    SelectedPageIndex = 0;
                OnPropertyChanged(nameof(CurrentPage));
                OnPropertyChanged(nameof(AtlasInfoText));
                IsPacking = false;
            });
        }
        catch (OperationCanceledException)
        {
            // Newer repack started
        }
        catch (Exception ex)
        {
            await _dispatcher.InvokeAsync(() =>
            {
                IsPacking = false;
                StatusMessage = IsEnglish ? $"Pack error: {ex.Message}" : $"打包出错: {ex.Message}";
            });
        }
    }

    public async Task<List<string>> ExportAsync()
    {
        if (PackResult == null || PackResult.Pages.Count == 0)
            throw new InvalidOperationException(IsEnglish ? "No sprites to export." : "没有可导出的图片。");

        var resultSnapshot = PackResult;
        var optionsSnapshot = Options.Clone();
        StatusMessage = IsEnglish ? "Exporting..." : "正在导出...";

        var files = await DataExporter.ExportAsync(resultSnapshot, optionsSnapshot);
        StatusMessage = IsEnglish
            ? $"Exported {files.Count} file(s) to {optionsSnapshot.SavePath}"
            : $"已导出 {files.Count} 个文件到 {optionsSnapshot.SavePath}";
        return files;
    }

    public async Task SaveProjectAsync(string filePath)
    {
        var project = new FtppProject
        {
            SavePath = Options.SavePath,
            PackOptions = FtppPackOptions.FromPackOptions(Options),
            Folders = _addedFolders.ToList(),
            Images = Sprites.Select(s => new FtppImageRef
            {
                Name = s.FileName,
                Path = s.FilePath,
                Folder = s.RelativeFolder
            }).ToList()
        };

        string json = JsonSerializer.Serialize(project, new JsonSerializerOptions { WriteIndented = true });
        await File.WriteAllTextAsync(filePath, json);
        ProjectFilePath = filePath;
        IsDirty = false;
        AddRecentProject(filePath);
        StatusMessage = IsEnglish ? $"Saved {Path.GetFileName(filePath)}" : $"已保存项目 {Path.GetFileName(filePath)}";
    }

    public async Task LoadProjectAsync(string filePath)
    {
        string json = await File.ReadAllTextAsync(filePath);
        var project = JsonSerializer.Deserialize<FtppProject>(json);
        if (project == null)
            throw new InvalidDataException("Invalid .ftpp project file.");

        _suppressDirty = true;
        try
        {
            ClearAll();
            Options = project.PackOptions.ToPackOptions(project.SavePath);
            ProjectFilePath = filePath;
            AddRecentProject(filePath);

            var loaded = new List<SpriteItem>();
            await Task.Run(async () =>
            {
                foreach (var img in project.Images)
                {
                    if (!string.IsNullOrWhiteSpace(img.Path) && File.Exists(img.Path))
                    {
                        var sp = await ImageProcessor.LoadSpriteAsync(img.Path, img.Folder);
                        if (sp != null) loaded.Add(sp);
                    }
                }
            });

            await _dispatcher.InvokeAsync(() =>
            {
                foreach (var sp in loaded)
                    Sprites.Add(sp);
            });

            foreach (var folder in project.Folders)
            {
                if (Directory.Exists(folder))
                    _addedFolders.Add(folder);
            }

            IsDirty = false;
        }
        finally
        {
            _suppressDirty = false;
        }

        RefreshWatchers();
        await TriggerRepackAsync();
    }

    public void AddRecentProject(string filePath)
    {
        var updated = RecentProjectsStore.AddRecent(RecentProjects.ToList(), filePath);
        RecentProjects.Clear();
        foreach (var p in updated)
            RecentProjects.Add(p);
        RecentProjectsStore.Save(updated);
    }

    public void RemoveRecentProject(string filePath)
    {
        var match = RecentProjects.FirstOrDefault(p => p.Equals(filePath, StringComparison.OrdinalIgnoreCase));
        if (match != null)
        {
            RecentProjects.Remove(match);
            RecentProjectsStore.Save(RecentProjects);
        }
    }

    public void ClearRecentProjects()
    {
        RecentProjects.Clear();
        RecentProjectsStore.Save(RecentProjects);
    }

    public void Dispose()
    {
        _repackDebounceTimer.Dispose();
        _packCts?.Cancel();
        _watchReloadCts?.Cancel();
        _fileWatcher.Dispose();
    }

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}
