# QwenStudio — Improvement Roadmap

Derived from a full self-evaluation of the codebase (~6,300 LOC, clean build, 0 errors).

**Verdict:** QwenStudio is a **~7/10 specialist** and a **~4/10 generalist**. As a *local-LLM agent
cockpit* it outperforms stock Cursor / Claude Code on unified-memory hardware, because those tools
assume cloud and QwenStudio assumes 128 GB. As a *product* it is roughly 15% of the way to Cursor —
the delta is almost entirely **trust infrastructure** (diffs, checkpoints, permissions) and **code
intelligence** (LSP, completion), not agent capability.

---

## Status Legend

| Marker | Meaning |
|---|---|
| ✅ | Done |
| 🟡 | Partially done |
| 🔲 | Open |

---

## The List (in ROI order)

| # | Item | Category | Status |
|---|---|---|:--:|
| 1 | **Diff review + auto-checkpoint** — snapshot workspace to `.qwenstudio/checkpoints/` before each `write_file`/`edit_file`; render Monaco `createDiffEditor` in the center pane with Accept / Revert. ~300 LOC unlocks the entire "trust it unattended" category. | Trust | ✅ |
| 2 | **Fix `edit_file` multi-replace** — count matches, error out if >1 unless `replace_all: true`. | Correctness | ✅ |
| 3 | **Make compaction engine-aware** — route `StartCompactionAsync` through `NativeAgentEngine` when `AgentEngine == "native"`. Currently shells out to the Qwen CLI unconditionally and fails if node is absent. | Bug | ✅ |
| 4 | **Read `usage` from the SSE stream** (`stream_options: {include_usage: true}`) — replaces the `chars/4` heuristic with truth, makes the pruning threshold honest, makes auto-compact work for cloud providers. | Correctness | ✅ |
| 5 | **Vendor Monaco into `wwwroot/`** — a local-first app must not depend on `cdnjs.cloudflare.com`; it silently degrades to a `<textarea>` offline. | Offline | ✅ |
| 6 | **Make `grep_search` actually regex** (or rename it) + add a per-file line cap. Documented as regex, implemented as `string.Contains`. | Correctness | ✅ |
| 7 | **Path allow-list** in `write_file` / `edit_file` — reject anything resolving outside the workspace unless explicitly flagged. | Safety | ✅ |
| 8 | **Multi-tab Monaco** + dirty-state guard against concurrent agent writes. | Editor | 🔲 |
| 9 | **Kill the silent `catch { }` blocks** (~20 across `MainForm`, `NativeAgentEngine`, `AstService`) — route them into the existing "CLI Diagnostics" console. | Robustness | 🔲 |
| 10 | **Replace `AstService` regex with Roslyn** (`Microsoft.CodeAnalysis.CSharp`) for `.cs`, tree-sitter for the rest. The current skeletons are wrong and the model navigates by a lying map. | Code Intel | 🔲 |
| 11 | **De-hardcode** `C:\Users\Bart\...` and `crash.log`. *(Smoke test + GitHub Actions CI still outstanding — see below.)* | Hygiene | 🟡 |
| 12 | **Workspace explorer as a true tree** — collapsible folders with chevrons and distinct folder / per-language file icons. | Editor | ✅ |

---

## Fix Notes

### #1 — Diff review + auto-checkpoint

**Backend — `CheckpointService.cs` (new).** Every `write_file` / `edit_file` is checkpointed before
it touches disk:

- Pre-image snapshotted to `.qwenstudio/checkpoints/<changeId>/files/` with a JSON manifest
  (relPath, existedBefore, bytesBefore/After, tool, snapshot slot).
- Multiple writes to the same file within one change merge into a single entry, so revert always
  lands on the **original** pre-image, never an intermediate state.
- Revert semantics: existing file → restored byte-for-byte; created file → deleted.
- Safety: manifest `relPath` is re-contained on restore (hand-edited `../../` traversal refused);
  binary files, files over `MaxSnapshotBytes`, and ignored paths (`bin/`, `obj/`, …) are never
  snapshotted — revert reports "not snapshotted" instead of corrupting.
- `Prune(keep: N)` caps checkpoint folders; `RestoreAll` reverts a whole change in one call.

**Engine — `NativeAgentEngine`.** `CapturePreImage` → `FinalizeAgentWriteAsync` →
`PostDiffReviewAsync` gates the agent loop on a `TaskCompletionSource` per change (10-minute
safety timeout, then the write is left on disk and the tray keeps its Revert button). `Stop()`
releases all pending gates so the loop unwinds instead of hanging. `ResolveDiffReview`,
`RevertCheckpoint`, `AcceptCheckpoint`, `ListCheckpoints` back the UI actions.

**Host — `MainForm`.** A `WebResourceRequested` filter serves `/diff-payload?change=&path=`
directly from the checkpoint folder (the virtual-host mapping can't reach `.qwenstudio/`), so the
WebView only fetches the two sides of a diff when the user opens one — no 10 MB of file text pushed
per write. `acceptDiff` / `revertDiff` web-message actions resolve the gate and update the tray.

**Frontend — `index.html`.** A collapsible Diff Review tray (badge count, per-file rows,
Accept-all / Revert-all) plus a center-pane Monaco `createDiffEditor` with a unified-diff
`<textarea>` fallback for oversized files. Handles `diffReview`, `diffReviewResolved`,
`diffReviewTimeout`, `diffReviewReleased`, `checkpointList`.

**Verified:** 23/23 in the `.smoketest/cpcheck` regression suite (capture, revert, merge,
traversal refusal, binary/oversize/ignored skips, RestoreAll, Prune); clean build; JS syntax and
UI-contract checks pass.

### #2 — `edit_file` silent multi-replace

**Was:** `fileContent.Replace(oldString, newString)` replaced *every* occurrence in the file.
A single ambiguous `old_string` (e.g. a repeated `}` -delimited block, a common `catch` clause)
would silently rewrite all of them.

**Now:** occurrences are counted first. A unique match is replaced; multiple matches return an
error instructing the model to widen `old_string` with surrounding context, or to pass the new
`replace_all: true` argument explicitly. This matches Claude Code's Edit semantics.

Applies to both matching tiers (exact, then CRLF/LF-normalised). `replace_all` also tolerates
models that emit `"true"` as a string rather than a JSON boolean.

### #3 — Compaction was CLI-only

**Was:** `StartCompactionAsync` always called `RunQwenPromptAsync`, which resolves the
`@qwen-code` npm runner. In Native Engine mode this either shelled out to a second agent runtime
with a *different* session, or failed outright with *"Could not find 'node.exe' or 'qwen.cmd'"*.

**Now:** `StartCompactionAsync` branches on `_settings.AgentEngine`. Native mode summarises the
live `_messageHistory` via `NativeAgentEngine.CompactSessionAsync`, writes
`PROJECT_SUMMARY.md` + a fresh `WORKSPACE_SKELETON.md`, truncates the in-memory history to
`[system, summary-user-message]`, and persists. The system prompt is rebuilt on the next turn so
the new summary is actually injected.

### #6 — `grep_search` was not regex

**Was:** description said "Fast regex or text search"; implementation was
`lines[i].Contains(query, OrdinalIgnoreCase)`. Searching `GetToolDefinitions|BuildSystemMessage`
returned *"No matches found"* while the literal string sat at `NativeAgentEngine.cs:570`.

**Now:** `RegexOptions.Compiled | IgnoreCase` with graceful fallback to literal substring search
when the query is not a valid regex. Added `max_results` argument (default 50), a per-file match
cap of 10 so one noisy file can't consume the whole budget, and a "results truncated" notice.

### #5 — Monaco vendored locally

`wwwroot/monaco/vs/` now holds the full monaco-editor 0.52.0 `min` bundle (103 files, 13.3 MB),
pulled via `npm pack` and copied in. `index.html` loads `monaco/vs/loader.js` and points
`require.config` at `monaco/vs`. The app no longer touches the network for its editor.

Also added the missing failure handling: `requirejs.onError`, a `try/catch` around editor
construction, and an 8-second watchdog all route to a new `enableFallbackEditor(reason)` which
swaps to the `<textarea>` and logs the reason. Previously a failed load left a blank centre pane
with no explanation.

### #7 — Write sandbox

New `TryResolveSafePath(workspace, filePath, allowOutside, out fullPath, out error)` in
`NativeAgentEngine`, applied to **`write_file`** and **`edit_file`**:

- Canonicalises via `Path.GetFullPath`, so `..\..\` traversal is resolved before the check.
- Compares against the workspace root **with a trailing separator**, so `C:\Proj` cannot be
  confused with `C:\ProjEvil`.
- Resolves **reparse points** (`FileInfo.LinkTarget` / `DirectoryInfo.LinkTarget`) so a symlink or
  junction planted inside the workspace cannot tunnel writes outside it.
- `MainForm.SaveFileToDisk` (the UI save path) got the same containment check.

Escape hatch: `AllowWritesOutsideWorkspace` in `studio-settings.json`, default **`false`**. The
engine holds no settings object, so `MainForm.RunNativePromptAsync` pushes the flag across before
each prompt.

> **Not covered:** `run_command` still executes arbitrary PowerShell, so the sandbox is a guard
> against hallucinated paths, not against a determined model. Real containment needs #1 (approval
> + diff review) or OS-level sandboxing.

### #11 — Hardcoded paths removed

- `Program.cs` crash dumps → `%LOCALAPPDATA%\QwenStudio\logs\crash.log` (was
  `C:\Projects\QwenStudio\crash.log`, which failed silently wherever that folder did not exist).
- New `MainForm.DefaultWorkspaceRoot` resolves `%USERPROFILE%\Projects` → `Documents` → temp, and
  replaces all five hardcoded `C:\Projects` sites.
- `StudioSettings.LastWorkspace` no longer defaults to `C:\Users\Bart\Projects\webcontacts`.
- `index.html`: workspace label starts as "No workspace selected"; the New Project parent input is
  now an empty field with a placeholder, and `submitNewProject` sends an empty parent for the host
  to resolve rather than hardcoding a path in JavaScript.

**Still open under #11:** smoke test + GitHub Actions CI.

### #4 — Authoritative token counts

The engine now sends `stream_options: { include_usage: true }` and parses the provider's `usage`
block from the final SSE chunk (which has an empty `choices` array, so parsing had to be moved
*above* the `delta == null` guard or the counts would never be read).

Exposed on `NativeAgentEngine`: `LastPromptTokens`, `LastCompletionTokens`, `LastTotalTokens`,
`LastCachedTokens`, `HasRealTokenUsage`, plus a `TokenUsageReported` event.

What that unlocked:

- **Pruning is honest.** `PruneMessageHistoryInMemory` uses the reported count when available and
  falls back to `chars/4` only for the first turn or providers that omit usage.
- **The lying clamp is gone.** `Math.Max(thresholdTokens, 75000)` silently overrode the user's
  configured `InFlightPruningThreshold` (default 40,000), making the UI setting decorative.
  Replaced by `ResolvePruningThreshold()`: live llama-server `n_ctx × 0.80` when known, otherwise
  the configured value, with an 8,000-token floor so a single turn always fits.
- The `read_file` prune exemption now scales as `threshold + 10,000` instead of a hardcoded 85,000.
- **Auto-compaction now works for cloud providers.** It previously depended on llama-server
  `/slots` telemetry, which does not exist for Groq/OpenRouter/Gemini. Native runs now check
  `LastPromptTokens >= AutoCompactThreshold` after each prompt.
- The telemetry bar prefers engine counts over slot counts for native sessions.
- Cached-token reporting gives a direct read on prompt-cache hit rate — the KV-cache design
  can now actually be measured.

**Resilience:** endpoints that reject `stream_options` with a 400 are remembered in
`_profilesRejectingStreamOptions` and retried without it, so a non-conforming provider degrades to
estimated counts rather than breaking the agent loop.

### #12 — Collapsible workspace explorer tree

**Backend (`BuildFileList`)**
- Directories and files are now emitted per level (all dirs, then all files, then descend). The
  previous version recursed *inside* the directory loop, so a folder's children appeared before the
  parent's own files — which reads wrong in a tree.
- Case-insensitive alphabetical ordering; shared `IgnoredDirectoryNames` set replaces two
  duplicated inline lists; caps raised from depth 5 / 500 items to depth 8 / 1500.
- `monaco` added to the ignore list — the vendored bundle's 103 files would otherwise flood the
  tree and crowd out real source. Same reasoning applied to the agent's own `grep_search` /
  `file_search` ignore list, which was returning mostly minified-editor noise.

**Frontend**
- True collapse/expand: `expandedDirs` set keyed on normalised relative path, persisted across
  re-renders. Top level auto-opens on first load.
- Rows are hidden when any ancestor folder is collapsed (ancestors derived from `relativePath`).
- Clicking a folder toggles it; clicking a file opens it.
- **Auto-reveal:** whatever is open in the editor gets its ancestor folders expanded, so files the
  agent writes into a collapsed folder are not lost.
- Expand-all / collapse-all buttons added to the Explorer header.
- Icons are now inline SVG instead of emoji: distinct closed/open folder glyphs, and per-language
  file icons (C#/csproj/sln, JS/JSX, TS/TSX, HTML, CSS/SCSS, JSON, Python, Markdown, config/XML/YAML,
  generic). Emoji rendering varies with font fallback; SVG is deterministic.

---

## Scorecard

| Dimension | /10 |
|---|:--:|
| Originality of thought | **9** |
| Fit-for-purpose (local LLM) | **8.5** |
| Agent loop correctness | 6 → **8** *(#2, #3, #4, #6)* |
| Safety & trust | 2 → **7** *(#7 sandbox; #1 diff review + auto-checkpoints)* |
| Code intelligence | **2** |
| Editor UX | 4 → **6** *(#5 offline Monaco, #12 tree explorer)* |
| Observability | 7 |
| Robustness / error handling | 4 |
| Engineering hygiene | 3 → **4** *(#11 paths; no tests/CI yet)* |
| Portability | 3 → **7** *(#5 offline, #11 de-hardcoded)* |

## Where QwenStudio is genuinely ahead

- **KV-cache-first design** — `cache_prompt: true`, and `reasoning_content` is deliberately
  *retained* for local llama-server and stripped for cloud, keeping the prefix hot across turns.
- **In-flight context proxy** (`InFlightContextProxy.cs`) — an `HttpListener` MITM on :8082→:8081
  that rewrites `chat/completions` bodies, giving third-party tools context pruning they don't support.
- **LLM Roulette** — cross-provider failover on 429/502/503/504/413 with provider-family dedup,
  preserving tool-call state mid-flight.
- **llama.cpp router slot management** — detects `status: unloaded` and auto-loads models via `/slots`.
- **Frozen system message + append-only history** — the correct pattern for prefix caching.

## Known defects not yet on the list

- `DispatchTurnAsync` leaks `HttpResponseMessage` on every failover path; only the final response
  is disposed.
- 25 s hard timeout on `SendAsync` triggers spurious roulette failover while a router is loading a
  large MoE into memory.
- `maxTurns = 50` with no user-visible budget or warning.
- API keys stored as plaintext JSON in `%APPDATA%`.
- `README.md` advertises a `LICENSE` file that does not exist.

---

## Verification log

### Session 2 — live re-test against the rebuilt, running binary

| Fix | Test | Result |
|---|---|---|
| #6 regex | `CompactSessionAsync\|SendCompactSummaryTurnAsync\|CountOccurrences\|StripOuterCodeFence` over `*.cs` | ✅ **9 matches** with `[N match(es) … — regex]` header. The identical query returned *"No matches found"* on the pre-fix build. |
| #6 max_results | `case "(read_file\|write_file\|…)"` with `max_results: 4` | ✅ truncates and emits the notice. |
| #2 ambiguous | `edit_file` with `old_string` matching 2 locations, `replace_all` omitted | ✅ **refused to write** — *"matches 2 locations … and was NOT replaced"*. |
| #2 escape hatch | same, `replace_all: true` | ✅ *"Successfully replaced all 2 occurrences"*. |
| #2 unique | `edit_file` on a unique `old_string` | ✅ *"Successfully replaced 1 occurrence"*; file diff confirmed only the target line changed. |
| build | `dotnet build` | ✅ 0 errors, 1 pre-existing `MSB3277` (WebView2 WPF unification). |

All tests used a throwaway fixture with **no-op replacements** so a broken guard could not corrupt
anything. Fixture removed after the run.

**Polish found during re-test:** `grep_search` reported the true collected count in its header but
quoted `max_results` in the truncation footer, and the cap was only checked per-file — so a single
file could overshoot the limit. The cap is now enforced inside the inner loop. *Requires a rebuild
and reload to take effect.*
