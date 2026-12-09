using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace QwenStudio;

/// <summary>
/// Pre-image of a file captured immediately before the agent writes to it.
/// ExistedBefore=false means the file was created by the write, so a revert deletes it.
/// SnapshotPath is null when the file was deliberately skipped (too large / binary / ignored),
/// in which case the change is still recorded but cannot be restored byte-for-byte.
/// </summary>
public sealed record PreImage(bool Captured, bool ExistedBefore, long Bytes, string? SnapshotPath);

/// <summary>One recorded file mutation inside a checkpoint.</summary>
public sealed record CheckpointEntry(
    string RelPath,
    bool ExistedBefore,
    long BytesBefore,
    long BytesAfter,
    string Tool,
    string? SnapshotName);

/// <summary>Everything the UI and the revert path need to know about one agent change.</summary>
public sealed record CheckpointManifest(
    string ChangeId,
    DateTime CreatedAt,
    List<CheckpointEntry> Entries);

/// <summary>
/// Auto-checkpoint + revert backing store for the Diff Review workflow (roadmap item #1).
///
/// Layout:  &lt;workspace&gt;/.qwenstudio/checkpoints/&lt;changeId&gt;/
///              manifest.json      — ordered list of mutated files + pre-image metadata
///              files/&lt;slot&gt;.&lt;ext&gt; — byte-for-byte pre-image of the file before the write
///
/// Pre-images are stored under an opaque slot name derived from the relative path hash rather
/// than mirroring the directory tree: it keeps the layout flat, sidesteps Windows' 260-char path
/// limit on deeply nested sources, and removes any chance of a crafted relative path escaping the
/// checkpoint folder during restore.
/// </summary>
public static class CheckpointService
{
    private static readonly object Gate = new();

    public const string StudioDirName = ".qwenstudio";
    public const string CheckpointsDirName = "checkpoints";

    /// <summary>Files above this size are not snapshotted — a checkpoint must never be the thing that fills the disk.</summary>
    public const long MaxSnapshotBytes = 10 * 1024 * 1024;

    /// <summary>How many recent checkpoints to keep before pruning.</summary>
    public const int KeepLatestCheckpoints = 40;

    private static readonly HashSet<string> IgnoredDirectoryNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git", "node_modules", "bin", "obj", ".vs", ".qwen", StudioDirName,
        "__pycache__", "monaco", ".next", ".nuxt", ".turbo", "TestResults", "dist", "build"
    };

    private static readonly string[] BinaryExtensions =
    {
        ".dll", ".exe", ".pdb", ".so", ".dylib", ".png", ".jpg", ".jpeg", ".gif", ".bmp",
        ".ico", ".webp", ".ttf", ".woff", ".woff2", ".eot", ".zip", ".gz", ".7z", ".rar",
        ".mp3", ".mp4", ".avi", ".mov", ".pdf", ".doc", ".docx", ".xls", ".xlsx", ".ppt",
        ".pptx", ".class", ".jar", ".o", ".a", ".lib", ".obj", ".bin", ".dat", ".sqlite", ".db"
    };

    // ---------------------------------------------------------------- paths

    public static string CheckpointsRoot(string workspace) =>
        Path.Combine(workspace, StudioDirName, CheckpointsDirName);

    public static string ChangeDirectory(string workspace, string changeId) =>
        Path.Combine(CheckpointsRoot(workspace), SanitizeId(changeId));

    private static string ManifestPath(string workspace, string changeId) =>
        Path.Combine(ChangeDirectory(workspace, changeId), "manifest.json");

    private static string SnapshotDirectory(string workspace, string changeId) =>
        Path.Combine(ChangeDirectory(workspace, changeId), "files");

    private static string SanitizeId(string changeId)
    {
        var sb = new StringBuilder(changeId.Length);
        foreach (var c in changeId)
        {
            sb.Append(char.IsLetterOrDigit(c) || c is '-' or '_' ? c : '-');
        }
        return sb.Length == 0 ? "change" : sb.ToString();
    }

    public static string NewChangeId() =>
        $"{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid().ToString("N")[..6]}";

    /// <summary>Workspace-relative, forward-slashed path used as the identity of a file in the UI.</summary>
    public static string ToRelative(string workspace, string fullPath)
    {
        var root = Path.GetFullPath(workspace).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var full = Path.GetFullPath(fullPath);
        if (full.Length > root.Length
            && full.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
        {
            return full[(root.Length + 1)..].Replace('\\', '/');
        }
        return full.Replace('\\', '/');
    }

    // ---------------------------------------------------------------- capture

    /// <summary>
    /// Copies the current on-disk contents of <paramref name="fullPath"/> into the checkpoint folder.
    /// Never throws: a checkpoint failure must not block or fail the agent's write.
    /// </summary>
    public static PreImage CaptureBeforeWrite(string workspace, string fullPath, string changeId, string tool)
    {
        try
        {
            var existed = File.Exists(fullPath);
            if (!existed)
            {
                // New file: revert means "delete it", so there is nothing to copy.
                return new PreImage(true, false, 0, null);
            }

            var info = new FileInfo(fullPath);
            if (ShouldSkipSnapshot(workspace, fullPath, info))
            {
                return new PreImage(false, true, info.Length, null);
            }

            var slotDir = SnapshotDirectory(workspace, changeId);
            Directory.CreateDirectory(slotDir);

            var slotName = SlotName(fullPath);
            var slotPath = Path.Combine(slotDir, slotName);

            // FileShare.ReadWrite: the agent may still be flushing through MSBuild / a dev server.
            using (var src = new FileStream(fullPath, FileMode.Open, FileAccess.Read,
                       FileShare.ReadWrite | FileShare.Delete))
            using (var dst = new FileStream(slotPath, FileMode.Create, FileAccess.Write))
            {
                src.CopyTo(dst);
            }

            return new PreImage(true, true, info.Length, slotName);
        }
        catch
        {
            return new PreImage(false, false, 0, null);
        }
    }

    /// <summary>
    /// Records the completed mutation in the checkpoint manifest. Returns false when the change was
    /// deliberately not snapshotted (ignored path / oversized / binary) — the UI then shows the diff
    /// but disables Revert for that file.
    /// </summary>
    public static bool RecordChange(
        string workspace, string changeId, string fullPath,
        PreImage preImage, long bytesAfter, string tool)
    {
        try
        {
            var relPath = ToRelative(workspace, fullPath);
            var entry = new JsonObject
            {
                ["relPath"] = relPath,
                ["existedBefore"] = preImage.ExistedBefore,
                ["bytesBefore"] = preImage.Bytes,
                ["bytesAfter"] = bytesAfter,
                ["tool"] = tool,
                ["snapshot"] = preImage.SnapshotPath,
                ["restorable"] = preImage.Captured
            };

            var path = ManifestPath(workspace, changeId);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);

            JsonArray entries;
            DateTime createdAt = DateTime.UtcNow;
            if (File.Exists(path))
            {
                var existing = JsonNode.Parse(File.ReadAllText(path, Encoding.UTF8)) as JsonObject;
                // DeepClone: a parsed JsonNode keeps its parent, and re-parenting throws
                // InvalidOperationException ("the node already has a parent") on write-back.
                entries = existing?["entries"]?.DeepClone() as JsonArray ?? new JsonArray();
                var rawCreated = existing?["createdAt"]?.GetValue<string>();
                if (DateTime.TryParse(rawCreated, out var parsed)) createdAt = parsed;
            }
            else
            {
                entries = new JsonArray();
            }

            // Re-writing the same file twice in one change: keep the *original* pre-image,
            // otherwise reverting would land on an intermediate agent state instead of the user's file.
            for (int i = 0; i < entries.Count; i++)
            {
                if (!string.Equals(entries[i]?["relPath"]?.GetValue<string>(), relPath, StringComparison.OrdinalIgnoreCase))
                    continue;

                var priorSnapshot = entries[i]?["snapshot"]?.GetValue<string>();
                var priorBytes = ReadLong(entries[i], "bytesBefore");
                var priorExisted = entries[i]?["existedBefore"]?.GetValue<bool>() ?? true;
                entries[i] = new JsonObject
                {
                    ["relPath"] = relPath,
                    ["existedBefore"] = priorExisted,
                    ["bytesBefore"] = priorBytes,
                    ["bytesAfter"] = bytesAfter,
                    ["tool"] = tool,
                    ["snapshot"] = priorSnapshot ?? preImage.SnapshotPath,
                    ["restorable"] = (priorSnapshot is { Length: > 0 }) || preImage.Captured
                };
                WriteManifest(path, changeId, createdAt, entries);
                return true;
            }

            entries.Add(entry);
            WriteManifest(path, changeId, createdAt, entries);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static void WriteManifest(string path, string changeId, DateTime createdAt, JsonArray entries)
    {
        var doc = new JsonObject
        {
            ["changeId"] = changeId,
            ["createdAt"] = createdAt.ToString("O"),
            ["entries"] = entries
        };
        File.WriteAllText(path, doc.ToJsonString(), Encoding.UTF8);
    }

    // ---------------------------------------------------------------- read

    public static CheckpointManifest? LoadManifest(string workspace, string changeId)
    {
        try
        {
            var path = ManifestPath(workspace, changeId);
            if (!File.Exists(path)) return null;
            var root = JsonNode.Parse(File.ReadAllText(path, Encoding.UTF8)) as JsonObject;
            if (root == null) return null;

            var list = new List<CheckpointEntry>();
            if (root["entries"] is JsonArray arr)
            {
                foreach (var node in arr)
                {
                    var rel = node?["relPath"]?.GetValue<string>();
                    if (string.IsNullOrWhiteSpace(rel)) continue;
                    list.Add(new CheckpointEntry(
                        rel,
                        node?["existedBefore"]?.GetValue<bool>() ?? true,
                        ReadLong(node, "bytesBefore"),
                        ReadLong(node, "bytesAfter"),
                        node?["tool"]?.GetValue<string>() ?? "write_file",
                        node?["snapshot"]?.GetValue<string>()));
                }
            }

            DateTime.TryParse(root["createdAt"]?.GetValue<string>(), out var created);
            return new CheckpointManifest(changeId, created == default ? DateTime.UtcNow : created, list);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>Pre-image text for the left-hand side of the diff ("" for a newly created file).</summary>
    public static string? ReadSnapshotText(string workspace, string changeId, CheckpointEntry entry)
    {
        if (!entry.ExistedBefore) return "";
        if (string.IsNullOrEmpty(entry.SnapshotName)) return null;
        try
        {
            var path = Path.Combine(SnapshotDirectory(workspace, changeId), entry.SnapshotName);
            if (!File.Exists(path)) return null;
            return File.ReadAllText(path, Encoding.UTF8);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>Current on-disk text for the right-hand side of the diff.</summary>
    public static string? ReadCurrentText(string workspace, string relPath)
    {
        try
        {
            if (!TryResolveContained(workspace, relPath, out var fullPath, out _)) return null;
            if (!File.Exists(fullPath)) return null;
            var info = new FileInfo(fullPath);
            if (info.Length > MaxSnapshotBytes) return null;
            return File.ReadAllText(fullPath, Encoding.UTF8);
        }
        catch
        {
            return null;
        }
    }

    // ---------------------------------------------------------------- revert

    /// <summary>
    /// Restores one file to its pre-write state. A file the agent created is deleted; a file it
    /// modified is overwritten from the snapshot. Returns false with a user-facing reason on failure.
    /// </summary>
    public static bool TryRestoreFile(string workspace, string changeId, string relPath, out string error)
    {
        error = string.Empty;
        try
        {
            var manifest = LoadManifest(workspace, changeId);
            var entry = manifest?.Entries.FirstOrDefault(e =>
                string.Equals(e.RelPath, relPath, StringComparison.OrdinalIgnoreCase));

            if (entry == null)
            {
                error = $"No checkpoint entry for '{relPath}' in change {changeId}.";
                return false;
            }

            if (!TryResolveContained(workspace, relPath, out var fullPath, out var containmentError))
            {
                error = containmentError;
                return false;
            }

            if (!entry.ExistedBefore)
            {
                if (File.Exists(fullPath)) File.Delete(fullPath);
                return true;
            }

            if (string.IsNullOrEmpty(entry.SnapshotName))
            {
                error = $"'{relPath}' was not snapshotted (oversized, binary, or an ignored path) — it cannot be reverted automatically.";
                return false;
            }

            var snapshotPath = Path.Combine(SnapshotDirectory(workspace, changeId), entry.SnapshotName);
            if (!File.Exists(snapshotPath))
            {
                error = $"Snapshot for '{relPath}' is missing from the checkpoint folder.";
                return false;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
            File.Copy(snapshotPath, fullPath, overwrite: true);
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    /// <summary>Reverts every file recorded in a checkpoint. Returns (restored, failures).</summary>
    public static (int Restored, List<string> Failures) RestoreAll(string workspace, string changeId)
    {
        var manifest = LoadManifest(workspace, changeId);
        var failures = new List<string>();
        if (manifest == null) return (0, new List<string> { $"Checkpoint {changeId} no longer exists." });

        int restored = 0;
        // Newest first: a file written twice is restored from the single original pre-image anyway,
        // but reversing the order keeps create/delete pairs consistent.
        foreach (var entry in manifest.Entries.AsEnumerable().Reverse())
        {
            if (TryRestoreFile(workspace, changeId, entry.RelPath, out var err)) restored++;
            else failures.Add(err);
        }
        return (restored, failures);
    }

    // ---------------------------------------------------------------- housekeeping

    /// <summary>Deletes the whole checkpoint folder (used when the user explicitly Accepts a change).</summary>
    public static void Discard(string workspace, string changeId)
    {
        try
        {
            var dir = ChangeDirectory(workspace, changeId);
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
        catch { }
    }

    /// <summary>Keeps the newest N checkpoints and deletes the rest.</summary>
    public static void Prune(string workspace, int keep = KeepLatestCheckpoints)
    {
        try
        {
            var root = CheckpointsRoot(workspace);
            if (!Directory.Exists(root)) return;

            var dirs = new DirectoryInfo(root).GetDirectories()
                .Where(d => File.Exists(Path.Combine(d.FullName, "manifest.json")))
                .OrderByDescending(d => d.CreationTimeUtc)
                .Skip(Math.Max(1, keep))
                .ToList();

            foreach (var dir in dirs)
            {
                try { dir.Delete(recursive: true); } catch { }
            }
        }
        catch { }
    }

    // ---------------------------------------------------------------- helpers

    private static long ReadLong(JsonNode? node, string key)
    {
        try { return node?[key]?.GetValue<long>() ?? 0; }
        catch { return 0; }
    }

    private static string SlotName(string fullPath)
    {
        var ext = Path.GetExtension(fullPath);
        if (string.IsNullOrEmpty(ext) || ext.Length > 8 || !ext.All(c => char.IsLetterOrDigit(c)))
        {
            ext = ".txt";
        }
        // Path hash keeps slots human-debuggable; the guid suffix keeps every capture in a
        // checkpoint distinct. Reusing one slot per path would let a second write overwrite the
        // original pre-image with an intermediate state, so Revert would land mid-change.
        var hash = Convert.ToHexString(
            System.Security.Cryptography.SHA1.HashData(
                Encoding.UTF8.GetBytes(Path.GetFullPath(fullPath).ToLowerInvariant())))[..16];
        return $"{hash}-{Guid.NewGuid().ToString("N")[..8]}{ext}";
    }

    private static bool ShouldSkipSnapshot(string workspace, string fullPath, FileInfo info)
    {
        if (info.Length > MaxSnapshotBytes) return true;
        if (IsIgnoredPath(fullPath)) return true;

        var ext = Path.GetExtension(fullPath).ToLowerInvariant();
        if (BinaryExtensions.Contains(ext)) return true;

        // Never snapshot a checkpoint into a checkpoint.
        var root = Path.GetFullPath(CheckpointsRoot(workspace));
        if (fullPath.StartsWith(root, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    private static bool IsIgnoredPath(string fullPath)
    {
        var parts = fullPath.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return parts.Any(p => IgnoredDirectoryNames.Contains(p));
    }

    /// <summary>
    /// Resolves a workspace-relative path for revert, refusing anything that escapes the workspace
    /// root (a hand-edited manifest.json must not become an arbitrary file-delete primitive).
    /// </summary>
    private static bool TryResolveContained(string workspace, string relPath, out string fullPath, out string error)
    {
        fullPath = string.Empty;
        error = string.Empty;

        var root = Path.GetFullPath(workspace).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var candidate = Path.IsPathRooted(relPath)
            ? Path.GetFullPath(relPath)
            : Path.GetFullPath(Path.Combine(root, relPath.Replace('/', Path.DirectorySeparatorChar)));

        var rootWithSep = root + Path.DirectorySeparatorChar;
        if (!candidate.Equals(root, StringComparison.OrdinalIgnoreCase)
            && !candidate.StartsWith(rootWithSep, StringComparison.OrdinalIgnoreCase))
        {
            error = $"'{relPath}' resolves outside the workspace — revert refused.";
            return false;
        }

        fullPath = candidate;
        return true;
    }
}
