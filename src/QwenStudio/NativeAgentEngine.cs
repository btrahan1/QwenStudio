using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace QwenStudio;

public sealed class NativeAgentEngine : IDisposable
{
    private static readonly Encoding Utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
    private readonly AstService _astService;
    private readonly Action<object> _postToUi;
    private readonly HttpClient _httpClient;
    private CancellationTokenSource? _activeCts;
    private readonly List<JsonObject> _messageHistory = new();
    private bool _isRunning;
    private string? _currentSessionId;
    private string? _activeWorkspace;

    public bool IsRunning => _isRunning;
    public string? CurrentSessionId => _currentSessionId;

    // ---- Authoritative token accounting (from the provider's `usage` block) ----
    // These replace the chars/4 heuristic wherever a provider reports usage. When a provider
    // does not report it, HasRealTokenUsage stays false and callers fall back to estimating.
    public int LastPromptTokens { get; private set; }
    public int LastCompletionTokens { get; private set; }
    public int LastTotalTokens { get; private set; }
    public int LastCachedTokens { get; private set; }
    public bool HasRealTokenUsage { get; private set; }

    /// <summary>
    /// Fires after every LLM turn that reported a usage block. MainForm uses this to drive
    /// auto-compaction for cloud providers, which expose no llama-server /slots telemetry.
    /// </summary>
    public event Action<int, int, int>? TokenUsageReported;

    /// <summary>
    /// Providers that 400 on `stream_options`. Retried without it and remembered, so a
    /// non-conforming endpoint never breaks the whole agent loop.
    /// </summary>
    private readonly HashSet<string> _profilesRejectingStreamOptions = new();

    /// <summary>
    /// Diff-review gates waiting on the user in "review" mode: changeId → the task the agent loop
    /// awaits. Accept completes it with true, Revert with false, Stop with a cancellation.
    /// </summary>
    private readonly ConcurrentDictionary<string, TaskCompletionSource<bool>> _pendingApprovals =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Mirrors StudioSettings.AllowWritesOutsideWorkspace. The engine deliberately holds no
    /// settings object, so MainForm pushes this flag across before each prompt runs.
    /// </summary>
    public bool AllowWritesOutsideWorkspace { get; set; }

    /// <summary>
    /// Mirrors StudioSettings.DiffReviewMode: "auto" | "review" | "off". The engine deliberately
    /// holds no settings object, so MainForm pushes this across before each prompt runs.
    /// "review" makes every write_file / edit_file block on the user accepting the diff.
    /// </summary>
    public string DiffReviewMode { get; set; } = "auto";

    /// <summary>
    /// Mirrors StudioSettings.AutoCheckpoint — when false the agent still writes, but no pre-image
    /// is taken and Revert is unavailable for those changes.
    /// </summary>
    public bool AutoCheckpoint { get; set; } = true;

    private static string GetNativeSessionPath(string workspace) =>
        Path.Combine(workspace, ".qwen", "native-session.json");

    public void SaveSessionToDisk(string? workspace)
    {
        if (string.IsNullOrWhiteSpace(workspace)) return;
        try
        {
            var dir = Path.Combine(workspace, ".qwen");
            Directory.CreateDirectory(dir);
            var arr = new JsonArray();
            lock (_messageHistory)
            {
                if (_messageHistory.Count == 0) return;
                foreach (var m in _messageHistory)
                {
                    arr.Add(JsonNode.Parse(m.ToJsonString()));
                }
            }
            var doc = new JsonObject
            {
                ["sessionId"] = _currentSessionId ?? Guid.NewGuid().ToString(),
                ["savedAt"] = DateTime.UtcNow.ToString("O"),
                ["messages"] = arr
            };
            File.WriteAllText(GetNativeSessionPath(workspace), doc.ToJsonString(), Encoding.UTF8);
        }
        catch { }
    }

    public (string SessionId, List<object> UiMessages)? TryLoadSessionFromDisk(string workspace)
    {
        if (string.IsNullOrWhiteSpace(workspace)) return null;
        try
        {
            var path = GetNativeSessionPath(workspace);
            if (!File.Exists(path)) return null;

            var root = JsonNode.Parse(File.ReadAllText(path, Encoding.UTF8)) as JsonObject;
            var msgs = root?["messages"] as JsonArray;
            if (msgs == null || msgs.Count == 0) return null;

            var sid = root?["sessionId"]?.GetValue<string>() ?? Guid.NewGuid().ToString();
            var uiMessages = new List<object>();

            lock (_messageHistory)
            {
                _messageHistory.Clear();
                foreach (var node in msgs)
                {
                    if (node is not JsonObject obj) continue;
                    var clone = JsonNode.Parse(obj.ToJsonString()) as JsonObject;
                    if (clone == null) continue;
                    _messageHistory.Add(clone);

                    var role = clone["role"]?.GetValue<string>();
                    if (role == "user")
                    {
                        var (text, images) = ReadMessageContent(clone["content"]);
                        if (!string.IsNullOrWhiteSpace(text) || images.Count > 0)
                        {
                            uiMessages.Add(new { role = "user", text, images });
                        }
                    }
                    else if (role == "assistant")
                    {
                        var (text, _) = ReadMessageContent(clone["content"]);
                        var thinking = clone["reasoning_content"]?.GetValue<string>() ?? "";
                        var tools = new List<object>();
                        if (clone["tool_calls"] is JsonArray tcs)
                        {
                            foreach (var tc in tcs)
                            {
                                tools.Add(new
                                {
                                    name = tc?["function"]?["name"]?.GetValue<string>() ?? "",
                                    args = tc?["function"]?["arguments"]?.GetValue<string>() ?? ""
                                });
                            }
                        }
                        if (!string.IsNullOrWhiteSpace(text) || !string.IsNullOrWhiteSpace(thinking) || tools.Count > 0)
                        {
                            uiMessages.Add(new { role = "assistant", thinking, text, tools });
                        }
                    }
                }
            }

            _currentSessionId = sid;
            _activeWorkspace = workspace;
            return (sid, uiMessages);
        }
        catch
        {
            return null;
        }
    }

    public NativeAgentEngine(AstService astService, Action<object> postToUi)
    {
        _astService = astService;
        _postToUi = postToUi;
        _httpClient = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
    }

    public void Stop()
    {
        try
        {
            _activeCts?.Cancel();
        }
        catch { }

        // Release any diff-review gates so the agent loop can unwind instead of blocking for the
        // full 10-minute safety timeout. The un-accepted write is left on disk; the tray keeps its
        // Revert button so the user can still roll it back by hand.
        foreach (var key in _pendingApprovals.Keys.ToList())
        {
            if (_pendingApprovals.TryRemove(key, out var tcs))
            {
                tcs.TrySetResult(true);
                _postToUi(new { type = "diffReviewReleased", changeId = key });
            }
        }

        _isRunning = false;
    }

    public void ClearSession(string? workspace = null)
    {
        Stop();
        lock (_messageHistory)
        {
            _messageHistory.Clear();
        }
        _currentSessionId = null;
        var ws = !string.IsNullOrWhiteSpace(workspace) ? workspace : _activeWorkspace;
        if (!string.IsNullOrWhiteSpace(ws))
        {
            try
            {
                var path = GetNativeSessionPath(ws);
                if (File.Exists(path)) File.Delete(path);
            }
            catch { }
        }
    }

    /// <summary>
    /// Native-engine context compaction. Asks the active model to distil the live conversation
    /// into PROJECT_SUMMARY.md, refreshes the repo map, then truncates the in-memory history to
    /// [system, summary] so the next turn starts from a small, high-signal prefix.
    /// Returns the summary markdown, or null when there was nothing worth compacting.
    /// </summary>
    public async Task<string?> CompactSessionAsync(
        string workspace,
        ProviderProfile profile,
        StudioSettings settings,
        CancellationToken ct = default)
    {
        if (_isRunning) return null;

        List<JsonObject> transcript;
        lock (_messageHistory)
        {
            if (_messageHistory.Count < 3) return null;
            transcript = _messageHistory
                .Where(m => m["role"]?.GetValue<string>() != "system")
                .Select(m => JsonNode.Parse(m.ToJsonString())!.AsObject())
                .ToList();
        }

        if (transcript.Count == 0) return null;

        transcript.Add(new JsonObject
        {
            ["role"] = "user",
            ["content"] =
                "You are compacting a long agent session so it can continue with a fresh context window.\n" +
                "Distil the conversation above into the markdown body of a PROJECT_SUMMARY.md file.\n" +
                "Sections, in this order:\n" +
                "1. Current Architecture & Completed Features\n" +
                "2. Working File Tree & Tech Stack\n" +
                "3. Unfinished Items / Known Bugs\n" +
                "4. Exact Next Steps to Execute\n" +
                "Be factual and terse. Output only the markdown document — no preamble and no wrapping code fence."
        });

        var summary = await SendCompactSummaryTurnAsync(transcript, profile, settings, ct);
        if (string.IsNullOrWhiteSpace(summary)) return null;

        summary = StripOuterCodeFence(summary.Trim());

        try
        {
            File.WriteAllText(Path.Combine(workspace, "PROJECT_SUMMARY.md"), summary, Encoding.UTF8);
        }
        catch { }

        // Refresh the architectural map so the rebuilt system prompt carries current symbols.
        try
        {
            var repoMap = _astService.GenerateWorkspaceRepoMap(workspace);
            if (!string.IsNullOrWhiteSpace(repoMap))
            {
                File.WriteAllText(Path.Combine(workspace, "WORKSPACE_SKELETON.md"), repoMap, Encoding.UTF8);
            }
        }
        catch { }

        lock (_messageHistory)
        {
            var systemMsg = _messageHistory.FirstOrDefault(m => m["role"]?.GetValue<string>() == "system");
            _messageHistory.Clear();
            if (systemMsg != null) _messageHistory.Add(systemMsg);
            _messageHistory.Add(new JsonObject
            {
                ["role"] = "user",
                ["content"] =
                    "[Context compacted]\n" +
                    "The earlier session was summarised into PROJECT_SUMMARY.md at the project root. " +
                    "Treat the summary below as established fact and continue from it.\n\n" + summary
            });
        }

        SaveSessionToDisk(workspace);
        return summary;
    }

    /// <summary>
    /// One-shot, tool-less chat completion used by compaction. Kept separate from
    /// DispatchTurnAsync so a summarisation request can never mutate files mid-compact.
    /// </summary>
    private async Task<string?> SendCompactSummaryTurnAsync(
        List<JsonObject> transcript,
        ProviderProfile profile,
        StudioSettings settings,
        CancellationToken ct)
    {
        var apiKey = ResolveApiKey(profile, settings);
        if (!profile.IsLocal && string.IsNullOrWhiteSpace(apiKey)) return null;

        var msgArray = new JsonArray();
        foreach (var m in transcript)
        {
            if (m["role"]?.GetValue<string>() == "system") continue;
            var cloned = JsonNode.Parse(m.ToJsonString()) as JsonObject;
            if (cloned == null) continue;
            if (!profile.IsLocal)
            {
                cloned.Remove("reasoning_content");
                cloned.Remove("tool_calls");
            }
            msgArray.Add(cloned);
        }

        var payload = new JsonObject
        {
            ["model"] = profile.Model,
            ["messages"] = msgArray,
            ["max_tokens"] = 1500,
            ["temperature"] = 0.1,
            ["stream"] = true
        };
        if (profile.IsLocal) payload["cache_prompt"] = true;

        var request = new HttpRequestMessage(HttpMethod.Post, GetEndpointForProfile(profile));
        request.Content = new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json");
        if (!string.IsNullOrWhiteSpace(apiKey) && apiKey != "local-no-key-needed")
        {
            request.Headers.Add("Authorization", $"Bearer {apiKey}");
        }

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(120));

        using var response = await _httpClient.SendAsync(
            request, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token);

        if (!response.IsSuccessStatusCode)
        {
            var err = await response.Content.ReadAsStringAsync(ct);
            PostThinkingChunk($"\n❌ [Compaction] {profile.Name} returned {(int)response.StatusCode}: {SliceDiagnosticOutput(err, 5, 5)}\n");
            return null;
        }

        var sb = new StringBuilder();
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var reader = new StreamReader(stream, Encoding.UTF8);

        while (!reader.EndOfStream && !ct.IsCancellationRequested)
        {
            var line = await reader.ReadLineAsync(ct);
            if (string.IsNullOrWhiteSpace(line) || !line.StartsWith("data: ")) continue;

            var data = line.Substring(6).Trim();
            if (data == "[DONE]") break;

            try
            {
                var node = JsonNode.Parse(data);
                var delta = node?["choices"]?[0]?["delta"];
                var text = delta?["content"]?.GetValue<string?>();
                if (!string.IsNullOrEmpty(text)) sb.Append(text);
            }
            catch { }
        }

        return sb.Length == 0 ? null : sb.ToString();
    }

    private static string StripOuterCodeFence(string text)
    {
        if (!text.StartsWith("```")) return text;

        var firstBreak = text.IndexOf('\n');
        if (firstBreak < 0) return text;

        var body = text.Substring(firstBreak + 1);
        var fence = body.LastIndexOf("```", StringComparison.Ordinal);
        if (fence >= 0 && body.Substring(fence + 3).Trim().Length == 0)
        {
            body = body.Substring(0, fence);
        }
        return body.Trim();
    }

    public async Task RunPromptAsync(
        string workspace,
        string prompt,
        ProviderProfile profile,
        StudioSettings settings,
        IReadOnlyList<SavedImage>? images = null)
    {
        if (_isRunning) Stop();

        _activeCts = new CancellationTokenSource();
        var ct = _activeCts.Token;
        _isRunning = true;
        _activeWorkspace = workspace;

        if (string.IsNullOrEmpty(_currentSessionId))
        {
            _currentSessionId = Guid.NewGuid().ToString();
        }

        // Refresh WORKSPACE_SKELETON.md before prompt so model always has an up-to-date repo map (preserving custom project docs)
        try
        {
            var skeletonPath = Path.Combine(workspace, "WORKSPACE_SKELETON.md");
            bool shouldGenerate = !File.Exists(skeletonPath);
            if (!shouldGenerate)
            {
                var firstLine = File.ReadLines(skeletonPath).FirstOrDefault() ?? "";
                if (firstLine.StartsWith("# Architectural Repo Map"))
                {
                    shouldGenerate = true;
                }
            }

            if (shouldGenerate)
            {
                var repoMap = _astService.GenerateWorkspaceRepoMap(workspace);
                if (!string.IsNullOrWhiteSpace(repoMap))
                {
                    File.WriteAllText(skeletonPath, repoMap, Encoding.UTF8);
                }
            }
        }
        catch { }

        _postToUi(new
        {
            type = "agentStarted",
            prompt,
            provider = profile.Name + " (Native Engine)",
            model = profile.Model,
            imageCount = images?.Count ?? 0
        });

        try
        {
            lock (_messageHistory)
            {
                if (_messageHistory.Count == 0)
                {
                    _messageHistory.Add(BuildSystemMessage(workspace, settings.TestMode));
                }

                _messageHistory.Add(BuildUserMessage(prompt, images));
            }

            int turnCount = 0;
            const int maxTurns = 50;
            var currentProfile = profile;

            while (turnCount++ < maxTurns && !ct.IsCancellationRequested)
            {
                // In-memory context pruning before sending to the model
                PruneMessageHistoryInMemory(ResolvePruningThreshold(settings.InFlightPruningThreshold));

                var (content, thinking, toolCalls, activeProfile) = await DispatchTurnAsync(currentProfile, settings, ct);
                currentProfile = activeProfile;

                if (ct.IsCancellationRequested) break;

                // If the model produced tool calls, execute them and continue loop
                if (toolCalls != null && toolCalls.Count > 0)
                {
                    // Record assistant message with tool calls (preserve reasoning_content for local KV-cache prefix reuse)
                    var assistantMsg = new JsonObject
                    {
                        ["role"] = "assistant",
                        ["content"] = string.IsNullOrEmpty(content) ? null : content
                    };
                    if (!string.IsNullOrEmpty(thinking))
                    {
                        assistantMsg["reasoning_content"] = thinking;
                    }

                    var tcArray = new JsonArray();
                    foreach (var tc in toolCalls)
                    {
                        // Guard against truncated/malformed JSON arguments (e.g. hitting max_tokens)
                        // so llama-server's Jinja template never crashes with 500 on subsequent turns.
                        var safeArgs = tc.Arguments;
                        try
                        {
                            using var _ = JsonDocument.Parse(string.IsNullOrWhiteSpace(safeArgs) ? "{}" : safeArgs);
                        }
                        catch
                        {
                            safeArgs = "{\"_truncated_invalid_json\":true}";
                        }

                        var tcObj = new JsonObject
                        {
                            ["id"] = tc.Id,
                            ["type"] = "function",
                            ["function"] = new JsonObject
                            {
                                ["name"] = tc.Name,
                                ["arguments"] = safeArgs
                            }
                        };
                        if (tc.ExtraContent != null)
                        {
                            tcObj["extra_content"] = JsonNode.Parse(tc.ExtraContent.ToJsonString());
                        }
                        tcArray.Add(tcObj);
                    }
                    assistantMsg["tool_calls"] = tcArray;

                    lock (_messageHistory)
                    {
                        _messageHistory.Add(assistantMsg);
                    }

                    // Execute tool calls natively (Parallel dispatch for read-only tools, sequential for writes)
                    bool allReadOnly = toolCalls.All(tc => tc.Name is "read_file" or "grep_search" or "file_search");

                    if (allReadOnly && toolCalls.Count > 1)
                    {
                        var parallelTasks = toolCalls.Select(async tc =>
                        {
                            var sw = Stopwatch.StartNew();
                            var res = await ExecuteToolAsync(tc.Name, tc.Arguments, workspace, ct);
                            sw.Stop();
                            return (tc, res);
                        }).ToList();

                        var results = await Task.WhenAll(parallelTasks);

                        foreach (var (tc, res) in results)
                        {
                            PostToolResult(res.Output, res.Success);
                            lock (_messageHistory)
                            {
                                _messageHistory.Add(new JsonObject
                                {
                                    ["role"] = "tool",
                                    ["tool_call_id"] = tc.Id,
                                    ["name"] = tc.Name,
                                    ["content"] = res.Output
                                });
                            }
                        }
                    }
                    else
                    {
                        foreach (var tc in toolCalls)
                        {
                            if (ct.IsCancellationRequested) break;

                            var sw = Stopwatch.StartNew();
                            var result = await ExecuteToolAsync(tc.Name, tc.Arguments, workspace, ct);
                            sw.Stop();

                            PostToolResult(result.Output, result.Success);

                            lock (_messageHistory)
                            {
                                _messageHistory.Add(new JsonObject
                                {
                                    ["role"] = "tool",
                                    ["tool_call_id"] = tc.Id,
                                    ["name"] = tc.Name,
                                    ["content"] = result.Output
                                });
                            }
                        }
                    }
                }
                else
                {
                    // Auto-Rescue: If the model dumped raw code into markdown or text instead of calling write_file
                    if (!string.IsNullOrWhiteSpace(content))
                    {
                        string? extractedCode = null;
                        string? targetName = null;

                        // Check 1: Full HTML Document detection
                        int htmlStart = content.IndexOf("<!DOCTYPE html", StringComparison.OrdinalIgnoreCase);
                        if (htmlStart < 0) htmlStart = content.IndexOf("<html", StringComparison.OrdinalIgnoreCase);
                        if (htmlStart >= 0)
                        {
                            int htmlEnd = content.LastIndexOf("</html>", StringComparison.OrdinalIgnoreCase);
                            if (htmlEnd > htmlStart)
                            {
                                extractedCode = content.Substring(htmlStart, (htmlEnd + 7) - htmlStart).Trim();
                                targetName = "index.html";
                            }
                        }

                        // Check 2: General markdown code block regex (resilient to missing closing backticks)
                        if (string.IsNullOrEmpty(extractedCode))
                        {
                            var match = Regex.Match(content, @"```(?:html|javascript|js|css|csharp|cs|json)?\s*\r?\n([\s\S]+?)(?:\r?\n```|$)", RegexOptions.Compiled);
                            if (match.Success)
                            {
                                extractedCode = match.Groups[1].Value.Trim();
                                var firstLines = extractedCode.Split('\n', 4);
                                foreach (var fl in firstLines)
                                {
                                    var commentMatch = Regex.Match(fl.Trim(), @"(?:<!--|//|/\*|#)\s*([a-zA-Z0-9_\-\.]+\.[a-zA-Z0-9]+)\s*(?:-->|\*/)?");
                                    if (commentMatch.Success)
                                    {
                                        targetName = commentMatch.Groups[1].Value;
                                        break;
                                    }
                                }

                                if (string.IsNullOrEmpty(targetName))
                                {
                                    if (extractedCode.Contains("<!DOCTYPE html", StringComparison.OrdinalIgnoreCase) || extractedCode.Contains("<html", StringComparison.OrdinalIgnoreCase))
                                    {
                                        targetName = "index.html";
                                    }
                                }
                            }
                        }

                        if (!string.IsNullOrEmpty(extractedCode) && !string.IsNullOrEmpty(targetName))
                        {
                            try
                            {
                                var targetPath = Path.Combine(workspace, targetName);
                                File.WriteAllText(targetPath, extractedCode, Encoding.UTF8);
                                PostToolResult($"[Auto-Rescue 💾] Saved generated code directly to '{targetName}' ({extractedCode.Length:N0} bytes).", true);
                                _postToUi(new { type = "fileChangedOnDisk", path = targetPath });
                            }
                            catch { }
                        }
                    }

                    // No more tool calls; the assistant completed its answer (preserve reasoning_content for cross-prompt local KV cache)
                    var assistantMsg = new JsonObject
                    {
                        ["role"] = "assistant",
                        ["content"] = content
                    };
                    if (!string.IsNullOrEmpty(thinking))
                    {
                        assistantMsg["reasoning_content"] = thinking;
                    }
                    lock (_messageHistory)
                    {
                        _messageHistory.Add(assistantMsg);
                    }
                    break;
                }
            }

            _postToUi(new { type = "agentCompleted", exitCode = 0, sessionId = _currentSessionId });
        }
        catch (OperationCanceledException)
        {
            _postToUi(new { type = "agentStopped", message = "Agent stopped by user." });
        }
        catch (Exception ex)
        {
            _postToUi(new { type = "agentError", message = ex.Message });
        }
        finally
        {
            SaveSessionToDisk(workspace);
            _isRunning = false;
        }
    }

    /// <summary>
    /// Builds an OpenAI-compatible user message. With attached images the content becomes a
    /// multimodal parts array ([text, image_url...]) which llama-server (mmproj), OpenAI,
    /// Groq, GitHub Models and DeepSeek all accept. Without images it stays a plain string
    /// so the local llama-server KV-cache prefix behaviour for text-only turns is untouched.
    /// </summary>
    private static JsonObject BuildUserMessage(string prompt, IReadOnlyList<SavedImage>? images)
    {
        var msg = new JsonObject { ["role"] = "user" };

        if (images == null || images.Count == 0)
        {
            msg["content"] = prompt;
            return msg;
        }

        var parts = new JsonArray
        {
            new JsonObject { ["type"] = "text", ["text"] = prompt }
        };

        foreach (var img in images)
        {
            parts.Add(new JsonObject
            {
                ["type"] = "image_url",
                ["image_url"] = new JsonObject { ["url"] = img.DataUrl }
            });
        }

        msg["content"] = parts;
        return msg;
    }

    /// <summary>
    /// Flattens a stored message's content (plain string OR multimodal parts array) into
    /// displayable text plus the image data URLs it carries.
    /// </summary>
    private static (string Text, List<string> Images) ReadMessageContent(JsonNode? content)
    {
        var images = new List<string>();
        if (content == null) return ("", images);

        if (content is JsonArray arr)
        {
            var sb = new StringBuilder();
            foreach (var part in arr)
            {
                var type = part?["type"]?.GetValue<string>();
                if (type == "text")
                {
                    sb.Append(part?["text"]?.GetValue<string>());
                }
                else if (type == "image_url")
                {
                    var url = part?["image_url"]?["url"]?.GetValue<string>();
                    if (!string.IsNullOrWhiteSpace(url)) images.Add(url!);
                }
            }
            return (sb.ToString(), images);
        }

        try { return (content.GetValue<string>() ?? "", images); }
        catch { return ("", images); }
    }

    private JsonObject BuildSystemMessage(string workspace, string testMode)
    {
        var sb = new StringBuilder();
        sb.AppendLine("You are an expert autonomous software engineer operating inside QwenStudio.");
        sb.AppendLine($"Working Directory: {workspace}");
        sb.AppendLine();
        sb.AppendLine("CORE PRINCIPLES & GUIDELINES:");
        sb.AppendLine("1. Be concise, direct, and fact-based. Avoid excessive conversational filler.");
        sb.AppendLine("2. When inspecting files, prefer targeted reads with `offset` and `limit` line numbers rather than reading entire large files.");
        sb.AppendLine("3. When editing files, prefer `edit_file` with exact `old_string` and `new_string` blocks. Ensure `old_string` matches exact indentation and whitespace.");
        sb.AppendLine("4. MANDATORY TOOL USE FOR FILE OPERATIONS: You are an autonomous agent with direct disk access. When the user asks you to create, generate, or build code, you MUST invoke the `write_file` or `edit_file` tool. NEVER output raw file implementations in markdown code blocks in your chat response without writing them to disk. The user expects actual files on disk.");
        sb.AppendLine("5. BATCH TOOL CALLS FOR SPEED: When inspecting multiple files, issue parallel `read_file` calls in a single turn. When fixing multiple issues in the same file, group related edits cleanly instead of making many tiny single-line round-trips.");
        sb.AppendLine("6. SCREENSHOTS & IMAGES: The user frequently pastes screenshots of the running app directly into chat. Attached images arrive as multimodal parts on the user message. Treat them as ground truth for visual state (layout bugs, wrong text, broken styling, console errors visible on screen) and tie every observation back to a concrete file/line before editing. Screenshots are also saved under `.qwenstudio/screenshots/` in the workspace; reference that path if you need to re-open one. If an attached image renders as unreadable, say so instead of inventing what it shows.");
        sb.AppendLine();

        // Direct injection of repository map into active prompt context
        var skeletonPath = Path.Combine(workspace, "WORKSPACE_SKELETON.md");
        if (File.Exists(skeletonPath))
        {
            try
            {
                var skeletonContent = File.ReadAllText(skeletonPath);
                if (!string.IsNullOrWhiteSpace(skeletonContent))
                {
                    sb.AppendLine("PROJECT ARCHITECTURE & REPOSITORY MAP (Active Context):");
                    sb.AppendLine("```markdown");
                    sb.AppendLine(skeletonContent.Trim());
                    sb.AppendLine("```");
                    sb.AppendLine();
                    sb.AppendLine("IMPORTANT: The files listed above are the ONLY source files in this workspace.");
                    sb.AppendLine("Never guess or hallucinate file paths that do not exist in the workspace.");
                    sb.AppendLine();
                }
            }
            catch { }
        }

        switch (testMode?.ToLowerInvariant())
        {
            case "none":
                sb.AppendLine("VERIFICATION POLICY: Direct execution mode (No Tests).");
                sb.AppendLine("- Focus purely on writing clean, high-quality code directly to disk.");
                sb.AppendLine("- Do not write automated test scripts or run test suites; conclude promptly once all code files are written.");
                break;

            case "rigorous":
                sb.AppendLine("VERIFICATION POLICY: Rigorous autonomous testing mode.");
                sb.AppendLine("- You are required to autonomously verify your work before declaring completion.");
                sb.AppendLine("- Write a dedicated automated smoke or unit test script (e.g. `tests/smoke-test.js` or project test runner).");
                sb.AppendLine("- Execute the test suite using `run_command`.");
                sb.AppendLine("- If any test fails, analyze the failure, apply targeted fixes using `edit_file`, and re-test.");
                sb.AppendLine("- Iterate autonomously until all tests pass cleanly before concluding.");
                break;

            case "fast":
            default:
                sb.AppendLine("VERIFICATION POLICY: Fast sanity checks mode.");
                sb.AppendLine("- Before concluding, perform rapid static sanity checks:");
                sb.AppendLine("  * UI Contract alignment: Verify that element IDs, classes, and listener names in JavaScript match the HTML elements exactly.");
                sb.AppendLine("  * CSS specificity: Ensure `[hidden]` has `display: none !important;` so layout rules (`display: flex/grid`) do not override it.");
                sb.AppendLine("  * Syntax sanity: If appropriate, perform a single fast non-interactive check (e.g. `node -c app.js` or `dotnet build`) to confirm zero syntax errors.");
                sb.AppendLine("- Do not write a 300-line test framework; keep verification fast and lightweight.");
                break;
        }

        sb.AppendLine();
        if (string.Equals(DiffReviewMode, "review", StringComparison.OrdinalIgnoreCase))
        {
            sb.AppendLine("DIFF REVIEW (REQUIRE APPROVAL): Every write_file / edit_file is snapshotted to");
            sb.AppendLine(".qwenstudio/checkpoints/ and shown to the user in the Diff Review tray. The agent loop PAUSES after");
            sb.AppendLine("each write until the user Accepts or Reverts it. If a tool result says the change was reverted, do NOT");
            sb.AppendLine("blindly re-apply the same edit — re-read the file, work out what was objected to, and take a different approach.");
        }
        else if (AutoCheckpoint)
        {
            sb.AppendLine("DIFF REVIEW: Every write_file / edit_file is auto-checkpointed to .qwenstudio/checkpoints/ and shown");
            sb.AppendLine("in the Diff Review tray, where the user can Accept or Revert it at any time. Reverts can happen between");
            sb.AppendLine("turns, so re-read a file with read_file before editing it again if a change may have been rolled back.");
        }

        sb.AppendLine();
        sb.AppendLine("Think step-by-step using <thought>...</thought> blocks before executing tools.");

        return new JsonObject
        {
            ["role"] = "system",
            ["content"] = sb.ToString()
        };
    }

    private static JsonArray GetToolDefinitions()
    {
        return new JsonArray
        {
            // read_file
            new JsonObject
            {
                ["type"] = "function",
                ["function"] = new JsonObject
                {
                    ["name"] = "read_file",
                    ["description"] = "Read the contents of a file. Supports line range offset and limit to inspect only relevant portions. Note: WORKSPACE_SKELETON.md is the project architectural map and is always returned in full without truncation.",
                    ["parameters"] = new JsonObject
                    {
                        ["type"] = "object",
                        ["properties"] = new JsonObject
                        {
                            ["file_path"] = new JsonObject { ["type"] = "string", ["description"] = "Absolute or relative path to the file." },
                            ["offset"] = new JsonObject { ["type"] = "integer", ["description"] = "Optional 1-based start line number." },
                            ["limit"] = new JsonObject { ["type"] = "integer", ["description"] = "Optional maximum number of lines to read." }
                        },
                        ["required"] = new JsonArray { "file_path" }
                    }
                }
            },
            // write_file
            new JsonObject
            {
                ["type"] = "function",
                ["function"] = new JsonObject
                {
                    ["name"] = "write_file",
                    ["description"] = "Create a new file or completely overwrite an existing file with new content.",
                    ["parameters"] = new JsonObject
                    {
                        ["type"] = "object",
                        ["properties"] = new JsonObject
                        {
                            ["file_path"] = new JsonObject { ["type"] = "string", ["description"] = "Path to the file to create or overwrite." },
                            ["content"] = new JsonObject { ["type"] = "string", ["description"] = "The complete content to write into the file." }
                        },
                        ["required"] = new JsonArray { "file_path", "content" }
                    }
                }
            },
            // edit_file
            new JsonObject
            {
                ["type"] = "function",
                ["function"] = new JsonObject
                {
                    ["name"] = "edit_file",
                    ["description"] = "Perform an exact string replacement in a file. `old_string` must match existing code including whitespace and indentation. If `old_string` matches more than one location the call fails; widen the context or pass replace_all=true to replace every occurrence deliberately.",
                    ["parameters"] = new JsonObject
                    {
                        ["type"] = "object",
                        ["properties"] = new JsonObject
                        {
                            ["file_path"] = new JsonObject { ["type"] = "string", ["description"] = "Path to the file to edit." },
                            ["old_string"] = new JsonObject { ["type"] = "string", ["description"] = "The exact existing code to be replaced. Must be unique in the file unless replace_all is true." },
                            ["new_string"] = new JsonObject { ["type"] = "string", ["description"] = "The replacement code." },
                            ["replace_all"] = new JsonObject { ["type"] = "boolean", ["description"] = "Set true to replace every occurrence of old_string. Defaults to false." }
                        },
                        ["required"] = new JsonArray { "file_path", "old_string", "new_string" }
                    }
                }
            },
            // run_command
            new JsonObject
            {
                ["type"] = "function",
                ["function"] = new JsonObject
                {
                    ["name"] = "run_command",
                    ["description"] = "Execute a command in PowerShell in the workspace directory (e.g. dotnet build, npm test, git status).",
                    ["parameters"] = new JsonObject
                    {
                        ["type"] = "object",
                        ["properties"] = new JsonObject
                        {
                            ["command"] = new JsonObject { ["type"] = "string", ["description"] = "The exact command to run." }
                        },
                        ["required"] = new JsonArray { "command" }
                    }
                }
            },
            // grep_search
            new JsonObject
            {
                ["type"] = "function",
                ["function"] = new JsonObject
                {
                    ["name"] = "grep_search",
                    ["description"] = "Fast regex search across workspace files (case-insensitive). The query is treated as a regular expression; if it is not valid regex it falls back to a literal substring search.",
                    ["parameters"] = new JsonObject
                    {
                        ["type"] = "object",
                        ["properties"] = new JsonObject
                        {
                            ["query"] = new JsonObject { ["type"] = "string", ["description"] = "Regular expression (or plain text) to search for." },
                            ["path"] = new JsonObject { ["type"] = "string", ["description"] = "Subdirectory to search in (defaults to workspace root)." },
                            ["include"] = new JsonObject { ["type"] = "string", ["description"] = "Optional file glob filter, e.g. '*.cs' or '*.js'." },
                            ["max_results"] = new JsonObject { ["type"] = "integer", ["description"] = "Maximum number of matching lines to return (default 50, hard cap 500)." }
                        },
                        ["required"] = new JsonArray { "query" }
                    }
                }
            },
            // file_search
            new JsonObject
            {
                ["type"] = "function",
                ["function"] = new JsonObject
                {
                    ["name"] = "file_search",
                    ["description"] = "Search for file paths matching a wildcard pattern.",
                    ["parameters"] = new JsonObject
                    {
                        ["type"] = "object",
                        ["properties"] = new JsonObject
                        {
                            ["pattern"] = new JsonObject { ["type"] = "string", ["description"] = "Wildcard pattern, e.g. '*Model*.cs' or '*.html'." },
                            ["path"] = new JsonObject { ["type"] = "string", ["description"] = "Subdirectory to search in (defaults to workspace root)." }
                        },
                        ["required"] = new JsonArray { "pattern" }
                    }
                }
            }
        };
    }

    private static string? ResolveApiKey(ProviderProfile profile, StudioSettings? settings)
    {
        if (profile.IsLocal) return "local-no-key-needed";
        if (!string.IsNullOrWhiteSpace(profile.ApiKey)) return profile.ApiKey.Trim();

        // Check environment variables as fallback
        if (profile.AuthType == "gemini" ||
            profile.Id.Contains("gemini", StringComparison.OrdinalIgnoreCase) ||
            profile.Model.StartsWith("gemini", StringComparison.OrdinalIgnoreCase))
        {
            return Environment.GetEnvironmentVariable("GEMINI_API_KEY");
        }

        if (profile.BaseUrl?.Contains("groq.com", StringComparison.OrdinalIgnoreCase) == true ||
            profile.Id.Contains("groq", StringComparison.OrdinalIgnoreCase))
        {
            return Environment.GetEnvironmentVariable("GROQ_API_KEY");
        }

        if (profile.BaseUrl?.Contains("models.github.ai", StringComparison.OrdinalIgnoreCase) == true ||
            profile.BaseUrl?.Contains("inference.ai.azure.com", StringComparison.OrdinalIgnoreCase) == true ||
            profile.Id.Contains("github", StringComparison.OrdinalIgnoreCase))
        {
            return Environment.GetEnvironmentVariable("GITHUB_TOKEN") ?? Environment.GetEnvironmentVariable("GH_TOKEN");
        }

        if (profile.BaseUrl?.Contains("deepseek.com", StringComparison.OrdinalIgnoreCase) == true ||
            profile.Id.Contains("deepseek", StringComparison.OrdinalIgnoreCase))
        {
            return Environment.GetEnvironmentVariable("DEEPSEEK_API_KEY");
        }

        if (profile.BaseUrl?.Contains("openrouter.ai", StringComparison.OrdinalIgnoreCase) == true ||
            profile.Id.Contains("openrouter", StringComparison.OrdinalIgnoreCase))
        {
            return Environment.GetEnvironmentVariable("OPENROUTER_API_KEY");
        }

        return null;
    }

    private static string GetEndpointForProfile(ProviderProfile profile)
    {
        var baseUrl = profile.BaseUrl?.TrimEnd('/') ?? "";
        if (profile.IsLocal)
        {
            baseUrl = "http://127.0.0.1:8081/v1";
        }
        else if (profile.AuthType == "gemini" ||
                 profile.Id.Contains("gemini", StringComparison.OrdinalIgnoreCase) ||
                 profile.Model.StartsWith("gemini", StringComparison.OrdinalIgnoreCase))
        {
            if (string.IsNullOrWhiteSpace(baseUrl))
            {
                baseUrl = "https://generativelanguage.googleapis.com/v1beta/openai";
            }
        }
        return $"{baseUrl}/chat/completions";
    }

    private async Task<(string Content, string Thinking, List<ToolCallItem> ToolCalls, ProviderProfile ActiveProfile)> DispatchTurnAsync(
        ProviderProfile profile,
        StudioSettings settings,
        CancellationToken ct)
    {
        var primaryKey = ResolveApiKey(profile, settings);
        if (!profile.IsLocal && string.IsNullOrWhiteSpace(primaryKey))
        {
            throw new InvalidOperationException($"No API key found for '{profile.Name}'. Please open Settings (⚙) and enter your API key.");
        }

        string GetFamily(ProviderProfile p)
        {
            if (p.AuthType == "gemini" || p.BaseUrl?.Contains("googleapis.com") == true) return "gemini";
            if (p.BaseUrl?.Contains("groq.com") == true || p.Id.Contains("groq")) return "groq";
            if (p.BaseUrl?.Contains("github") == true || p.Id.Contains("github")) return "github";
            if (p.BaseUrl?.Contains("deepseek.com") == true || p.Id.Contains("deepseek")) return "deepseek";
            return p.Id;
        }

        // Google Gemini ONLY enforces thought_signatures when the IMMEDIATE last message is a "tool" result 
        // expecting an assistant completion. For normal user prompt turns, Gemini accepts full history regardless.
        bool hasActiveNonGoogleToolCall = false;
        lock (_messageHistory)
        {
            if (_messageHistory.Count > 0 && _messageHistory[^1]?["role"]?.GetValue<string>() == "tool")
            {
                for (int i = _messageHistory.Count - 2; i >= 0; i--)
                {
                    var msg = _messageHistory[i];
                    var role = msg?["role"]?.GetValue<string>();
                    if (role == "assistant" && msg?["tool_calls"] is JsonArray tcs && tcs.Count > 0)
                    {
                        foreach (var tc in tcs)
                        {
                            if (tc?["extra_content"]?["google"]?["thought_signature"] == null)
                            {
                                hasActiveNonGoogleToolCall = true;
                                break;
                            }
                        }
                        break;
                    }
                }
            }
        }

        // Build candidate rotation list for LLM Roulette across DISTINCT providers
        var candidateProfiles = new List<ProviderProfile>();
        if (!hasActiveNonGoogleToolCall || GetFamily(profile) != "gemini")
        {
            candidateProfiles.Add(profile);
        }

        if (settings?.LlmRouletteEnabled == true && settings?.Providers != null)
        {
            var seenFamilies = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (candidateProfiles.Count > 0)
            {
                seenFamilies.Add(GetFamily(candidateProfiles[0]));
            }

            foreach (var p in settings.Providers)
            {
                if (p.IsLocal || p.Id == profile.Id) continue;
                // Exclude Gemini ONLY if we are mid-tool-loop answering a non-Google tool call
                if (hasActiveNonGoogleToolCall && GetFamily(p) == "gemini") continue;

                var resolvedKey = ResolveApiKey(p, settings);
                if (string.IsNullOrWhiteSpace(resolvedKey)) continue;

                var family = GetFamily(p);
                // Ensure we don't rotate to another model in the same provider family (which would hit the same quota/rate limit)
                if (seenFamilies.Contains(family)) continue;

                candidateProfiles.Add(p);
                seenFamilies.Add(family);
            }
        }

        if (candidateProfiles.Count == 0)
        {
            candidateProfiles.Add(profile);
        }

        HttpResponseMessage? response = null;
        ProviderProfile activeProfile = profile;
        const int maxRounds = 10;
        const int retryDelayMs = 10000; // 10 seconds wait when all candidate models hit limits

        int candidateIdx = 0;
        int round = 1;

        while (round <= maxRounds)
        {
            activeProfile = candidateProfiles[candidateIdx];
            var activeKey = ResolveApiKey(activeProfile, settings);
            var endpoint = GetEndpointForProfile(activeProfile);

            var msgArray = new JsonArray();
            lock (_messageHistory)
            {
                foreach (var m in _messageHistory)
                {
                    var cloned = JsonNode.Parse(m.ToJsonString()) as JsonObject;
                    if (cloned != null)
                    {
                        // Strip reasoning_content for cloud APIs that reject unknown message fields;
                        // preserve it for local llama-server so Qwen3/3.8 tool-loop KV cache stays hot.
                        if (!activeProfile.IsLocal && cloned.ContainsKey("reasoning_content"))
                        {
                            cloned.Remove("reasoning_content");
                        }
                        msgArray.Add(cloned);
                    }
                }
            }

            // Dynamic max_tokens: allow 16K output for local models (large JSON/code files), 2K for Groq free tier
            int maxTokens = activeProfile.IsLocal ? 16384 : 8192;
            if (activeProfile.BaseUrl?.Contains("groq.com", StringComparison.OrdinalIgnoreCase) == true ||
                activeProfile.Id.Contains("groq", StringComparison.OrdinalIgnoreCase))
            {
                maxTokens = 2048;
            }

            var payload = new JsonObject
            {
                ["model"] = activeProfile.Model,
                ["messages"] = msgArray,
                ["tools"] = GetToolDefinitions(),
                ["tool_choice"] = "auto",
                ["max_tokens"] = maxTokens,
                ["stream"] = true,
                ["temperature"] = 0.2
            };

            if (activeProfile.IsLocal)
            {
                payload["cache_prompt"] = true;
            }

            // Ask the provider for authoritative token counts on the final SSE chunk.
            // Not universally supported, so a 400 downgrades this profile permanently.
            bool sentStreamOptions = !_profilesRejectingStreamOptions.Contains(activeProfile.Id);
            if (sentStreamOptions)
            {
                payload["stream_options"] = new JsonObject { ["include_usage"] = true };
            }

            var request = new HttpRequestMessage(HttpMethod.Post, endpoint);
            request.Content = new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json");

            if (!string.IsNullOrWhiteSpace(activeKey) && activeKey != "local-no-key-needed")
            {
                request.Headers.Add("Authorization", $"Bearer {activeKey}");
                if (activeProfile.AuthType == "gemini" || activeProfile.Model.StartsWith("gemini", StringComparison.OrdinalIgnoreCase))
                {
                    request.Headers.Add("x-goog-api-key", activeKey);
                }
            }

            try
            {
                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeoutCts.CancelAfter(TimeSpan.FromSeconds(activeProfile.IsLocal ? 180 : 25));
                response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                // Network glitch, timeout, or DNS error, failover if roulette enabled
                if (candidateProfiles.Count > 1)
                {
                    candidateIdx = (candidateIdx + 1) % candidateProfiles.Count;
                    var nextProf = candidateProfiles[candidateIdx];
                    string msg = (ex is OperationCanceledException) ? "timed out (25s)" : ex.Message;
                    PostThinkingChunk($"\n🎲 [LLM Roulette] Connection to {activeProfile.Name} {msg}. Switching immediately to {nextProf.Name}...\n");
                    if (candidateIdx == 0)
                    {
                        round++;
                        await Task.Delay(2000, ct);
                    }
                    continue;
                }
                throw;
            }

            // Some endpoints reject `stream_options` outright with a 400. Drop it and retry the
            // same provider rather than failing over or losing token accounting everywhere.
            if (!response.IsSuccessStatusCode && sentStreamOptions && (int)response.StatusCode == 400)
            {
                _profilesRejectingStreamOptions.Add(activeProfile.Id);
                PostThinkingChunk($"\n⚠️ [Usage] {activeProfile.Name} rejected stream_options; retrying without it.\n");
                response.Dispose();
                response = null;
                continue;
            }

            if (response.IsSuccessStatusCode)
            {
                // If roulette switched us to a different model, notify in thinking log
                if (activeProfile.Id != profile.Id)
                {
                    PostThinkingChunk($"\n🎯 [LLM Roulette] Turn handled by {activeProfile.Name} ({activeProfile.Model})\n");
                }
                break;
            }

            int statusCode = (int)response.StatusCode;
            string reason = response.ReasonPhrase ?? "Busy";

            if (statusCode == 429 || statusCode == 503 || statusCode == 502 || statusCode == 504 || statusCode == 413)
            {
                response.Dispose();
                response = null;

                if (candidateProfiles.Count > 1)
                {
                    // Failover immediately to next online model in rotation
                    candidateIdx = (candidateIdx + 1) % candidateProfiles.Count;
                    var nextProf = candidateProfiles[candidateIdx];

                    if (candidateIdx == 0)
                    {
                        // We rotated through ALL candidate online models in this pass and all were rate-limited/busy
                        PostThinkingChunk($"\n⏳ [All {candidateProfiles.Count} online models in rotation returned {statusCode} / busy. Waiting 10s before next rotation pass ({round}/{maxRounds})...]\n");
                        round++;
                        await Task.Delay(retryDelayMs, ct);
                    }
                    else
                    {
                        PostThinkingChunk($"\n🎲 [LLM Roulette] {activeProfile.Name} returned {statusCode} ({reason}). Switching immediately to {nextProf.Name}...\n");
                    }
                    continue;
                }
                else
                {
                    // Single model mode (roulette off or no other keys): standard 10s backoff
                    round++;
                    if (round <= maxRounds)
                    {
                        PostThinkingChunk($"\n⏳ [Rate limit / server load ({statusCode} {reason}). Waiting 10s before retry ({round}/{maxRounds})...]\n");
                        await Task.Delay(retryDelayMs, ct);
                        continue;
                    }
                }
            }

            var err = response != null ? await response.Content.ReadAsStringAsync(ct) : "Unknown error";
            response?.Dispose();
            PostThinkingChunk($"\n❌ [{activeProfile.Name} ({activeProfile.Model})] API error ({statusCode}): {err}\n");
            throw new HttpRequestException($"API request to {activeProfile.Name} ({activeProfile.Model}) failed with {statusCode}:\n{err}");
        }

        using var validResponse = response!;
        using var responseStream = await validResponse.Content.ReadAsStreamAsync(ct);
        using var reader = new StreamReader(responseStream, Encoding.UTF8);

        var fullContent = new StringBuilder();
        var fullThinking = new StringBuilder();
        var toolCallsAcc = new Dictionary<int, (string Id, string Name, StringBuilder Args, JsonNode? ExtraContent)>();

        bool insideThought = false;

        // Micro-batching buffers (25ms flush window) to throttle IPC overhead across WebView2
        var thinkingBatch = new StringBuilder();
        var contentBatch = new StringBuilder();
        var toolArgsBatch = new StringBuilder();
        long lastFlushTicks = Stopwatch.GetTimestamp();

        void FlushThinking(bool force = false)
        {
            if (thinkingBatch.Length == 0) return;
            if (force || Stopwatch.GetElapsedTime(lastFlushTicks).TotalMilliseconds >= 25 || thinkingBatch.ToString().Contains('\n'))
            {
                PostThinkingChunk(thinkingBatch.ToString());
                thinkingBatch.Clear();
                lastFlushTicks = Stopwatch.GetTimestamp();
            }
        }

        void FlushContent(bool force = false)
        {
            if (contentBatch.Length == 0) return;
            if (force || Stopwatch.GetElapsedTime(lastFlushTicks).TotalMilliseconds >= 25 || contentBatch.ToString().Contains('\n'))
            {
                PostContentChunk(contentBatch.ToString());
                contentBatch.Clear();
                lastFlushTicks = Stopwatch.GetTimestamp();
            }
        }

        void FlushToolArgs(bool force = false)
        {
            if (toolArgsBatch.Length == 0) return;
            if (force || Stopwatch.GetElapsedTime(lastFlushTicks).TotalMilliseconds >= 25 || toolArgsBatch.ToString().Contains('\n'))
            {
                PostToolArgsChunk(toolArgsBatch.ToString());
                toolArgsBatch.Clear();
                lastFlushTicks = Stopwatch.GetTimestamp();
            }
        }

        while (!reader.EndOfStream && !ct.IsCancellationRequested)
        {
            var line = await reader.ReadLineAsync(ct);
            if (string.IsNullOrWhiteSpace(line)) continue;
            if (!line.StartsWith("data: ")) continue;

            var data = line.Substring(6).Trim();
            if (data == "[DONE]") break;

            try
            {
                var chunk = JsonNode.Parse(data);

                // llama.cpp / vLLM / OpenAI / Groq emit a final usage-only chunk whose `choices`
                // array is empty, so this has to be read before the delta null-check below.
                if (chunk?["usage"] is JsonObject usage)
                {
                    LastPromptTokens = ReadJsonInt(usage, "prompt_tokens");
                    LastCompletionTokens = ReadJsonInt(usage, "completion_tokens");
                    LastTotalTokens = ReadJsonInt(usage, "total_tokens");
                    LastCachedTokens = ReadJsonInt(
                        usage["prompt_tokens_details"] as JsonObject, "cached_tokens");
                    if (LastTotalTokens == 0) LastTotalTokens = LastPromptTokens + LastCompletionTokens;
                    HasRealTokenUsage = true;

                    var cacheNote = LastCachedTokens > 0
                        ? $" · cached {LastCachedTokens:N0} ({(LastPromptTokens > 0 ? 100.0 * LastCachedTokens / LastPromptTokens : 0):F0}% prefix hit)"
                        : "";
                    PostThinkingChunk(
                        $"\n📊 [Usage] prompt {LastPromptTokens:N0} · completion {LastCompletionTokens:N0} · total {LastTotalTokens:N0}{cacheNote}\n");

                    TokenUsageReported?.Invoke(LastPromptTokens, LastCompletionTokens, LastTotalTokens);
                }

                var delta = chunk?["choices"]?[0]?["delta"];
                if (delta == null) continue;

                // Handle reasoning / thought tokens (e.g. from Groq delta.reasoning, DeepSeek reasoning_content, or <thought>/<think> tags)
                var reasoningContent = delta["reasoning_content"]?.GetValue<string?>() ?? delta["reasoning"]?.GetValue<string?>();
                if (!string.IsNullOrEmpty(reasoningContent))
                {
                    fullThinking.Append(reasoningContent);
                    thinkingBatch.Append(reasoningContent);
                    FlushThinking(force: false);
                }

                var contentChunk = delta["content"]?.GetValue<string?>();
                if (!string.IsNullOrEmpty(contentChunk))
                {
                    // Check for embedded <thought> or <think> tags in text models
                    if (contentChunk.Contains("<thought>") || contentChunk.Contains("<think>")) insideThought = true;

                    if (insideThought)
                    {
                        fullThinking.Append(contentChunk);
                        thinkingBatch.Append(contentChunk);
                        bool closed = contentChunk.Contains("</thought>") || contentChunk.Contains("</think>");
                        FlushThinking(force: closed);
                        if (closed) insideThought = false;
                    }
                    else
                    {
                        fullContent.Append(contentChunk);
                        contentBatch.Append(contentChunk);
                        FlushContent(force: false);
                    }
                }

                // Handle streaming tool_calls
                var deltaTools = delta["tool_calls"]?.AsArray();
                if (deltaTools != null)
                {
                    foreach (var dt in deltaTools)
                    {
                        int index = dt?["index"]?.GetValue<int>() ?? 0;
                        if (!toolCallsAcc.TryGetValue(index, out var item))
                        {
                            item = ("", "", new StringBuilder(), null);
                            toolCallsAcc[index] = item;
                        }

                        var id = dt?["id"]?.GetValue<string?>();
                        if (!string.IsNullOrEmpty(id)) item.Id = id;

                        var extraContent = dt?["extra_content"];
                        if (extraContent != null)
                        {
                            item.ExtraContent = JsonNode.Parse(extraContent.ToJsonString());
                        }

                        var fn = dt?["function"];
                        if (fn != null)
                        {
                            var fnName = fn["name"]?.GetValue<string?>();
                            if (!string.IsNullOrEmpty(fnName))
                            {
                                if (string.IsNullOrEmpty(item.Name))
                                {
                                    var idVal = string.IsNullOrEmpty(item.Id) ? $"call_{Guid.NewGuid():N}" : item.Id;
                                    PostToolUseStart(fnName, idVal);
                                }
                                item.Name = fnName;
                            }

                            var fnArgs = fn["arguments"]?.GetValue<string?>();
                            if (!string.IsNullOrEmpty(fnArgs))
                            {
                                item.Args.Append(fnArgs);
                                toolArgsBatch.Append(fnArgs);
                                FlushToolArgs(force: false);
                            }
                        }

                        toolCallsAcc[index] = item;
                    }
                }
            }
            catch { }
        }

        // Flush any remaining buffered tokens
        FlushThinking(force: true);
        FlushContent(force: true);
        FlushToolArgs(force: true);
        if (toolCallsAcc.Count > 0)
        {
            PostContentBlockStop();
        }

        var resultTools = new List<ToolCallItem>();
        foreach (var kvp in toolCallsAcc)
        {
            var item = kvp.Value;
            var id = string.IsNullOrEmpty(item.Id) ? $"call_{Guid.NewGuid():N}" : item.Id;
            resultTools.Add(new ToolCallItem(id, item.Name, item.Args.ToString(), item.ExtraContent));
        }

        return (fullContent.ToString(), fullThinking.ToString(), resultTools, activeProfile);
    }

    private async Task<(bool Success, string Output)> ExecuteToolAsync(
        string name,
        string argsJson,
        string workspace,
        CancellationToken ct)
    {
        try
        {
            var args = JsonNode.Parse(argsJson);
            switch (name)
            {
                case "read_file":
                {
                    var filePath = args?["file_path"]?.GetValue<string?>();
                    if (string.IsNullOrWhiteSpace(filePath)) return (false, "Error: file_path argument required.");

                    var fullPath = Path.IsPathRooted(filePath) ? filePath : Path.Combine(workspace, filePath);
                    if (!File.Exists(fullPath)) return (false, $"Error: File '{filePath}' does not exist.");

                    var offset = args?["offset"]?.GetValue<int?>() ?? 1;
                    var limit = args?["limit"]?.GetValue<int?>();

                    var lines = await File.ReadAllLinesAsync(fullPath, ct);
                    if (offset > lines.Length) return (false, $"Error: offset {offset} exceeds file line count ({lines.Length}).");

                    int startIdx = Math.Max(0, offset - 1);
                    const int defaultUncappedLimit = 150;
                    bool isSkeleton = Path.GetFileName(filePath).Equals("WORKSPACE_SKELETON.md", StringComparison.OrdinalIgnoreCase);
                    bool cappedByDefault = false;
                    int count;

                    if (isSkeleton)
                    {
                        // WORKSPACE_SKELETON.md is the critical architectural map; always provide it in full without truncation
                        count = limit.HasValue ? Math.Max(limit.Value, lines.Length - startIdx) : lines.Length - startIdx;
                    }
                    else if (limit.HasValue)
                    {
                        count = Math.Min(limit.Value, lines.Length - startIdx);
                    }
                    else if (lines.Length - startIdx > defaultUncappedLimit)
                    {
                        count = defaultUncappedLimit;
                        cappedByDefault = true;
                    }
                    else
                    {
                        count = lines.Length - startIdx;
                    }

                    var sb = new StringBuilder();
                    for (int i = 0; i < count; i++)
                    {
                        sb.AppendLine($"{startIdx + i + 1,5} | {lines[startIdx + i]}");
                    }

                    if (cappedByDefault)
                    {
                        int remaining = lines.Length - (startIdx + count);
                        sb.AppendLine($"\n[... {remaining:N0} more lines in '{Path.GetFileName(filePath)}'. Use offset={startIdx + count + 1}, limit=150 to inspect further ...]");
                    }

                    return (true, sb.ToString());
                }

                case "write_file":
                {
                    var filePath = args?["file_path"]?.GetValue<string?>();
                    var content = args?["content"]?.GetValue<string?>();
                    if (content == null) return (false, "Error: content argument required.");

                    if (!TryResolveSafePath(workspace, filePath, AllowWritesOutsideWorkspace, out var fullPath, out var pathErr))
                        return (false, pathErr);

                    // Roadmap #1: snapshot the pre-image BEFORE anything touches the disk.
                    var (changeId, pre) = CapturePreImage(workspace, fullPath);

                    Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
                    await File.WriteAllTextAsync(fullPath, content, Utf8NoBom, ct);

                    var summary = $"File '{Path.GetFileName(filePath)}' written successfully ({content.Length:N0} characters).";
                    return (true, await FinalizeAgentWriteAsync(workspace, fullPath, changeId, pre, "write_file", summary, ct));
                }

                case "edit_file":
                {
                    var filePath = args?["file_path"]?.GetValue<string?>();
                    var oldString = args?["old_string"]?.GetValue<string?>();
                    var newString = args?["new_string"]?.GetValue<string?>();

                    // Tolerate models that emit "true"/"false" strings instead of real JSON booleans.
                    bool replaceAll = false;
                    try { replaceAll = args?["replace_all"]?.GetValue<bool>() ?? false; }
                    catch
                    {
                        var raw = args?["replace_all"]?.ToString();
                        replaceAll = string.Equals(raw, "true", StringComparison.OrdinalIgnoreCase) || raw == "1";
                    }

                    if (oldString == null || newString == null) return (false, "Error: old_string and new_string required.");
                    if (oldString.Length == 0) return (false, "Error: old_string must not be empty.");

                    if (!TryResolveSafePath(workspace, filePath, AllowWritesOutsideWorkspace, out var fullPath, out var pathErr))
                        return (false, pathErr);

                    if (!File.Exists(fullPath)) return (false, $"Error: File '{filePath}' does not exist.");

                    // Roadmap #1: snapshot the pre-image BEFORE anything touches the disk.
                    var (changeId, pre) = CapturePreImage(workspace, fullPath);

                    var fileContent = await File.ReadAllTextAsync(fullPath, ct);
                    var fileName = Path.GetFileName(filePath);

                    // 1. Exact match — replace only when unambiguous, otherwise fail loudly instead of
                    //    silently rewriting every occurrence of a repeated block.
                    int exactMatches = CountOccurrences(fileContent, oldString);
                    if (exactMatches == 1)
                    {
                        fileContent = fileContent.Replace(oldString, newString);
                        await File.WriteAllTextAsync(fullPath, fileContent, Utf8NoBom, ct);
                        var msg = $"Successfully replaced 1 occurrence in '{fileName}'.";
                        return (true, await FinalizeAgentWriteAsync(workspace, fullPath, changeId, pre, "edit_file", msg, ct));
                    }
                    if (exactMatches > 1 && !replaceAll)
                    {
                        return (false, $"Error: `old_string` matches {exactMatches} locations in '{fileName}' and was NOT replaced. Widen old_string with more surrounding context so it is unique, or pass replace_all: true to replace all {exactMatches} occurrences deliberately.");
                    }
                    if (exactMatches > 1)
                    {
                        fileContent = fileContent.Replace(oldString, newString);
                        await File.WriteAllTextAsync(fullPath, fileContent, Utf8NoBom, ct);
                        var msg = $"Successfully replaced all {exactMatches} occurrences in '{fileName}' (replace_all was set).";
                        return (true, await FinalizeAgentWriteAsync(workspace, fullPath, changeId, pre, "edit_file", msg, ct));
                    }

                    // 2. CRLF vs LF normalized match
                    var normFile = fileContent.Replace("\r\n", "\n");
                    var normOld = oldString.Replace("\r\n", "\n");
                    var normNew = newString.Replace("\r\n", "\n");

                    int normMatches = CountOccurrences(normFile, normOld);
                    if (normMatches == 1)
                    {
                        normFile = normFile.Replace(normOld, normNew);
                        // Restore Windows CRLF
                        await File.WriteAllTextAsync(fullPath, normFile.Replace("\n", "\r\n"), Utf8NoBom, ct);
                        var msg = $"Successfully replaced 1 occurrence in '{fileName}' (newline-normalized).";
                        return (true, await FinalizeAgentWriteAsync(workspace, fullPath, changeId, pre, "edit_file", msg, ct));
                    }
                    if (normMatches > 1 && !replaceAll)
                    {
                        return (false, $"Error: `old_string` matches {normMatches} locations in '{fileName}' (after newline normalization) and was NOT replaced. Widen old_string with more surrounding context so it is unique, or pass replace_all: true to replace all {normMatches} occurrences deliberately.");
                    }
                    if (normMatches > 1)
                    {
                        normFile = normFile.Replace(normOld, normNew);
                        await File.WriteAllTextAsync(fullPath, normFile.Replace("\n", "\r\n"), Utf8NoBom, ct);
                        var msg = $"Successfully replaced all {normMatches} occurrences in '{fileName}' (newline-normalized, replace_all was set).";
                        return (true, await FinalizeAgentWriteAsync(workspace, fullPath, changeId, pre, "edit_file", msg, ct));
                    }

                    return (false, $"Error: `old_string` was not found in '{fileName}'. Inspect the file lines first using `read_file` to ensure exact whitespace match.");
                }

                case "run_command":
                {
                    var cmd = args?["command"]?.GetValue<string?>();
                    if (string.IsNullOrWhiteSpace(cmd)) return (false, "Error: command argument required.");

                    var psi = new ProcessStartInfo
                    {
                        FileName = "powershell.exe",
                        Arguments = $"-NoProfile -ExecutionPolicy Bypass -Command \"{cmd.Replace("\"", "\\\"")}\"",
                        WorkingDirectory = workspace,
                        RedirectStandardOutput = true,
                        RedirectStandardError = true,
                        UseShellExecute = false,
                        CreateNoWindow = true,
                        StandardOutputEncoding = Encoding.UTF8,
                        StandardErrorEncoding = Encoding.UTF8
                    };

                    using var proc = new Process { StartInfo = psi };
                    proc.Start();

                    using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(45));
                    using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, timeoutCts.Token);

                    try
                    {
                        var outputTask = proc.StandardOutput.ReadToEndAsync(linkedCts.Token);
                        var errorTask = proc.StandardError.ReadToEndAsync(linkedCts.Token);

                        await proc.WaitForExitAsync(linkedCts.Token);
                        var stdout = await outputTask;
                        var stderr = await errorTask;

                        var combined = (stdout + "\n" + stderr).Trim();
                        if (combined.Length > 4000)
                        {
                            combined = SliceDiagnosticOutput(combined, 15, 35);
                        }
                        return (proc.ExitCode == 0, combined);
                    }
                    catch (OperationCanceledException)
                    {
                        try
                        {
                            if (!proc.HasExited)
                            {
                                proc.Kill(entireProcessTree: true);
                            }
                        }
                        catch { }

                        if (ct.IsCancellationRequested)
                        {
                            return (false, "Command cancelled by user.");
                        }

                        return (false, "Command timed out after 45 seconds and was terminated. Long-running servers or tests must run asynchronously or exit promptly.");
                    }
                }

                case "grep_search":
                {
                    var query = args?["query"]?.GetValue<string?>();
                    var relPath = args?["path"]?.GetValue<string?>() ?? "";
                    var include = args?["include"]?.GetValue<string?>() ?? "*.*";

                    if (string.IsNullOrWhiteSpace(query)) return (false, "Error: query required.");

                    int maxResults;
                    try { maxResults = args?["max_results"]?.GetValue<int>() ?? 50; }
                    catch { maxResults = 50; }
                    maxResults = Math.Clamp(maxResults < 1 ? 50 : maxResults, 1, 500);

                    const int perFileCap = 10;

                    // The tool has always been advertised as regex-capable; honour that.
                    // Invalid patterns degrade to a literal substring search rather than an error.
                    Regex? regex = null;
                    try { regex = new Regex(query, RegexOptions.Compiled | RegexOptions.IgnoreCase, TimeSpan.FromSeconds(2)); }
                    catch (ArgumentException) { regex = null; }

                    var searchDir = string.IsNullOrWhiteSpace(relPath) ? workspace : Path.Combine(workspace, relPath);
                    if (!Directory.Exists(searchDir)) return (false, $"Error: Directory '{relPath}' does not exist.");

                    var results = new List<string>();
                    bool truncated = false;
                    var files = Directory.GetFiles(searchDir, include, SearchOption.AllDirectories);

                    foreach (var f in files)
                    {
                        if (ct.IsCancellationRequested) break;
                        if (IsIgnoredPath(f)) continue;
                        try
                        {
                            var lines = await File.ReadAllLinesAsync(f, ct);
                            int fileMatches = 0;
                            for (int i = 0; i < lines.Length; i++)
                            {
                                bool isMatch = regex != null
                                    ? regex.IsMatch(lines[i])
                                    : lines[i].Contains(query, StringComparison.OrdinalIgnoreCase);

                                if (!isMatch) continue;

                                var displayPath = Path.GetRelativePath(workspace, f);
                                var text = lines[i].Trim();
                                if (text.Length > 300) text = text.Substring(0, 300) + "…";
                                results.Add($"{displayPath}:{i + 1}: {text}");

                                if (results.Count >= maxResults)
                                {
                                    truncated = true;
                                    break;
                                }

                                if (++fileMatches >= perFileCap)
                                {
                                    results.Add($"{displayPath}: … (more matches in this file suppressed, {lines.Length - i - 1} lines not scanned)");
                                    break;
                                }
                            }
                        }
                        catch { }

                        if (results.Count >= maxResults)
                        {
                            truncated = true;
                            break;
                        }
                    }

                    if (results.Count == 0) return (true, $"No matches found for '{query}'.");

                    var mode = regex != null ? "regex" : "literal (query was not valid regex)";
                    var header = $"[{results.Count} match(es) for '{query}' — {mode}]";
                    var footer = truncated
                        ? $"\n[... results truncated at {maxResults}. Narrow with 'include'/'path', or raise max_results ...]"
                        : "";
                    return (true, header + "\n" + string.Join("\n", results) + footer);
                }

                case "file_search":
                {
                    var pattern = args?["pattern"]?.GetValue<string?>() ?? "*";
                    var relPath = args?["path"]?.GetValue<string?>() ?? "";

                    var searchDir = string.IsNullOrWhiteSpace(relPath) ? workspace : Path.Combine(workspace, relPath);
                    if (!Directory.Exists(searchDir)) return (false, $"Error: Directory '{relPath}' does not exist.");

                    var files = Directory.GetFiles(searchDir, pattern, SearchOption.AllDirectories)
                        .Where(f => !IsIgnoredPath(f))
                        .Take(50)
                        .Select(f => Path.GetRelativePath(workspace, f));

                    return (true, string.Join("\n", files));
                }

                default:
                    return (false, $"Error: Unknown tool '{name}'.");
            }
        }
        catch (Exception ex)
        {
            return (false, $"Error executing tool {name}: {ex.Message}");
        }
    }

    /// <summary>
    /// Tolerant integer reader — some providers serialise token counts as doubles.
    /// </summary>
    private static int ReadJsonInt(JsonObject? obj, string key)
    {
        var node = obj?[key];
        if (node == null) return 0;
        try { return node.GetValue<int>(); }
        catch
        {
            try { return (int)Math.Round(node.GetValue<double>()); }
            catch { return 0; }
        }
    }

    /// <summary>
    /// Live context window size, pushed in by MainForm from llama-server /slots telemetry.
    /// Zero for cloud providers, which report no context size — ResolvePruningThreshold then
    /// falls back to the configured InFlightPruningThreshold.
    /// </summary>
    public int ContextWindowTokens { get; set; }

    /// <summary>
    /// Resolves the context size to prune against. Prefers the live llama-server slot, then
    /// falls back to the configured InFlightPruningThreshold. The previous Math.Max(..., 75000)
    /// silently overrode the user's setting, so the UI threshold was decorative.
    /// </summary>
    private int ResolvePruningThreshold(int configuredThreshold)
    {
        var floor = 8000; // never prune so aggressively that a single turn cannot fit
        if (ContextWindowTokens > 0)
        {
            // Leave headroom for the reply itself.
            var usable = (int)(ContextWindowTokens * 0.80);
            return Math.Max(usable, floor);
        }
        return Math.Max(configuredThreshold, floor);
    }

    private void PruneMessageHistoryInMemory(int thresholdTokens)
    {
        lock (_messageHistory)
        {
            if (_messageHistory.Count < 4) return;

            int rawLength = _messageHistory.Sum(m => m.ToJsonString().Length);

            // Prefer the provider's own count from the last completed turn. chars/4 is only a
            // fallback for the first turn or providers that omit the usage block entirely.
            int estimatedTokens = HasRealTokenUsage
                ? LastPromptTokens + LastCompletionTokens
                : rawLength / 4;

            // thresholdTokens is already resolved by ResolvePruningThreshold. The previous
            // Math.Max(thresholdTokens, 75000) silently overrode whatever the user configured.
            int effectiveThreshold = thresholdTokens;
            if (estimatedTokens < effectiveThreshold) return;

            PostThinkingChunk($"\n✂️ [In-Memory Pruning] Context at {estimatedTokens:N0} {(HasRealTokenUsage ? "tokens (reported)" : "tokens (est.)")} >= {effectiveThreshold:N0}. Compacting older tool outputs.\n");

            // Find the most recent assistant message with tool calls.
            // The tool outputs belonging to this active/latest turn must remain 100% intact.
            int activeTurnIdx = -1;
            for (int i = _messageHistory.Count - 1; i >= 0; i--)
            {
                var role = _messageHistory[i]["role"]?.GetValue<string>();
                if (role == "assistant" && _messageHistory[i]["tool_calls"] != null)
                {
                    activeTurnIdx = i;
                    break;
                }
            }

            // Older turns (before activeTurnIdx) have their verbose tool responses compacted
            int cutoff = activeTurnIdx > 0 ? activeTurnIdx : _messageHistory.Count - 2;

            for (int i = 1; i < cutoff; i++)
            {
                var m = _messageHistory[i];
                var role = m["role"]?.GetValue<string>();

                if (role == "tool")
                {
                    var content = m["content"]?.GetValue<string>();
                    var toolName = m["name"]?.GetValue<string>() ?? "tool";

                    // Prioritize pruning large run_command / compiler logs first.
                    // read_file output is kept verbatim until context is 10k past the threshold,
                    // to avoid the model re-reading files it already has. Scales with the real
                    // threshold instead of the old hardcoded 85,000.
                    bool shouldPrune = !string.IsNullOrEmpty(content) && content.Length > 250 && !content.StartsWith("[Pruned:");
                    if (toolName == "read_file" && estimatedTokens < effectiveThreshold + 10000)
                    {
                        shouldPrune = false;
                    }

                    if (shouldPrune)
                    {
                        m["content"] = $"[Prior output of {toolName} ({content!.Length:N0} chars) compacted from working memory to conserve context. Persistent details are preserved on disk.]";
                    }
                }
            }
        }
    }

    /// <summary>
    /// Resolves a model-supplied path and refuses anything that escapes the workspace.
    /// Reparse points (symlinks / junctions) are resolved so a link planted inside the
    /// workspace cannot be used as a tunnel to write elsewhere on disk.
    /// </summary>
    private static bool TryResolveSafePath(
        string workspace, string? filePath, bool allowOutside,
        out string fullPath, out string error)
    {
        fullPath = string.Empty;
        error = string.Empty;

        if (string.IsNullOrWhiteSpace(filePath))
        {
            error = "Error: file_path argument required.";
            return false;
        }

        try
        {
            var root = Path.GetFullPath(workspace);
            var candidate = Path.IsPathRooted(filePath)
                ? Path.GetFullPath(filePath)
                : Path.GetFullPath(Path.Combine(root, filePath));

            // Trailing separator prevents "C:\Proj" matching "C:\ProjEvil".
            var rootWithSep = root.EndsWith(Path.DirectorySeparatorChar.ToString())
                ? root
                : root + Path.DirectorySeparatorChar;

            var resolved = candidate;
            try
            {
                var info = new FileInfo(candidate);
                if (info.Exists)
                {
                    resolved = info.LinkTarget is { Length: > 0 }
                        ? Path.GetFullPath(Path.Combine(Path.GetDirectoryName(candidate)!, info.LinkTarget))
                        : candidate;
                }
                else
                {
                    var dir = Path.GetDirectoryName(candidate);
                    if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir))
                    {
                        var di = new DirectoryInfo(dir);
                        if (di.LinkTarget is { Length: > 0 })
                        {
                            resolved = Path.GetFullPath(
                                Path.Combine(di.FullName, di.LinkTarget, Path.GetFileName(candidate)));
                        }
                    }
                }
            }
            catch
            {
                resolved = candidate;
            }

            var inside = resolved.Equals(root, StringComparison.OrdinalIgnoreCase)
                         || resolved.StartsWith(rootWithSep, StringComparison.OrdinalIgnoreCase);

            if (!inside && !allowOutside)
            {
                error = $"Error: path '{filePath}' resolves outside the workspace '{root}'. Writes are sandboxed to the workspace. Set AllowWritesOutsideWorkspace to true in studio-settings.json if you really need to edit elsewhere.";
                return false;
            }

            fullPath = resolved;
            return true;
        }
        catch (Exception ex)
        {
            error = $"Error: could not resolve path '{filePath}' ({ex.Message}).";
            return false;
        }
    }

    /// <summary>
    /// Non-overlapping occurrence count. Used to detect ambiguous `edit_file` targets before
    /// writing, instead of letting String.Replace silently rewrite every hit.
    /// </summary>
    private static int CountOccurrences(string haystack, string needle)
    {
        if (string.IsNullOrEmpty(needle)) return 0;
        int count = 0;
        int index = 0;
        while ((index = haystack.IndexOf(needle, index, StringComparison.Ordinal)) >= 0)
        {
            count++;
            index += needle.Length;
        }
        return count;
    }

    private static string SliceDiagnosticOutput(string text, int headLines = 15, int tailLines = 35)
    {
        var lines = text.Split('\n');
        if (lines.Length <= headLines + tailLines + 5)
        {
            if (text.Length <= 4000) return text;
            return text.Substring(0, 1500) + $"\n\n[... {text.Length - 3000:N0} chars omitted for context efficiency ...]\n\n" + text.Substring(text.Length - 1500);
        }

        var head = string.Join("\n", lines.Take(headLines));
        var tail = string.Join("\n", lines.Skip(lines.Length - tailLines));
        int omitted = lines.Length - headLines - tailLines;
        return $"{head}\n\n[... {omitted} lines ({text.Length:N0} chars) omitted for context efficiency ...]\n\n{tail}";
    }

    private static bool IsIgnoredPath(string path)
    {
        var parts = path.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        // "monaco" is the vendored editor bundle: 103 minified files that would otherwise
        // dominate every grep_search and file_search result.
        return parts.Any(p => p is ".git" or "node_modules" or "bin" or "obj" or ".vs"
                                  or ".qwen" or ".qwenstudio" or "__pycache__" or "monaco"
                                  or ".next" or ".nuxt" or ".turbo" or "TestResults");
    }

    private void PostThinkingChunk(string chunk)
    {
        _postToUi(new
        {
            type = "qwenStream",
            raw = "",
            packet = new
            {
                type = "stream_event",
                @event = new
                {
                    type = "content_block_delta",
                    delta = new
                    {
                        type = "thinking_delta",
                        thinking = chunk
                    }
                }
            }
        });
    }

    private void PostContentChunk(string chunk)
    {
        _postToUi(new
        {
            type = "qwenStream",
            raw = "",
            packet = new
            {
                type = "stream_event",
                @event = new
                {
                    type = "content_block_delta",
                    delta = new
                    {
                        type = "text_delta",
                        text = chunk
                    }
                }
            }
        });
    }

    private void PostToolArgsChunk(string chunk)
    {
        _postToUi(new
        {
            type = "qwenStream",
            raw = "",
            packet = new
            {
                type = "stream_event",
                @event = new
                {
                    type = "content_block_delta",
                    delta = new
                    {
                        type = "input_json_delta",
                        partial_json = chunk
                    }
                }
            }
        });
    }

    // ---------------------------------------------------------------- diff review + checkpoints (roadmap #1)

    /// <summary>
    /// Starts a new checkpoint and copies the file's current bytes into it. Never throws: a
    /// checkpoint failure degrades Revert, it must never block or fail the agent's write.
    /// </summary>
    private (string ChangeId, PreImage PreImage) CapturePreImage(string workspace, string fullPath)
    {
        var changeId = CheckpointService.NewChangeId();
        if (!AutoCheckpoint) return (changeId, new PreImage(false, false, 0, null));
        try
        {
            return (changeId, CheckpointService.CaptureBeforeWrite(workspace, fullPath, changeId, "write"));
        }
        catch
        {
            return (changeId, new PreImage(false, false, 0, null));
        }
    }

    /// <summary>
    /// Records the completed mutation, pushes the diff to the Diff Review tray, and — in
    /// "review" mode — blocks the agent loop until the user Accepts or Reverts. Returns the
    /// tool-result text handed back to the model.
    /// </summary>
    private async Task<string> FinalizeAgentWriteAsync(
        string workspace, string fullPath, string changeId, PreImage pre,
        string tool, string summary, CancellationToken ct)
    {
        long bytesAfter = 0;
        try
        {
            if (File.Exists(fullPath)) bytesAfter = new FileInfo(fullPath).Length;
        }
        catch { }

        if (AutoCheckpoint)
        {
            CheckpointService.RecordChange(workspace, changeId, fullPath, pre, bytesAfter, tool);
            await PostDiffReviewAsync(workspace, changeId, fullPath, pre, bytesAfter, tool, ct).ConfigureAwait(false);
        }

        if (!AutoCheckpoint) return summary;

        if (!pre.Captured && pre.ExistedBefore)
        {
            return summary + " (No checkpoint: file is oversized, binary, or in an ignored folder — Revert unavailable.)";
        }

        return pre.ExistedBefore
            ? summary + $" [checkpoint {changeId} taken — Revert available in the Diff Review tray]"
            : summary + $" [new file, checkpoint {changeId} — Revert will delete it; see the Diff Review tray]";
    }

    /// <summary>
    /// Emits the diff payload to the UI and, when review mode is on, waits for the user's verdict.
    /// Revert restores the pre-image and returns true so the caller can tell the model its change
    /// was rolled back — the same contract Claude Code uses for rejected edits.
    /// </summary>
    private async Task PostDiffReviewAsync(
        string workspace, string changeId, string fullPath, PreImage pre,
        long bytesAfter, string tool, CancellationToken ct)
    {
        var relPath = CheckpointService.ToRelative(workspace, fullPath);
        var before = pre.ExistedBefore ? CheckpointService.ReadSnapshotText(workspace, changeId, ToEntry(pre, relPath, bytesAfter, tool)) : "";
        var after = ReadCurrentForDiff(fullPath);

        var requiresReview = string.Equals(DiffReviewMode, "review", StringComparison.OrdinalIgnoreCase);

        _postToUi(new
        {
            type = "diffReview",
            changeId,
            path = fullPath,
            relPath,
            name = Path.GetFileName(fullPath),
            tool,
            created = !pre.ExistedBefore,
            restorable = pre.Captured || !pre.ExistedBefore,
            bytesBefore = pre.Bytes,
            bytesAfter,
            createdAt = DateTime.Now.ToString("HH:mm:ss"),
            requiresReview,
            before,
            after,
            beforeAvailable = before != null
        });

        if (!requiresReview) return;

        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pendingApprovals[changeId] = tcs;

        try
        {
            // Bounded so a forgotten tray can never wedge the agent loop permanently.
            var completed = await Task.WhenAny(tcs.Task, Task.Delay(TimeSpan.FromMinutes(10), ct)).ConfigureAwait(false);

            if (completed != tcs.Task)
            {
                _pendingApprovals.TryRemove(changeId, out _);
                _postToUi(new { type = "diffReviewTimeout", changeId, relPath });
                return;
            }

            var accepted = await tcs.Task.ConfigureAwait(false);
            if (!accepted)
            {
                CheckpointService.TryRestoreFile(workspace, changeId, relPath, out var revertErr);
                _postToUi(new
                {
                    type = "diffReviewResolved",
                    changeId,
                    relPath,
                    action = "reverted",
                    message = string.IsNullOrEmpty(revertErr) ? null : revertErr
                });
            }
        }
        catch (OperationCanceledException)
        {
            _pendingApprovals.TryRemove(changeId, out _);
        }
    }

    private static CheckpointEntry ToEntry(PreImage pre, string relPath, long bytesAfter, string tool) =>
        new(relPath, pre.ExistedBefore, pre.Bytes, bytesAfter, tool, pre.SnapshotPath);

    private static string? ReadCurrentForDiff(string fullPath)
    {
        try
        {
            if (!File.Exists(fullPath)) return null;
            if (new FileInfo(fullPath).Length > CheckpointService.MaxSnapshotBytes) return null;
            return File.ReadAllText(fullPath, Encoding.UTF8);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>UI pressed Accept on a pending review. Returns false if the gate is no longer waiting.</summary>
    public bool ResolveDiffReview(string changeId, bool accept)
    {
        if (string.IsNullOrWhiteSpace(changeId)) return false;
        if (!_pendingApprovals.TryRemove(changeId, out var tcs)) return false;
        return tcs.TrySetResult(accept);
    }

    /// <summary>
    /// UI pressed Revert on an already-applied (auto-mode) change: restore the pre-image from disk.
    /// Returns (success, user-facing message).
    /// </summary>
    public static (bool Success, string Message) RevertCheckpoint(string workspace, string changeId, string? relPath)
    {
        if (string.IsNullOrWhiteSpace(workspace) || !Directory.Exists(workspace))
            return (false, "Workspace is not available.");

        if (!string.IsNullOrWhiteSpace(relPath))
        {
            var ok = CheckpointService.TryRestoreFile(workspace, changeId, relPath, out var err);
            return ok
                ? (true, $"Reverted {relPath} to its pre-write state.")
                : (false, err);
        }

        var (restored, failures) = CheckpointService.RestoreAll(workspace, changeId);
        if (restored == 0 && failures.Count == 0) return (false, $"Checkpoint {changeId} has no files to revert.");
        var msg = $"Reverted {restored} file(s) from checkpoint {changeId}.";
        if (failures.Count > 0) msg += " " + string.Join(" ", failures);
        return (true, msg);
    }

    /// <summary>UI pressed Accept permanently: drop the stored pre-image so it stops cluttering the tray.</summary>
    public static void AcceptCheckpoint(string workspace, string changeId)
    {
        if (string.IsNullOrWhiteSpace(workspace) || string.IsNullOrWhiteSpace(changeId)) return;
        try { CheckpointService.Discard(workspace, changeId); } catch { }
    }

    /// <summary>Lists recent checkpoints so the Diff Review tray can be rebuilt after a reload.</summary>
    public static List<object> ListCheckpoints(string workspace, int max = 25)
    {
        var list = new List<object>();
        try
        {
            var root = CheckpointService.CheckpointsRoot(workspace);
            if (!Directory.Exists(root)) return list;

            var dirs = new DirectoryInfo(root).GetDirectories()
                .Where(d => File.Exists(Path.Combine(d.FullName, "manifest.json")))
                .OrderByDescending(d => d.CreationTimeUtc)
                .Take(max);

            foreach (var dir in dirs)
            {
                var manifest = CheckpointService.LoadManifest(workspace, dir.Name);
                if (manifest == null || manifest.Entries.Count == 0) continue;
                list.Add(new
                {
                    changeId = manifest.ChangeId,
                    createdAt = manifest.CreatedAt.ToLocalTime().ToString("HH:mm:ss"),
                    files = manifest.Entries.Select(e => new
                    {
                        relPath = e.RelPath,
                        name = Path.GetFileName(e.RelPath),
                        created = !e.ExistedBefore,
                        restorable = e.ExistedBefore ? e.SnapshotName != null : true,
                        bytesBefore = e.BytesBefore,
                        bytesAfter = e.BytesAfter,
                        tool = e.Tool
                    }).ToList()
                });
            }
        }
        catch { }
        return list;
    }

    private void PostToolUseStart(string toolName, string id)
    {
        _postToUi(new
        {
            type = "qwenStream",
            raw = "",
            packet = new
            {
                type = "stream_event",
                @event = new
                {
                    type = "content_block_start",
                    content_block = new
                    {
                        type = "tool_use",
                        name = toolName,
                        id = id
                    }
                }
            }
        });
    }

    private void PostContentBlockStop()
    {
        _postToUi(new
        {
            type = "qwenStream",
            raw = "",
            packet = new
            {
                type = "stream_event",
                @event = new
                {
                    type = "content_block_stop"
                }
            }
        });
    }

    private void PostToolResult(string output, bool success)
    {
        _postToUi(new
        {
            type = "qwenStream",
            raw = "",
            packet = new
            {
                type = "user",
                message = new
                {
                    content = new[]
                    {
                        new
                        {
                            type = "tool_result",
                            is_error = !success,
                            content = output
                        }
                    }
                }
            }
        });
    }

    public void Dispose()
    {
        Stop();
        _httpClient.Dispose();
    }
}

public sealed record ToolCallItem(string Id, string Name, string Arguments, JsonNode? ExtraContent = null);
