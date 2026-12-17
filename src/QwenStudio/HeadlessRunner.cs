using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace QwenStudio;

internal static class HeadlessRunner
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = false
    };

    public static int Run(string[] args)
    {
        string workspace = Environment.CurrentDirectory;
        string? prompt = null;
        string? promptFile = null;
        string endpoint = "http://127.0.0.1:8081/v1";
        string model = "qwen4-35b-a3b";
        string apiKey = "sk-local";
        string verify = "fast";
        string? eventsFile = null;
        bool resume = false;

        for (int i = 0; i < args.Length; i++)
        {
            string a = args[i];
            string? Next() => (i + 1 < args.Length) ? args[++i] : null;

            switch (a)
            {
                case "--headless":
                    break;
                case "--workspace":
                    workspace = Next() ?? workspace;
                    break;
                case "--prompt":
                    prompt = Next();
                    break;
                case "--prompt-file":
                    promptFile = Next();
                    break;
                case "--endpoint":
                    endpoint = Next() ?? endpoint;
                    break;
                case "--model":
                    model = Next() ?? model;
                    break;
                case "--api-key":
                    apiKey = Next() ?? apiKey;
                    break;
                case "--verify":
                    verify = (Next() ?? verify).ToLowerInvariant();
                    break;
                case "--events-file":
                    eventsFile = Next();
                    break;
                case "--resume":
                    resume = true;
                    break;
            }
        }

        if (!string.IsNullOrWhiteSpace(promptFile) && File.Exists(promptFile))
        {
            prompt = File.ReadAllText(promptFile, Encoding.UTF8);
        }

        if (string.IsNullOrWhiteSpace(prompt))
        {
            Console.Error.WriteLine("QwenStudio --headless requires --prompt or --prompt-file.");
            return 2;
        }

        workspace = Path.GetFullPath(workspace);
        Directory.CreateDirectory(workspace);

        string qwenDir = Path.Combine(workspace, ".qwen");
        Directory.CreateDirectory(qwenDir);
        eventsFile ??= Path.Combine(qwenDir, "headless-events.ndjson");
        Directory.CreateDirectory(Path.GetDirectoryName(eventsFile)!);

        // Fresh event log for this run
        File.WriteAllText(eventsFile, "", new UTF8Encoding(false));

        object writeLock = new();
        var textBuffer = new StringBuilder();
        int filesWritten = 0;
        int toolCalls = 0;
        bool hadError = false;
        string? lastError = null;

        void Emit(object payload)
        {
            string line = JsonSerializer.Serialize(payload, JsonOpts);
            lock (writeLock)
            {
                try
                {
                    File.AppendAllText(eventsFile, line + "\n", new UTF8Encoding(false));
                }
                catch { }
                try
                {
                    Console.Out.WriteLine(line);
                    Console.Out.Flush();
                }
                catch { }
            }
        }

        void FlushText()
        {
            string txt;
            lock (writeLock)
            {
                if (textBuffer.Length == 0) return;
                txt = textBuffer.ToString().Trim();
                textBuffer.Clear();
            }
            if (!string.IsNullOrEmpty(txt))
            {
                Emit(new { type = "message", text = txt, ts = DateTimeOffset.UtcNow.ToUnixTimeSeconds() });
            }
        }

        void OnEngineEvent(object ev)
        {
            try
            {
                var node = JsonSerializer.SerializeToNode(ev) as JsonObject;
                if (node == null) return;
                string? evType = node["type"]?.GetValue<string>();

                if (evType == "agentStarted")
                {
                    Emit(new
                    {
                        type = "started",
                        workspace,
                        model,
                        verify,
                        resume,
                        ts = DateTimeOffset.UtcNow.ToUnixTimeSeconds()
                    });
                }
                else if (evType == "fileChangedOnDisk")
                {
                    filesWritten++;
                    string fullPath = node["path"]?.GetValue<string>() ?? "";
                    string rel = fullPath;
                    try { rel = Path.GetRelativePath(workspace, fullPath).Replace('\\', '/'); } catch { }
                    Emit(new
                    {
                        type = "file",
                        path = rel,
                        count = filesWritten,
                        ts = DateTimeOffset.UtcNow.ToUnixTimeSeconds()
                    });
                }
                else if (evType == "agentError" || evType == "agentStopped")
                {
                    hadError = true;
                    lastError = node["message"]?.GetValue<string>() ?? "Unknown error";
                    FlushText();
                    Emit(new { type = "error", message = lastError, ts = DateTimeOffset.UtcNow.ToUnixTimeSeconds() });
                }
                else if (evType == "agentCompleted")
                {
                    FlushText();
                    Emit(new
                    {
                        type = "completed",
                        exitCode = node["exitCode"]?.GetValue<int>() ?? 0,
                        filesWritten,
                        toolCalls,
                        ts = DateTimeOffset.UtcNow.ToUnixTimeSeconds()
                    });
                }
                else if (evType == "qwenStream")
                {
                    var data = node["data"] as JsonObject;
                    var inner = data?["event"] as JsonObject;
                    string? innerType = inner?["type"]?.GetValue<string>();

                    if (innerType == "content_block_start")
                    {
                        var cb = inner?["content_block"] as JsonObject;
                        if (cb?["type"]?.GetValue<string>() == "tool_use")
                        {
                            FlushText();
                            toolCalls++;
                            string name = cb["name"]?.GetValue<string>() ?? "tool";
                            Emit(new
                            {
                                type = "tool",
                                name,
                                count = toolCalls,
                                ts = DateTimeOffset.UtcNow.ToUnixTimeSeconds()
                            });
                        }
                    }
                    else if (innerType == "content_block_delta")
                    {
                        var delta = inner?["delta"] as JsonObject;
                        string? dType = delta?["type"]?.GetValue<string>();
                        if (dType == "text_delta")
                        {
                            string chunk = delta?["text"]?.GetValue<string>() ?? "";
                            if (chunk.Length > 0)
                            {
                                lock (writeLock) { textBuffer.Append(chunk); }
                            }
                        }
                    }
                    else if (innerType == "content_block_stop")
                    {
                        FlushText();
                    }
                }
            }
            catch { }
        }

        try
        {
            var ast = new AstService();
            using var engine = new NativeAgentEngine(ast, OnEngineEvent);
            engine.AllowWritesOutsideWorkspace = false;
            engine.AutoCheckpoint = false;
            engine.DiffReviewMode = "off";

            if (resume)
            {
                engine.TryLoadSessionFromDisk(workspace);
            }

            var profile = new ProviderProfile
            {
                Id = "headless-local",
                Name = "Local Qwen",
                AuthType = "openai",
                BaseUrl = endpoint,
                ApiKey = apiKey,
                Model = model,
                IsLocal = IsLocalEndpoint(endpoint)
            };

            var settings = new StudioSettings
            {
                AgentEngine = "native",
                TestMode = verify is "none" or "fast" or "rigorous" ? verify : "fast",
                AllowWritesOutsideWorkspace = false,
                AutoCheckpoint = false,
                DiffReviewMode = "off",
                AutoCompact = true,
                InFlightPruningEnabled = true
            };

            engine.RunPromptAsync(workspace, prompt, profile, settings).GetAwaiter().GetResult();
            engine.SaveSessionToDisk(workspace);

            FlushText();
            Emit(new
            {
                type = "done",
                ok = !hadError,
                error = lastError,
                filesWritten,
                toolCalls,
                promptTokens = engine.LastPromptTokens,
                completionTokens = engine.LastCompletionTokens,
                ts = DateTimeOffset.UtcNow.ToUnixTimeSeconds()
            });

            return hadError ? 1 : 0;
        }
        catch (Exception ex)
        {
            Emit(new { type = "error", message = ex.Message, ts = DateTimeOffset.UtcNow.ToUnixTimeSeconds() });
            Emit(new { type = "done", ok = false, error = ex.Message, filesWritten, toolCalls, ts = DateTimeOffset.UtcNow.ToUnixTimeSeconds() });
            return 1;
        }
    }

    /// <summary>
    /// True when the endpoint points at loopback or a private LAN address (e.g. the RTX 5090
    /// worker at 192.168.0.17). LAN llama-servers are local infrastructure and get the
    /// generous 180s first-request budget instead of the 25s cloud-API timeout.
    /// </summary>
    private static bool IsLocalEndpoint(string url)
    {
        if (url.Contains("127.0.0.1", StringComparison.OrdinalIgnoreCase) ||
            url.Contains("localhost", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            var host = uri.Host;
            if (host.StartsWith("192.168.", StringComparison.OrdinalIgnoreCase) ||
                host.StartsWith("10.", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
            // 172.16.0.0/12 private range
            var parts = host.Split('.');
            if (host.StartsWith("172.", StringComparison.OrdinalIgnoreCase) &&
                parts.Length >= 2 &&
                int.TryParse(parts[1], out var second) &&
                second >= 16 && second <= 31)
            {
                return true;
            }
        }

        return false;
    }
}
