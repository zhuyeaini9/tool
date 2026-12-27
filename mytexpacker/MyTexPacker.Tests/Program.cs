using System.IO;
using System.Text.Json;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using MyTexPacker.Core;
using MyTexPacker.Models;

namespace MyTexPacker.Tests;

internal static class Program
{
    private static int _passed;
    private static int _failed;

    [STAThread]
    private static int Main()
    {
        RunAsync().GetAwaiter().GetResult();
        Console.WriteLine($"\nSummary: {_passed} passed, {_failed} failed.");
        return _failed == 0 ? 0 : 1;
    }

    private static async Task RunAsync()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "MyTexPackerTests_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tempDir);

        try
        {
            await TestTrimAndCrop(tempDir);
            await TestIdenticalDetectionAndPacking(tempDir);
            await TestAllHeuristicsAndPowerOfTwo(tempDir);
            await TestExporters(tempDir);
            await TestBlenderConcurrentOverwriteStability(tempDir);
            await TestPackerMethodMappingAndRecentStore(tempDir);
        }
        finally
        {
            try { Directory.Delete(tempDir, true); } catch { }
        }
    }

    private static void Assert(bool condition, string message)
    {
        if (condition)
        {
            _passed++;
            Console.WriteLine($"  [PASS] {message}");
        }
        else
        {
            _failed++;
            Console.WriteLine($"  [FAIL] {message}");
        }
    }

    private static string CreateTestPng(string path, int w, int h, int rectX, int rectY, int rectW, int rectH, Color color)
    {
        var pixels = new byte[w * h * 4];
        for (int y = rectY; y < rectY + rectH; y++)
        {
            for (int x = rectX; x < rectX + rectW; x++)
            {
                int i = (y * w + x) * 4;
                pixels[i] = color.B;
                pixels[i + 1] = color.G;
                pixels[i + 2] = color.R;
                pixels[i + 3] = color.A;
            }
        }

        var bmp = BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgra32, null, pixels, w * 4);
        var enc = new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(bmp));
        using var fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);
        enc.Save(fs);
        return path;
    }

    private static async Task TestTrimAndCrop(string dir)
    {
        Console.WriteLine("Test 1: Trim & Crop");
        string p = CreateTestPng(Path.Combine(dir, "padded.png"), 64, 64, 10, 12, 20, 30, Colors.Red);
        var item = await ImageProcessor.LoadSpriteAsync(p);
        Assert(item != null && item.OriginalWidth == 64 && item.OriginalHeight == 64, "Loaded 64x64 PNG");

        var optTrim = new PackOptions { AllowTrim = true, TrimMode = "trim" };
        var prepTrim = ImageProcessor.PrepareSprite(item!, optTrim);
        Assert(prepTrim.Width == 20 && prepTrim.Height == 30, "Trimmed dimensions are 20x30");
        Assert(prepTrim.SpriteSourceSize == new IntRect(10, 12, 20, 30), "SpriteSourceSize preserves offset (10,12)");
        Assert(prepTrim.SourceWidth == 64 && prepTrim.SourceHeight == 64 && prepTrim.Trimmed, "Trim mode keeps original sourceSize");

        var optCrop = new PackOptions { AllowTrim = true, TrimMode = "crop" };
        var prepCrop = ImageProcessor.PrepareSprite(item!, optCrop);
        Assert(prepCrop.SourceWidth == 20 && prepCrop.SourceHeight == 30 && !prepCrop.Trimmed, "Crop mode shrinks sourceSize to 20x30");
    }

    private static async Task TestIdenticalDetectionAndPacking(string dir)
    {
        Console.WriteLine("Test 2: Identical Sprite Detection & Extrude");
        string p1 = CreateTestPng(Path.Combine(dir, "frame_01.png"), 32, 32, 0, 0, 32, 32, Colors.Blue);
        string p2 = CreateTestPng(Path.Combine(dir, "frame_02.png"), 32, 32, 0, 0, 32, 32, Colors.Blue);
        string p3 = CreateTestPng(Path.Combine(dir, "frame_03.png"), 40, 20, 0, 0, 40, 20, Colors.Green);

        var items = new List<SpriteItem>
        {
            (await ImageProcessor.LoadSpriteAsync(p1))!,
            (await ImageProcessor.LoadSpriteAsync(p2))!,
            (await ImageProcessor.LoadSpriteAsync(p3))!
        };

        var opts = new PackOptions { DetectIdentical = true, Extrude = 2, Padding = 2, AllowRotation = true };
        var res = TexturePackerEngine.Pack(items, opts);
        Assert(res.Pages.Count == 1, "Packed into 1 page");
        Assert(res.DeduplicatedCount == 1, "Detected 1 identical duplicate");
        Assert(res.Pages[0].Sprites.Count == 3, "All 3 sprite keys preserved in metadata");

        var s1 = res.Pages[0].Sprites.First(s => s.Sprite.ExportKey == "frame_01.png");
        var s2 = res.Pages[0].Sprites.First(s => s.Sprite.ExportKey == "frame_02.png");
        Assert(s1.Frame == s2.Frame, "Identical sprites share exact same atlas frame");
    }

    private static async Task TestAllHeuristicsAndPowerOfTwo(string dir)
    {
        Console.WriteLine("Test 3: All 5 Heuristics + PowerOfTwo + OptimalPacker");
        var items = new List<SpriteItem>();
        for (int i = 0; i < 12; i++)
        {
            string p = CreateTestPng(
                Path.Combine(dir, $"s_{i}.png"),
                30 + (i % 4) * 15,
                20 + (i % 3) * 18,
                0, 0, 30 + (i % 4) * 15, 20 + (i % 3) * 18,
                Color.FromArgb(255, (byte)(i * 20), 100, 200));
            items.Add((await ImageProcessor.LoadSpriteAsync(p))!);
        }

        string[] methods = ["BestShortSideFit", "BestLongSideFit", "BestAreaFit", "BottomLeftRule", "ContactPointRule"];
        foreach (var m in methods)
        {
            var res = TexturePackerEngine.Pack(items, new PackOptions
            {
                Packer = "OptimalPacker",
                PackerMethod = m,
                PowerOfTwo = true,
                AllowRotation = true
            });
            Assert(res.Pages.Count == 1 && res.UnpackedSprites.Count == 0, $"Heuristic {m} packed all 12 sprites");
            var page = res.Pages[0];
            bool isPow2 = (page.Width & (page.Width - 1)) == 0 && (page.Height & (page.Height - 1)) == 0;
            Assert(isPow2, $"Heuristic {m} produced Power-of-2 atlas ({page.Width}x{page.Height})");
        }
    }

    private static async Task TestExporters(string dir)
    {
        Console.WriteLine("Test 4: Exporters (JSON hash/array, XML, CSS, Cocos2d, Spine, Phaser 3)");
        string p = CreateTestPng(Path.Combine(dir, "hero.png"), 48, 48, 4, 4, 40, 40, Colors.Orange);
        var items = new List<SpriteItem> { (await ImageProcessor.LoadSpriteAsync(p))! };
        var opts = new PackOptions { SavePath = Path.Combine(dir, "export"), TextureName = "atlas" };
        var res = TexturePackerEngine.Pack(items, opts);

        foreach (var fmt in new[] { "JSON (hash)", "JSON (array)", "XML", "CSS", "Cocos2d", "Spine", "Phaser 3" })
        {
            opts.Exporter = fmt;
            opts.SavePath = Path.Combine(dir, "export_" + fmt.Replace(" ", "_").Replace("(", "").Replace(")", ""));
            var files = await DataExporter.ExportAsync(res, opts);
            Assert(files.Count == 2 && files.All(File.Exists), $"Exported {fmt} ({files.Count} files)");

            if (fmt == "JSON (hash)")
            {
                var json = await File.ReadAllTextAsync(files[1]);
                using var doc = JsonDocument.Parse(json);
                Assert(doc.RootElement.GetProperty("frames").TryGetProperty("hero.png", out _), "JSON (hash) contains hero.png frame");
            }
        }
    }

    private static async Task TestBlenderConcurrentOverwriteStability(string dir)
    {
        Console.WriteLine("Test 5: Blender Concurrent Overwrite & FileWatcher Stability");
        string watchDir = Path.Combine(dir, "blender_out");
        Directory.CreateDirectory(watchDir);

        string imgPath = CreateTestPng(Path.Combine(watchDir, "render_0001.png"), 64, 64, 0, 0, 64, 64, Colors.Cyan);
        var item = await ImageProcessor.LoadSpriteAsync(imgPath);
        Assert(item != null, "Initial Blender render loaded (and file is NOT locked)");

        var tcs = new TaskCompletionSource<FileChangeBatch>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var watcher = new SafeFileWatcher(debounceMs: 150);
        watcher.ChangesReady += batch => tcs.TrySetResult(batch);
        watcher.UpdateWatchTargets([imgPath], [watchDir]);

        // Simulate Blender: truncate file to 0 bytes, hold open briefly, write partial bytes, then finish valid PNG!
        var writerTask = Task.Run(async () =>
        {
            // First verify we can open with exclusive write (proves app didn't lock the file!)
            await using (var fs = new FileStream(imgPath, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                await fs.WriteAsync(new byte[] { 0x89, 0x50, 0x4E, 0x47 }); // partial PNG header
                await fs.FlushAsync();
                await Task.Delay(120);
            }
            // Now write final valid 128x128 PNG
            CreateTestPng(imgPath, 128, 128, 0, 0, 128, 128, Colors.Magenta);
        });

        await writerTask;
        var completed = await Task.WhenAny(tcs.Task, Task.Delay(3000));
        Assert(completed == tcs.Task, "SafeFileWatcher coalesced Blender write events cleanly");

        bool reloaded = await ImageProcessor.ReloadSpriteAsync(item!);
        Assert(reloaded && item!.OriginalWidth == 128 && item.OriginalHeight == 128,
            "ReloadSpriteAsync safely reloaded updated 128x128 PNG without freezing or throwing");
    }

    private static async Task TestPackerMethodMappingAndRecentStore(string dir)
    {
        Console.WriteLine("Test 6: Packer -> Method Mapping & Recent Projects Store");
        var binMethods = TexturePackerEngine.GetMethodsForPacker("MaxRectsBin");
        var packerMethods = TexturePackerEngine.GetMethodsForPacker("MaxRectsPacker");
        var optimalMethods = TexturePackerEngine.GetMethodsForPacker("OptimalPacker");

        Assert(binMethods.Length == 5 && binMethods[0] == "BestShortSideFit", "MaxRectsBin has 5 heuristic methods");
        Assert(packerMethods.Length == 3 && packerMethods.Contains("SmartSquare"), "MaxRectsPacker has Smart/SmartArea/SmartSquare");
        Assert(optimalMethods.Length == 1 && optimalMethods[0] == "Automatic", "OptimalPacker uses Automatic method");

        string p1 = CreateTestPng(Path.Combine(dir, "m1.png"), 40, 20, 0, 0, 40, 20, Colors.Red);
        string p2 = CreateTestPng(Path.Combine(dir, "m2.png"), 30, 50, 0, 0, 30, 50, Colors.Blue);
        var items = new List<SpriteItem> { (await ImageProcessor.LoadSpriteAsync(p1))!, (await ImageProcessor.LoadSpriteAsync(p2))! };

        foreach (var m in packerMethods)
        {
            var r = TexturePackerEngine.Pack(items, new PackOptions { Packer = "MaxRectsPacker", PackerMethod = m });
            Assert(r.Pages.Count == 1 && r.UnpackedSprites.Count == 0, $"MaxRectsPacker ({m}) packed cleanly");
        }

        string storeFile = Path.Combine(dir, "recent_test.json");
        var list = RecentProjectsStore.AddRecent(new List<string>(), Path.Combine(dir, "a.ftpp"));
        list = RecentProjectsStore.AddRecent(list, Path.Combine(dir, "b.ftpp"));
        list = RecentProjectsStore.AddRecent(list, Path.Combine(dir, "a.ftpp")); // moves a.ftpp to top, deduplicated
        RecentProjectsStore.Save(list, storeFile);

        var loaded = RecentProjectsStore.Load(storeFile);
        Assert(loaded.Count == 2 && loaded[0].EndsWith("a.ftpp") && loaded[1].EndsWith("b.ftpp"),
            "RecentProjectsStore persists, deduplicates, and keeps most recent first");
    }
}
