using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using MyTexPacker.Models;

namespace MyTexPacker.Core;

public static class DataExporter
{
    public static readonly string[] SupportedExporters =
    [
        "JSON (hash)",
        "JSON (array)",
        "XML",
        "CSS",
        "Pixi.js",
        "Phaser (hash)",
        "Phaser (array)",
        "Phaser 3",
        "Cocos2d",
        "Spine",
        "Starling",
        "Unity3D",
        "Godot",
        "UnrealEngine"
    ];

    public static async Task<List<string>> ExportAsync(
        PackResult result,
        PackOptions options,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(options.SavePath))
            throw new InvalidOperationException("请先选择保存路径 / Please select a save path.");

        Directory.CreateDirectory(options.SavePath);

        string baseName = string.IsNullOrWhiteSpace(options.TextureName) ? "texture" : options.TextureName.Trim();
        string imgExt = string.Equals(options.TextureFormat, "jpg", StringComparison.OrdinalIgnoreCase) ? "jpg" : "png";
        bool multiPage = result.Pages.Count > 1;
        var exportedFiles = new List<string>();

        // Special handling for Phaser 3 (single JSON referencing all pages)
        if (options.Exporter == "Phaser 3")
        {
            var imageNames = new List<string>();
            for (int i = 0; i < result.Pages.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                var page = result.Pages[i];
                string pageName = multiPage ? $"{baseName}-{i}" : baseName;
                string imgFileName = $"{pageName}.{imgExt}";
                string imgFullPath = Path.Combine(options.SavePath, imgFileName);

                var bytes = await EncodeAndMaybeTinifyAsync(page, imgExt, options, ct).ConfigureAwait(false);
                if (options.Base64Export)
                {
                    string b64Path = Path.Combine(options.SavePath, $"{pageName}.base64.txt");
                    await File.WriteAllTextAsync(b64Path, $"data:image/{imgExt};base64,{Convert.ToBase64String(bytes)}", ct).ConfigureAwait(false);
                    exportedFiles.Add(b64Path);
                }
                else
                {
                    await File.WriteAllBytesAsync(imgFullPath, bytes, ct).ConfigureAwait(false);
                    exportedFiles.Add(imgFullPath);
                }
                imageNames.Add(imgFileName);
            }

            string json = BuildPhaser3Json(result.Pages, imageNames, options);
            string dataPath = Path.Combine(options.SavePath, $"{baseName}.json");
            await File.WriteAllTextAsync(dataPath, json, Encoding.UTF8, ct).ConfigureAwait(false);
            exportedFiles.Add(dataPath);
            return exportedFiles;
        }

        for (int i = 0; i < result.Pages.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var page = result.Pages[i];
            string pageName = multiPage ? $"{baseName}-{i}" : baseName;
            string imgFileName = $"{pageName}.{imgExt}";
            string imgFullPath = Path.Combine(options.SavePath, imgFileName);

            var imgBytes = await EncodeAndMaybeTinifyAsync(page, imgExt, options, ct).ConfigureAwait(false);
            string? base64Uri = options.Base64Export
                ? $"data:image/{imgExt};base64,{Convert.ToBase64String(imgBytes)}"
                : null;

            if (options.Base64Export)
            {
                string b64Path = Path.Combine(options.SavePath, $"{pageName}.base64.txt");
                await File.WriteAllTextAsync(b64Path, base64Uri!, Encoding.UTF8, ct).ConfigureAwait(false);
                exportedFiles.Add(b64Path);
            }
            else
            {
                await File.WriteAllBytesAsync(imgFullPath, imgBytes, ct).ConfigureAwait(false);
                exportedFiles.Add(imgFullPath);
            }

            var (dataExt, content) = GenerateMetadata(page, imgFileName, base64Uri, options);
            string dataPath = Path.Combine(options.SavePath, $"{pageName}.{dataExt}");
            await File.WriteAllTextAsync(dataPath, content, Encoding.UTF8, ct).ConfigureAwait(false);
            exportedFiles.Add(dataPath);
        }

        return exportedFiles;
    }

    private static async Task<byte[]> EncodeAndMaybeTinifyAsync(
        PackedPage page,
        string imgExt,
        PackOptions options,
        CancellationToken ct)
    {
        var bytes = AtlasCompositor.EncodePageImage(page, imgExt);
        if (options.Tinify && !string.IsNullOrWhiteSpace(options.TinifyKey))
        {
            bytes = await CompressWithTinyPngAsync(bytes, options.TinifyKey.Trim(), ct).ConfigureAwait(false);
        }
        return bytes;
    }

    private static async Task<byte[]> CompressWithTinyPngAsync(byte[] imageBytes, string apiKey, CancellationToken ct)
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(45) };
        string auth = Convert.ToBase64String(Encoding.ASCII.GetBytes($"api:{apiKey}"));
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", auth);

        using var content = new ByteArrayContent(imageBytes);
        using var resp = await http.PostAsync("https://api.tinify.com/shrink", content, ct).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();

        string json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        using var doc = JsonDocument.Parse(json);
        string? outputUrl = doc.RootElement.GetProperty("output").GetProperty("url").GetString();
        if (string.IsNullOrEmpty(outputUrl))
            return imageBytes;

        return await http.GetByteArrayAsync(outputUrl, ct).ConfigureAwait(false);
    }

    public static (string Extension, string Content) GenerateMetadata(
        PackedPage page,
        string imageFileName,
        string? base64Uri,
        PackOptions options)
    {
        string imgRef = base64Uri ?? imageFileName;

        return options.Exporter switch
        {
            "JSON (array)" or "Phaser (array)" => ("json", BuildJsonArray(page, imgRef, options)),
            "XML" or "Starling" => ("xml", BuildXml(page, imgRef)),
            "CSS" => ("css", BuildCss(page, imgRef)),
            "Cocos2d" => ("plist", BuildCocos2dPlist(page, imgRef)),
            "Spine" => ("atlas", BuildSpineAtlas(page, imgRef)),
            "Unity3D" or "Godot" => ("tpsheet", BuildJsonHash(page, imgRef, options)),
            "UnrealEngine" => ("paper2dsprites", BuildJsonHash(page, imgRef, options)),
            _ => ("json", BuildJsonHash(page, imgRef, options)) // JSON (hash), Pixi.js, Phaser (hash)
        };
    }

    private static string BuildJsonHash(PackedPage page, string imageRef, PackOptions options)
    {
        var frames = new Dictionary<string, object>();
        foreach (var s in page.Sprites)
        {
            frames[s.Sprite.ExportKey] = new
            {
                frame = new { x = s.Frame.X, y = s.Frame.Y, w = s.Sprite.Width, h = s.Sprite.Height },
                rotated = s.Rotated,
                trimmed = s.Sprite.Trimmed,
                spriteSourceSize = new
                {
                    x = s.Sprite.SpriteSourceSize.X,
                    y = s.Sprite.SpriteSourceSize.Y,
                    w = s.Sprite.SpriteSourceSize.Width,
                    h = s.Sprite.SpriteSourceSize.Height
                },
                sourceSize = new { w = s.Sprite.SourceWidth, h = s.Sprite.SourceHeight }
            };
        }

        var root = new
        {
            frames,
            meta = new
            {
                app = "MyTexPacker (C#)",
                version = "1.0.0",
                image = imageRef,
                format = "RGBA8888",
                size = new { w = page.Width, h = page.Height },
                scale = options.Scale.ToString(CultureInfo.InvariantCulture)
            }
        };

        return JsonSerializer.Serialize(root, new JsonSerializerOptions { WriteIndented = true });
    }

    private static string BuildJsonArray(PackedPage page, string imageRef, PackOptions options)
    {
        var frames = page.Sprites.Select(s => new
        {
            filename = s.Sprite.ExportKey,
            frame = new { x = s.Frame.X, y = s.Frame.Y, w = s.Sprite.Width, h = s.Sprite.Height },
            rotated = s.Rotated,
            trimmed = s.Sprite.Trimmed,
            spriteSourceSize = new
            {
                x = s.Sprite.SpriteSourceSize.X,
                y = s.Sprite.SpriteSourceSize.Y,
                w = s.Sprite.SpriteSourceSize.Width,
                h = s.Sprite.SpriteSourceSize.Height
            },
            sourceSize = new { w = s.Sprite.SourceWidth, h = s.Sprite.SourceHeight }
        }).ToList();

        var root = new
        {
            frames,
            meta = new
            {
                app = "MyTexPacker (C#)",
                version = "1.0.0",
                image = imageRef,
                format = "RGBA8888",
                size = new { w = page.Width, h = page.Height },
                scale = options.Scale.ToString(CultureInfo.InvariantCulture)
            }
        };

        return JsonSerializer.Serialize(root, new JsonSerializerOptions { WriteIndented = true });
    }

    private static string BuildPhaser3Json(List<PackedPage> pages, List<string> imageNames, PackOptions options)
    {
        var textures = new List<object>();
        for (int i = 0; i < pages.Count; i++)
        {
            var page = pages[i];
            textures.Add(new
            {
                image = imageNames[i],
                format = "RGBA8888",
                size = new { w = page.Width, h = page.Height },
                scale = options.Scale,
                frames = page.Sprites.Select(s => new
                {
                    filename = s.Sprite.ExportKey,
                    rotated = s.Rotated,
                    trimmed = s.Sprite.Trimmed,
                    sourceSize = new { w = s.Sprite.SourceWidth, h = s.Sprite.SourceHeight },
                    spriteSourceSize = new
                    {
                        x = s.Sprite.SpriteSourceSize.X,
                        y = s.Sprite.SpriteSourceSize.Y,
                        w = s.Sprite.SpriteSourceSize.Width,
                        h = s.Sprite.SpriteSourceSize.Height
                    },
                    frame = new { x = s.Frame.X, y = s.Frame.Y, w = s.Frame.Width, h = s.Frame.Height }
                }).ToList()
            });
        }

        var root = new
        {
            textures,
            meta = new { app = "MyTexPacker (C#)", version = "1.0.0" }
        };

        return JsonSerializer.Serialize(root, new JsonSerializerOptions { WriteIndented = true });
    }

    private static string BuildXml(PackedPage page, string imageRef)
    {
        var doc = new XDocument(
            new XDeclaration("1.0", "UTF-8", null),
            new XElement("TextureAtlas",
                new XAttribute("imagePath", imageRef),
                new XAttribute("width", page.Width),
                new XAttribute("height", page.Height),
                page.Sprites.Select(s => new XElement("SubTexture",
                    new XAttribute("name", s.Sprite.ExportKey),
                    new XAttribute("x", s.Frame.X),
                    new XAttribute("y", s.Frame.Y),
                    new XAttribute("width", s.Frame.Width),
                    new XAttribute("height", s.Frame.Height),
                    new XAttribute("frameX", -s.Sprite.SpriteSourceSize.X),
                    new XAttribute("frameY", -s.Sprite.SpriteSourceSize.Y),
                    new XAttribute("frameWidth", s.Sprite.SourceWidth),
                    new XAttribute("frameHeight", s.Sprite.SourceHeight),
                    s.Rotated ? new XAttribute("rotated", "true") : null
                ))
            )
        );
        return doc.ToString();
    }

    private static string BuildCss(PackedPage page, string imageRef)
    {
        var sb = new StringBuilder();
        sb.AppendLine(".sprite {");
        sb.AppendLine($"    background-image: url('{imageRef}');");
        sb.AppendLine("    background-repeat: no-repeat;");
        sb.AppendLine("    display: inline-block;");
        sb.AppendLine("}");
        sb.AppendLine();

        foreach (var s in page.Sprites)
        {
            string cssName = SanitizeCssClass(s.Sprite.ExportKey);
            sb.AppendLine($".sprite-{cssName} {{");
            sb.AppendLine($"    width: {s.Frame.Width}px;");
            sb.AppendLine($"    height: {s.Frame.Height}px;");
            sb.AppendLine($"    background-position: -{s.Frame.X}px -{s.Frame.Y}px;");
            sb.AppendLine("}");
        }
        return sb.ToString();
    }

    private static string BuildCocos2dPlist(PackedPage page, string imageRef)
    {
        var sb = new StringBuilder();
        sb.AppendLine("<?xml version=\"1.0\" encoding=\"UTF-8\"?>");
        sb.AppendLine("<!DOCTYPE plist PUBLIC \"-//Apple Computer//DTD PLIST 1.0//EN\" \"http://www.apple.com/DTDs/PropertyList-1.0.dtd\">");
        sb.AppendLine("<plist version=\"1.0\">");
        sb.AppendLine("<dict>");
        sb.AppendLine("    <key>frames</key>");
        sb.AppendLine("    <dict>");
        foreach (var s in page.Sprites)
        {
            int offsetX = s.Sprite.SpriteSourceSize.X + s.Sprite.Width / 2 - s.Sprite.SourceWidth / 2;
            int offsetY = (s.Sprite.SourceHeight / 2) - (s.Sprite.SpriteSourceSize.Y + s.Sprite.Height / 2);
            sb.AppendLine($"        <key>{System.Security.SecurityElement.Escape(s.Sprite.ExportKey)}</key>");
            sb.AppendLine("        <dict>");
            sb.AppendLine("            <key>frame</key>");
            sb.AppendLine($"            <string>{{{{{s.Frame.X},{s.Frame.Y}}},{{{s.Sprite.Width},{s.Sprite.Height}}}}}</string>");
            sb.AppendLine("            <key>offset</key>");
            sb.AppendLine($"            <string>{{{offsetX},{offsetY}}}</string>");
            sb.AppendLine("            <key>rotated</key>");
            sb.AppendLine(s.Rotated ? "            <true/>" : "            <false/>");
            sb.AppendLine("            <key>sourceColorRect</key>");
            sb.AppendLine($"            <string>{{{{{s.Sprite.SpriteSourceSize.X},{s.Sprite.SpriteSourceSize.Y}}},{{{s.Sprite.Width},{s.Sprite.Height}}}}}</string>");
            sb.AppendLine("            <key>sourceSize</key>");
            sb.AppendLine($"            <string>{{{s.Sprite.SourceWidth},{s.Sprite.SourceHeight}}}</string>");
            sb.AppendLine("        </dict>");
        }
        sb.AppendLine("    </dict>");
        sb.AppendLine("    <key>metadata</key>");
        sb.AppendLine("    <dict>");
        sb.AppendLine("        <key>format</key>");
        sb.AppendLine("        <integer>2</integer>");
        sb.AppendLine("        <key>realTextureFileName</key>");
        sb.AppendLine($"        <string>{System.Security.SecurityElement.Escape(imageRef)}</string>");
        sb.AppendLine("        <key>size</key>");
        sb.AppendLine($"        <string>{{{page.Width},{page.Height}}}</string>");
        sb.AppendLine("        <key>textureFileName</key>");
        sb.AppendLine($"        <string>{System.Security.SecurityElement.Escape(imageRef)}</string>");
        sb.AppendLine("    </dict>");
        sb.AppendLine("</dict>");
        sb.AppendLine("</plist>");
        return sb.ToString();
    }

    private static string BuildSpineAtlas(PackedPage page, string imageRef)
    {
        var sb = new StringBuilder();
        sb.AppendLine();
        sb.AppendLine(imageRef);
        sb.AppendLine($"size: {page.Width},{page.Height}");
        sb.AppendLine("format: RGBA8888");
        sb.AppendLine("filter: Linear,Linear");
        sb.AppendLine("repeat: none");
        foreach (var s in page.Sprites)
        {
            sb.AppendLine(s.Sprite.ExportKey);
            sb.AppendLine($"  rotate: {(s.Rotated ? "true" : "false")}");
            sb.AppendLine($"  xy: {s.Frame.X}, {s.Frame.Y}");
            sb.AppendLine($"  size: {s.Sprite.Width}, {s.Sprite.Height}");
            sb.AppendLine($"  orig: {s.Sprite.SourceWidth}, {s.Sprite.SourceHeight}");
            sb.AppendLine($"  offset: {s.Sprite.SpriteSourceSize.X}, {s.Sprite.SourceHeight - s.Sprite.SpriteSourceSize.Y - s.Sprite.Height}");
            sb.AppendLine("  index: -1");
        }
        return sb.ToString();
    }

    private static string SanitizeCssClass(string name)
    {
        var sb = new StringBuilder(name.Length);
        foreach (char c in name)
            sb.Append(char.IsLetterOrDigit(c) || c == '-' || c == '_' ? c : '-');
        return sb.ToString();
    }
}
