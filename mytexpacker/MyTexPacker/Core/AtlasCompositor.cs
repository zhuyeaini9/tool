using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using MyTexPacker.Models;

namespace MyTexPacker.Core;

public static class AtlasCompositor
{
    public static void CompositePage(PackedPage page, PackOptions options)
    {
        int atlasW = page.Width;
        int atlasH = page.Height;
        var atlas = new byte[atlasW * atlasH * 4];
        int extrude = Math.Max(0, options.Extrude);

        // If JPG format, fill background with opaque black (or white) since JPG has no alpha
        bool isJpg = string.Equals(options.TextureFormat, "jpg", StringComparison.OrdinalIgnoreCase);
        if (isJpg)
        {
            for (int i = 3; i < atlas.Length; i += 4)
                atlas[i] = 255;
        }

        foreach (var packed in page.Sprites)
        {
            // Skip duplicate entries (their master sprite already blitted this exact frame)
            if (packed.Sprite.IdenticalTo != null)
                continue;

            BlitSprite(atlas, atlasW, atlasH, packed, extrude);
        }

        page.Pixels = atlas;

        // Create frozen BitmapSource so WPF can render it from UI thread without copying/blocking
        var bmp = BitmapSource.Create(
            atlasW,
            atlasH,
            96,
            96,
            PixelFormats.Bgra32,
            null,
            atlas,
            atlasW * 4);
        bmp.Freeze();
        page.PreviewImage = bmp;
    }

    private static void BlitSprite(byte[] atlas, int atlasW, int atlasH, PackedSprite packed, int extrude)
    {
        var src = packed.Sprite.Pixels;
        int srcW = packed.Sprite.Width;
        int srcH = packed.Sprite.Height;
        int dstX = packed.Frame.X;
        int dstY = packed.Frame.Y;
        int dstW = packed.Frame.Width;
        int dstH = packed.Frame.Height;

        if (!packed.Rotated)
        {
            // Normal blit
            for (int y = 0; y < srcH; y++)
            {
                int ay = dstY + y;
                if (ay < 0 || ay >= atlasH) continue;
                int srcRow = y * srcW * 4;
                int dstRow = (ay * atlasW + dstX) * 4;
                int copyW = Math.Min(srcW, atlasW - dstX);
                if (copyW > 0 && dstX >= 0)
                {
                    Buffer.BlockCopy(src, srcRow, atlas, dstRow, copyW * 4);
                }
            }
        }
        else
        {
            // 90° clockwise rotation: (x, y) in src -> (srcH - 1 - y, x) in dst
            for (int y = 0; y < srcH; y++)
            {
                int outX = dstX + (srcH - 1 - y);
                if (outX < 0 || outX >= atlasW) continue;
                for (int x = 0; x < srcW; x++)
                {
                    int outY = dstY + x;
                    if (outY < 0 || outY >= atlasH) continue;
                    int si = (y * srcW + x) * 4;
                    int di = (outY * atlasW + outX) * 4;
                    atlas[di] = src[si];
                    atlas[di + 1] = src[si + 1];
                    atlas[di + 2] = src[si + 2];
                    atlas[di + 3] = src[si + 3];
                }
            }
        }

        // Extrude border pixels outward by `extrude` pixels
        if (extrude > 0 && dstW > 0 && dstH > 0)
        {
            ApplyExtrude(atlas, atlasW, atlasH, dstX, dstY, dstW, dstH, extrude);
        }
    }

    private static void ApplyExtrude(byte[] atlas, int atlasW, int atlasH, int x, int y, int w, int h, int extrude)
    {
        // Top & bottom edges
        for (int e = 1; e <= extrude; e++)
        {
            CopyRow(atlas, atlasW, atlasH, x, y, x, y - e, w);
            CopyRow(atlas, atlasW, atlasH, x, y + h - 1, x, y + h - 1 + e, w);
        }

        // Left & right edges (including extruded corners)
        int totalY = y - extrude;
        int totalH = h + extrude * 2;
        for (int row = totalY; row < totalY + totalH; row++)
        {
            if (row < 0 || row >= atlasH) continue;
            for (int e = 1; e <= extrude; e++)
            {
                CopyPixel(atlas, atlasW, atlasH, x, row, x - e, row);
                CopyPixel(atlas, atlasW, atlasH, x + w - 1, row, x + w - 1 + e, row);
            }
        }
    }

    private static void CopyRow(byte[] atlas, int atlasW, int atlasH, int srcX, int srcY, int dstX, int dstY, int count)
    {
        if (srcY < 0 || srcY >= atlasH || dstY < 0 || dstY >= atlasH) return;
        int clampedStart = Math.Max(0, Math.Max(srcX, dstX));
        int clampedEnd = Math.Min(atlasW, srcX + count);
        int len = clampedEnd - clampedStart;
        if (len <= 0) return;

        int srcOffset = (srcY * atlasW + clampedStart) * 4;
        int dstOffset = (dstY * atlasW + clampedStart) * 4;
        Buffer.BlockCopy(atlas, srcOffset, atlas, dstOffset, len * 4);
    }

    private static void CopyPixel(byte[] atlas, int atlasW, int atlasH, int sx, int sy, int dx, int dy)
    {
        if (sx < 0 || sx >= atlasW || sy < 0 || sy >= atlasH ||
            dx < 0 || dx >= atlasW || dy < 0 || dy >= atlasH) return;
        int si = (sy * atlasW + sx) * 4;
        int di = (dy * atlasW + dx) * 4;
        atlas[di] = atlas[si];
        atlas[di + 1] = atlas[si + 1];
        atlas[di + 2] = atlas[si + 2];
        atlas[di + 3] = atlas[si + 3];
    }

    public static byte[] EncodePageImage(PackedPage page, string format)
    {
        if (page.PreviewImage == null)
            throw new InvalidOperationException("Page has not been composited.");

        BitmapEncoder encoder = string.Equals(format, "jpg", StringComparison.OrdinalIgnoreCase)
            ? new JpegBitmapEncoder { QualityLevel = 92 }
            : new PngBitmapEncoder();

        encoder.Frames.Add(BitmapFrame.Create(page.PreviewImage));
        using var ms = new MemoryStream();
        encoder.Save(ms);
        return ms.ToArray();
    }
}
