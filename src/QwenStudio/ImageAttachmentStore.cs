using System.Text.Json.Nodes;

namespace QwenStudio;

/// <summary>
/// A pasted/dropped image that has been persisted into the workspace so that both the
/// Native engine (base64 multimodal parts) and the Qwen CLI engine (@path at-mentions)
/// can consume the exact same artifact.
/// </summary>
public sealed record SavedImage(
    string FileName,
    string AbsolutePath,
    string RelativePath,
    string MimeType,
    string DataUrl,
    long Bytes);

public static class ImageAttachmentStore
{
    // Qwen CLI caps a single session attachment at 8 MB; mirror that ceiling here.
    public const long MaxImageBytes = 8 * 1024 * 1024;
    public const int MaxImagesPerPrompt = 6;

    private static readonly HashSet<string> AllowedMime = new(StringComparer.OrdinalIgnoreCase)
    {
        "image/png", "image/jpeg", "image/jpg", "image/gif", "image/webp", "image/bmp"
    };

    /// <summary>
    /// Workspace-relative folder for screenshots. It must live INSIDE the workspace and must
    /// NOT be matched by .gitignore/.qwenignore, otherwise the Qwen CLI at-mention resolver
    /// silently drops the reference.
    /// </summary>
    private const string FolderName = ".qwenstudio";
    private const string SubFolder = "screenshots";

    public static string GetDirectory(string workspace) =>
        Path.Combine(workspace, FolderName, SubFolder);

    public static string GetRelativeDirectory() =>
        $"{FolderName}/{SubFolder}";

    /// <summary>
    /// Decodes base64 data-URL images coming from the WebView2 UI and writes them to disk.
    /// Never throws: per-image problems are reported back as human readable warnings.
    /// </summary>
    public static (List<SavedImage> Saved, List<string> Warnings) SaveAll(string workspace, JsonArray? images)
    {
        var saved = new List<SavedImage>();
        var warnings = new List<string>();
        if (images == null || images.Count == 0) return (saved, warnings);

        var dir = GetDirectory(workspace);
        try
        {
            Directory.CreateDirectory(dir);
        }
        catch (Exception ex)
        {
            warnings.Add($"Could not create screenshot folder '{dir}': {ex.Message}");
            return (saved, warnings);
        }

        var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
        int index = 0;

        foreach (var node in images)
        {
            if (saved.Count >= MaxImagesPerPrompt)
            {
                warnings.Add($"Only the first {MaxImagesPerPrompt} images were attached to this prompt.");
                break;
            }

            index++;

            string mimeType;
            try { mimeType = node?["mimeType"]?.GetValue<string>() ?? ""; }
            catch { mimeType = ""; }

            string dataUrl;
            try { dataUrl = node?["dataUrl"]?.GetValue<string>() ?? ""; }
            catch { dataUrl = ""; }

            if (string.IsNullOrWhiteSpace(dataUrl) || !dataUrl.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
            {
                warnings.Add($"Image #{index} was not a valid data URL and was skipped.");
                continue;
            }

            int comma = dataUrl.IndexOf(',');
            if (comma <= 0)
            {
                warnings.Add($"Image #{index} data URL had no payload and was skipped.");
                continue;
            }

            if (string.IsNullOrWhiteSpace(mimeType))
            {
                mimeType = dataUrl.Substring(5, comma - 5).Split(';')[0].Trim();
            }

            if (!AllowedMime.Contains(mimeType))
            {
                warnings.Add($"Image #{index} has unsupported type '{mimeType}' (png, jpeg, gif, webp, bmp only).");
                continue;
            }

            byte[] bytes;
            try
            {
                bytes = Convert.FromBase64String(dataUrl.Substring(comma + 1));
            }
            catch
            {
                warnings.Add($"Image #{index} could not be base64-decoded and was skipped.");
                continue;
            }

            if (bytes.Length == 0)
            {
                warnings.Add($"Image #{index} was empty and was skipped.");
                continue;
            }

            if (bytes.Length > MaxImageBytes)
            {
                warnings.Add($"Image #{index} is {bytes.Length / (1024 * 1024.0):0.0} MB which exceeds the {MaxImageBytes / (1024 * 1024)} MB limit.");
                continue;
            }

            var fileName = $"screenshot-{stamp}-{index:D2}{ExtensionFor(mimeType)}";
            var absolutePath = Path.Combine(dir, fileName);

            try
            {
                File.WriteAllBytes(absolutePath, bytes);
            }
            catch (Exception ex)
            {
                warnings.Add($"Could not write '{fileName}': {ex.Message}");
                continue;
            }

            saved.Add(new SavedImage(
                fileName,
                absolutePath,
                $"{GetRelativeDirectory()}/{fileName}",
                mimeType,
                $"data:{mimeType};base64,{Convert.ToBase64String(bytes)}",
                bytes.Length));
        }

        return (saved, warnings);
    }

    /// <summary>
    /// Rebuilds a data URL from a screenshot already on disk (used when replaying old sessions
    /// into the chat without bloating the session JSON with duplicated base64 payloads).
    /// </summary>
    public static string? DataUrlFromFile(string absolutePath)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(absolutePath) || !File.Exists(absolutePath)) return null;
            var bytes = File.ReadAllBytes(absolutePath);
            if (bytes.Length == 0 || bytes.Length > MaxImageBytes) return null;
            return $"data:{MimeTypeFromPath(absolutePath)};base64,{Convert.ToBase64String(bytes)}";
        }
        catch
        {
            return null;
        }
    }

    public static string ExtensionFor(string mimeType) => mimeType.ToLowerInvariant() switch
    {
        "image/jpeg" or "image/jpg" => ".jpg",
        "image/gif" => ".gif",
        "image/webp" => ".webp",
        "image/bmp" => ".bmp",
        _ => ".png"
    };

    public static string MimeTypeFromPath(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".jpg" or ".jpeg" => "image/jpeg",
        ".gif" => "image/gif",
        ".webp" => "image/webp",
        ".bmp" => "image/bmp",
        _ => "image/png"
    };

    /// <summary>
    /// Appends at-mention references to a headless Qwen CLI prompt. Qwen Code resolves
    /// "@relative/path" into real image parts before the query reaches the model, and its
    /// vision bridge transcribes them when the active model is text-only.
    /// </summary>
    public static string BuildCliPrompt(string prompt, IReadOnlyList<SavedImage> images)
    {
        if (images.Count == 0) return prompt;

        var body = prompt?.Trim() ?? "";
        if (string.IsNullOrWhiteSpace(body))
        {
            body = "Inspect the attached screenshot(s) of the running project, describe what you see, " +
                   "and identify anything that looks broken or worth improving.";
        }

        var sb = new System.Text.StringBuilder(body);
        sb.AppendLine();
        sb.AppendLine();
        sb.AppendLine($"[QwenStudio] The user attached {images.Count} image(s) to this message. Attached file(s):");
        foreach (var img in images)
        {
            sb.AppendLine($"@{img.RelativePath}");
        }
        sb.AppendLine();
        sb.AppendLine("These are screenshots of the running project. Inspect them visually and base your analysis and code changes on what they show.");
        sb.AppendLine("If an image above cannot be loaded, call the read_file tool on that exact path to load it.");
        return sb.ToString();
    }
}
