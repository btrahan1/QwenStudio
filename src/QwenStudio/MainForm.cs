using System.Diagnostics;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace QwenStudio;

public sealed class MainForm : Form
{
    private readonly WebView2 _webView;
    private readonly HttpClient _httpClient = new() { Timeout = TimeSpan.FromSeconds(2) };
    private readonly HttpClient _modelLoaderClient = new() { Timeout = TimeSpan.FromSeconds(90) };
    private readonly HashSet<string> _loadingModels = new(StringComparer.OrdinalIgnoreCase);
    private bool _isPollingTelemetry;
    private readonly System.Windows.Forms.Timer _telemetryTimer;
    private FileSystemWatcher? _workspaceWatcher;
    private Process? _activeQwenProcess;
    private readonly InFlightContextProxy _proxy;
    private readonly AstService _astService = new();
    private readonly NativeAgentEngine _nativeAgentEngine;

    private string _currentWorkspace = DefaultWorkspaceRoot;

    /// <summary>
    /// Machine-independent fallback workspace root. Replaces the hardcoded C:\Projects and
    /// C:\Users\Bart\... defaults that made the app unusable on any other machine.
    /// </summary>
    public static string DefaultWorkspaceRoot { get; } = ResolveDefaultWorkspaceRoot();

    private static string ResolveDefaultWorkspaceRoot()
    {
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        foreach (var candidate in new[]
        {
            Path.Combine(profile, "Projects"),
            Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
            Path.GetTempPath()
        })
        {
            if (!string.IsNullOrWhiteSpace(candidate) && Directory.Exists(candidate))
                return candidate;
        }
        return profile;
    }
    private string? _currentSessionId;
    private StudioSettings _settings;

    private int _lastDecodedTokens;
    private DateTime _lastTelemetryTime = DateTime.UtcNow;
    private double _smoothedTps;

    private int _lastKnownNPrompt;
    private int _lastKnownNCtx = 65536;
    private bool _isCompacting;
    private bool _userCancelled;

    private static readonly string SettingsFilePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "QwenStudio",
        "studio-settings.json");

    public MainForm()
    {
        Text = "QwenStudio — Local & Cloud Agentic IDE";
        Width = 1600;
        Height = 960;
        StartPosition = FormStartPosition.CenterScreen;
        BackColor = Color.FromArgb(15, 17, 23);

        _settings = LoadSettings();
        if (!string.IsNullOrWhiteSpace(_settings.LastWorkspace) && Directory.Exists(_settings.LastWorkspace))
        {
            _currentWorkspace = _settings.LastWorkspace;
        }
        else if (!Directory.Exists(_currentWorkspace))
        {
            _currentWorkspace = DefaultWorkspaceRoot;
        }

        _proxy = new InFlightContextProxy("http://127.0.0.1:8081", 8082)
        {
            IsPruningEnabled = () => _settings.InFlightPruningEnabled,
            GetPruningThresholdTokens = () => _settings.InFlightPruningThreshold,
            OnPruned = (orig, pruned, saved) =>
            {
                BeginInvoke(() =>
                {
                    PostToUi(new
                    {
                        type = "inFlightPruning",
                        originalTokens = orig,
                        prunedTokens = pruned,
                        savedTokens = saved
                    });
                });
            }
        };
        _proxy.Start();
        _nativeAgentEngine = new NativeAgentEngine(_astService, PostToUi);
        _nativeAgentEngine.TokenUsageReported += (prompt, completion, total) =>
        {
            // Cloud providers expose no llama-server /slots telemetry, so the engine's own
            // usage report is the only auto-compaction signal available for them.
            if (_settings.AgentEngine == "native")
                _lastKnownNPrompt = prompt;
        };

        _webView = new WebView2
        {
            Dock = DockStyle.Fill,
            DefaultBackgroundColor = Color.FromArgb(15, 17, 23)
        };
        Controls.Add(_webView);

        _telemetryTimer = new System.Windows.Forms.Timer { Interval = 1000 };
        _telemetryTimer.Tick += async (_, _) => await PollLlamaServerAsync();

        Load += async (_, _) => await InitializeAsync();
        FormClosing += (_, _) =>
        {
            if (!string.IsNullOrWhiteSpace(_currentSessionId))
            {
                _settings.LastSessionId = _currentSessionId;
                _settings.LastWorkspace = _currentWorkspace;
                SaveSettings(_settings);
            }
            StopActiveQwenProcess();
            _nativeAgentEngine?.Dispose();
            _proxy?.Dispose();
            _workspaceWatcher?.Dispose();
            _telemetryTimer.Stop();
        };
    }

    private async Task InitializeAsync()
    {
        var userDataFolder = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "QwenStudio",
            "WebView2");

        var env = await CoreWebView2Environment.CreateAsync(null, userDataFolder);
        await _webView.EnsureCoreWebView2Async(env);

        _webView.CoreWebView2.Settings.IsStatusBarEnabled = false;
        _webView.CoreWebView2.Settings.AreDefaultContextMenusEnabled = true;
        _webView.CoreWebView2.WebMessageReceived += OnWebMessageReceived;

        var wwwroot = Path.Combine(AppContext.BaseDirectory, "wwwroot");
        _webView.CoreWebView2.SetVirtualHostNameToFolderMapping(
            "qwenstudio.local",
            wwwroot,
            CoreWebView2HostResourceAccessKind.Allow);

        // Diff Review payloads (roadmap #1): the tray lists changes cheaply and fetches the two
        // sides of a diff only when the user actually opens one. A virtual-host mapping cannot
        // serve .qwenstudio/ (it is outside wwwroot), so this intercepts /diff-payload and reads
        // the checkpoint folder directly — no 10 MB of file text pushed into the WebView per write.
        _webView.CoreWebView2.WebResourceRequested += OnDiffPayloadRequest;
        _webView.CoreWebView2.AddWebResourceRequestedFilter("*diff-payload*", CoreWebView2WebResourceContext.All);

        _webView.Source = new Uri("https://qwenstudio.local/index.html");
        SetupWorkspaceWatcher(_currentWorkspace);
        Task.Run(() =>
        {
            SanitizeGlobalMemories();
            GenerateWorkspaceSkeleton(_currentWorkspace);
        });
        _telemetryTimer.Start();
    }

    /// <summary>
    /// Serves <c>/diff-payload?change=&lt;id&gt;&amp;path=&lt;rel&gt;</c> to the Diff Review tray: the
    /// checkpoint pre-image plus the file's current bytes, as JSON. Reads are workspace-contained.
    /// </summary>
    private void OnDiffPayloadRequest(object? sender, CoreWebView2WebResourceRequestedEventArgs e)
    {
        const int maxDiffBytes = 4 * 1024 * 1024;
        try
        {
            var uri = new Uri(e.Request.Uri);
            if (!uri.AbsolutePath.EndsWith("/diff-payload", StringComparison.OrdinalIgnoreCase)) return;

            var changeId = GetQueryValue(uri.Query, "change");
            var relPath = GetQueryValue(uri.Query, "path");

            string? before = null;
            string? after = null;
            bool created = false, restorable = false;

            var manifest = CheckpointService.LoadManifest(_currentWorkspace, changeId);
            var entry = manifest?.Entries.FirstOrDefault(en =>
                string.Equals(en.RelPath, relPath, StringComparison.OrdinalIgnoreCase));

            if (entry != null)
            {
                created = !entry.ExistedBefore;
                restorable = entry.ExistedBefore ? entry.SnapshotName is { Length: > 0 } : true;
                before = entry.ExistedBefore
                    ? CheckpointService.ReadSnapshotText(_currentWorkspace, changeId, entry)
                    : "";
                after = CheckpointService.ReadCurrentText(_currentWorkspace, entry.RelPath);
            }

            var payload = new JsonObject
            {
                ["changeId"] = changeId,
                ["relPath"] = relPath,
                ["found"] = entry != null,
                ["created"] = created,
                ["restorable"] = restorable,
                ["truncated"] = (before?.Length ?? 0) > maxDiffBytes || (after?.Length ?? 0) > maxDiffBytes
            };
            if (before != null) payload["before"] = before.Length > maxDiffBytes ? before[..maxDiffBytes] : before;
            if (after != null) payload["after"] = after.Length > maxDiffBytes ? after[..maxDiffBytes] : after;

            var bytes = Encoding.UTF8.GetBytes(payload.ToJsonString());
            var stream = new MemoryStream(bytes);
            e.Response = _webView.CoreWebView2.Environment.CreateWebResourceResponse(
                stream, 200, "OK", "Content-Type: application/json; charset=utf-8");
        }
        catch
        {
            try
            {
                e.Response = _webView.CoreWebView2.Environment.CreateWebResourceResponse(null, 404, "Not Found", "");
            }
            catch { }
        }
    }

    private static string GetQueryValue(string query, string key)
    {
        if (string.IsNullOrEmpty(query)) return string.Empty;
        foreach (var part in query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = part.IndexOf('=');
            if (eq <= 0) continue;
            if (string.Equals(Uri.UnescapeDataString(part[..eq]), key, StringComparison.OrdinalIgnoreCase))
            {
                return Uri.UnescapeDataString(part[(eq + 1)..]).Replace('+', ' ');
            }
        }
        return string.Empty;
    }

    private void OnWebMessageReceived(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        try
        {
            var json = JsonNode.Parse(e.WebMessageAsJson);
            var action = json?["action"]?.GetValue<string>();
            if (string.IsNullOrEmpty(action)) return;

            switch (action)
            {
                case "ready":
                    SendInitialState();
                    break;

                case "pickFolder":
                    PickWorkspaceFolder();
                    break;

                case "newProject":
                    var projName = json?["name"]?.GetValue<string>()?.Trim();
                    var parentDir = json?["parentDir"]?.GetValue<string>()?.Trim();
                    if (string.IsNullOrWhiteSpace(parentDir) || !Directory.Exists(parentDir))
                    {
                        parentDir = DefaultWorkspaceRoot;
                    }
                    if (!Directory.Exists(parentDir))
                    {
                        try { Directory.CreateDirectory(parentDir); } catch { }
                    }
                    if (!string.IsNullOrWhiteSpace(projName))
                    {
                        foreach (var c in Path.GetInvalidFileNameChars())
                        {
                            projName = projName.Replace(c, '_');
                        }
                        var newPath = Path.Combine(parentDir, projName);
                        if (!Directory.Exists(newPath))
                        {
                            Directory.CreateDirectory(newPath);
                        }
                        SetWorkspace(newPath);
                        StopActiveQwenProcess();
                        _nativeAgentEngine?.ClearSession(_currentWorkspace);
                        _currentSessionId = null;
                        _settings.LastSessionId = null;
                        SaveSettings(_settings);
                        PostToUi(new { type = "chatCleared", sessionId = (string?)null });
                    }
                    break;

                case "pickNewProjectParent":
                    using (var parentDialog = new FolderBrowserDialog())
                    {
                        parentDialog.SelectedPath = Directory.Exists(DefaultWorkspaceRoot) ? DefaultWorkspaceRoot : _currentWorkspace;
                        parentDialog.Description = "Select Parent Directory for New Projects";
                        if (parentDialog.ShowDialog() == DialogResult.OK && !string.IsNullOrWhiteSpace(parentDialog.SelectedPath))
                        {
                            PostToUi(new { type = "newProjectParentSelected", path = parentDialog.SelectedPath });
                        }
                    }
                    break;

                case "setWorkspace":
                    var path = json?["path"]?.GetValue<string>();
                    if (!string.IsNullOrWhiteSpace(path) && Directory.Exists(path))
                    {
                        SetWorkspace(path);
                    }
                    break;

                case "refreshFiles":
                    SendFileTree();
                    break;

                // ---- Diff review + auto-checkpoint (roadmap #1) ----

                case "acceptDiff":
                    var acceptId = json?["changeId"]?.GetValue<string>();
                    if (!string.IsNullOrWhiteSpace(acceptId))
                    {
                        // Unblocks the agent loop if it is parked in "review" mode, then drops the
                        // stored pre-image — the user has signed off on the change.
                        _nativeAgentEngine.ResolveDiffReview(acceptId, true);
                        NativeAgentEngine.AcceptCheckpoint(_currentWorkspace, acceptId);
                        PostToUi(new
                        {
                            type = "diffReviewResolved",
                            changeId = acceptId,
                            relPath = json?["path"]?.GetValue<string>(),
                            action = "accepted"
                        });
                        PostToUi(new { type = "checkpointList", checkpoints = NativeAgentEngine.ListCheckpoints(_currentWorkspace) });
                    }
                    break;

                case "revertDiff":
                    var revertId = json?["changeId"]?.GetValue<string>();
                    var revertPath = json?["path"]?.GetValue<string>();
                    if (!string.IsNullOrWhiteSpace(revertId))
                    {
                        // Rejecting a pending review resolves the gate with false, which makes the
                        // engine roll the file back itself; for already-settled auto-mode changes
                        // there is no gate and the restore below does the work.
                        var hadGate = _nativeAgentEngine.ResolveDiffReview(revertId, false);
                        if (!hadGate)
                        {
                            var (ok, message) = NativeAgentEngine.RevertCheckpoint(_currentWorkspace, revertId, revertPath);
                            PostToUi(new
                            {
                                type = "diffReviewResolved",
                                changeId = revertId,
                                relPath = revertPath,
                                action = ok ? "reverted" : "revertFailed",
                                message
                            });
                        }
                        else
                        {
                            PostToUi(new { type = "diffReviewResolved", changeId = revertId, relPath = revertPath, action = "reverted" });
                        }
                        SendFileTree();
                    }
                    break;

                case "listCheckpoints":
                    PostToUi(new { type = "checkpointList", checkpoints = NativeAgentEngine.ListCheckpoints(_currentWorkspace) });
                    break;

                case "readFile":
                    var filePath = json?["path"]?.GetValue<string>();
                    if (!string.IsNullOrWhiteSpace(filePath))
                    {
                        ReadAndSendFile(filePath);
                    }
                    break;

                case "saveFile":
                    var savePath = json?["path"]?.GetValue<string>();
                    var content = json?["content"]?.GetValue<string>();
                    if (!string.IsNullOrWhiteSpace(savePath) && content != null)
                    {
                        SaveFileToDisk(savePath, content);
                    }
                    break;

                case "sendPrompt":
                    var prompt = json?["prompt"]?.GetValue<string>();
                    JsonArray? imageNodes = null;
                    try
                    {
                        imageNodes = json?["images"]?.AsArray();
                    }
                    catch
                    {
                        imageNodes = null;
                    }

                    var (savedImages, imageWarnings) = ImageAttachmentStore.SaveAll(_currentWorkspace, imageNodes);
                    foreach (var warning in imageWarnings)
                    {
                        PostToUi(new { type = "imageAttachmentWarning", message = warning });
                    }

                    if (!string.IsNullOrWhiteSpace(prompt) || savedImages.Count > 0)
                    {
                        if (_settings.AgentEngine == "native")
                        {
                            var nativePrompt = string.IsNullOrWhiteSpace(prompt)
                                ? "Inspect the attached screenshot of the running project, describe what you see, and identify anything that looks broken."
                                : prompt;
                            var imgs = savedImages;
                            _ = Task.Run(async () => await RunNativePromptAsync(nativePrompt, imgs).ConfigureAwait(false));
                        }
                        else
                        {
                            var cliPrompt = ImageAttachmentStore.BuildCliPrompt(prompt ?? "", savedImages);
                            var cliImages = savedImages;
                            _ = Task.Run(async () => await RunQwenPromptAsync(cliPrompt, cliImages).ConfigureAwait(false));
                        }
                    }
                    break;

                case "stopPrompt":
                    StopActiveQwenProcess();
                    PostToUi(new { type = "agentStopped" });
                    break;

                case "compactSession":
                    if (_activeQwenProcess != null && !_activeQwenProcess.HasExited)
                    {
                        PostToUi(new { type = "error", message = "Agent is currently busy. Wait for completion or stop it first." });
                        break;
                    }
                    if (string.IsNullOrWhiteSpace(_currentSessionId))
                    {
                        PostToUi(new { type = "error", message = "No active session to compact." });
                        break;
                    }
                    _ = StartCompactionAsync("manual");
                    break;

                case "toggleAutoCompact":
                    var autoEnabled = json?["enabled"]?.GetValue<bool>() ?? true;
                    _settings.AutoCompact = autoEnabled;
                    SaveSettings(_settings);
                    PostToUi(new { type = "settingsSaved", settings = _settings });
                    break;

                case "newChat":
                    StopActiveQwenProcess();
                    _nativeAgentEngine?.ClearSession(_currentWorkspace);
                    _currentSessionId = null;
                    _settings.LastSessionId = null;
                    SaveSettings(_settings);
                    Task.Run(() => SanitizeGlobalMemories());
                    PostToUi(new { type = "chatCleared", sessionId = (string?)null });
                    SendChatSessions();
                    break;

                case "loadSession":
                    var sessionId = json?["sessionId"]?.GetValue<string>();
                    var file = json?["file"]?.GetValue<string>();
                    if (!string.IsNullOrWhiteSpace(sessionId) && !string.IsNullOrWhiteSpace(file))
                    {
                        LoadSessionHistory(sessionId, file);
                    }
                    break;

                case "deleteSession":
                    var delFile = json?["file"]?.GetValue<string>();
                    if (!string.IsNullOrWhiteSpace(delFile) && File.Exists(delFile))
                    {
                        try { File.Delete(delFile); } catch { }
                        SendChatSessions();
                    }
                    break;

                case "saveSettings":
                    var settingsNode = json?["settings"];
                    if (settingsNode != null)
                    {
                        var updated = JsonSerializer.Deserialize<StudioSettings>(settingsNode.ToJsonString());
                        if (updated != null)
                        {
                            _settings = updated;
                            _settings.LastWorkspace = _currentWorkspace;
                            SaveSettings(_settings);
                            PostToUi(new { type = "settingsSaved", settings = _settings });
                            _ = PollLlamaServerAsync();
                        }
                    }
                    break;

                case "openInExplorer":
                    Process.Start("explorer.exe", _currentWorkspace);
                    break;

                case "copyAllSource":
                    CopyAllSourceToClipboard();
                    break;

                case "clearKvCache":
                    _ = ClearKvCacheAsync();
                    break;
            }
        }
        catch (Exception ex)
        {
            PostToUi(new { type = "error", message = ex.Message });
        }
    }

    private void SendInitialState()
    {
        var sessionToRestore = _settings.LastSessionId;
        var chatFile = !string.IsNullOrWhiteSpace(sessionToRestore)
            ? FindSessionFile(_currentWorkspace, sessionToRestore)
            : null;

        if (chatFile == null)
        {
            var recent = FindMostRecentSession(_currentWorkspace);
            if (recent != null)
            {
                sessionToRestore = recent.Value.sessionId;
                chatFile = recent.Value.filePath;
            }
        }

        _currentSessionId = sessionToRestore;

        PostToUi(new
        {
            type = "init",
            workspace = _currentWorkspace,
            sessionId = _currentSessionId,
            settings = _settings
        });
        SendFileTree();
        SendChatSessions();
        PostToUi(new { type = "checkpointList", checkpoints = NativeAgentEngine.ListCheckpoints(_currentWorkspace) });

        if (!string.IsNullOrWhiteSpace(_currentSessionId) && chatFile != null)
        {
            LoadSessionHistory(_currentSessionId, chatFile);
        }
        else
        {
            var nativeSession = _nativeAgentEngine.TryLoadSessionFromDisk(_currentWorkspace);
            if (nativeSession != null)
            {
                _currentSessionId = nativeSession.Value.SessionId;
                PostToUi(new
                {
                    type = "sessionLoaded",
                    sessionId = nativeSession.Value.SessionId,
                    messages = nativeSession.Value.UiMessages
                });
            }
        }
    }

    private void PickWorkspaceFolder()
    {
        using var dialog = new FolderBrowserDialog
        {
            SelectedPath = Directory.Exists(_currentWorkspace) ? _currentWorkspace : DefaultWorkspaceRoot,
            Description = "Select Project Workspace Folder",
            UseDescriptionForTitle = true
        };

        if (dialog.ShowDialog(this) == DialogResult.OK && !string.IsNullOrWhiteSpace(dialog.SelectedPath))
        {
            SetWorkspace(dialog.SelectedPath);
        }
    }

    private void SetWorkspace(string path)
    {
        StopActiveQwenProcess();
        _currentWorkspace = path;
        _settings.LastWorkspace = path;

        var recent = FindMostRecentSession(path);
        _currentSessionId = recent?.sessionId;
        _settings.LastSessionId = _currentSessionId;
        SaveSettings(_settings);

        SetupWorkspaceWatcher(path);
        CheckpointService.Prune(path);
        PostToUi(new
        {
            type = "workspaceChanged",
            workspace = _currentWorkspace,
            sessionId = _currentSessionId
        });
        SendFileTree();
        SendChatSessions();
        Task.Run(() =>
        {
            SanitizeGlobalMemories();
            GenerateWorkspaceSkeleton(path);
        });

        if (recent != null)
        {
            LoadSessionHistory(recent.Value.sessionId, recent.Value.filePath);
        }
        else
        {
            var nativeSession = _nativeAgentEngine.TryLoadSessionFromDisk(path);
            if (nativeSession != null)
            {
                _currentSessionId = nativeSession.Value.SessionId;
                PostToUi(new
                {
                    type = "sessionLoaded",
                    sessionId = nativeSession.Value.SessionId,
                    messages = nativeSession.Value.UiMessages
                });
            }
            else
            {
                _nativeAgentEngine.ClearSession();
            }
        }
    }

    private void SanitizeGlobalMemories()
    {
        try
        {
            var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            var memoriesDir = Path.Combine(userProfile, ".qwen", "memories");
            if (!Directory.Exists(memoriesDir)) return;

            var memoryMd = Path.Combine(memoriesDir, "MEMORY.md");
            var projectFilesToRemove = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var file in Directory.GetFiles(memoriesDir, "*.md"))
            {
                var filename = Path.GetFileName(file);
                if (filename.Equals("MEMORY.md", StringComparison.OrdinalIgnoreCase))
                    continue;

                try
                {
                    var content = File.ReadAllText(file);
                    // Purge anything that is tagged as project memory or contains project structure / code
                    if (content.Contains("type: project") ||
                        content.Contains("category: project_introduction") ||
                        (content.Contains("usage_scenarios:") && content.Contains("project")) ||
                        content.Contains("index.html") ||
                        content.Contains("app.js") ||
                        content.Contains("Program.cs") ||
                        content.Contains("package.json") ||
                        content.Contains("Contacts27B"))
                    {
                        projectFilesToRemove.Add(filename);
                        File.Delete(file);
                    }
                }
                catch { }
            }

            if (File.Exists(memoryMd))
            {
                var lines = File.ReadAllLines(memoryMd);
                var keptLines = new List<string>();
                bool modified = false;

                foreach (var line in lines)
                {
                    if (string.IsNullOrWhiteSpace(line)) continue;

                    bool remove = false;
                    foreach (var removedFile in projectFilesToRemove)
                    {
                        if (line.Contains(removedFile, StringComparison.OrdinalIgnoreCase))
                        {
                            remove = true;
                            break;
                        }
                    }
                    if (!remove)
                    {
                        keptLines.Add(line);
                    }
                    else
                    {
                        modified = true;
                    }
                }

                if (modified || keptLines.Count != lines.Length)
                {
                    File.WriteAllLines(memoryMd, keptLines, Encoding.UTF8);
                }
            }
        }
        catch { }
    }

    private void GenerateWorkspaceSkeleton(string path)
    {
        try
        {
            if (!Directory.Exists(path)) return;
            var repoMap = _astService.GenerateWorkspaceRepoMap(path);
            if (!string.IsNullOrWhiteSpace(repoMap))
            {
                var skeletonPath = Path.Combine(path, "WORKSPACE_SKELETON.md");
                File.WriteAllText(skeletonPath, repoMap, Encoding.UTF8);

                // Write native Qwen CLI rule for context efficiency and skeleton-first navigation
                try
                {
                    var rulesDir = Path.Combine(path, ".qwen", "rules");
                    Directory.CreateDirectory(rulesDir);
                    var ruleFile = Path.Combine(rulesDir, "00-context-efficiency.md");
                    var testPolicy = _settings.TestMode switch
                    {
                        "none" => "5. Verification Mode: Direct (No Tests). Do not write automated smoke-test scripts or invoke testing skills unless requested.\n",
                        "rigorous" => "5. Verification Mode: Rigorous. Write and execute automated smoke/unit tests before declaring completion.\n",
                        _ => "5. Verification Mode: Fast Sanity. Check HTML/JS contract alignment and CSS [hidden] specificity before concluding.\n"
                    };

                    var ruleContent = 
                        "# Workspace Context Efficiency Rules\n\n" +
                        "1. A complete architectural symbol map of this workspace is maintained at `WORKSPACE_SKELETON.md`.\n" +
                        "2. ALWAYS consult `WORKSPACE_SKELETON.md` first to locate classes, functions, and symbols before reading source files.\n" +
                        "3. When inspecting or modifying code, use targeted reads (`offset` and `limit` line ranges) around the specific function or method rather than reading entire large files.\n" +
                        "4. Never re-read full files that you have already inspected or created unless verifying changes.\n" +
                        testPolicy;
                    File.WriteAllText(ruleFile, ruleContent, Encoding.UTF8);
                }
                catch { }

                BeginInvoke(() => SendFileTree());
            }
        }
        catch { }
    }

    private void SetupWorkspaceWatcher(string path)
    {
        _workspaceWatcher?.Dispose();
        if (!Directory.Exists(path)) return;

        _workspaceWatcher = new FileSystemWatcher(path)
        {
            IncludeSubdirectories = true,
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size,
            EnableRaisingEvents = true
        };

        FileSystemEventHandler handler = (_, e) =>
        {
            if (IsIgnoredPath(e.FullPath)) return;
            BeginInvoke(() =>
            {
                SendFileTree();
                if (File.Exists(e.FullPath))
                {
                    PostToUi(new { type = "fileChangedOnDisk", path = e.FullPath });
                }
            });
        };

        _workspaceWatcher.Created += handler;
        _workspaceWatcher.Changed += handler;
        _workspaceWatcher.Deleted += handler;
        _workspaceWatcher.Renamed += (_, e) => BeginInvoke(SendFileTree);
    }

    /// <summary>
    /// Directory names excluded from the explorer tree and the workspace watcher.
    /// "monaco" is the vendored editor bundle (103 files) — listing it would flood the tree
    /// and crowd out real source, same rationale as node_modules.
    /// </summary>
    private static readonly HashSet<string> IgnoredDirectoryNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git", "node_modules", "bin", "obj", ".vs", ".qwen", ".qwenstudio",
        "__pycache__", "monaco", ".next", ".nuxt", ".turbo", "TestResults"
    };

    private static bool IsIgnoredPath(string fullPath)
    {
        if (fullPath.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase)) return true;
        var parts = fullPath.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return parts.Any(p => IgnoredDirectoryNames.Contains(p));
    }

    private void SendFileTree()
    {
        if (!Directory.Exists(_currentWorkspace)) return;

        var items = new List<object>();
        BuildFileList(_currentWorkspace, _currentWorkspace, items, 0);
        PostToUi(new { type = "fileTree", workspace = _currentWorkspace, items });
    }

    private void BuildFileList(string root, string current, List<object> output, int depth)
    {
        if (depth > 8 || output.Count > 1500) return;

        try
        {
            var dirs = Directory.GetDirectories(current)
                .Where(d => !IgnoredDirectoryNames.Contains(Path.GetFileName(d)))
                .OrderBy(d => Path.GetFileName(d), StringComparer.OrdinalIgnoreCase)
                .ToList();

            var files = Directory.GetFiles(current)
                .Where(f => !f.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase))
                .OrderBy(f => Path.GetFileName(f), StringComparer.OrdinalIgnoreCase)
                .ToList();

            // Emit all directories at this level, then all files, then descend.
            // Recursing inside the directory loop (as before) placed a folder's children
            // before the parent's own files, which reads wrong in a tree view.
            foreach (var dir in dirs)
            {
                if (output.Count > 1500) return;
                output.Add(new
                {
                    name = Path.GetFileName(dir),
                    path = dir,
                    relativePath = Path.GetRelativePath(root, dir),
                    isDirectory = true,
                    depth
                });
            }

            foreach (var file in files)
            {
                if (output.Count > 1500) return;
                var info = new FileInfo(file);
                output.Add(new
                {
                    name = info.Name,
                    path = file,
                    relativePath = Path.GetRelativePath(root, file),
                    isDirectory = false,
                    size = info.Length,
                    depth
                });
            }

            foreach (var dir in dirs)
            {
                if (output.Count > 1500) return;
                BuildFileList(root, dir, output, depth + 1);
            }
        }
        catch { }
    }

    private static readonly HashSet<string> SourceExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".html", ".htm", ".css", ".scss", ".less",
        ".js", ".mjs", ".cjs", ".ts", ".tsx", ".jsx", ".vue", ".svelte",
        ".cs", ".csproj", ".sln", ".xaml", ".razor",
        ".json", ".xml", ".yaml", ".yml", ".toml", ".ini", ".cfg",
        ".py", ".ps1", ".sh", ".bat", ".cmd", ".sql",
        ".c", ".cpp", ".cc", ".h", ".hpp", ".go", ".rs", ".java", ".kt", ".php", ".rb",
        ".md", ".txt"
    };

    private static readonly HashSet<string> IgnoredSourceFiles = new(StringComparer.OrdinalIgnoreCase)
    {
        "WORKSPACE_SKELETON.md", "package-lock.json", "yarn.lock", "pnpm-lock.yaml"
    };

    private void CopyAllSourceToClipboard()
    {
        if (string.IsNullOrWhiteSpace(_currentWorkspace) || !Directory.Exists(_currentWorkspace))
        {
            PostToUi(new { type = "sourceCopied", fileCount = 0, chars = 0 });
            return;
        }

        var files = new List<string>();
        CollectSourceFiles(_currentWorkspace, files);

        var sb = new StringBuilder();
        int count = 0;

        foreach (var file in files)
        {
            try
            {
                var info = new FileInfo(file);
                if (info.Length > 512 * 1024) continue; // Skip >512 KB files

                var content = File.ReadAllText(file, Encoding.UTF8);
                if (content.Contains('\0')) continue; // Skip binary files

                var relPath = Path.GetRelativePath(_currentWorkspace, file).Replace('\\', '/');
                if (count > 0)
                {
                    sb.AppendLine();
                    sb.AppendLine("-------------------");
                    sb.AppendLine();
                }

                sb.AppendLine($"File: {relPath}");
                sb.AppendLine("-------------------");
                sb.AppendLine(content.TrimEnd());
                count++;
            }
            catch { }
        }

        var output = sb.ToString();
        if (count > 0 && !string.IsNullOrEmpty(output))
        {
            Clipboard.SetText(output);
        }

        PostToUi(new { type = "sourceCopied", fileCount = count, chars = output.Length });
    }

    private static void CollectSourceFiles(string current, List<string> output, int depth = 0)
    {
        if (depth > 8) return;

        try
        {
            foreach (var file in Directory.GetFiles(current).OrderBy(Path.GetFileName))
            {
                var name = Path.GetFileName(file);
                if (IgnoredSourceFiles.Contains(name)) continue;

                var ext = Path.GetExtension(file);
                if (SourceExtensions.Contains(ext) || name is "Dockerfile" or "Makefile")
                {
                    output.Add(file);
                }
            }

            foreach (var dir in Directory.GetDirectories(current).OrderBy(Path.GetFileName))
            {
                var name = Path.GetFileName(dir);
                // Reuse the shared ignore list (.qwenstudio checkpoints, monaco, TestResults, ...)
                // plus build-output dirs that only make sense to exclude from clipboard copies.
                if (name is "dist" or "build" || IsIgnoredPath(dir))
                    continue;

                CollectSourceFiles(dir, output, depth + 1);
            }
        }
        catch { }
    }

    private void ReadAndSendFile(string path)
    {
        try
        {
            if (!File.Exists(path)) return;
            var info = new FileInfo(path);
            if (info.Length > 2 * 1024 * 1024)
            {
                PostToUi(new
                {
                    type = "fileContent",
                    path,
                    name = info.Name,
                    content = $"// File is too large to display in editor ({info.Length / 1024:N0} KB)"
                });
                return;
            }

            // Retry up to 3 times with FileShare.ReadWrite to avoid locking collisions with active Qwen/MSBuild writes
            string? content = null;
            for (int attempt = 0; attempt < 3; attempt++)
            {
                try
                {
                    using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    using var reader = new StreamReader(stream, Encoding.UTF8);
                    content = reader.ReadToEnd();
                    break;
                }
                catch (IOException) when (attempt < 2)
                {
                    Thread.Sleep(80);
                }
            }

            if (content == null) return; // File is still actively locked by writer; ignore until next flush

            PostToUi(new
            {
                type = "fileContent",
                path,
                name = info.Name,
                content
            });
        }
        catch (Exception ex)
        {
            // Transient preview failure should never kill agent state or hide the Stop button
            PostToUi(new { type = "fileError", message = $"Cannot preview {Path.GetFileName(path)}: {ex.Message}" });
        }
    }

    private void SaveFileToDisk(string path, string content)
    {
        try
        {
            var fullPath = Path.IsPathRooted(path)
                ? Path.GetFullPath(path)
                : Path.GetFullPath(Path.Combine(_currentWorkspace, path));

            var root = Path.GetFullPath(_currentWorkspace);
            var rootWithSep = root.EndsWith(Path.DirectorySeparatorChar.ToString())
                ? root
                : root + Path.DirectorySeparatorChar;

            if (!fullPath.Equals(root, StringComparison.OrdinalIgnoreCase)
                && !fullPath.StartsWith(rootWithSep, StringComparison.OrdinalIgnoreCase))
            {
                PostToUi(new { type = "error", message = $"Refused to save outside the workspace: {path}" });
                return;
            }

            var changeId = CheckpointService.NewChangeId();
            var pre = _settings.AutoCheckpoint && File.Exists(fullPath)
                ? CheckpointService.CaptureBeforeWrite(_currentWorkspace, fullPath, changeId, "user_edit")
                : new PreImage(false, false, 0, null);

            File.WriteAllText(fullPath, content, new UTF8Encoding(false));
            PostToUi(new { type = "fileSaved", path });

            // The Diff Review tray must show the user's own save as a change they can Accept or
            // Revert too — otherwise a manual edit that breaks the build is the one change with
            // no undo. The pre-image is taken *after* the write succeeds, from the snapshot copy.
            if (_settings.AutoCheckpoint && pre.Captured)
            {
                var relPath = CheckpointService.ToRelative(_currentWorkspace, fullPath);
                CheckpointService.RecordChange(_currentWorkspace, changeId, fullPath, pre, content.Length, "user_edit");
                PostToUi(new
                {
                    type = "diffReview",
                    changeId,
                    path = fullPath,
                    relPath,
                    name = Path.GetFileName(fullPath),
                    tool = "user_edit",
                    created = false,
                    restorable = true,
                    bytesBefore = pre.Bytes,
                    bytesAfter = content.Length,
                    createdAt = DateTime.Now.ToString("HH:mm:ss"),
                    requiresReview = false,
                    before = CheckpointService.ReadSnapshotText(_currentWorkspace, changeId,
                        new CheckpointEntry(relPath, true, pre.Bytes, content.Length, "user_edit", pre.SnapshotPath)),
                    after = content,
                    beforeAvailable = true
                });
            }
        }
        catch (Exception ex)
        {
            PostToUi(new { type = "error", message = $"Failed to save file: {ex.Message}" });
        }
    }

    private void SendChatSessions()
    {
        try
        {
            var workspaceChatsDir = FindWorkspaceChatsDirectory(_currentWorkspace);
            if (workspaceChatsDir == null || !Directory.Exists(workspaceChatsDir))
            {
                PostToUi(new { type = "chatSessions", currentSessionId = _currentSessionId, sessions = Array.Empty<object>() });
                return;
            }

            var chatFiles = new DirectoryInfo(workspaceChatsDir)
                .GetFiles("*.jsonl")
                .Where(f => f.Length > 0)
                .OrderByDescending(f => f.LastWriteTime)
                .Take(40);

            var sessions = new List<object>();
            foreach (var file in chatFiles)
            {
                var sessionId = Path.GetFileNameWithoutExtension(file.Name);
                string title = "Chat Session";
                int messageCount = 0;

                // 1. Check if <sessionId>.title.json exists (official Qwen CLI title metadata)
                var titleJsonPath = Path.Combine(workspaceChatsDir, sessionId + ".title.json");
                if (File.Exists(titleJsonPath))
                {
                    try
                    {
                        var tNode = JsonNode.Parse(File.ReadAllText(titleJsonPath));
                        var disp = tNode?["displayName"]?.GetValue<string>();
                        if (!string.IsNullOrWhiteSpace(disp)) title = disp;
                    }
                    catch { }
                }

                // 2. Count user messages and fall back to first user prompt if title was default
                try
                {
                    foreach (var line in File.ReadLines(file.FullName))
                    {
                        var node = JsonNode.Parse(line);
                        var type = node?["type"]?.GetValue<string>();
                        var subtype = node?["subtype"]?.GetValue<string>();
                        if (type == "user" && string.IsNullOrEmpty(subtype))
                        {
                            messageCount++;
                            if (title == "Chat Session")
                            {
                                var firstText = node?["message"]?["parts"]?[0]?["text"]?.GetValue<string>();
                                if (!string.IsNullOrWhiteSpace(firstText))
                                {
                                    title = firstText.Length > 55 ? firstText[..55] + "…" : firstText;
                                }
                            }
                        }
                    }
                }
                catch { }

                sessions.Add(new
                {
                    sessionId,
                    title,
                    messageCount,
                    lastModified = file.LastWriteTime.ToString("MMM d, h:mm tt"),
                    file = file.FullName,
                    isActive = sessionId == _currentSessionId
                });
            }

            PostToUi(new { type = "chatSessions", currentSessionId = _currentSessionId, sessions });
        }
        catch { }
    }

    private static string? FindWorkspaceChatsDirectory(string workspacePath)
    {
        var qwenProjectsRoot = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            ".qwen",
            "projects");

        if (!Directory.Exists(qwenProjectsRoot)) return null;

        var slug = EncodeQwenWorkspaceSlug(workspacePath);
        var exactDir = Path.Combine(qwenProjectsRoot, slug, "chats");
        if (Directory.Exists(exactDir)) return exactDir;

        var folderName = Path.GetFileName(workspacePath.TrimEnd('\\', '/')).ToLowerInvariant();
        if (string.IsNullOrWhiteSpace(folderName)) return null;

        var dirs = Directory.GetDirectories(qwenProjectsRoot);
        foreach (var dir in dirs)
        {
            var name = Path.GetFileName(dir).ToLowerInvariant();
            if (name.EndsWith("-" + folderName) || name == folderName)
            {
                var chats = Path.Combine(dir, "chats");
                if (Directory.Exists(chats)) return chats;
            }
        }
        return null;
    }

    private static string? FindSessionFile(string workspacePath, string? sessionId)
    {
        if (string.IsNullOrWhiteSpace(sessionId)) return null;
        var dir = FindWorkspaceChatsDirectory(workspacePath);
        if (dir == null) return null;
        var target = Path.Combine(dir, sessionId + ".jsonl");
        return File.Exists(target) ? target : null;
    }

    private static (string sessionId, string filePath)? FindMostRecentSession(string workspacePath)
    {
        var dir = FindWorkspaceChatsDirectory(workspacePath);
        if (dir == null || !Directory.Exists(dir)) return null;
        var mostRecent = new DirectoryInfo(dir)
            .GetFiles("*.jsonl")
            .Where(f => f.Length > 0)
            .OrderByDescending(f => f.LastWriteTime)
            .FirstOrDefault();
        if (mostRecent == null) return null;
        return (Path.GetFileNameWithoutExtension(mostRecent.Name), mostRecent.FullName);
    }

    private static string EncodeQwenWorkspaceSlug(string workspacePath)
    {
        var normalized = workspacePath.TrimEnd('\\', '/').ToLowerInvariant();
        var sb = new StringBuilder();
        foreach (var ch in normalized)
        {
            if (char.IsLetterOrDigit(ch)) sb.Append(ch);
            else sb.Append('-');
        }
        return sb.ToString();
    }

    private void LoadSessionHistory(string sessionId, string filePath)
    {
        try
        {
            if (!File.Exists(filePath)) return;
            StopActiveQwenProcess();
            _currentSessionId = sessionId;
            _settings.LastSessionId = sessionId;
            _settings.LastWorkspace = _currentWorkspace;
            SaveSettings(_settings);

            var messages = new List<object>();
            foreach (var line in File.ReadLines(filePath))
            {
                try
                {
                    var node = JsonNode.Parse(line);
                    var type = node?["type"]?.GetValue<string>();
                    var subtype = node?["subtype"]?.GetValue<string>();

                    if (type == "user" && string.IsNullOrEmpty(subtype))
                    {
                        var text = node?["message"]?["parts"]?[0]?["text"]?.GetValue<string>();

                        // Screenshots attached in chat are resolved by the CLI into inline data parts.
                        var images = new List<string>();
                        var userParts = node?["message"]?["parts"]?.AsArray();
                        if (userParts != null)
                        {
                            foreach (var p in userParts)
                            {
                                var inline = p?["inlineData"] ?? p?["inline_data"];
                                var mime = inline?["mimeType"]?.GetValue<string>() ?? inline?["mime_type"]?.GetValue<string>();
                                var data = inline?["data"]?.GetValue<string>();
                                if (!string.IsNullOrWhiteSpace(mime) && !string.IsNullOrWhiteSpace(data))
                                {
                                    images.Add($"data:{mime};base64,{data}");
                                }
                            }
                        }

                        if (!string.IsNullOrWhiteSpace(text) || images.Count > 0)
                        {
                            messages.Add(new { role = "user", text, images });
                        }
                    }
                    else if (type == "assistant")
                    {
                        var parts = node?["message"]?["parts"]?.AsArray();
                        if (parts != null)
                        {
                            string thinking = "";
                            string text = "";
                            var tools = new List<object>();

                            foreach (var p in parts)
                            {
                                if (p?["thought"]?.GetValue<bool>() == true)
                                {
                                    thinking += p?["text"]?.GetValue<string>() ?? "";
                                }
                                else if (p?["text"] != null)
                                {
                                    text += p["text"]!.GetValue<string>();
                                }
                                else if (p?["functionCall"] != null)
                                {
                                    tools.Add(new
                                    {
                                        name = p["functionCall"]!["name"]?.GetValue<string>(),
                                        args = p["functionCall"]!["args"]?.ToJsonString()
                                    });
                                }
                            }

                            messages.Add(new { role = "assistant", thinking, text, tools });
                        }
                    }
                }
                catch { }
            }

            PostToUi(new
            {
                type = "sessionLoaded",
                sessionId,
                messages
            });
        }
        catch (Exception ex)
        {
            PostToUi(new { type = "error", message = $"Failed to load session: {ex.Message}" });
        }
    }

    private async Task StartCompactionAsync(string triggerReason)
    {
        if (_isCompacting) return;
        _isCompacting = true;
        _userCancelled = false;

        PostToUi(new
        {
            type = "compactionStarted",
            trigger = triggerReason,
            cachedTokens = _lastKnownNPrompt
        });

        // Native Engine mode: compact the in-memory agent history directly. Shelling out to the
        // Qwen CLI here would either fork a second, divergent session or fail outright when node
        // is not installed, so the CLI path below is only for the CLI engine.
        if (_settings.AgentEngine == "native")
        {
            try
            {
                var activeProfile = _settings.Providers.FirstOrDefault(p => p.Id == _settings.ActiveProviderId)
                                    ?? _settings.Providers.First();

                var summary = await _nativeAgentEngine.CompactSessionAsync(
                    _currentWorkspace, activeProfile, _settings, CancellationToken.None).ConfigureAwait(false);

                if (!string.IsNullOrWhiteSpace(summary))
                {
                    _lastKnownNPrompt = 0;
                    var summaryLength = summary.Length;
                    BeginInvoke(() =>
                    {
                        PostToUi(new
                        {
                            type = "compactionComplete",
                            trigger = triggerReason,
                            engine = "native",
                            summaryChars = summaryLength
                        });
                        SendFileTree();
                        SendChatSessions();
                    });
                }
                else
                {
                    BeginInvoke(() => PostToUi(new
                    {
                        type = "compactionAborted",
                        message = "Nothing to compact yet — this session has too few turns."
                    }));
                }
            }
            catch (OperationCanceledException)
            {
                BeginInvoke(() => PostToUi(new { type = "compactionAborted", message = "Compaction was cancelled." }));
            }
            catch (Exception ex)
            {
                BeginInvoke(() => PostToUi(new { type = "compactionAborted", message = $"Native compaction failed: {ex.Message}" }));
            }
            finally
            {
                _isCompacting = false;
            }
            return;
        }

        const string summaryPrompt =
            "Generate a concise, factual PROJECT_SUMMARY.md in the project root containing:\n" +
            "1. Current Architecture & Completed Features\n" +
            "2. Working File Tree & Tech Stack\n" +
            "3. Unfinished Items / Known Bugs\n" +
            "4. Exact Next Steps to Execute.\n" +
            "Keep it brief and markdown-formatted.";

        await RunQwenPromptAsync(summaryPrompt);
    }

    private async Task RunQwenPromptAsync(string prompt, IReadOnlyList<SavedImage>? images = null)
    {
        StopActiveQwenProcess();
        _userCancelled = false;
        SanitizeGlobalMemories();

        var activeProfile = _settings.Providers.FirstOrDefault(p => p.Id == _settings.ActiveProviderId)
                            ?? _settings.Providers.First();

        var runner = ResolveQwenRunner();
        if (runner.ExePath == null)
        {
            PostToUi(new { type = "agentError", message = "Could not find 'node.exe' or 'qwen.cmd' in PATH or npm global bin." });
            return;
        }

        var args = new List<string>(runner.PrefixArgs)
        {
            "--output-format", "stream-json",
            "--include-partial-messages",
            "--approval-mode", "yolo",
            "--auth-type", activeProfile.AuthType,
            "--model", activeProfile.Model
        };

        string effectiveBaseUrl = activeProfile.BaseUrl;
        if (activeProfile.IsLocal && _settings.InFlightPruningEnabled)
        {
            effectiveBaseUrl = "http://127.0.0.1:8082/v1";
        }
        else if (activeProfile.AuthType == "gemini" ||
                 activeProfile.Model.StartsWith("gemini", StringComparison.OrdinalIgnoreCase) ||
                 activeProfile.Id.Contains("gemini", StringComparison.OrdinalIgnoreCase))
        {
            if (string.IsNullOrWhiteSpace(effectiveBaseUrl))
            {
                effectiveBaseUrl = "https://generativelanguage.googleapis.com/v1beta/openai";
            }
        }

        if (!string.IsNullOrWhiteSpace(effectiveBaseUrl))
        {
            args.Add("--openai-base-url");
            args.Add(effectiveBaseUrl);
        }

        if (!string.IsNullOrWhiteSpace(activeProfile.ApiKey))
        {
            args.Add("--openai-api-key");
            args.Add(activeProfile.ApiKey);
        }

        if (!string.IsNullOrWhiteSpace(_currentSessionId))
        {
            args.Add("--resume");
            args.Add(_currentSessionId);
        }

        args.Add("-p");
        args.Add(prompt);

        var psi = new ProcessStartInfo
        {
            FileName = runner.ExePath,
            WorkingDirectory = _currentWorkspace,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };

        foreach (var a in args)
        {
            psi.ArgumentList.Add(a);
        }

        psi.Environment["QWEN_STREAM_MAX_LIFETIME_MS"] = "0";
        psi.Environment["MSBUILDDISABLENODEREUSE"] = "1";
        psi.Environment["DOTNET_CLI_DO_NOT_USE_MSBUILD_SERVER"] = "1";
        if (!string.IsNullOrWhiteSpace(effectiveBaseUrl))
            psi.Environment["OPENAI_BASE_URL"] = effectiveBaseUrl;
        if (!string.IsNullOrWhiteSpace(activeProfile.ApiKey))
            psi.Environment["OPENAI_API_KEY"] = activeProfile.ApiKey;
        if (!string.IsNullOrWhiteSpace(activeProfile.Model))
            psi.Environment["OPENAI_MODEL"] = activeProfile.Model;
        if (activeProfile.AuthType == "gemini" && !string.IsNullOrWhiteSpace(activeProfile.ApiKey))
            psi.Environment["GEMINI_API_KEY"] = activeProfile.ApiKey;
        if (activeProfile.AuthType == "anthropic" && !string.IsNullOrWhiteSpace(activeProfile.ApiKey))
            psi.Environment["ANTHROPIC_API_KEY"] = activeProfile.ApiKey;

        var proc = new Process { StartInfo = psi, EnableRaisingEvents = true };
        _activeQwenProcess = proc;

        PostToUi(new
        {
            type = "agentStarted",
            prompt,
            provider = activeProfile.Name,
            model = activeProfile.Model,
            imageCount = images?.Count ?? 0
        });

        try
        {
            proc.Start();

            var stdoutTask = Task.Run(async () =>
            {
                while (!proc.StandardOutput.EndOfStream)
                {
                    var line = await proc.StandardOutput.ReadLineAsync();
                    if (string.IsNullOrWhiteSpace(line)) continue;

                    BeginInvoke(() => HandleQwenStreamLine(line));
                }
            });

            var stderrTask = Task.Run(async () =>
            {
                while (!proc.StandardError.EndOfStream)
                {
                    var errLine = await proc.StandardError.ReadLineAsync();
                    if (string.IsNullOrWhiteSpace(errLine)) continue;

                    BeginInvoke(() => PostToUi(new { type = "qwenStderr", line = errLine }));
                }
            });

            await Task.WhenAll(stdoutTask, stderrTask);
            await proc.WaitForExitAsync();

            BeginInvoke(async () =>
            {
                PostToUi(new { type = "agentCompleted", exitCode = proc.ExitCode, sessionId = _currentSessionId });
                SendFileTree();
                SendChatSessions();

                if (_isCompacting)
                {
                    if (proc.ExitCode == 0 && !_userCancelled)
                    {
                        _isCompacting = false;
                        var oldTokens = _lastKnownNPrompt;
                        _lastKnownNPrompt = 0;

                        // Clear current session to force a fresh session resumption
                        _currentSessionId = null;
                        _settings.LastSessionId = null;
                        SaveSettings(_settings);

                        PostToUi(new { type = "chatCleared", sessionId = (string?)null });
                        PostToUi(new
                        {
                            type = "compactionPhase2",
                            cachedTokens = oldTokens,
                            message = "Context cleared. Resuming project from PROJECT_SUMMARY.md in fresh session..."
                        });
                        SendChatSessions();

                        await Task.Delay(500);

                        const string resumePrompt =
                            "Resuming project from PROJECT_SUMMARY.md. Review the summary and files on disk, then proceed with the next unfinished step.";

                        _ = RunQwenPromptAsync(resumePrompt);
                    }
                    else
                    {
                        _isCompacting = false;
                        PostToUi(new { type = "compactionAborted", message = "Compaction was cancelled or did not exit cleanly." });
                    }
                }
                else if (!_userCancelled && _settings.AutoCompact && _lastKnownNPrompt >= _settings.AutoCompactThreshold && !string.IsNullOrWhiteSpace(_currentSessionId))
                {
                    PostToUi(new
                    {
                        type = "autoCompactTriggered",
                        nPrompt = _lastKnownNPrompt,
                        threshold = _settings.AutoCompactThreshold
                    });

                    await Task.Delay(500);
                    _ = StartCompactionAsync("auto");
                }
            });
        }
        catch (Exception ex)
        {
            BeginInvoke(() => PostToUi(new { type = "agentError", message = $"Agent execution error: {ex.Message}" }));
        }
    }

    private void HandleQwenStreamLine(string rawJsonLine)
    {
        try
        {
            var node = JsonNode.Parse(rawJsonLine);
            if (node == null) return;

            var sessionId = node["session_id"]?.GetValue<string>();
            if (!string.IsNullOrWhiteSpace(sessionId) && _currentSessionId != sessionId)
            {
                _currentSessionId = sessionId;
                _settings.LastSessionId = sessionId;
                _settings.LastWorkspace = _currentWorkspace;
                SaveSettings(_settings);
                BeginInvoke(SendChatSessions);
            }

            PostToUi(new
            {
                type = "qwenStream",
                raw = rawJsonLine,
                packet = node
            });
        }
        catch
        {
            PostToUi(new { type = "qwenStderr", line = rawJsonLine });
        }
    }

    private async Task RunNativePromptAsync(string prompt, IReadOnlyList<SavedImage>? images = null)
    {
        StopActiveQwenProcess();
        _userCancelled = false;
        SanitizeGlobalMemories();

        var activeProfile = _settings.Providers.FirstOrDefault(p => p.Id == _settings.ActiveProviderId)
                            ?? _settings.Providers.First();

        // Keep the engine's write sandbox in step with the saved settings on every prompt.
        _nativeAgentEngine.AllowWritesOutsideWorkspace = _settings.AllowWritesOutsideWorkspace;
        _nativeAgentEngine.AutoCheckpoint = _settings.AutoCheckpoint;
        _nativeAgentEngine.DiffReviewMode = _settings.DiffReviewMode;

        await _nativeAgentEngine.RunPromptAsync(_currentWorkspace, prompt, activeProfile, _settings, images);

        // Push the engine's authoritative token counts to the UI once the run has settled.
        if (_nativeAgentEngine.HasRealTokenUsage)
        {
            PostToUi(new
            {
                type = "nativeTokenUsage",
                promptTokens = _nativeAgentEngine.LastPromptTokens,
                completionTokens = _nativeAgentEngine.LastCompletionTokens,
                totalTokens = _nativeAgentEngine.LastTotalTokens,
                cachedTokens = _nativeAgentEngine.LastCachedTokens,
                contextWindow = _nativeAgentEngine.ContextWindowTokens
            });
        }

        // Auto-compaction used to fire only on the CLI engine's agentCompleted event, so
        // native sessions grew until the model started silently dropping context.
        if (_settings.AutoCompact
            && _nativeAgentEngine.HasRealTokenUsage
            && _nativeAgentEngine.LastPromptTokens >= _settings.AutoCompactThreshold
            && !_isCompacting)
        {
            await StartCompactionAsync("auto");
        }

        SendFileTree();
        SendChatSessions();
    }

    private void StopActiveQwenProcess()
    {
        _nativeAgentEngine?.Stop();
        var proc = _activeQwenProcess;
        _activeQwenProcess = null;
        if (proc == null) return;

        _userCancelled = true;
        _isCompacting = false;

        try
        {
            if (!proc.HasExited)
            {
                proc.Kill(entireProcessTree: true);
            }
        }
        catch { }
        finally
        {
            proc.Dispose();
        }
    }

    private static (string? ExePath, List<string> PrefixArgs) ResolveQwenRunner()
    {
        var appDataNpmCli = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "npm",
            "node_modules",
            "@qwen-code",
            "qwen-code",
            "cli-entry.js");

        var nodeExe = @"C:\Program Files\nodejs\node.exe";
        if (!File.Exists(nodeExe))
        {
            var pathDirs = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator);
            foreach (var dir in pathDirs)
            {
                var candidate = Path.Combine(dir, "node.exe");
                if (File.Exists(candidate))
                {
                    nodeExe = candidate;
                    break;
                }
            }
        }

        // Bypassing cmd.exe / qwen.cmd directly preserves multi-line prompts, '<', and quotes without shell mangling
        if (File.Exists(appDataNpmCli) && File.Exists(nodeExe))
        {
            return (nodeExe, new List<string> { appDataNpmCli });
        }

        var appDataNpm = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "npm",
            "qwen.cmd");
        if (File.Exists(appDataNpm)) return (appDataNpm, new List<string>());

        var envDirs = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator);
        foreach (var dir in envDirs)
        {
            try
            {
                var candidate = Path.Combine(dir, "qwen.cmd");
                if (File.Exists(candidate)) return (candidate, new List<string>());
            }
            catch { }
        }
        return (null, new List<string>());
    }

    private async Task ClearKvCacheAsync()
    {
        try
        {
            var activeProfile = _settings.Providers.FirstOrDefault(p => p.Id == _settings.ActiveProviderId)
                                ?? _settings.Providers.First();
            var targetModel = activeProfile.IsLocal && !string.IsNullOrWhiteSpace(activeProfile.Model)
                ? activeProfile.Model
                : "qwen3.8-flash-next";

            bool cleared = false;
            string method = "erase";

            // 1. Try instant slot erase endpoint (works when llama-server has --slot-save-path)
            try
            {
                var body = new JsonObject { ["model"] = targetModel }.ToJsonString();
                using var req = new HttpRequestMessage(HttpMethod.Post, "http://127.0.0.1:8081/slots/0?action=erase");
                req.Content = new StringContent(body, Encoding.UTF8, "application/json");
                using var resp = await _httpClient.SendAsync(req);
                if (resp.IsSuccessStatusCode)
                {
                    cleared = true;
                }
            }
            catch { }

            // 2. Fallback: 1-token cache_prompt=false completion resets slot KV cache even without --slot-save-path
            if (!cleared)
            {
                method = "flush";
                var flushPayload = new JsonObject
                {
                    ["model"] = targetModel,
                    ["prompt"] = " ",
                    ["max_tokens"] = 1,
                    ["cache_prompt"] = false
                }.ToJsonString();
                using var req = new HttpRequestMessage(HttpMethod.Post, "http://127.0.0.1:8081/v1/completions");
                req.Content = new StringContent(flushPayload, Encoding.UTF8, "application/json");
                using var resp = await _httpClient.SendAsync(req);
                cleared = resp.IsSuccessStatusCode;
            }

            _lastKnownNPrompt = 0;
            PostToUi(new { type = "kvCacheCleared", ok = cleared, model = targetModel, method });
            await PollLlamaServerAsync();
        }
        catch (Exception ex)
        {
            PostToUi(new { type = "kvCacheCleared", ok = false, message = ex.Message });
        }
    }

    private async Task PollLlamaServerAsync()
    {
        if (_isPollingTelemetry) return;
        // When active generation is running, throttle polling to reduce server mutex contention
        if (_nativeAgentEngine?.IsRunning == true)
        {
            if (Random.Shared.Next(0, 3) != 0) return;
        }
        _isPollingTelemetry = true;

        try
        {
            var activeProfile = _settings.Providers.FirstOrDefault(p => p.Id == _settings.ActiveProviderId)
                                ?? _settings.Providers.First();
            var targetModel = activeProfile.IsLocal && !string.IsNullOrWhiteSpace(activeProfile.Model)
                ? activeProfile.Model
                : "qwen3.8-27b-q4";

            // Check /v1/models first to support Router Mode without blocking on unloaded models
            var modelsResp = await _httpClient.GetStringAsync("http://127.0.0.1:8081/v1/models");
            var modelsNode = JsonNode.Parse(modelsResp);
            var dataArr = modelsNode?["data"]?.AsArray();

            if (dataArr != null)
            {
                var matchingModel = dataArr.FirstOrDefault(m =>
                    string.Equals(m?["id"]?.GetValue<string>(), targetModel, StringComparison.OrdinalIgnoreCase));
                var statusVal = matchingModel?["status"]?["value"]?.GetValue<string>();

                if (statusVal == "unloaded")
                {
                    if (_loadingModels.Add(targetModel))
                    {
                        var modelToLoad = targetModel;
                        _ = Task.Run(async () =>
                        {
                            try
                            {
                                await _modelLoaderClient.GetStringAsync(
                                    $"http://127.0.0.1:8081/slots?model={Uri.EscapeDataString(modelToLoad)}");
                            }
                            catch { }
                            finally
                            {
                                BeginInvoke(() => _loadingModels.Remove(modelToLoad));
                            }
                        });
                    }

                    PostToUi(new
                    {
                        type = "telemetry",
                        online = true,
                        modelStatus = "loading",
                        activeModel = targetModel,
                        isProcessing = false,
                        nPrompt = 0,
                        nPromptProcessed = 0,
                        nDecoded = 0,
                        nCtx = 0,
                        tps = 0.0
                    });
                    return;
                }

                if (statusVal == "loading")
                {
                    PostToUi(new
                    {
                        type = "telemetry",
                        online = true,
                        modelStatus = "loading",
                        activeModel = targetModel,
                        isProcessing = false,
                        nPrompt = 0,
                        nPromptProcessed = 0,
                        nDecoded = 0,
                        nCtx = 0,
                        tps = 0.0
                    });
                    return;
                }
            }

            var resp = await _httpClient.GetStringAsync(
                $"http://127.0.0.1:8081/slots?model={Uri.EscapeDataString(targetModel)}");
            var arr = JsonNode.Parse(resp)?.AsArray();
            if (arr == null || arr.Count == 0) return;

            var slot = arr[0]!;
            bool isProcessing = slot["is_processing"]?.GetValue<bool>() ?? false;
            int nPrompt = slot["n_prompt_tokens"]?.GetValue<int>() ?? 0;
            int nPromptProcessed = slot["n_prompt_tokens_processed"]?.GetValue<int>() ?? 0;
            int nCtx = slot["n_ctx"]?.GetValue<int>() ?? 65536;
            int nDecoded = slot["next_token"]?[0]?["n_decoded"]?.GetValue<int>() ?? 0;

            _lastKnownNPrompt = nPrompt;
            _lastKnownNCtx = nCtx;
            if (_nativeAgentEngine != null)
                _nativeAgentEngine.ContextWindowTokens = nCtx;

            var now = DateTime.UtcNow;
            var elapsed = (now - _lastTelemetryTime).TotalSeconds;
            if (isProcessing && nDecoded > _lastDecodedTokens && elapsed > 0.2)
            {
                var instantTps = (nDecoded - _lastDecodedTokens) / elapsed;
                _smoothedTps = _smoothedTps <= 0.1 ? instantTps : (_smoothedTps * 0.6 + instantTps * 0.4);
            }
            else if (!isProcessing)
            {
                _smoothedTps = 0;
            }

            _lastDecodedTokens = nDecoded;
            _lastTelemetryTime = now;

            // Cloud providers have no llama-server slot, so for native sessions the engine's own
            // usage block is the only authoritative token signal available.
            int reportedPrompt = nPrompt;
            int reportedTotal = nPrompt + nDecoded;
            if (_nativeAgentEngine != null && _settings.AgentEngine == "native" && _nativeAgentEngine.HasRealTokenUsage)
            {
                reportedPrompt = _nativeAgentEngine.LastPromptTokens;
                reportedTotal = _nativeAgentEngine.LastTotalTokens;
            }

            PostToUi(new
            {
                type = "telemetry",
                online = true,
                modelStatus = "loaded",
                activeModel = targetModel,
                isProcessing,
                nPrompt = reportedPrompt,
                nPromptProcessed,
                nDecoded,
                nCtx,
                tps = Math.Round(_smoothedTps, 1)
            });
        }
        catch
        {
            PostToUi(new
            {
                type = "telemetry",
                online = false,
                modelStatus = "offline",
                isProcessing = false,
                nPrompt = 0,
                nPromptProcessed = 0,
                nDecoded = 0,
                nCtx = 0,
                tps = 0.0
            });
        }
        finally
        {
            _isPollingTelemetry = false;
        }
    }

    private void PostToUi(object payload)
    {
        if (IsDisposed) return;
        try
        {
            var json = JsonSerializer.Serialize(payload);
            if (InvokeRequired)
            {
                BeginInvoke(new Action(() =>
                {
                    try
                    {
                        if (!IsDisposed && _webView?.CoreWebView2 != null)
                        {
                            _webView.CoreWebView2.PostWebMessageAsJson(json);
                        }
                    }
                    catch { }
                }));
            }
            else
            {
                if (_webView?.CoreWebView2 != null)
                {
                    _webView.CoreWebView2.PostWebMessageAsJson(json);
                }
            }
        }
        catch { }
    }

    private static StudioSettings LoadSettings()
    {
        var defaults = StudioSettings.CreateDefault();
        try
        {
            if (File.Exists(SettingsFilePath))
            {
                var raw = File.ReadAllText(SettingsFilePath);
                var parsed = JsonSerializer.Deserialize<StudioSettings>(raw);
                if (parsed != null && parsed.Providers.Count > 0)
                {
                    if (parsed.AutoCompactThreshold <= 0)
                    {
                        parsed.AutoCompactThreshold = 65000;
                    }
                    if (parsed.InFlightPruningThreshold <= 0)
                    {
                        parsed.InFlightPruningThreshold = 40000;
                    }

                    bool changed = false;
                    if (!raw.Contains("\"LlmRouletteEnabled\""))
                    {
                        parsed.LlmRouletteEnabled = true;
                        changed = true;
                    }

                    // Auto-merge any newly added default profiles (like 9B & 14B Turbo) into existing user settings
                    foreach (var def in defaults.Providers)
                    {
                        if (!parsed.Providers.Any(p => p.Id == def.Id))
                        {
                            // Insert local profiles near the top so they group together cleanly
                            if (def.IsLocal)
                                parsed.Providers.Insert(Math.Min(2, parsed.Providers.Count), def);
                            else
                                parsed.Providers.Add(def);
                            changed = true;
                        }
                    }
                    if (changed) SaveSettings(parsed);
                    return parsed;
                }
            }
        }
        catch { }

        return defaults;
    }

    private static void SaveSettings(StudioSettings settings)
    {
        try
        {
            var dir = Path.GetDirectoryName(SettingsFilePath)!;
            Directory.CreateDirectory(dir);
            var json = JsonSerializer.Serialize(settings, new JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(SettingsFilePath, json);
        }
        catch { }
    }
}

public sealed class StudioSettings
{
    public string AgentEngine { get; set; } = "qwen-cli";
    public string TestMode { get; set; } = "fast"; // "none" | "fast" | "rigorous"
    public string ActiveProviderId { get; set; } = "local-qwen38-q4";
    public string? LastWorkspace { get; set; }
    public string? LastSessionId { get; set; }
    public bool AutoCompact { get; set; } = true;
    public int AutoCompactThreshold { get; set; } = 65000;
    public bool InFlightPruningEnabled { get; set; } = true;
    public int InFlightPruningThreshold { get; set; } = 40000;
    public bool LlmRouletteEnabled { get; set; } = true;

    /// <summary>
    /// When false (the default), write_file / edit_file refuse any path that resolves outside the
    /// current workspace. Flip to true only if you deliberately want the agent editing elsewhere.
    /// </summary>
    public bool AllowWritesOutsideWorkspace { get; set; } = false;

    /// <summary>
    /// Take a byte-for-byte pre-image of every file the agent is about to write into
    /// .qwenstudio/checkpoints/ so it can be reverted from the Diff Review tray.
    /// </summary>
    public bool AutoCheckpoint { get; set; } = true;

    /// <summary>
    /// "auto"   — write immediately, show the diff, keep Revert available (default).
    /// "review" — the agent loop blocks until the user Accepts or Reverts each write.
    /// "off"    — no diff tray at all (implies no checkpoints).
    /// </summary>
    public string DiffReviewMode { get; set; } = "auto";

    public List<ProviderProfile> Providers { get; set; } = new();

    public static StudioSettings CreateDefault() => new()
    {
        AgentEngine = "qwen-cli",
        TestMode = "fast",
        ActiveProviderId = "local-qwen38-q4",
        AutoCompact = true,
        AutoCompactThreshold = 65000,
        InFlightPruningEnabled = true,
        InFlightPruningThreshold = 40000,
        LlmRouletteEnabled = true,
        AutoCheckpoint = true,
        DiffReviewMode = "auto",
        Providers = new List<ProviderProfile>
        {
            new()
            {
                Id = "local-qwen4-35b-a3b",
                Name = "Local: Qwen 4 35B-A3B MoE (UD-Q4_K_XL + MTP)",
                AuthType = "openai",
                BaseUrl = "http://127.0.0.1:8081/v1",
                ApiKey = "local-no-key-needed",
                Model = "qwen4-35b-a3b",
                IsLocal = true
            },
            new()
            {
                Id = "local-qwen38-flash-next",
                Name = "Local: Qwen 3.8 Flash-Next 125B MoE (UD-Q3_K_XL + MTP)",
                AuthType = "openai",
                BaseUrl = "http://127.0.0.1:8081/v1",
                ApiKey = "local-no-key-needed",
                Model = "qwen3.8-flash-next",
                IsLocal = true
            },
            new()
            {
                Id = "local-qwen38-q4",
                Name = "Local: Qwen 3.8 27B Architect (UD-Q4_K_XL + MTP)",
                AuthType = "openai",
                BaseUrl = "http://127.0.0.1:8081/v1",
                ApiKey = "local-no-key-needed",
                Model = "qwen3.8-27b-q4",
                IsLocal = true
            },
            new()
            {
                Id = "local-qwen35-9b-turbo",
                Name = "Local: Qwen 3.5 9B Turbo (UD-Q6_K_XL + 0.8B Draft)",
                AuthType = "openai",
                BaseUrl = "http://127.0.0.1:8081/v1",
                ApiKey = "local-no-key-needed",
                Model = "qwen3.5-9b-turbo",
                IsLocal = true
            },
            new()
            {
                Id = "local-qwen35-9b-q4",
                Name = "Local: Qwen 3.5 9B Fast (Q4_K_M + 0.8B Draft)",
                AuthType = "openai",
                BaseUrl = "http://127.0.0.1:8081/v1",
                ApiKey = "local-no-key-needed",
                Model = "qwen3.5-9b-q4",
                IsLocal = true
            },
            new()
            {
                Id = "local-qwen3-14b-turbo",
                Name = "Local: Qwen 3 14B Turbo (Q4_K_M + 0.6B Draft)",
                AuthType = "openai",
                BaseUrl = "http://127.0.0.1:8081/v1",
                ApiKey = "local-no-key-needed",
                Model = "qwen3-14b-turbo",
                IsLocal = true
            },
            new()
            {
                Id = "local-qwen38-q6",
                Name = "Local: Qwen 3.8 27B Dense (UD-Q6_K_XL + MTP)",
                AuthType = "openai",
                BaseUrl = "http://127.0.0.1:8081/v1",
                ApiKey = "local-no-key-needed",
                Model = "qwen3.8-27b",
                IsLocal = true
            },
            new()
            {
                Id = "local-qwen25-32b",
                Name = "Local: Qwen 2.5 Coder 32B Dense",
                AuthType = "openai",
                BaseUrl = "http://127.0.0.1:8081/v1",
                ApiKey = "local-no-key-needed",
                Model = "qwen2.5-coder-32b",
                IsLocal = true
            },
            new()
            {
                Id = "cloud-gemini-35-flash-lite",
                Name = "Cloud: Google Gemini 3.5 Flash Lite ⚡",
                AuthType = "gemini",
                BaseUrl = "https://generativelanguage.googleapis.com/v1beta/openai",
                ApiKey = "",
                Model = "gemini-3.5-flash-lite",
                IsLocal = false
            },
            new()
            {
                Id = "cloud-gemini-35-flash",
                Name = "Cloud: Google Gemini 3.5 Flash ⚡",
                AuthType = "gemini",
                BaseUrl = "https://generativelanguage.googleapis.com/v1beta/openai",
                ApiKey = "",
                Model = "gemini-3.5-flash",
                IsLocal = false
            },
            new()
            {
                Id = "cloud-groq-gptoss120b",
                Name = "Cloud: Groq GPT-OSS 120B ⚡ (Ultra-Fast Free Tier)",
                AuthType = "openai",
                BaseUrl = "https://api.groq.com/openai/v1",
                ApiKey = "",
                Model = "openai/gpt-oss-120b",
                IsLocal = false
            },
            new()
            {
                Id = "cloud-groq-qwen38",
                Name = "Cloud: Groq Qwen 3.8 27B ⚡ (Free Tier)",
                AuthType = "openai",
                BaseUrl = "https://api.groq.com/openai/v1",
                ApiKey = "",
                Model = "qwen/qwen3.8-27b",
                IsLocal = false
            },
            new()
            {
                Id = "cloud-deepseek",
                Name = "Cloud: DeepSeek V3 / R1 (OpenAI API)",
                AuthType = "openai",
                BaseUrl = "https://api.deepseek.com/v1",
                ApiKey = "",
                Model = "deepseek-chat",
                IsLocal = false
            },
            new()
            {
                Id = "cloud-groq-llama33",
                Name = "Cloud: Groq Llama 3.3 70B ⚡ (Free Tier)",
                AuthType = "openai",
                BaseUrl = "https://api.groq.com/openai/v1",
                ApiKey = "",
                Model = "llama-3.3-70b-versatile",
                IsLocal = false
            },
            new()
            {
                Id = "cloud-github-gpt4o-mini",
                Name = "Cloud: GitHub Models: GPT-4o-mini 🐙 (Free Tier)",
                AuthType = "openai",
                BaseUrl = "https://models.inference.ai.azure.com",
                ApiKey = "",
                Model = "gpt-4o-mini",
                IsLocal = false
            },
            new()
            {
                Id = "cloud-github-llama33",
                Name = "Cloud: GitHub Models: Llama 3.3 70B 🐙 (Free Tier)",
                AuthType = "openai",
                BaseUrl = "https://models.inference.ai.azure.com",
                ApiKey = "",
                Model = "meta-llama-3.3-70b-instruct",
                IsLocal = false
            },
            new()
            {
                Id = "cloud-openrouter",
                Name = "Cloud: OpenRouter / Big-Pickle / Custom",
                AuthType = "openai",
                BaseUrl = "https://openrouter.ai/api/v1",
                ApiKey = "",
                Model = "qwen/qwen3-coder",
                IsLocal = false
            }
        }
    };
}

public sealed class ProviderProfile
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string AuthType { get; set; } = "openai";
    public string BaseUrl { get; set; } = "";
    public string ApiKey { get; set; } = "";
    public string Model { get; set; } = "";
    public bool IsLocal { get; set; }
}

