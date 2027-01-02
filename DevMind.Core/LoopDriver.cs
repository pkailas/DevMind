// File: LoopDriver.cs  v1.2
// Copyright (c) iOnline Consulting LLC. All rights reserved.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace DevMind
{
    /// <summary>
    /// Drives one post-stream-complete iteration of the agentic pipeline:
    /// classify → execute → decide → signal.
    /// Owns no WPF state; signals the extension via <see cref="LoopIterationResult.Kind"/>
    /// for terminal UI cleanup and re-trigger orchestration.
    /// </summary>
    public sealed class LoopDriver
    {
        private readonly ILlmClient _llmClient;
        private readonly IAgenticHost _agenticHost;
        private readonly ILoopCallbacks _callbacks;
        private readonly ILlmOptions _options;
        private readonly LoopState _state;
        private readonly ITrainingLogger _trainingLogger;

        /// <summary>Headless stall-watchdog record (H-37), set per turn by HeadlessSession;
        /// ticked each time a tool block returns. Null for the TUI.</summary>
        public JobLiveness Liveness { get; set; }

        /// <summary>
        /// Executes the model's mcp__server__tool calls; handed to each iteration's
        /// AgenticExecutor. Null (the default) means no MCP client: an mcp__ call then returns
        /// an error to the model. Hosts set this to the same McpClientManager they give
        /// <see cref="LlmClient.McpClients"/>, so an advertised tool can also run.
        /// </summary>
        public IMcpToolInvoker McpTools { get; set; }

        /// <summary>
        /// Depth-cap auto-extension for a headless job that reaches the cap still converging,
        /// set per turn by HeadlessSession. Null (the default, and always for the TUI) means
        /// the cap is fixed: finish-up directive, then depth_cap, exactly as before.
        /// </summary>
        public DepthAutoExtender DepthExtender { get; set; }

        /// <summary>
        /// Appended to this iteration's "[AGENTIC] Iteration" transcript line — set by
        /// HeadlessSession for one ProcessIterationAsync call (H-71: " (thinking cut off)").
        /// Null (the default, and always for the TUI) leaves the line as it was.
        /// </summary>
        public string IterationLineNote { get; set; }

       // Same heuristic as the extension constant — gives slack for legitimate
        // progressive debugging cycles without masking genuine stuck loops.
        private const int ConsecutiveErrorAbortThreshold = 5;

        // ── Thrash guard thresholds ─────────────────────────────────────
        // Detects edit→build→SAME-error cycles that the consecutive-error counter
        // misses (the tools alternate: patch_file succeeds, run_build fails, so the
        // per-tool counter keeps resetting while the underlying error never changes).
        // At the nudge threshold the re-trigger prompt is replaced with a research
        // directive (LSP → library/memory → web); at the abort threshold the loop
        // stops with TerminalReason "thrashing".
        private const int ThrashNudgeThreshold = 3;
        private const int ThrashAbortThreshold = 5;

        // ── Layer 2: Narration-stall retry guard ──────────────────────────────
        //
        // When the model returns prose with no tool_calls but the content matches
        // a "claim signal" (language that asserts a tool-worthy action), re-issue
        // the same turn once with tool_choice forced to "required". This catches
        // mid-session stalls that Layer 1 (cold-start) cannot reach.
        //
        // Patterns ported from tools/narration_scan.py (validated against 68-stall scan).
        // Cap: ONE forced retry per STALL (H-52). Any iteration that makes a tool call
        // re-arms it (and the prose-finish re-prompt); a stall that still returns no
        // tool_call after both falls through to the terminal path.

        private const bool NARRATION_RETRY_ENABLED = true;

        // H-52: hard stop for a model that keeps narrating. The narration retry and the
        // prose-finish re-prompt each fire at most once per stall, so a stall already ends
        // within three no-tool-call responses; this cap states that bound explicitly so a
        // future third re-prompt cannot turn it into a loop.
        internal const int MaxConsecutiveNoToolCallResponses = 3;

       private static readonly Regex[] _narrationClaimPatterns =
        {
            // announced_action: "let me read/check/look/inspect/verify/find/search/
            //   grep/fix/update/edit/modify/change/add/create/remove/delete/rename/
            //   run/build/test"
            new Regex(
                @"\b(?:now\s+)?let me\s+" +
                @"(?:read|check|look|inspect|verify|find|search|grep|fix|update|" +
                @"edit|modify|change|add|create|remove|delete|rename|run|build|test)" +
                @"\b",
                RegexOptions.IgnoreCase | RegexOptions.Compiled),

            // build_test_claim: "build: N errors", "build succeeded/failed"
            new Regex(@"\bbuild:\s*\d+\s*(?:errors?|warnings?)\b",
                RegexOptions.IgnoreCase | RegexOptions.Compiled),

            // build_test_claim: "0 errors", "0 warnings"
            new Regex(@"\b0\s+(?:errors?|warnings?)\b",
                RegexOptions.IgnoreCase | RegexOptions.Compiled),

            // build_test_claim: "build succeeded/failed"
            new Regex(@"\bbuild\s+(?:succeeded|failed)\b",
                RegexOptions.IgnoreCase | RegexOptions.Compiled),

            // build_test_claim: "tests passed", "test passed"
            new Regex(@"\btests?\s+pass(?:ed)?\b",
                RegexOptions.IgnoreCase | RegexOptions.Compiled),

            // build_test_claim: "compiles cleanly"
            new Regex(@"\bcompiles?\s+cleanly\b",
                RegexOptions.IgnoreCase | RegexOptions.Compiled),

            // report_header: "## Fix", "## Root Cause", "## Changes", "## Summary"
            new Regex(
                @"^\s*#{1,6}\s+(?:fix|root cause|changes|summary)\b",
                RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.Multiline),

            // prose_tool_call: the model wrote the call out as TEXT instead of emitting it
            // on the tool-call channel, so the turn arrived with no tool calls at all. That
            // is the strongest narration claim there is — the model did not merely describe
            // an action, it wrote the exact call it meant to make.
            //
            // Matching it here routes the turn to the tool_choice=required retry, which asks
            // the SERVER for a structured call. Nothing reads, parses or executes the text.
            // Extracting the call from prose and running it was the alternative, and it is
            // the wrong trade: a missed recovery costs one iteration, while a misread one
            // executes something the model never asked for — and the shapes that would be
            // misread (a model quoting a call while explaining it, or a half-written call it
            // then talked itself out of) are exactly the shapes a text heuristic cannot tell
            // apart from the real thing. Without this pattern the turn instead fell to the
            // prose-finish re-prompt, which asks for task_done or ask_caller — the wrong
            // instruction for a model that was trying to call read_file, and one that ends
            // the run early.
            new Regex(@"<tool_call>|<function\s*=",
                RegexOptions.IgnoreCase | RegexOptions.Compiled),
        };

       public LoopDriver(
            ILlmClient llmClient,
            IAgenticHost agenticHost,
            ILoopCallbacks callbacks,
            ILlmOptions options,
            LoopState state,
            ITrainingLogger trainingLogger = null)
        {
            _llmClient      = llmClient;
            _agenticHost    = agenticHost;
            _callbacks      = callbacks;
            _options        = options;
            _state          = state;
            _trainingLogger = trainingLogger;
        }

        /// <summary>
        /// Returns the first matching claim-signal category from the narration patterns,
        /// or null if no pattern matched. Used to gate the Layer 2 retry.
        /// </summary>
        private static string MatchNarrationClaim(string text)
        {
            if (string.IsNullOrEmpty(text))
                return null;
            for (int i = 0; i < _narrationClaimPatterns.Length; i++)
            {
                if (_narrationClaimPatterns[i].IsMatch(text))
                    return _narrationClaimPatterns[i].ToString(); // pattern as identifier
            }
            return null;
        }

        /// <summary>Whether a view_image block names a file that sniffs as a video
        /// clip (header only, same checks as the executor's TryValidate) — the
        /// R1 gate that decides whether the video-capability wait is worth paying.</summary>
        private static bool ResponseBlockIsClip(ResponseBlock block, string workingDirectory)
        {
            if (string.IsNullOrWhiteSpace(block.FileName))
                return false;
            try
            {
                var res = FileReadTools.ResolvePath(block.FileName, workingDirectory);
                return res.Path != null && System.IO.File.Exists(res.Path)
                    && ImagePathScanner.TryValidate(FileReadTools.FileKey(res.Path), out DetectedImage image, out _)
                    && ImagePathScanner.IsVideo(image.MimeType);
            }
            catch
            {
                return false; // an unresolvable path is the executor's error to report
            }
        }

        /// <summary>
        /// Processes one iteration of the agentic pipeline for the given LLM response.
        /// Must be called on the main thread (VS Dispatcher / JoinableTaskFactory).
        /// </summary>
        /// <param name="userMessage">The user/contextual message that was sent for this iteration
        /// (the original input on iteration 1, the contextual re-trigger prompt thereafter).
        /// Recorded as <c>user_message</c> in the training log.</param>
        /// <param name="assistantResponse">Full LLM response (thinking-stripped, from responseBuffer).</param>
        /// <param name="buildCommand">Build command for this project, passed to ToolCallMapper.</param>
        /// <param name="ct">Token from the extension's CancellationTokenSource.</param>
        public async Task<LoopIterationResult> ProcessIterationAsync(
            string userMessage,
            string assistantResponse,
            string buildCommand,
            CancellationToken ct)
        {
            _callbacks.AppendNewLine();

            // ── Classify ──────────────────────────────────────────────────────────────

            ResponseOutcome outcome = ResponseOutcome.Empty();
            var lastToolCalls = _llmClient.LastToolCalls;

            if (_options.ShowDebugOutput)
                _agenticHost.AppendOutput($"[DIAG] LastToolCalls: {lastToolCalls?.Count ?? 0}\n", OutputColor.Dim);

            if (lastToolCalls != null && lastToolCalls.Count > 0)
            {
                var toolBlocks = ToolCallMapper.Map(lastToolCalls, buildCommand);

                if (_options.ShowDebugOutput)
                {
                    foreach (var tb in toolBlocks)
                        _agenticHost.AppendOutput(
                            $"[DIAG] Block: Type={tb.Type}, FileName={tb.FileName}, Command={tb.Command}, MemoryTopic={tb.MemoryTopic}\n",
                            OutputColor.Dim);
                }

                string prose = assistantResponse.TrimEnd('\r', '\n');
                if (!string.IsNullOrEmpty(prose))
                    toolBlocks.Insert(0, new ResponseBlock { Type = BlockType.Text, Content = prose });

                // The response's reasoning rides along (by reference — the executor reads only
                // its tail) for the approval dialog's "Why (thinking):" fallback: with thinking
                // on, the model rarely writes visible prose before a tool call. Same value the
                // training log records as reasoning_content.
                outcome = new ResponseOutcome(toolBlocks) { Reasoning = _llmClient.LastReasoning };


                if (_options.ShowDebugOutput)
                    _agenticHost.AppendOutput(
                        $"[DIAG] Tool use path: {lastToolCalls.Count} call(s) mapped to {toolBlocks.Count} block(s)\n",
                        OutputColor.Dim);
            }

            var executor = new AgenticExecutor(_agenticHost, _options);
            executor.SetCancellationToken(ct);
            executor.McpTools = McpTools;
            // A view_image clip needs the capability resolved first; the manual-size
            // path reads /props lazily, so wait (bounded, idempotent) before judging.
            // Only when this response actually asks to view a clip — a hanging
            // /props must not cost 5 s on every other iteration. The file is
            // resolved exactly as the executor resolves it, and the header is
            // sniffed the same way TryValidate sniffs it.
            if (_llmClient is LlmClient llmClient
                && outcome.Blocks.Any(b => b.Type == BlockType.ViewImage
                    && ResponseBlockIsClip(b, _agenticHost.GetWorkingDirectory())))
                await llmClient.WaitForVideoDetectionAsync(ct);
            executor.SupportsVideo = () => _llmClient.SupportsVideo;
            if (Liveness is { } liveness)
                executor.BlockExecuted = type => liveness.Tick($"tool call returned: {type}");
            int maxDepth = _options.AgenticLoopMaxDepth;

            if (_options.ShowDebugOutput)
                _agenticHost.AppendOutput(
                    $"[DIAG] Outcome: HasPatches={outcome.HasPatches}, HasShell={outcome.HasShellCommands}, " +
                    $"HasRead={outcome.HasReadRequests}, IsDone={outcome.IsDone}, IsReadOnly={outcome.IsReadOnly}\n",
                    OutputColor.Dim);

            // ── Execute & Decide ──────────────────────────────────────────────────────

            if (lastToolCalls != null && lastToolCalls.Count > 0)
            {
                // Tool use path: model called tools — execute them, then decide next step.
                // H-52: a tool call ends any stall, so the stall guards re-arm. They were
                // per-turn, and a delegated job is ONE turn: job-1974 used both on an early
                // stall, and its next narration-only reply 80 iterations later ended the job.
                _state.NarrationRetryUsed             = false;
                _state.PromptedForTaskDone            = false;
                _state.ConsecutiveNoToolCallResponses = 0;

                var action = new AgenticAction { Type = ActionType.ApplyAndBuild };
                ExecutionResult result = await executor.ExecuteAsync(action, outcome);

                LoopHelpers.InjectToolResultMessages(_llmClient, lastToolCalls, result, outcome.Blocks);

                // Update consecutive-error counter for stuck-loop detection.
                string primaryTool = lastToolCalls.Count > 0 ? lastToolCalls[0].Name : null;
                bool turnHadError  = result.Errors.Count > 0
                                     || (result.ShellExitCode.HasValue && result.ShellExitCode.Value != 0);
                if (primaryTool != null && turnHadError)
                {
                    if (primaryTool == _state.ConsecutiveErrorToolName)
                        _state.ConsecutiveErrorCount++;
                    else
                    {
                        _state.ConsecutiveErrorToolName = primaryTool;
                        _state.ConsecutiveErrorCount    = 1;
                    }
                }
                else
                {
                    _state.ConsecutiveErrorToolName = null;
                    _state.ConsecutiveErrorCount    = 0;
                }

                // Update thrash-guard signature: does THIS failure look like the LAST one?
                string sig = null;
                if (turnHadError)
                {
                    sig = NormalizeFailureSignature(
                        result.Errors.Count > 0 ? result.Errors[0] : result.ShellOutput);
                    if (sig != null)
                    {
                        if (sig == _state.LastFailureSignature)
                        {
                            _state.RepeatedFailureCount++;
                        }
                        else
                        {
                            _state.LastFailureSignature = sig;
                            _state.RepeatedFailureCount = 1;
                            _state.ResearchNudgeIssued  = false;
                        }
                    }
                }
                else if (result.ShellExitCode.HasValue && result.ShellExitCode.Value == 0)
                {
                    // A clean shell/build/test run resolves the failure. Read-only turns
                    // (research between failures) deliberately leave the counters alone.
                    _state.LastFailureSignature = null;
                    _state.RepeatedFailureCount = 0;
                    _state.ResearchNudgeIssued  = false;
                }

                // Convergence evidence for the depth-cap auto-extension (headless only).
                DepthExtender?.Tracker.Observe(
                    result.PatchesApplied + result.FilesCreated.Count + result.FilesAppended.Count
                        + result.FilesDeleted.Count + result.FilesRenamed.Count,
                    sig, result.ShellExitCode, result.LastShellCommand);

                // ask_caller — the model is blocked and needs the caller's answer.
                if (outcome.IsNeedsInput)
                {
                    _agenticHost.AppendOutput("[AGENTIC] Task paused — the agent needs input from the caller (ask_caller).\n", OutputColor.Normal);
                    _state.AgenticDepth = 0;
                    return MakeTerminal(userMessage, assistantResponse, outcome, result, lastToolCalls, "needs_input");
                }

                // Explicit DONE signal
                if (outcome.IsDone)
                {
                    _agenticHost.AppendOutput("[AGENTIC] Task complete.\n", OutputColor.Success);
                    _state.AgenticDepth = 0;
                    return MakeTerminal(userMessage, assistantResponse, outcome, result, lastToolCalls);
                }

                // No implicit DONE (H-20). A successful `dotnet run`/`dotnet exec` used to end
                // the turn when it was the first run of a pure-shell turn — meant for chat
                // models that never call task_done. It fired on research: job-1693 ran one
                // PowerShell script that wrote a probe Program.cs via Set-Content (invisible to
                // the mutation gate) and `dotnet run` it after ~20 read iterations, and the
                // job ended `done` with no answer and no work. A run is never evidence the task
                // is finished. The loop ends on task_done / ask_caller, the prose-finish
                // re-prompt, the depth cap, cancellation or the stop conditions below.

                // Consecutive-error abort — same tool failing without resolution
                if (_state.ConsecutiveErrorCount >= ConsecutiveErrorAbortThreshold)
                {
                    const int SnippetLen = 250;
                    string firstError  = result.Errors.Count > 0 ? result.Errors[0] : "(no error detail)";
                    string cmdLine     = result.LastShellCommand.Length > 0
                                         ? $"\nLast command: {result.LastShellCommand}" : "";
                    string outputSnip  = result.ShellOutput.Length > 0
                                         ? $"\nOutput:\n{result.ShellOutput.Substring(0, Math.Min(result.ShellOutput.Length, SnippetLen))}" : "";
                    _agenticHost.AppendOutput(
                        $"[AGENTIC] Aborted: '{_state.ConsecutiveErrorToolName}' failed {_state.ConsecutiveErrorCount} " +
                        $"consecutive times with no resolution.\n" +
                        $"Last error: {firstError}{cmdLine}{outputSnip}\n" +
                        // Name the pattern, not just "something failed". Five failures sharing
                        // ONE tool is the finding: it separates "this tool is being called
                        // wrongly" from "five unrelated things went wrong", and that is what
                        // decides whether the fix is the brief or the code.
                        $"Pattern: every one of those {_state.ConsecutiveErrorCount} failures was " +
                        $"'{_state.ConsecutiveErrorToolName}' — the tool is being called wrongly, " +
                        "not failing at random. Fix how it is called, or use a different tool.\n",
                        OutputColor.Error);
                    _state.ConsecutiveErrorToolName = null;
                    _state.ConsecutiveErrorCount    = 0;
                    _state.AgenticDepth = 0;
                    return MakeTerminal(userMessage, assistantResponse, outcome, result, lastToolCalls, "consecutive_errors");
                }

                // Thrash abort — same failure signature past the cap, research nudge spent.
                if (_state.RepeatedFailureCount >= ThrashAbortThreshold && _state.ResearchNudgeIssued)
                {
                    _agenticHost.AppendOutput(
                        $"[AGENTIC] Stopped: the same failure recurred {_state.RepeatedFailureCount} times, " +
                        "including after a research directive.\n" +
                        $"Failure: {_state.LastFailureSignature}\n" +
                        "The current approach is wrong — re-brief with more context or answer the agent's open questions.\n",
                        OutputColor.Error);
                    _state.AgenticDepth = 0;
                    return MakeTerminal(userMessage, assistantResponse, outcome, result, lastToolCalls, "thrashing");
                }

                // Depth cap
                if (maxDepth > 0 && _state.AgenticDepth >= maxDepth)
                {
                    if (result.ShellExitCode.HasValue && result.ShellExitCode != 0)
                    {
                        // The branch stays distinct from the clean stop below: "the build is
                        // broken" is the single most actionable thing the operator can be told
                        // here, and collapsing the two would lose it.
                        //
                        // What it must NOT do is offer to put the edits back. Nothing in the
                        // tree restores a file from a patch backup — no handler, no operator
                        // command — and this is the worst possible moment to imply otherwise:
                        // the loop has just walked away from a half-edited tree.
                        // The replacement states what is actually true, without assuming the
                        // working directory is a git repository (it often is not).
                        _agenticHost.AppendOutput($"[AGENTIC] Depth cap reached ({_state.AgenticDepth}) — build still failing.\n", OutputColor.Error);
                        _agenticHost.AppendOutput("The edits made this run are on disk and have not been reverted — the working tree is mid-change.\n", OutputColor.Dim);
                        _agenticHost.AppendOutput("Continue the task, or revert the changes yourself before re-running.\n", OutputColor.Dim);
                    }
                    else
                    {
                        _agenticHost.AppendOutput($"[AGENTIC] Depth cap reached ({_state.AgenticDepth}). Stopping.\n", OutputColor.Dim);
                    }
                    _state.AgenticDepth = 0;
                    return MakeTerminal(userMessage, assistantResponse, outcome, result, lastToolCalls, "depth_cap");
                }

                // ── Context-window guard ───────────────────────────────────────────────
                // Pause and ask before another round once the conversation fills the context
                // window past the limit (n_past / n_ctx ≥ limit%). Fires once per upward
                // crossing; re-arms after usage drops back below the limit (e.g. a compaction).
                int ctxLimitPct = _options.AgenticContextLimitPercent;
                if (ctxLimitPct > 0 && _llmClient.ServerContextSize > 0 && _llmClient.LastContextUsed > 0)
                {
                    int usedPct = (int)(_llmClient.LastContextUsed * 100L / _llmClient.ServerContextSize);
                    if (usedPct >= ctxLimitPct && _state.ContextGuardArmed)
                    {
                        bool cont = await _agenticHost.ConfirmContinueAsync(
                            $"Context window at {usedPct}% " +
                            $"({_llmClient.LastContextUsed:N0} / {_llmClient.ServerContextSize:N0} tokens), " +
                            $"past the {ctxLimitPct}% limit. Continue?");
                        if (!cont)
                        {
                            _agenticHost.AppendOutput(
                                $"[AGENTIC] Stopped at {usedPct}% context " +
                                $"({_llmClient.LastContextUsed:N0} / {_llmClient.ServerContextSize:N0}).\n",
                                OutputColor.Dim);
                            _state.AgenticDepth = 0;
                            return MakeTerminal(userMessage, assistantResponse, outcome, result, lastToolCalls);
                        }
                        _state.ContextGuardArmed = false; // don't nag until usage drops and climbs again
                    }
                    else if (usedPct < ctxLimitPct - 5)
                    {
                        _state.ContextGuardArmed = true; // headroom restored — re-arm
                    }
                }

                // Re-trigger: feed results back, let model decide next step
                _state.AgenticDepth++;

                // Depth-cap auto-extension (headless only): decided at the boundary that would
                // send the finish-up directive below, so an extended job is never told to stop.
                // On extension the cap moves and the == maxDepth branch below no longer matches.
                if (DepthExtender != null && maxDepth > 0 && _state.AgenticDepth == maxDepth)
                    maxDepth = DecideDepthExtension(maxDepth);

                {
                    int agCtx  = _llmClient.ServerContextSize > 0 ? _llmClient.ServerContextSize : _llmClient.MaxPromptTokens;
                    int agUsed = _llmClient.LastContextUsed > 0 ? _llmClient.LastContextUsed : _llmClient.EstimateHistoryTokens();
                    int agPct  = agCtx > 0 ? (int)(agUsed * 100.0 / agCtx) : 0;
                    string iterLabel = maxDepth > 0
                        ? $"Iteration {_state.AgenticDepth}/{maxDepth}"
                        : $"Iteration {_state.AgenticDepth}";
                    _agenticHost.AppendOutput($"[AGENTIC] {iterLabel} — {agUsed:N0} / {agCtx:N0} ({agPct}%){IterationLineNote}\n", OutputColor.Dim);
                }

                if (ct.IsCancellationRequested)
                {
                    _state.ShellLoopPending = false;
                    _state.AgenticDepth     = 0;
                    _agenticHost.AppendOutput("[AGENTIC] Cancelled.\n", OutputColor.Dim);
                    return LoopIterationResult.MakeCancelled(assistantResponse, outcome, result, lastToolCalls);
                }

                // Thrash nudge — replace the neutral re-trigger with a research directive
                // the first time a failure signature repeats to the nudge threshold.
                string nextMessage = SyntheticPrompts.Continue;
                if (_state.RepeatedFailureCount >= ThrashNudgeThreshold && !_state.ResearchNudgeIssued)
                {
                    _state.ResearchNudgeIssued = true;
                    _agenticHost.AppendOutput(
                        $"[AGENTIC] Thrash guard: same failure {_state.RepeatedFailureCount}x — injecting research directive.\n",
                        OutputColor.Dim);
                    nextMessage =
                        $"STOP. The SAME failure has now occurred {_state.RepeatedFailureCount} times in a row:\n" +
                        $"{_state.LastFailureSignature}\n" +
                        "Your current hypothesis is wrong — do not patch again yet. Research first, in this order, " +
                        "citing the evidence you gather: " +
                        "(1) LSP: hover / go_to_definition / find_references on the exact symbols named in the error — " +
                        "verify real signatures, return types, and overloads instead of guessing; " +
                        "(2) query_library and recall_memory / search_memory for repo conventions related to this error; " +
                        "(3) web_search the exact error text. " +
                        "Then state your NEW hypothesis and the evidence for it before your next patch. " +
                        "If research does not produce a new hypothesis, call ask_caller with specific questions " +
                        "instead of patching again.";
                }
                // Finish-up reserve — the message that starts the LAST iteration before the cap
                // tells the model to stop working and write the answer. Field evidence
                // (2026-09-02/03, jobs 1390/1395/1397/1399): four of six headless runs finished
                // the work with 1-3 iterations to spare and then spent them on a final build,
                // a re-read, or "let me update the scratchpad", so the cap fired with the real
                // summary unwritten and the caller received a status line as the answer.
                // AgenticDepth was incremented above, so == maxDepth means the request built
                // here starts iteration N/N — the last one before the cap check fires.
                else if (maxDepth > 0 && _state.AgenticDepth == maxDepth)
                {
                    _agenticHost.AppendOutput(
                        $"[AGENTIC] Finish-up reserve: iteration {_state.AgenticDepth} of {maxDepth} is the last — asking for the final summary.\n",
                        OutputColor.Dim);
                    nextMessage =
                        $"This is your LAST iteration before the {maxDepth}-iteration cap. Do not edit any file, " +
                        "run any command, or read anything further. Write your final answer now: what was done " +
                        "(files changed/created), what was verified (build/test results you actually observed), " +
                        "what is NOT done or NOT verified, and anything the caller must know. If the tool is " +
                        "available, deliver it via task_done; otherwise reply with the summary as plain text.";
                }

                // view_image hand-off: the images ride the re-trigger request built from
                // nextMessage — staged here, on the one path that sends another request, so an
                // iteration that ends the turn (task_done, ask_caller, a stop) leaves none behind
                // to leak into the next turn. Transient: the send after that one replaces them
                // with their placeholders, so each image is in exactly one request.
                foreach (var (dataUri, savedPath, page) in result.StagedImages)
                    _llmClient.StagePendingImage(dataUri, savedPath, transient: true, page: page);

                _state.ShellLoopPending = true;
                MaybeLogTurn(userMessage, assistantResponse, outcome, result, lastToolCalls);
                return LoopIterationResult.MakeShouldReTrigger(
                    assistantResponse, outcome, result, lastToolCalls,
                    nextMessage, shouldLog: true, isSyntheticPrompt: true);
            }
           else
            {
                // No-tool-calls path: model answered in prose or called task_done inline.
                if (outcome.IsDone)
                {
                    // Tagged, like the tool-call path above. Untagged it reached the TUI as
                    // prose, so a run that finished by calling task_done inline ended with a
                    // bare sentence where the other path ends with a marked event — two
                    // endings that are the same thing and did not look like it.
                    _agenticHost.AppendOutput("[AGENTIC] Task complete.\n", OutputColor.Success);
                }

                string trimmedResponse = assistantResponse?.Trim() ?? "";
                bool insideAgenticCycle = _state.AgenticDepth > 0 || _state.ShellLoopPending;
                // ">= 20" (was "> 40"): the re-prompt below is a terminal DECISION
                // (task_done vs ask_caller), so a SHORT question-only ending — e.g.
                // "Should I use SQL or ORM?" — must reach it too. A pure one-word
                // ack ("ok"/"done", < 20 chars) still terminates without re-prompting.
                bool prosePresent       = trimmedResponse.Length >= 20 && !outcome.HasAnyDirective && !outcome.IsDone;
                _state.ConsecutiveNoToolCallResponses++;
                bool stallCapReached    = _state.ConsecutiveNoToolCallResponses >= MaxConsecutiveNoToolCallResponses;

                // ── Layer 2: Narration-stall retry guard ─────────────────────────
                // When inside an agentic cycle, no tool calls were made, but the prose
                // matches a claim signal (e.g. "let me check the build" or "build: 0 errors"),
                // re-issue the turn once with tool_choice forced to "required".
                // This catches mid-session stalls that Layer 1 (cold-start) cannot reach.
                //
                // Gate: ONE retry per stall (re-armed by any tool call). If the retry also
                // returns no tool_call, fall through to the normal prose-finish / terminal path.
                if (NARRATION_RETRY_ENABLED && insideAgenticCycle && !_state.NarrationRetryUsed && !outcome.IsDone
                    && !stallCapReached)
                {
                    string claimSignal = MatchNarrationClaim(trimmedResponse);
                    if (claimSignal != null)
                    {
                        _state.NarrationRetryUsed = true;
                        _state.ShellLoopPending   = true;

                        if (_options.ShowDebugOutput)
                            _agenticHost.AppendOutput(
                                $"[DIAG] Narration stall detected (claim: {claimSignal}) — " +
                                $"retrying with tool_choice=required.\n", OutputColor.Dim);

                        return LoopIterationResult.MakeShouldReTrigger(
                            assistantResponse, outcome, null, null,
                            SyntheticPrompts.NarrationRetry, shouldLog: false,
                            forceToolChoiceRequired: true, isSyntheticPrompt: true);
                    }
                }

                if (insideAgenticCycle && prosePresent && !_state.PromptedForTaskDone && !stallCapReached)
                {
                    // One-shot re-prompt: the model ended in prose with no terminal tool
                    // call — the exact point where it must choose task_done (done) vs
                    // ask_caller (needs_input). The prompt presents both so a blocked run
                    // is not pushed to bury its questions in a task_done summary.
                    _state.PromptedForTaskDone = true;
                    _state.ShellLoopPending    = true;

                    if (_options.ShowDebugOutput)
                        _agenticHost.AppendOutput("[DIAG] Prose-finish detected — re-prompting for task_done or ask_caller.\n", OutputColor.Dim);

                    return LoopIterationResult.MakeShouldReTrigger(
                        assistantResponse, outcome, null, null,
                        SyntheticPrompts.ProseFinish, shouldLog: false, isSyntheticPrompt: true);
                }

                // Stop — question answered, already re-prompted once, or empty response
                _state.AgenticDepth = 0;
                if (_options.ShowDebugOutput)
                {
                    if (stallCapReached)
                        _agenticHost.AppendOutput(
                            $"[DIAG] {_state.ConsecutiveNoToolCallResponses} consecutive responses with no tool call — accepting prose-finish.\n",
                            OutputColor.Dim);
                    else if (_state.PromptedForTaskDone)
                        _agenticHost.AppendOutput(
                            "[DIAG] Tool use loop: re-prompt also produced no tool calls — accepting prose-finish.\n",
                            OutputColor.Dim);
                    else if (_state.NarrationRetryUsed)
                        _agenticHost.AppendOutput(
                            "[DIAG] Narration retry also produced no tool calls — accepting prose-finish.\n",
                            OutputColor.Dim);
                    else
                        _agenticHost.AppendOutput("[DIAG] Tool use loop: no tool calls — stopping.\n", OutputColor.Dim);
                }
                return MakeTerminal(userMessage, assistantResponse, outcome, null, null);
            }
        }

        // Asks the extender whether to raise the cap; returns the cap now in force and writes
        // the transcript line that says which way it went.
        private int DecideDepthExtension(int maxDepth)
        {
            int ctxLimitPct = _options.AgenticContextLimitPercent;
            int? usedPct = _llmClient.ServerContextSize > 0 && _llmClient.LastContextUsed > 0
                ? (int)(_llmClient.LastContextUsed * 100L / _llmClient.ServerContextSize)
                : null;

            DepthExtensionDecision decision = DepthExtender.Decide(
                _state.AgenticDepth, maxDepth, _state, usedPct, ctxLimitPct);
            if (decision.Extended)
            {
                _agenticHost.AppendOutput(
                    $"[AGENTIC] Depth cap reached ({maxDepth}) — still converging ({decision.Detail}); " +
                    $"extending to {decision.NewCap} (extension {DepthExtender.Count}/{DepthExtender.MaxExtensions}).\n",
                    OutputColor.Dim);
                return decision.NewCap;
            }

            _agenticHost.AppendOutput(
                $"[AGENTIC] Depth cap reached ({maxDepth}) — not extending: {decision.Detail}.\n",
                OutputColor.Dim);
            return maxDepth;
        }

        private LoopIterationResult MakeTerminal(
            string userMessage, string assistantResponse, ResponseOutcome outcome, ExecutionResult result, List<ToolCallResult> toolCalls,
            string terminalReason = null)
        {
            if (_options.ShowContextBudget)
            {
                int cbCtx  = _llmClient.ServerContextSize > 0 ? _llmClient.ServerContextSize : _llmClient.MaxPromptTokens;
                int cbUsed = _llmClient.LastContextUsed > 0 ? _llmClient.LastContextUsed : _llmClient.EstimateHistoryTokens();
                int cbPct  = cbCtx > 0 ? (int)(cbUsed * 100.0 / cbCtx) : 0;
                OutputColor cbColor = cbPct < 60 ? OutputColor.Dim
                                    : cbPct < 80 ? OutputColor.Normal
                                    : OutputColor.Error;
                _agenticHost.AppendOutput($"[CONTEXT] {cbUsed:N0} / {cbCtx:N0} ({cbPct}%)\n", cbColor);
            }
            _state.AgenticDepth = 0;
            // Terminal results always carry ShouldLogTurn == true (see LoopIterationResult.MakeTerminal).
            MaybeLogTurn(userMessage, assistantResponse, outcome, result, toolCalls);
            return LoopIterationResult.MakeTerminal(assistantResponse, outcome, result, toolCalls, terminalReason);
        }

        // ── Failure-signature vocabulary (H-82) ────────────────────────────────
        // The signature has to identify the FAILURE, not the tool output around it.

        /// <summary>The signature cap, unchanged from the original normaliser.</summary>
        private const int SignatureCap = 240;

        /// <summary>A real compiler/MSBuild diagnostic: "error CS0103: ...", "error MSB3026: ...".
        /// Preferred over a count line when the output holds both.</summary>
        private static readonly Regex DiagnosticLine = new Regex(
            @"\berror\s+[A-Za-z]{2,}\d+\s*:", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        /// <summary>A NON-zero count of errors/warnings/failures: "3 Error(s)", "Failed: 1",
        /// "2 errors". Its presence means the line reports something that went wrong.</summary>
        private static readonly Regex NonZeroCount = new Regex(
            @"\b[1-9]\d*\s*(?:errors?|warnings?|failures?)\b" +
            @"|(?:errors?|warnings?|failures?|failed)\s*[:=]?\s*\(?\s*[1-9]\d*\b",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        /// <summary>A ZERO-count summary: "Build succeeded.", "    0 Error(s)", "0 errors",
        /// "Failed: 0". Every counter on such a line is zero, so the line reports the ABSENCE
        /// of a failure — MSBuild prints one at the end of every successful build.</summary>
        private static readonly Regex ZeroCountSummary = new Regex(
            @"^\s*build succeeded\b" +
            @"|\b0\s*(?:errors?|warnings?|failures?|failed)\b" +
            @"|(?:errors?|warnings?|failures?|failed)\s*[:=]?\s*\(?\s*0\b",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        /// <summary>
        /// Reduces raw failure output to a comparable one-line signature: WHICH failure this is,
        /// not which tool printed it. In order —
        ///   (a) a test run with failing tests: the failing test names (sorted, joined), read by
        ///       the existing <see cref="TestRunOutcome"/> parser, so the same test(s) still
        ///       match and a different one does not;
        ///   (b) else the first REAL error line: one containing "error" that is not a zero-count
        ///       summary ("0 Error(s)", "Build succeeded.", "0 failed"), preferring an actual
        ///       "error CS0103:" / "error MSB3026:" diagnostic over a count line;
        ///   (c) else the first non-empty line, unchanged.
        /// Whitespace-collapsed and capped either way. Two iterations with the same signature are
        /// fighting the same failure, whatever tools they used to get there.
        ///
        /// H-82b: a join over the cap is signed as its first 200 characters plus a stable hash of
        /// the full join and the failure count, so two failing sets cannot collide past the cap;
        /// and a test run that FAILED but named no test is signed by the run's own failure lines,
        /// never by the surrounding build's summary noise.
        /// </summary>
        internal static string NormalizeFailureSignature(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return null;

            // (a) The failing test names ARE the failure. H-82 / job-37: a brief whose three
            // mutation checks ran "dotnet build; dotnet test" as ONE shell command, so
            // every run's output carried a SUCCESSFUL build's "    0 Error(s)" summary ahead of
            // its test failures. "First line containing 'error'" picked that summary out of all
            // three runs, three different failing tests looked like one repeated failure, and the
            // thrash guard's research nudge fired on a correct job (job-37 was nudged once and
            // completed; the abort at 5 was two more identical failures away).
            TestRunOutcome run = TestRunOutcome.Parse(raw);
            if (run != null && !run.Passed && run.FailedTests.Count > 0)
                return CapTestNames(string.Join(", ", run.FailedTests), run.FailedTests.Count);

            string[] lines = raw.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);

            // (b1) A real diagnostic beats a count line when the output has both.
            string line = null;
            foreach (string l in lines)
            {
                if (DiagnosticLine.IsMatch(l))
                {
                    line = l;
                    break;
                }
            }

            // (b2) ...else the first line that mentions an error and is not a zero count.
            if (line == null)
            {
                foreach (string l in lines)
                {
                    if (l.IndexOf("error", StringComparison.OrdinalIgnoreCase) >= 0
                        && !IsZeroCountSummary(l))
                    {
                        line = l;
                        break;
                    }
                }
            }

            // (c) Unchanged fallback.
            line = line ?? lines[0];

            // H-82b: a test run that FAILED but named no test (a wrap deeper than the parser's
            // look-ahead, or a shape it does not know) must not be signed by the surrounding
            // build's summary noise - "Build succeeded.", "0 Error(s)", "Time Elapsed ..." are
            // the job-37 collision one layer down: two different tests both sign the same
            // summary. Prefer the run's own "[xUnit.net ...]"/"Failed " lines, else its
            // failed-summary line with the duration stripped (the duration moves between runs;
            // the failure does not).
            if (run != null && !run.Passed && run.FailedTests.Count == 0 && IsSummaryNoise(line))
                return CapSignature(QuietFailedRunSignature(lines));

            return CapSignature(line);
        }

        /// <summary>True when the line is a zero-count summary rather than a failure: no non-zero
        /// counter anywhere on it, and a shape that reports zero ("Build succeeded.", "0 Error(s)",
        /// "Failed: 0"). A line counting something non-zero is never one of these.</summary>
        private static bool IsZeroCountSummary(string line)
        {
            if (NonZeroCount.IsMatch(line)) return false;
            return ZeroCountSummary.IsMatch(line);
        }

        /// <summary>Whitespace-collapse, trim and apply the cap — the tail the original
        /// normaliser ended with, now shared by all three signature rules.</summary>
        private static string CapSignature(string line)
        {
            line = Regex.Replace(line.Trim(), @"\s+", " ");
            return line.Length <= SignatureCap ? line : line.Substring(0, SignatureCap);
        }

        /// <summary>True when the line is build-summary noise rather than a failure: a zero-count
        /// summary ("Build succeeded.", "    0 Error(s)", "Failed: 0") or a timing line
        /// ("Time Elapsed 00:00:03.09").</summary>
        private static bool IsSummaryNoise(string line)
            => IsZeroCountSummary(line)
               || line.Contains("Time Elapsed", StringComparison.OrdinalIgnoreCase);

        /// <summary>The failed run's own summary line (H-82b) - the shapes <see cref="TestRunOutcome"/>
        /// gates a failing run on: the classic "Test Run Failed.", the xUnit/minimal
        /// "Failed!  - Failed: N, ...", or the MTP "Test run summary: Failed!".</summary>
        private static readonly Regex FailedRunSummary = new Regex(
            @"Test Run Failed\.|^\s*Failed!\s+-|Test run summary:\s*Failed!",
            RegexOptions.Compiled);

        /// <summary>H-82b: the signature for a test run that FAILED but named no test. The first
        /// xUnit v2 / classic-VSTest failure line (a wrap the parser could not reach, or a shape it
        /// does not know), signed by rule (a)'s identity, else the run's failed-summary line with
        /// its duration stripped - the duration moves between runs, the failure does not. A line is
        /// always found: a failed run matched the failed-summary pattern, which is what made it a
        /// failed run.</summary>
        private static string QuietFailedRunSignature(string[] lines)
        {
            // Branch 1 - the run's own failure lines, signed by rule (a)'s IDENTITY and not by the
            // line verbatim (review job-43). The verbatim line carried the elapsed-time prefix
            // ("[xUnit.net 00:00:01.00]") and the argument fragment the console happened to wrap
            // onto it, so the SAME deep-wrapped failure signed differently every run and the
            // thrash guard's ordinal compare never reached three for that shape. The identity is
            // the test name with the elapsed time, the argument list and the duration all cut
            // away, read through TestRunOutcome's own entry scan so this branch cannot drift from
            // the parser. The adapter's banner and progress lines and the restore noise printed
            // ahead of a test run are NOT failures: TestRunOutcome returns the empty identity for
            // anything that is not a single test-name-shaped token, so no second list of them is
            // kept here either.
            for (int i = 0; i < lines.Length; i++)
            {
                string t = lines[i].TrimStart();
                string identity =
                    t.StartsWith("[xUnit.net ", StringComparison.Ordinal)
                        ? TestRunOutcome.XUnitV2EntryIdentity(lines, i)
                    : t.StartsWith("Failed ", StringComparison.Ordinal)
                        ? TestRunOutcome.VsTestFailedLineIdentity(lines[i])
                        : null;
                if (!string.IsNullOrEmpty(identity)) return identity;
            }
            foreach (string l in lines)
            {
                if (FailedRunSummary.IsMatch(l))
                    return Regex.Replace(l, @",\s*Duration:\s*[^,\r\n]*?(?=\s+-|\s*$)", "");
            }
            return lines[0];
        }

        /// <summary>How much of an over-cap failing-name join the signature keeps (H-82b); the
        /// rest is represented by the hash and the failure count.</summary>
        private const int TestNamePrefixChars = 200;

        /// <summary>Rule (a)'s tail (H-82b): the sorted join of the failing names, capped. A join
        /// over <see cref="SignatureCap"/> is signed as its first <see cref="TestNamePrefixChars"/>
        /// characters plus a short stable hash of the FULL join and the failure count, so two
        /// different failing sets cannot collide past the cap while the same set still matches run
        /// after run. The hash is the first 8 hex characters of SHA-256 over the join's UTF-8 bytes
        /// - deterministic across processes and runs, unlike string.GetHashCode.</summary>
        private static string CapTestNames(string join, int count)
        {
            join = Regex.Replace(join.Trim(), @"\s+", " ");
            if (join.Length <= SignatureCap) return join;
            string hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(join)))
                               .Substring(0, 8).ToLowerInvariant();
            return join.Substring(0, TestNamePrefixChars) + " … (" + count +
                   (count == 1 ? " test" : " tests") + ", #" + hash + ")";
        }

        // ── Training-turn capture ─────────────────────────────────────────────────
        // Core owns both the WHEN (ShouldLogTurn — every terminal result and the
        // tool-use re-trigger) and the call. The host supplies the logger (config +
        // enablement) through the constructor; a null or disabled logger is a no-op.

        private void MaybeLogTurn(
            string userMessage, string assistantResponse, ResponseOutcome outcome,
            ExecutionResult result, List<ToolCallResult> toolCalls)
        {
            if (_trainingLogger == null || !_trainingLogger.Enabled)
                return;

            try
            {
                _trainingLogger.LogTurn(
                    BuildTurnData(userMessage, assistantResponse, outcome, result, toolCalls));
            }
            catch
            {
                // Logging must never break the agentic loop.
            }
        }

        private TrainingTurnData BuildTurnData(
            string userMessage, string assistantResponse, ResponseOutcome outcome,
            ExecutionResult result, List<ToolCallResult> toolCalls)
        {
            bool hasErrors = result?.Errors?.Count > 0
                || (result?.ShellExitCode.HasValue == true && result.ShellExitCode != 0);
            bool hasToolCalls = toolCalls?.Count > 0
                || (outcome?.Blocks?.Any(b => b.Type != BlockType.Text && b.Type != BlockType.Scratchpad) == true);

            int nCtx = _llmClient.ServerContextSize > 0 ? _llmClient.ServerContextSize : _llmClient.MaxPromptTokens;
            int nPast = _llmClient.LastContextUsed;
            int pct = nCtx > 0 ? (int)(nPast * 100.0 / nCtx) : 0;
            // Floor at 100ms: sub-millisecond timings on degenerate turns (1 cached
            // token) produced absurd rates — the corpus recorded 1,000,000 tok/s.
            // A turn too fast to time meaningfully reports 0, not a fiction.
            double tokPerSec = _llmClient.LastGeneratedMs >= 100
                ? _llmClient.LastGeneratedTokens * 1000.0 / _llmClient.LastGeneratedMs
                : 0;

            // The model's visible text is captured from LlmClient.LastAssistantText, NOT from the
            // responseBuffer the host passes in. That buffer is fed by the SAME onToken callback the
            // client uses to emit its own [CONTEXT]/[LLM]/[TOOL_USE] status lines, so chrome and model
            // prose are interleaved BY DESIGN and cannot be separated without a lossy strip. LastAssistantText
            // is built purely from content deltas — zero chrome — and is the same shape of per-turn state
            // every other field in this method already reads. Fall back to the raw param when null (pre-first
            // -response error paths). The user transcript is untouched — this is the logged field only.
            string loggedResponse = _llmClient.LastAssistantText ?? assistantResponse;

            return new TrainingTurnData
            {
                TurnNumber = _llmClient.CurrentTurn,
                SystemPrompt = _llmClient.SystemPromptContent,
                UserMessage = userMessage,
                AssistantResponse = loggedResponse,
                Reasoning = _llmClient.LastReasoning,
                ToolCalls = JsonlTrainingLogger.ExtractToolCalls(outcome?.Blocks),
                ToolResults = JsonlTrainingLogger.ExtractToolResults(result),
                SummaryContext = _llmClient.LastCompactionSummary,
                Metrics = new MetricsEntry
                {
                    NPast = nPast,
                    NCtx = nCtx,
                    PredictedTokens = _llmClient.LastGeneratedTokens,
                    PromptTokens = _llmClient.LastPromptTokens,
                    TokPerSec = Math.Round(tokPerSec, 1),
                    Iteration = _state.AgenticDepth,
                    ContextPercent = pct
                },
                Outcome = JsonlTrainingLogger.ClassifyOutcome(
                    outcome?.IsDone == true,
                    hasErrors,
                    outcome?.HasReadRequests == true,
                    outcome?.HasPatches == true,
                    outcome?.HasFileCreation == true,
                    outcome?.HasShellCommands == true,
                    hasToolCalls)
            };
        }
    }
}
