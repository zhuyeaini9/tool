using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace MyTexPacker.Models;

public class PackOptions : INotifyPropertyChanged
{
    private string _textureName = "texture";
    private string _textureFormat = "png";
    private bool _removeFileExtension = false;
    private bool _prependFolderName = true;
    private bool _base64Export = false;
    private bool _tinify = false;
    private string _tinifyKey = string.Empty;
    private double _scale = 1.0;
    private string _filter = "none";
    private string _exporter = "JSON (hash)";
    private string _savePath = string.Empty;
    private int _width = 2048;
    private int _height = 2048;
    private bool _fixedSize = false;
    private bool _powerOfTwo = false;
    private int _padding = 0;
    private int _extrude = 0;
    private bool _allowRotation = true;
    private bool _allowTrim = true;
    private string _trimMode = "trim";
    private int _alphaThreshold = 0;
    private bool _detectIdentical = true;
    private string _packer = "MaxRectsBin";
    private string _packerMethod = "BestShortSideFit";

    public event PropertyChangedEventHandler? PropertyChanged;

    public string TextureName { get => _textureName; set => SetField(ref _textureName, value); }
    public string TextureFormat { get => _textureFormat; set => SetField(ref _textureFormat, value); }
    public bool RemoveFileExtension { get => _removeFileExtension; set => SetField(ref _removeFileExtension, value); }
    public bool PrependFolderName { get => _prependFolderName; set => SetField(ref _prependFolderName, value); }
    public bool Base64Export { get => _base64Export; set => SetField(ref _base64Export, value); }
    public bool Tinify { get => _tinify; set => SetField(ref _tinify, value); }
    public string TinifyKey { get => _tinifyKey; set => SetField(ref _tinifyKey, value); }
    public double Scale { get => _scale; set => SetField(ref _scale, Math.Clamp(value, 0.05, 8.0)); }
    public string Filter { get => _filter; set => SetField(ref _filter, value); }
    public string Exporter { get => _exporter; set => SetField(ref _exporter, value); }
    public string SavePath { get => _savePath; set => SetField(ref _savePath, value); }
    public int Width { get => _width; set => SetField(ref _width, Math.Clamp(value, 16, 16384)); }
    public int Height { get => _height; set => SetField(ref _height, Math.Clamp(value, 16, 16384)); }
    public bool FixedSize { get => _fixedSize; set => SetField(ref _fixedSize, value); }
    public bool PowerOfTwo { get => _powerOfTwo; set => SetField(ref _powerOfTwo, value); }
    public int Padding { get => _padding; set => SetField(ref _padding, Math.Clamp(value, 0, 256)); }
    public int Extrude { get => _extrude; set => SetField(ref _extrude, Math.Clamp(value, 0, 64)); }
    public bool AllowRotation { get => _allowRotation; set => SetField(ref _allowRotation, value); }
    public bool AllowTrim { get => _allowTrim; set => SetField(ref _allowTrim, value); }
    public string TrimMode { get => _trimMode; set => SetField(ref _trimMode, value); }
    public int AlphaThreshold { get => _alphaThreshold; set => SetField(ref _alphaThreshold, Math.Clamp(value, 0, 255)); }
    public bool DetectIdentical { get => _detectIdentical; set => SetField(ref _detectIdentical, value); }
    public string Packer { get => _packer; set => SetField(ref _packer, value); }
    public string PackerMethod { get => _packerMethod; set => SetField(ref _packerMethod, value); }

    public PackOptions Clone() => (PackOptions)MemberwiseClone();

    private void SetField<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }
}
