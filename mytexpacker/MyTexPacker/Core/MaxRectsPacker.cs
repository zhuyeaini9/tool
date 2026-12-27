using System.Diagnostics;
using MyTexPacker.Models;

namespace MyTexPacker.Core;

public enum MaxRectsHeuristic
{
    BestShortSideFit,
    BestLongSideFit,
    BestAreaFit,
    BottomLeftRule,
    ContactPointRule
}

public static class TexturePackerEngine
{
    public static readonly IReadOnlyDictionary<string, string[]> MethodsByPacker =
        new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase)
        {
            ["MaxRectsBin"] =
            [
                "BestShortSideFit",
                "BestLongSideFit",
                "BestAreaFit",
                "BottomLeftRule",
                "ContactPointRule"
            ],
            ["MaxRectsPacker"] =
            [
                "Smart",
                "SmartArea",
                "SmartSquare"
            ],
            ["OptimalPacker"] =
            [
                "Automatic"
            ]
        };

    public static string[] GetMethodsForPacker(string packer)
        => MethodsByPacker.TryGetValue(packer, out var methods)
            ? methods
            : MethodsByPacker["MaxRectsBin"];

    public static PackResult Pack(IReadOnlyList<SpriteItem> items, PackOptions options, CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        var result = new PackResult { TotalSprites = items.Count };

        if (items.Count == 0)
        {
            result.ElapsedMs = sw.Elapsed.TotalMilliseconds;
            return result;
        }

        // 1. Prepare sprites (scale, filter, trim, hash) in parallel
        var prepared = new PreparedSprite[items.Count];
        Parallel.For(0, items.Count, new ParallelOptions { CancellationToken = ct }, i =>
        {
            prepared[i] = ImageProcessor.PrepareSprite(items[i], options);
        });

        // 2. Deduplicate identical sprites if enabled
        var uniqueSprites = new List<PreparedSprite>(prepared.Length);
        var duplicatesMap = new Dictionary<PreparedSprite, List<PreparedSprite>>();

        if (options.DetectIdentical)
        {
            var seen = new Dictionary<string, PreparedSprite>(StringComparer.Ordinal);
            foreach (var sp in prepared)
            {
                if (!string.IsNullOrEmpty(sp.ContentHash) && seen.TryGetValue(sp.ContentHash, out var master))
                {
                    sp.IdenticalTo = master;
                    if (!duplicatesMap.TryGetValue(master, out var list))
                    {
                        list = new List<PreparedSprite>();
                        duplicatesMap[master] = list;
                    }
                    list.Add(sp);
                    result.DeduplicatedCount++;
                }
                else
                {
                    if (!string.IsNullOrEmpty(sp.ContentHash))
                        seen[sp.ContentHash] = sp;
                    uniqueSprites.Add(sp);
                }
            }
        }
        else
        {
            uniqueSprites.AddRange(prepared);
        }

        // Sort largest-first for optimal packing density
        uniqueSprites.Sort((a, b) =>
        {
            int maxA = Math.Max(a.Width, a.Height);
            int maxB = Math.Max(b.Width, b.Height);
            int cmp = maxB.CompareTo(maxA);
            if (cmp != 0) return cmp;
            return (b.Width * b.Height).CompareTo(a.Width * a.Height);
        });

        var heuristic = ParseHeuristic(options.PackerMethod);
        int maxW = Math.Max(16, options.Width);
        int maxH = Math.Max(16, options.Height);
        int pad = Math.Max(0, options.Padding);
        int extrude = Math.Max(0, options.Extrude);
        int extra = pad + extrude * 2;

        // Filter out sprites that cannot possibly fit even in an empty bin
        var packable = new List<PreparedSprite>(uniqueSprites.Count);
        foreach (var sp in uniqueSprites)
        {
            int reqW = sp.Width + extra;
            int reqH = sp.Height + extra;
            bool fitsNormal = reqW <= maxW && reqH <= maxH;
            bool fitsRotated = options.AllowRotation && reqH <= maxW && reqW <= maxH;
            if (fitsNormal || fitsRotated)
            {
                packable.Add(sp);
            }
            else
            {
                result.UnpackedSprites.Add(sp.ExportKey);
            }
        }

        // 3. Pack into one or more pages
        var remaining = new List<PreparedSprite>(packable);
        int pageIndex = 0;

        while (remaining.Count > 0)
        {
            ct.ThrowIfCancellationRequested();

            List<(PreparedSprite Sprite, IntRect OuterRect, bool Rotated)> placed;
            int binW = maxW;
            int binH = maxH;

            if (string.Equals(options.Packer, "OptimalPacker", StringComparison.OrdinalIgnoreCase) && !options.FixedSize)
            {
                (placed, binW, binH) = PackOptimal(remaining, maxW, maxH, extra, options.AllowRotation, options.PowerOfTwo, ct);
            }
            else if (string.Equals(options.Packer, "MaxRectsPacker", StringComparison.OrdinalIgnoreCase) && !options.FixedSize)
            {
                (placed, binW, binH) = PackSmart(remaining, maxW, maxH, extra, options.AllowRotation, options.PowerOfTwo, options.PackerMethod, ct);
            }
            else
            {
                placed = PackSingleBin(remaining, maxW, maxH, extra, options.AllowRotation, heuristic);
            }

            if (placed.Count == 0)
            {
                // Safety guard: avoid infinite loop
                foreach (var sp in remaining)
                    result.UnpackedSprites.Add(sp.ExportKey);
                break;
            }

            // Compute actual page bounds
            int usedW = 0, usedH = 0;
            foreach (var p in placed)
            {
                usedW = Math.Max(usedW, p.OuterRect.X + p.OuterRect.Width);
                usedH = Math.Max(usedH, p.OuterRect.Y + p.OuterRect.Height);
            }

            int finalW = options.FixedSize ? maxW : Math.Max(1, usedW);
            int finalH = options.FixedSize ? maxH : Math.Max(1, usedH);

            if (options.PowerOfTwo && !options.FixedSize)
            {
                finalW = Math.Min(maxW, NextPowerOfTwo(finalW));
                finalH = Math.Min(maxH, NextPowerOfTwo(finalH));
            }

            var page = new PackedPage
            {
                PageIndex = pageIndex,
                Width = finalW,
                Height = finalH
            };

            var placedSet = new HashSet<PreparedSprite>();
            foreach (var (sprite, outerRect, rotated) in placed)
            {
                placedSet.Add(sprite);
                // Inner frame excludes padding (half on each side or trailing) and extrude
                int frameX = outerRect.X + extrude;
                int frameY = outerRect.Y + extrude;
                int frameW = rotated ? sprite.Height : sprite.Width;
                int frameH = rotated ? sprite.Width : sprite.Height;

                var packedSprite = new PackedSprite
                {
                    Sprite = sprite,
                    Frame = new IntRect(frameX, frameY, frameW, frameH),
                    Rotated = rotated,
                    PageIndex = pageIndex
                };
                page.Sprites.Add(packedSprite);

                // Attach deduplicated identical sprites pointing to the exact same frame
                if (duplicatesMap.TryGetValue(sprite, out var dupes))
                {
                    foreach (var dupe in dupes)
                    {
                        page.Sprites.Add(new PackedSprite
                        {
                            Sprite = dupe,
                            Frame = packedSprite.Frame,
                            Rotated = rotated,
                            PageIndex = pageIndex
                        });
                    }
                }
            }

            // Composite atlas pixels & frozen preview BitmapSource
            AtlasCompositor.CompositePage(page, options);
            result.Pages.Add(page);

            remaining.RemoveAll(s => placedSet.Contains(s));
            pageIndex++;
        }

        sw.Stop();
        result.ElapsedMs = sw.Elapsed.TotalMilliseconds;
        return result;
    }

    private static (List<(PreparedSprite, IntRect, bool)> Placed, int W, int H) PackSmart(
        List<PreparedSprite> sprites,
        int maxW,
        int maxH,
        int extra,
        bool allowRotation,
        bool powerOfTwo,
        string method,
        CancellationToken ct)
    {
        bool preferSquare = string.Equals(method, "SmartSquare", StringComparison.OrdinalIgnoreCase);
        var heuristic = string.Equals(method, "SmartArea", StringComparison.OrdinalIgnoreCase)
            ? MaxRectsHeuristic.BestAreaFit
            : MaxRectsHeuristic.BestShortSideFit;

        long totalArea = 0;
        int minW = 16, minH = 16;
        foreach (var s in sprites)
        {
            int w = s.Width + extra;
            int h = s.Height + extra;
            totalArea += (long)w * h;
            minW = Math.Max(minW, allowRotation ? Math.Min(w, h) : w);
            minH = Math.Max(minH, allowRotation ? Math.Min(w, h) : h);
        }

        int side = Math.Clamp((int)Math.Ceiling(Math.Sqrt(totalArea * 1.15)), Math.Max(minW, minH), Math.Min(maxW, maxH));
        var candidates = new List<(int W, int H)>();

        if (preferSquare)
        {
            int s = powerOfTwo ? NextPowerOfTwo(side) : side;
            while (s <= Math.Min(maxW, maxH))
            {
                candidates.Add((s, s));
                s = powerOfTwo ? s * 2 : (int)Math.Ceiling(s * 1.25);
                if (candidates.Count > 8) break;
            }
        }
        else
        {
            int w = Math.Clamp(side, minW, maxW);
            int h = Math.Clamp((int)Math.Ceiling((double)totalArea * 1.12 / w), minH, maxH);
            if (powerOfTwo)
            {
                w = Math.Min(maxW, NextPowerOfTwo(w));
                h = Math.Min(maxH, NextPowerOfTwo(h));
            }
            candidates.Add((w, h));
        }

        candidates.Add((maxW, maxH));

        foreach (var (cw, ch) in candidates)
        {
            ct.ThrowIfCancellationRequested();
            var attempt = PackSingleBin(sprites, cw, ch, extra, allowRotation, heuristic);
            if (attempt.Count == sprites.Count)
                return (attempt, cw, ch);
        }

        return (PackSingleBin(sprites, maxW, maxH, extra, allowRotation, heuristic), maxW, maxH);
    }

    private static (List<(PreparedSprite, IntRect, bool)> Placed, int W, int H) PackOptimal(
        List<PreparedSprite> sprites,
        int maxW,
        int maxH,
        int extra,
        bool allowRotation,
        bool powerOfTwo,
        CancellationToken ct)
    {
        // OptimalPacker automatically tests multiple heuristics & candidate bin sizes to minimize total atlas area
        MaxRectsHeuristic[] heuristics =
        [
            MaxRectsHeuristic.BestShortSideFit,
            MaxRectsHeuristic.BestAreaFit,
            MaxRectsHeuristic.BestLongSideFit
        ];

        long totalArea = 0;
        int minW = 16, minH = 16;
        foreach (var s in sprites)
        {
            int w = s.Width + extra;
            int h = s.Height + extra;
            totalArea += (long)w * h;
            int smallestSide = allowRotation ? Math.Min(w, h) : w;
            minW = Math.Max(minW, smallestSide);
            minH = Math.Max(minH, allowRotation ? Math.Min(w, h) : h);
        }

        var candidates = new List<(int W, int H)>();
        if (powerOfTwo)
        {
            for (int w = NextPowerOfTwo(minW); w <= maxW; w *= 2)
            {
                for (int h = NextPowerOfTwo(minH); h <= maxH; h *= 2)
                {
                    if ((long)w * h >= totalArea)
                        candidates.Add((w, h));
                }
            }
        }
        else
        {
            int side = (int)Math.Ceiling(Math.Sqrt(totalArea * 1.15));
            int[] mults = [100, 115, 130, 150];
            foreach (var m in mults)
            {
                int w = Math.Clamp(side * m / 100, minW, maxW);
                int h = Math.Clamp((int)Math.Ceiling((double)totalArea * 1.15 / w), minH, maxH);
                candidates.Add((w, h));
            }
        }

        candidates.Add((maxW, maxH));
        candidates.Sort((a, b) => ((long)a.W * a.H).CompareTo((long)b.W * b.H));

        List<(PreparedSprite, IntRect, bool)>? bestPlaced = null;
        int bestW = maxW, bestH = maxH;
        long bestArea = long.MaxValue;

        foreach (var (cw, ch) in candidates)
        {
            ct.ThrowIfCancellationRequested();
            if ((long)cw * ch >= bestArea) break;

            foreach (var h in heuristics)
            {
                var attempt = PackSingleBin(sprites, cw, ch, extra, allowRotation, h);
                if (attempt.Count == sprites.Count)
                {
                    int usedW = 0, usedH = 0;
                    foreach (var p in attempt)
                    {
                        usedW = Math.Max(usedW, p.Item2.X + p.Item2.Width);
                        usedH = Math.Max(usedH, p.Item2.Y + p.Item2.Height);
                    }
                    int effW = powerOfTwo ? NextPowerOfTwo(usedW) : usedW;
                    int effH = powerOfTwo ? NextPowerOfTwo(usedH) : usedH;
                    long area = (long)effW * effH;
                    if (area < bestArea)
                    {
                        bestArea = area;
                        bestPlaced = attempt;
                        bestW = effW;
                        bestH = effH;
                    }
                    break;
                }
            }
        }

        if (bestPlaced != null)
            return (bestPlaced, bestW, bestH);

        return (PackSingleBin(sprites, maxW, maxH, extra, allowRotation, MaxRectsHeuristic.BestShortSideFit), maxW, maxH);
    }

    private static List<(PreparedSprite Sprite, IntRect OuterRect, bool Rotated)> PackSingleBin(
        List<PreparedSprite> sprites,
        int binWidth,
        int binHeight,
        int extra,
        bool allowRotation,
        MaxRectsHeuristic heuristic)
    {
        var bin = new MaxRectsBin(binWidth, binHeight, allowRotation);
        var placed = new List<(PreparedSprite, IntRect, bool)>(sprites.Count);

        foreach (var sp in sprites)
        {
            int reqW = sp.Width + extra;
            int reqH = sp.Height + extra;
            if (bin.Insert(reqW, reqH, heuristic, out var rect, out var rotated))
            {
                placed.Add((sp, rect, rotated));
            }
        }

        return placed;
    }

    private static MaxRectsHeuristic ParseHeuristic(string name) => name switch
    {
        "BestLongSideFit" => MaxRectsHeuristic.BestLongSideFit,
        "BestAreaFit" => MaxRectsHeuristic.BestAreaFit,
        "BottomLeftRule" => MaxRectsHeuristic.BottomLeftRule,
        "ContactPointRule" => MaxRectsHeuristic.ContactPointRule,
        _ => MaxRectsHeuristic.BestShortSideFit
    };

    public static int NextPowerOfTwo(int v)
    {
        if (v <= 1) return 1;
        v--;
        v |= v >> 1;
        v |= v >> 2;
        v |= v >> 4;
        v |= v >> 8;
        v |= v >> 16;
        return v + 1;
    }
}

/// <summary>
/// Jylänki MaxRects 2D bin packer supporting all 5 standard heuristics and optional 90° rotation.
/// </summary>
public sealed class MaxRectsBin
{
    private readonly int _binWidth;
    private readonly int _binHeight;
    private readonly bool _allowRotation;
    private readonly List<IntRect> _usedRects = new();
    private readonly List<IntRect> _freeRects = new();

    public MaxRectsBin(int width, int height, bool allowRotation)
    {
        _binWidth = width;
        _binHeight = height;
        _allowRotation = allowRotation;
        _freeRects.Add(new IntRect(0, 0, width, height));
    }

    public bool Insert(int width, int height, MaxRectsHeuristic method, out IntRect result, out bool rotated)
    {
        int score1 = int.MaxValue;
        int score2 = int.MaxValue;
        rotated = false;
        result = default;

        IntRect bestNode = method switch
        {
            MaxRectsHeuristic.BestShortSideFit => FindPositionForNewNodeBestShortSideFit(width, height, ref score1, ref score2, out rotated),
            MaxRectsHeuristic.BestLongSideFit => FindPositionForNewNodeBestLongSideFit(width, height, ref score2, ref score1, out rotated),
            MaxRectsHeuristic.BestAreaFit => FindPositionForNewNodeBestAreaFit(width, height, ref score1, ref score2, out rotated),
            MaxRectsHeuristic.BottomLeftRule => FindPositionForNewNodeBottomLeft(width, height, ref score1, ref score2, out rotated),
            MaxRectsHeuristic.ContactPointRule => FindPositionForNewNodeContactPoint(width, height, ref score1, out rotated),
            _ => FindPositionForNewNodeBestShortSideFit(width, height, ref score1, ref score2, out rotated)
        };

        if (bestNode.Height == 0)
            return false;

        PlaceRect(bestNode);
        result = bestNode;
        return true;
    }

    private void PlaceRect(IntRect node)
    {
        int numRectsToProcess = _freeRects.Count;
        for (int i = 0; i < numRectsToProcess; i++)
        {
            if (SplitFreeNode(_freeRects[i], node))
            {
                _freeRects.RemoveAt(i);
                i--;
                numRectsToProcess--;
            }
        }

        PruneFreeList();
        _usedRects.Add(node);
    }

    private IntRect FindPositionForNewNodeBestShortSideFit(int width, int height, ref int bestShortSideFit, ref int bestLongSideFit, out bool rotated)
    {
        IntRect bestNode = default;
        rotated = false;
        bestShortSideFit = int.MaxValue;
        bestLongSideFit = int.MaxValue;

        for (int i = 0; i < _freeRects.Count; i++)
        {
            var fr = _freeRects[i];
            if (fr.Width >= width && fr.Height >= height)
            {
                int leftoverHoriz = Math.Abs(fr.Width - width);
                int leftoverVert = Math.Abs(fr.Height - height);
                int shortSideFit = Math.Min(leftoverHoriz, leftoverVert);
                int longSideFit = Math.Max(leftoverHoriz, leftoverVert);

                if (shortSideFit < bestShortSideFit || (shortSideFit == bestShortSideFit && longSideFit < bestLongSideFit))
                {
                    bestNode = new IntRect(fr.X, fr.Y, width, height);
                    bestShortSideFit = shortSideFit;
                    bestLongSideFit = longSideFit;
                    rotated = false;
                }
            }

            if (_allowRotation && width != height && fr.Width >= height && fr.Height >= width)
            {
                int flippedLeftoverHoriz = Math.Abs(fr.Width - height);
                int flippedLeftoverVert = Math.Abs(fr.Height - width);
                int flippedShortSideFit = Math.Min(flippedLeftoverHoriz, flippedLeftoverVert);
                int flippedLongSideFit = Math.Max(flippedLeftoverHoriz, flippedLeftoverVert);

                if (flippedShortSideFit < bestShortSideFit || (flippedShortSideFit == bestShortSideFit && flippedLongSideFit < bestLongSideFit))
                {
                    bestNode = new IntRect(fr.X, fr.Y, height, width);
                    bestShortSideFit = flippedShortSideFit;
                    bestLongSideFit = flippedLongSideFit;
                    rotated = true;
                }
            }
        }

        return bestNode;
    }

    private IntRect FindPositionForNewNodeBestLongSideFit(int width, int height, ref int bestShortSideFit, ref int bestLongSideFit, out bool rotated)
    {
        IntRect bestNode = default;
        rotated = false;
        bestShortSideFit = int.MaxValue;
        bestLongSideFit = int.MaxValue;

        for (int i = 0; i < _freeRects.Count; i++)
        {
            var fr = _freeRects[i];
            if (fr.Width >= width && fr.Height >= height)
            {
                int leftoverHoriz = Math.Abs(fr.Width - width);
                int leftoverVert = Math.Abs(fr.Height - height);
                int shortSideFit = Math.Min(leftoverHoriz, leftoverVert);
                int longSideFit = Math.Max(leftoverHoriz, leftoverVert);

                if (longSideFit < bestLongSideFit || (longSideFit == bestLongSideFit && shortSideFit < bestShortSideFit))
                {
                    bestNode = new IntRect(fr.X, fr.Y, width, height);
                    bestShortSideFit = shortSideFit;
                    bestLongSideFit = longSideFit;
                    rotated = false;
                }
            }

            if (_allowRotation && width != height && fr.Width >= height && fr.Height >= width)
            {
                int leftoverHoriz = Math.Abs(fr.Width - height);
                int leftoverVert = Math.Abs(fr.Height - width);
                int shortSideFit = Math.Min(leftoverHoriz, leftoverVert);
                int longSideFit = Math.Max(leftoverHoriz, leftoverVert);

                if (longSideFit < bestLongSideFit || (longSideFit == bestLongSideFit && shortSideFit < bestShortSideFit))
                {
                    bestNode = new IntRect(fr.X, fr.Y, height, width);
                    bestShortSideFit = shortSideFit;
                    bestLongSideFit = longSideFit;
                    rotated = true;
                }
            }
        }

        return bestNode;
    }

    private IntRect FindPositionForNewNodeBestAreaFit(int width, int height, ref int bestAreaFit, ref int bestShortSideFit, out bool rotated)
    {
        IntRect bestNode = default;
        rotated = false;
        bestAreaFit = int.MaxValue;
        bestShortSideFit = int.MaxValue;

        for (int i = 0; i < _freeRects.Count; i++)
        {
            var fr = _freeRects[i];
            int areaFit = fr.Width * fr.Height - width * height;

            if (fr.Width >= width && fr.Height >= height)
            {
                int leftoverHoriz = Math.Abs(fr.Width - width);
                int leftoverVert = Math.Abs(fr.Height - height);
                int shortSideFit = Math.Min(leftoverHoriz, leftoverVert);

                if (areaFit < bestAreaFit || (areaFit == bestAreaFit && shortSideFit < bestShortSideFit))
                {
                    bestNode = new IntRect(fr.X, fr.Y, width, height);
                    bestShortSideFit = shortSideFit;
                    bestAreaFit = areaFit;
                    rotated = false;
                }
            }

            if (_allowRotation && width != height && fr.Width >= height && fr.Height >= width)
            {
                int leftoverHoriz = Math.Abs(fr.Width - height);
                int leftoverVert = Math.Abs(fr.Height - width);
                int shortSideFit = Math.Min(leftoverHoriz, leftoverVert);

                if (areaFit < bestAreaFit || (areaFit == bestAreaFit && shortSideFit < bestShortSideFit))
                {
                    bestNode = new IntRect(fr.X, fr.Y, height, width);
                    bestShortSideFit = shortSideFit;
                    bestAreaFit = areaFit;
                    rotated = true;
                }
            }
        }

        return bestNode;
    }

    private IntRect FindPositionForNewNodeBottomLeft(int width, int height, ref int bestY, ref int bestX, out bool rotated)
    {
        IntRect bestNode = default;
        rotated = false;
        bestY = int.MaxValue;
        bestX = int.MaxValue;

        for (int i = 0; i < _freeRects.Count; i++)
        {
            var fr = _freeRects[i];
            if (fr.Width >= width && fr.Height >= height)
            {
                int topSideY = fr.Y + height;
                if (topSideY < bestY || (topSideY == bestY && fr.X < bestX))
                {
                    bestNode = new IntRect(fr.X, fr.Y, width, height);
                    bestY = topSideY;
                    bestX = fr.X;
                    rotated = false;
                }
            }

            if (_allowRotation && width != height && fr.Width >= height && fr.Height >= width)
            {
                int topSideY = fr.Y + width;
                if (topSideY < bestY || (topSideY == bestY && fr.X < bestX))
                {
                    bestNode = new IntRect(fr.X, fr.Y, height, width);
                    bestY = topSideY;
                    bestX = fr.X;
                    rotated = true;
                }
            }
        }

        return bestNode;
    }

    private IntRect FindPositionForNewNodeContactPoint(int width, int height, ref int bestContactScore, out bool rotated)
    {
        IntRect bestNode = default;
        rotated = false;
        bestContactScore = -1;

        for (int i = 0; i < _freeRects.Count; i++)
        {
            var fr = _freeRects[i];
            if (fr.Width >= width && fr.Height >= height)
            {
                int score = ContactPointScoreNode(fr.X, fr.Y, width, height);
                if (score > bestContactScore)
                {
                    bestNode = new IntRect(fr.X, fr.Y, width, height);
                    bestContactScore = score;
                    rotated = false;
                }
            }

            if (_allowRotation && width != height && fr.Width >= height && fr.Height >= width)
            {
                int score = ContactPointScoreNode(fr.X, fr.Y, height, width);
                if (score > bestContactScore)
                {
                    bestNode = new IntRect(fr.X, fr.Y, height, width);
                    bestContactScore = score;
                    rotated = true;
                }
            }
        }

        return bestNode;
    }

    private int ContactPointScoreNode(int x, int y, int width, int height)
    {
        int score = 0;
        if (x == 0 || x + width == _binWidth) score += height;
        if (y == 0 || y + height == _binHeight) score += width;

        for (int i = 0; i < _usedRects.Count; i++)
        {
            var r = _usedRects[i];
            if (r.X == x + width || r.X + r.Width == x)
                score += CommonIntervalLength(r.Y, r.Y + r.Height, y, y + height);
            if (r.Y == y + height || r.Y + r.Height == y)
                score += CommonIntervalLength(r.X, r.X + r.Width, x, x + width);
        }

        return score;
    }

    private static int CommonIntervalLength(int i1Start, int i1End, int i2Start, int i2End)
    {
        if (i1End < i2Start || i2End < i1Start) return 0;
        return Math.Min(i1End, i2End) - Math.Max(i1Start, i2Start);
    }

    private bool SplitFreeNode(IntRect freeNode, IntRect usedNode)
    {
        if (usedNode.X >= freeNode.X + freeNode.Width || usedNode.X + usedNode.Width <= freeNode.X ||
            usedNode.Y >= freeNode.Y + freeNode.Height || usedNode.Y + usedNode.Height <= freeNode.Y)
            return false;

        if (usedNode.X < freeNode.X + freeNode.Width && usedNode.X + usedNode.Width > freeNode.X)
        {
            if (usedNode.Y > freeNode.Y && usedNode.Y < freeNode.Y + freeNode.Height)
            {
                _freeRects.Add(new IntRect(freeNode.X, freeNode.Y, freeNode.Width, usedNode.Y - freeNode.Y));
            }
            if (usedNode.Y + usedNode.Height < freeNode.Y + freeNode.Height)
            {
                _freeRects.Add(new IntRect(freeNode.X, usedNode.Y + usedNode.Height, freeNode.Width,
                    freeNode.Y + freeNode.Height - (usedNode.Y + usedNode.Height)));
            }
        }

        if (usedNode.Y < freeNode.Y + freeNode.Height && usedNode.Y + usedNode.Height > freeNode.Y)
        {
            if (usedNode.X > freeNode.X && usedNode.X < freeNode.X + freeNode.Width)
            {
                _freeRects.Add(new IntRect(freeNode.X, freeNode.Y, usedNode.X - freeNode.X, freeNode.Height));
            }
            if (usedNode.X + usedNode.Width < freeNode.X + freeNode.Width)
            {
                _freeRects.Add(new IntRect(usedNode.X + usedNode.Width, freeNode.Y,
                    freeNode.X + freeNode.Width - (usedNode.X + usedNode.Width), freeNode.Height));
            }
        }

        return true;
    }

    private void PruneFreeList()
    {
        for (int i = 0; i < _freeRects.Count; i++)
        {
            for (int j = i + 1; j < _freeRects.Count; j++)
            {
                if (IsContainedIn(_freeRects[i], _freeRects[j]))
                {
                    _freeRects.RemoveAt(i);
                    i--;
                    break;
                }
                if (IsContainedIn(_freeRects[j], _freeRects[i]))
                {
                    _freeRects.RemoveAt(j);
                    j--;
                }
            }
        }
    }

    private static bool IsContainedIn(IntRect a, IntRect b) =>
        a.X >= b.X && a.Y >= b.Y &&
        a.X + a.Width <= b.X + b.Width &&
        a.Y + a.Height <= b.Y + b.Height;
}
