using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using System.Windows.Media.Imaging;

namespace MyTexPacker.Models;

public class SpriteItem : INotifyPropertyChanged
{
    private string _filePath = string.Empty;
    private string _relativeFolder = string.Empty;
    private int _originalWidth;
    private int _originalHeight;
    private BitmapSource? _thumbnail;
    private DateTime _lastLoadedUtc;
    private bool _isReloadedRecently;

    public event PropertyChangedEventHandler? PropertyChanged;

    public string Id { get; } = Guid.NewGuid().ToString("N");

    public string FilePath
    {
        get => _filePath;
        set
        {
            if (_filePath == value) return;
            _filePath = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(FileName));
            OnPropertyChanged(nameof(DisplayName));
        }
    }

    public string RelativeFolder
    {
        get => _relativeFolder;
        set
        {
            if (_relativeFolder == value) return;
            _relativeFolder = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(DisplayName));
        }
    }

    public string FileName => Path.GetFileName(FilePath);

    public string DisplayName => string.IsNullOrEmpty(RelativeFolder)
        ? FileName
        : $"{RelativeFolder}/{FileName}";

    public int OriginalWidth
    {
        get => _originalWidth;
        set { _originalWidth = value; OnPropertyChanged(); OnPropertyChanged(nameof(SizeText)); }
    }

    public int OriginalHeight
    {
        get => _originalHeight;
        set { _originalHeight = value; OnPropertyChanged(); OnPropertyChanged(nameof(SizeText)); }
    }

    public string SizeText => $"{OriginalWidth} × {OriginalHeight}";

    public BitmapSource? Thumbnail
    {
        get => _thumbnail;
        set { _thumbnail = value; OnPropertyChanged(); }
    }

    public DateTime LastLoadedUtc
    {
        get => _lastLoadedUtc;
        set { _lastLoadedUtc = value; OnPropertyChanged(); }
    }

    public bool IsReloadedRecently
    {
        get => _isReloadedRecently;
        set { _isReloadedRecently = value; OnPropertyChanged(); }
    }

    /// <summary>
    /// Immutable BGRA32 pixel buffer (4 bytes per pixel, stride = OriginalWidth * 4).
    /// Stored in memory so source files on disk are NEVER locked.
    /// </summary>
    public byte[] Pixels { get; set; } = Array.Empty<byte>();

    public string GetExportKey(bool removeExtension, bool prependFolder)
    {
        var name = removeExtension
            ? Path.GetFileNameWithoutExtension(FilePath)
            : Path.GetFileName(FilePath);

        if (prependFolder && !string.IsNullOrEmpty(RelativeFolder))
        {
            return $"{RelativeFolder.Replace('\\', '/')}/{name}";
        }

        return name;
    }

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}
