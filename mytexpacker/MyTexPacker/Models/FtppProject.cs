using System.Text.Json.Serialization;

namespace MyTexPacker.Models;

/// <summary>
/// Compatible with Free Texture Packer (.ftpp) JSON project files.
/// </summary>
public class FtppProject
{
    [JsonPropertyName("meta")]
    public FtppMeta Meta { get; set; } = new();

    [JsonPropertyName("savePath")]
    public string SavePath { get; set; } = string.Empty;

    [JsonPropertyName("images")]
    public List<FtppImageRef> Images { get; set; } = new();

    [JsonPropertyName("folders")]
    public List<string> Folders { get; set; } = new();

    [JsonPropertyName("packOptions")]
    public FtppPackOptions PackOptions { get; set; } = new();
}

public class FtppMeta
{
    [JsonPropertyName("version")]
    public string Version { get; set; } = "0.6.7";
}

public class FtppImageRef
{
    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    [JsonPropertyName("path")]
    public string Path { get; set; } = string.Empty;

    [JsonPropertyName("folder")]
    public string Folder { get; set; } = string.Empty;
}

public class FtppPackOptions
{
    [JsonPropertyName("textureName")] public string TextureName { get; set; } = "texture";
    [JsonPropertyName("textureFormat")] public string TextureFormat { get; set; } = "png";
    [JsonPropertyName("removeFileExtension")] public bool RemoveFileExtension { get; set; } = false;
    [JsonPropertyName("prependFolderName")] public bool PrependFolderName { get; set; } = true;
    [JsonPropertyName("base64Export")] public bool Base64Export { get; set; } = false;
    [JsonPropertyName("tinify")] public bool Tinify { get; set; } = false;
    [JsonPropertyName("tinifyKey")] public string TinifyKey { get; set; } = string.Empty;
    [JsonPropertyName("scale")] public double Scale { get; set; } = 1.0;
    [JsonPropertyName("filter")] public string Filter { get; set; } = "none";
    [JsonPropertyName("exporter")] public string Exporter { get; set; } = "JSON (hash)";
    [JsonPropertyName("width")] public int Width { get; set; } = 2048;
    [JsonPropertyName("height")] public int Height { get; set; } = 2048;
    [JsonPropertyName("fixedSize")] public bool FixedSize { get; set; } = false;
    [JsonPropertyName("powerOfTwo")] public bool PowerOfTwo { get; set; } = false;
    [JsonPropertyName("padding")] public int Padding { get; set; } = 0;
    [JsonPropertyName("extrude")] public int Extrude { get; set; } = 0;
    [JsonPropertyName("allowRotation")] public bool AllowRotation { get; set; } = true;
    [JsonPropertyName("allowTrim")] public bool AllowTrim { get; set; } = true;
    [JsonPropertyName("trimMode")] public string TrimMode { get; set; } = "trim";
    [JsonPropertyName("alphaThreshold")] public int AlphaThreshold { get; set; } = 0;
    [JsonPropertyName("detectIdentical")] public bool DetectIdentical { get; set; } = true;
    [JsonPropertyName("packer")] public string Packer { get; set; } = "MaxRectsBin";
    [JsonPropertyName("packerMethod")] public string PackerMethod { get; set; } = "BestShortSideFit";

    public PackOptions ToPackOptions(string savePath) => new()
    {
        TextureName = TextureName,
        TextureFormat = TextureFormat,
        RemoveFileExtension = RemoveFileExtension,
        PrependFolderName = PrependFolderName,
        Base64Export = Base64Export,
        Tinify = Tinify,
        TinifyKey = TinifyKey,
        Scale = Scale,
        Filter = Filter,
        Exporter = Exporter,
        SavePath = savePath,
        Width = Width,
        Height = Height,
        FixedSize = FixedSize,
        PowerOfTwo = PowerOfTwo,
        Padding = Padding,
        Extrude = Extrude,
        AllowRotation = AllowRotation,
        AllowTrim = AllowTrim,
        TrimMode = TrimMode,
        AlphaThreshold = AlphaThreshold,
        DetectIdentical = DetectIdentical,
        Packer = Packer,
        PackerMethod = PackerMethod
    };

    public static FtppPackOptions FromPackOptions(PackOptions o) => new()
    {
        TextureName = o.TextureName,
        TextureFormat = o.TextureFormat,
        RemoveFileExtension = o.RemoveFileExtension,
        PrependFolderName = o.PrependFolderName,
        Base64Export = o.Base64Export,
        Tinify = o.Tinify,
        TinifyKey = o.TinifyKey,
        Scale = o.Scale,
        Filter = o.Filter,
        Exporter = o.Exporter,
        Width = o.Width,
        Height = o.Height,
        FixedSize = o.FixedSize,
        PowerOfTwo = o.PowerOfTwo,
        Padding = o.Padding,
        Extrude = o.Extrude,
        AllowRotation = o.AllowRotation,
        AllowTrim = o.AllowTrim,
        TrimMode = o.TrimMode,
        AlphaThreshold = o.AlphaThreshold,
        DetectIdentical = o.DetectIdentical,
        Packer = o.Packer,
        PackerMethod = o.PackerMethod
    };
}
