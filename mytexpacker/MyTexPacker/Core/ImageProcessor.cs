using System.IO;
using System.Security.Cryptography;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using MyTexPacker.Models;

namespace MyTexPacker.Core;

public static class ImageProcessor
{
    public static readonly HashSet<string> SupportedExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".bmp", ".gif", ".tif", ".tiff", ".webp"
    };

    public static bool IsSupportedImage(string path)
        => SupportedExtensions.Contains(Path.GetExtension(path));

    /// <summary>
    /// Safely reads an image file without locking it on disk, with retries for concurrent writers like Blender.
    /// </summary>
    public static async Task<SpriteItem?> LoadSpriteAsync(
        string filePath,
        string relativeFolder = "",
        CancellationToken ct = default)
    {
        var bytes = await ReadAllBytesWithRetryAsync(filePath, ct).ConfigureAwait(false);
        if (bytes == null || bytes.Length == 0)
            return null;

        return DecodeSpriteFromBytes(bytes, filePath, relativeFolder);
    }

    public static async Task<bool> ReloadSpriteAsync(SpriteItem item, CancellationToken ct = default)
    {
        var bytes = await ReadAllBytesWithRetryAsync(item.FilePath, ct).ConfigureAwait(false);
        if (bytes == null || bytes.Length == 0)
            return false;

        try
        {
            var decoded = DecodeSpriteFromBytes(bytes, item.FilePath, item.RelativeFolder);
            if (decoded == null) return false;

            item.Pixels = decoded.Pixels;
            item.OriginalWidth = decoded.OriginalWidth;
            item.OriginalHeight = decoded.OriginalHeight;
            item.Thumbnail = decoded.Thumbnail;
            item.LastLoadedUtc = DateTime.UtcNow;
            item.IsReloadedRecently = true;
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static async Task<byte[]?> ReadAllBytesWithRetryAsync(string filePath, CancellationToken ct)
    {
        int[] delaysMs = [60, 120, 220, 380, 600, 900];
        for (int attempt = 0; attempt <= delaysMs.Length; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                if (!File.Exists(filePath))
                    return null;

                await using var fs = new FileStream(
                    filePath,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete,
                    bufferSize: 65536,
                    useAsync: true);

                if (fs.Length == 0)
                    throw new IOException("File is currently empty (writer still flushing).");

                using var ms = new MemoryStream((int)Math.Min(fs.Length, int.MaxValue));
                await fs.CopyToAsync(ms, ct).ConfigureAwait(false);
                var data = ms.ToArray();

                // Quick sanity check for PNG trailer (IEND) so we don't decode half-written Blender PNGs
                if (Path.GetExtension(filePath).Equals(".png", StringComparison.OrdinalIgnoreCase))
                {
                    if (!HasValidPngTrailer(data))
                        throw new IOException("PNG file is still being written (missing IEND).");
                }

                return data;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception) when (attempt < delaysMs.Length)
            {
                await Task.Delay(delaysMs[attempt], ct).ConfigureAwait(false);
            }
            catch
            {
                return null;
            }
        }

        return null;
    }

    private static bool HasValidPngTrailer(byte[] data)
    {
        if (data.Length < 12) return false;
        int n = data.Length;
        for (int i = Math.Max(0, n - 32); i <= n - 8; i++)
        {
            if (data[i] == 0x49 && data[i + 1] == 0x45 && data[i + 2] == 0x4E && data[i + 3] == 0x44 &&
                data[i + 4] == 0xAE && data[i + 5] == 0x42 && data[i + 6] == 0x60 && data[i + 7] == 0x82)
            {
                return true;
            }
        }
        return false;
    }

    public static SpriteItem? DecodeSpriteFromBytes(byte[] bytes, string filePath, string relativeFolder = "")
    {
        using var ms = new MemoryStream(bytes, writable: false);
        var decoder = BitmapDecoder.Create(
            ms,
            BitmapCreateOptions.PreservePixelFormat,
            BitmapCacheOption.OnLoad);

        if (decoder.Frames.Count == 0)
            return null;

        BitmapSource frame = decoder.Frames[0];
        if (frame.Format != PixelFormats.Bgra32)
        {
            frame = new FormatConvertedBitmap(frame, PixelFormats.Bgra32, null, 0);
        }

        int width = frame.PixelWidth;
        int height = frame.PixelHeight;
        if (width <= 0 || height <= 0)
            return null;

        int stride = width * 4;
        var pixels = new byte[stride * height];
        frame.CopyPixels(pixels, stride, 0);

        var thumb = CreateThumbnail(frame, 40);

        return new SpriteItem
        {
            FilePath = filePath,
            RelativeFolder = relativeFolder,
            OriginalWidth = width,
            OriginalHeight = height,
            Pixels = pixels,
            Thumbnail = thumb,
            LastLoadedUtc = DateTime.UtcNow
        };
    }

    private static BitmapSource CreateThumbnail(BitmapSource source, int maxDim)
    {
        double scale = Math.Min(1.0, (double)maxDim / Math.Max(source.PixelWidth, source.PixelHeight));
        BitmapSource result = scale < 1.0
            ? new TransformedBitmap(source, new ScaleTransform(scale, scale))
            : source;

        var copy = new WriteableBitmap(result);
        copy.Freeze();
        return copy;
    }

    public static PreparedSprite PrepareSprite(SpriteItem item, PackOptions options)
    {
        int srcW = item.OriginalWidth;
        int srcH = item.OriginalHeight;
        byte[] working = item.Pixels;

        if (Math.Abs(options.Scale - 1.0) > 0.0001)
        {
            int newW = Math.Max(1, (int)Math.Round(srcW * options.Scale));
            int newH = Math.Max(1, (int)Math.Round(srcH * options.Scale));
            working = ResizeBilinearBgra32(working, srcW, srcH, newW, newH);
            srcW = newW;
            srcH = newH;
        }
        else if (!string.Equals(options.Filter, "none", StringComparison.OrdinalIgnoreCase))
        {
            working = (byte[])working.Clone();
        }

        if (string.Equals(options.Filter, "grayscale", StringComparison.OrdinalIgnoreCase))
        {
            ApplyGrayscale(working);
        }
        else if (string.Equals(options.Filter, "mask", StringComparison.OrdinalIgnoreCase))
        {
            ApplyMask(working);
        }

        int trimX = 0, trimY = 0, trimW = srcW, trimH = srcH;
        bool trimmed = false;
        byte[] finalPixels = working;

        if (options.AllowTrim)
        {
            int threshold = Math.Clamp(options.AlphaThreshold, 0, 255);
            int minX = srcW, minY = srcH, maxX = -1, maxY = -1;

            for (int y = 0; y < srcH; y++)
            {
                int rowOffset = y * srcW * 4;
                for (int x = 0; x < srcW; x++)
                {
                    byte a = working[rowOffset + x * 4 + 3];
                    if (a > threshold)
                    {
                        if (x < minX) minX = x;
                        if (x > maxX) maxX = x;
                        if (y < minY) minY = y;
                        if (y > maxY) maxY = y;
                    }
                }
            }

            if (maxX < minX || maxY < minY)
            {
                trimX = 0;
                trimY = 0;
                trimW = 1;
                trimH = 1;
                trimmed = (srcW != 1 || srcH != 1);
                finalPixels = new byte[4];
            }
            else if (minX > 0 || minY > 0 || maxX < srcW - 1 || maxY < srcH - 1)
            {
                trimX = minX;
                trimY = minY;
                trimW = maxX - minX + 1;
                trimH = maxY - minY + 1;
                trimmed = true;
                finalPixels = CropBgra32(working, srcW, trimX, trimY, trimW, trimH);
            }
        }

        bool isCropMode = string.Equals(options.TrimMode, "crop", StringComparison.OrdinalIgnoreCase);
        int outSourceW = isCropMode ? trimW : srcW;
        int outSourceH = isCropMode ? trimH : srcH;
        var spriteSourceSize = isCropMode
            ? new IntRect(0, 0, trimW, trimH)
            : new IntRect(trimX, trimY, trimW, trimH);

        string hash = string.Empty;
        if (options.DetectIdentical)
        {
            hash = ComputePixelHash(trimW, trimH, finalPixels);
        }

        return new PreparedSprite
        {
            Source = item,
            ExportKey = item.GetExportKey(options.RemoveFileExtension, options.PrependFolderName),
            Pixels = finalPixels,
            Width = trimW,
            Height = trimH,
            SourceWidth = outSourceW,
            SourceHeight = outSourceH,
            SpriteSourceSize = spriteSourceSize,
            Trimmed = trimmed && !isCropMode,
            ContentHash = hash
        };
    }

    private static string ComputePixelHash(int w, int h, byte[] pixels)
    {
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Span<byte> dims = stackalloc byte[8];
        BitConverter.TryWriteBytes(dims[..4], w);
        BitConverter.TryWriteBytes(dims[4..], h);
        sha.AppendData(dims);
        sha.AppendData(pixels);
        return Convert.ToHexString(sha.GetHashAndReset());
    }

    private static byte[] CropBgra32(byte[] src, int srcW, int x, int y, int w, int h)
    {
        var dst = new byte[w * h * 4];
        int srcStride = srcW * 4;
        int dstStride = w * 4;
        for (int row = 0; row < h; row++)
        {
            Buffer.BlockCopy(src, (y + row) * srcStride + x * 4, dst, row * dstStride, dstStride);
        }
        return dst;
    }

    private static byte[] ResizeBilinearBgra32(byte[] src, int srcW, int srcH, int dstW, int dstH)
    {
        var dst = new byte[dstW * dstH * 4];
        double scaleX = (double)srcW / dstW;
        double scaleY = (double)srcH / dstH;

        for (int y = 0; y < dstH; y++)
        {
            double gy = (y + 0.5) * scaleY - 0.5;
            int y0 = Math.Clamp((int)Math.Floor(gy), 0, srcH - 1);
            int y1 = Math.Clamp(y0 + 1, 0, srcH - 1);
            double wy = Math.Clamp(gy - y0, 0.0, 1.0);

            for (int x = 0; x < dstW; x++)
            {
                double gx = (x + 0.5) * scaleX - 0.5;
                int x0 = Math.Clamp((int)Math.Floor(gx), 0, srcW - 1);
                int x1 = Math.Clamp(x0 + 1, 0, srcW - 1);
                double wx = Math.Clamp(gx - x0, 0.0, 1.0);

                int i00 = (y0 * srcW + x0) * 4;
                int i10 = (y0 * srcW + x1) * 4;
                int i01 = (y1 * srcW + x0) * 4;
                int i11 = (y1 * srcW + x1) * 4;
                int dstIdx = (y * dstW + x) * 4;

                double w00 = (1 - wx) * (1 - wy);
                double w10 = wx * (1 - wy);
                double w01 = (1 - wx) * wy;
                double w11 = wx * wy;

                for (int c = 0; c < 4; c++)
                {
                    double v = src[i00 + c] * w00 + src[i10 + c] * w10 + src[i01 + c] * w01 + src[i11 + c] * w11;
                    dst[dstIdx + c] = (byte)Math.Clamp((int)Math.Round(v), 0, 255);
                }
            }
        }
        return dst;
    }

    private static void ApplyGrayscale(byte[] pixels)
    {
        for (int i = 0; i < pixels.Length; i += 4)
        {
            byte gray = (byte)(0.114 * pixels[i] + 0.587 * pixels[i + 1] + 0.299 * pixels[i + 2]);
            pixels[i] = gray;
            pixels[i + 1] = gray;
            pixels[i + 2] = gray;
        }
    }

    private static void ApplyMask(byte[] pixels)
    {
        for (int i = 0; i < pixels.Length; i += 4)
        {
            if (pixels[i + 3] > 0)
            {
                pixels[i] = 255;
                pixels[i + 1] = 255;
                pixels[i + 2] = 255;
            }
        }
    }
}
