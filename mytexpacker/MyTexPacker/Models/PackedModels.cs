using System.Windows.Media.Imaging;

namespace MyTexPacker.Models;

public readonly record struct IntRect(int X, int Y, int Width, int Height);

public class PreparedSprite
{
    public required SpriteItem Source { get; init; }
    public required string ExportKey { get; init; }
    public required byte[] Pixels { get; init; }
    public int Width { get; init; }
    public int Height { get; init; }
    public int SourceWidth { get; init; }
    public int SourceHeight { get; init; }
    public IntRect SpriteSourceSize { get; init; }
    public bool Trimmed { get; init; }
    public string ContentHash { get; init; } = string.Empty;
    public PreparedSprite? IdenticalTo { get; set; }
}

public class PackedSprite
{
    public required PreparedSprite Sprite { get; init; }
    public IntRect Frame { get; init; }
    public bool Rotated { get; init; }
    public int PageIndex { get; init; }
}

public class PackedPage
{
    public int PageIndex { get; init; }
    public int Width { get; init; }
    public int Height { get; init; }
    public List<PackedSprite> Sprites { get; } = new();
    public byte[] Pixels { get; set; } = Array.Empty<byte>();
    public BitmapSource? PreviewImage { get; set; }
}

public class PackResult
{
    public List<PackedPage> Pages { get; } = new();
    public List<string> UnpackedSprites { get; } = new();
    public double ElapsedMs { get; set; }
    public int TotalSprites { get; set; }
    public int DeduplicatedCount { get; set; }
}
