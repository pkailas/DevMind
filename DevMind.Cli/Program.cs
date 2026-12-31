// File: Program.cs  v1.4
// Copyright (c) iOnline Consulting LLC. All rights reserved.

using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace DevMind
{
    internal static class Program
    {
        // Turn clock: advances once per user turn at the boundary (TurnClock.BeginTurn),
        // never per agentic-loop iteration, and not again on an ask_caller answer (same turn).
        static TurnClock _turnClock = new();

        static async Task<int> Main(string[] args)
        {
            if (HasFlag(args, "--help") || HasFlag(args, "-h"))
            {
                PrintUsage();
                return 0;
            }

            // Load ~/.devmind.env before any env var reads.
            EnvFileLoader.Load();
            var options = CliOptions.FromArgs(args);
            // Lets LlmClient recognise a served model with no thinking off switch (Muse Glimmer).
            options.ModelProfileAliases = ModelProfiles.ConfiguredAliases();

            // Context file discovery: check working dir then git root.
            string devMindContext = LoadContextFile(options.WorkingDirectory);

            // Construct core objects
            var llmClient = new LlmClient(options);
            llmClient.Configure(options.EndpointUrl, options.ApiKey);

            var cts = new CancellationTokenSource();
            var host = new ConsoleAgenticHost(options.WorkingDirectory, () => cts.Cancel())
            {
                NearlineCache = llmClient.NearlineCache, // for the recall_cache tool
            };
            var callbacks = new ConsoleLoopCallbacks(llmClient);
            var state = new LoopState();
            var driver = new LoopDriver(llmClient, host, callbacks, options, state);

            // Ctrl+C cancels the current turn without terminating the process.
            Console.CancelKeyPress += (s, e) =>
            {
                e.Cancel = true;
                cts.Cancel();
            };

            // Build combined system prompt once for the session lifetime.
            string combinedSystemPrompt = BuildCombinedSystemPrompt(options, devMindContext);

            PrintBanner(options, devMindContext != null);

            // ── REPL ─────────────────────────────────────────────────────────────

            while (true)
            {
                Console.Write("\n> ");
                string input = Console.ReadLine();

                if (input == null) break; // EOF (piped input exhausted)
                if (input.Equals("exit", StringComparison.OrdinalIgnoreCase) ||
                    input.Equals("quit", StringComparison.OrdinalIgnoreCase))
                    break;
                if (string.IsNullOrWhiteSpace(input)) continue;

                // Refresh CTS after a cancelled turn so the session stays alive.
                if (cts.IsCancellationRequested)
                {
                    var old = cts;
                    cts = new CancellationTokenSource();
                    old.Dispose();
                }

                if (input.Equals("/restart", StringComparison.OrdinalIgnoreCase))
                {
                    state.ResetForUserTurn();
                    llmClient.ClearHistory();
                    host.ResetSession();
                    var old = cts;
                    cts = new CancellationTokenSource();
                    old.Dispose();
                    Console.WriteLine("[REPL] Session restarted.");
                    continue;
                }

                if (input.Equals("/context", StringComparison.OrdinalIgnoreCase))
                {
                    Console.WriteLine("[REPL] /context: not yet implemented in v1.");
                    continue;
                }

                // /resolve — resolve pending merge conflict
                if (input.StartsWith("/resolve", StringComparison.OrdinalIgnoreCase))
                {
                    string[] parts = input.Trim().Split((char[])null, StringSplitOptions.RemoveEmptyEntries);
                    if (parts.Length < 2)
                    {
                        Console.WriteLine("[MERGE] Usage: /resolve accept_proposed | accept_current | cancel");
                        continue;
                    }
                    string choice = parts[1].ToLowerInvariant();
                    // ResolvePendingConflict is a method on ConsoleAgenticHost wired below
                    var resolveResult = host.ResolvePendingConflict(choice);
                    if (resolveResult != null)
                        Console.WriteLine(resolveResult);
                    continue;
                }

                // Direct PATCH routing — equivalent to the extension's input.StartsWith("PATCH ") check.
                if (input.StartsWith("PATCH ", StringComparison.OrdinalIgnoreCase))
                {
                    await RunDirectPatchAsync(input, host, cts.Token);
                    continue;
                }

               await RunTurnAsync(input, options, llmClient, host, driver, state,
                    callbacks, () => BuildCombinedSystemPrompt(options, devMindContext), cts);
            }

            return 0;
        }

        // ── Agentic turn loop ─────────────────────────────────────────────────────

       static async Task RunTurnAsync(
            string userInput,
            CliOptions options,
            LlmClient llmClient,
            ConsoleAgenticHost host,
            LoopDriver driver,
            LoopState state,
            ConsoleLoopCallbacks callbacks,
            Func<string> buildSystemPrompt,
            CancellationTokenSource cts)
        {
            state.ResetForUserTurn();
            host.ResetTaskContext();

            // Turn clock: advance ONCE per user turn, at this boundary — NOT per iteration of
            // the agentic loop below (see TurnClock). Every re-trigger shares the turn, and an
            // answer to a pending ask_caller question resumes the SAME turn rather than
            // advancing a second time. A per-iteration increment ran the context-aging clock
            // ~an order of magnitude faster than dropAge was tuned for.
            if (_turnClock.BeginTurn())
                llmClient.IncrementTurn();

            var thinkFilter = new ThinkFilter();
            string currentPrompt = userInput;
            bool firstIteration = true;

            while (true)
            {
                if (cts.Token.IsCancellationRequested) return;

                host.CancellationToken = cts.Token;

                if (!firstIteration) thinkFilter.Reset();
                firstIteration = false;

                var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                var responseBuffer = new StringBuilder();
                bool timerStopped = false;
                bool suppressDisplay = false; // FILE: / END_FILE suppression
                string lineAccum = string.Empty;

                callbacks.StartThinkingTimer(state.AgenticDepth, options.AgenticLoopMaxDepth);

                // LlmClient swallows OperationCanceledException silently without calling
                // onComplete or onError. Without this registration, await tcs.Task below
                // would block forever after Ctrl+C.
                using var cancelReg = cts.Token.Register(() => tcs.TrySetCanceled(cts.Token));

                await llmClient.SendMessageAsync(
                    currentPrompt,
                    onToken: token =>
                    {
                        string visible = thinkFilter.Process(token, options.ShowLlmThinking,
                            out string thinkText);

                        if (!string.IsNullOrEmpty(thinkText))
                        {
                            if (!timerStopped) { callbacks.StopThinkingTimer(); timerStopped = true; }
                            Console.Write("\x1b[35m" + thinkText + "\x1b[0m");
                        }

                        if (string.IsNullOrEmpty(visible)) return;

                        if (!timerStopped) { callbacks.StopThinkingTimer(); timerStopped = true; }

                        responseBuffer.Append(visible);

                        // Check completed lines for FILE: / END_FILE at newline boundaries.
                        lineAccum += visible;
                        int nlIdx;
                        while ((nlIdx = lineAccum.IndexOf('\n')) >= 0)
                        {
                            string completedLine = lineAccum.Substring(0, nlIdx).TrimEnd('\r').TrimEnd();
                            lineAccum = lineAccum.Substring(nlIdx + 1);
                            if (completedLine.StartsWith("FILE: ", StringComparison.Ordinal) &&
                                completedLine.Length > 6)
                                suppressDisplay = true;
                            else if (completedLine.Equals("END_FILE", StringComparison.Ordinal))
                                suppressDisplay = false;
                        }

                        if (!suppressDisplay)
                            Console.Write(visible);
                    },
                    onComplete: () => tcs.TrySetResult(true),
                    onError: ex => tcs.TrySetException(ex),
                   deferCompression: state.ShellLoopPending,
                    combinedSystemPrompt: buildSystemPrompt(),
                    cancellationToken: cts.Token,
                    taskScratchpad: host.TaskScratchpad);

                try
                {
                    await tcs.Task;
                }
                catch (OperationCanceledException)
                {
                    if (!timerStopped) callbacks.StopThinkingTimer();
                    Console.WriteLine("\n[Stopped]");
                    return;
                }
                catch (Exception ex)
                {
                    if (!timerStopped) callbacks.StopThinkingTimer();
                    Console.Error.WriteLine($"\n[ERROR] {ex.Message}");
                    return;
                }
                finally
                {
                    if (!timerStopped) callbacks.StopThinkingTimer();
                }

                LoopIterationResult iter;
                try
                {
                    iter = await driver.ProcessIterationAsync(currentPrompt, responseBuffer.ToString(),
                        ResolveBuildCommand(options), cts.Token);
                }
                catch (OperationCanceledException)
                {
                    Console.WriteLine("[Stopped]");
                    return;
                }

                switch (iter.Kind)
                {
                    case LoopIterationKind.Terminal:
                    case LoopIterationKind.Cancelled:
                        // Record whether this turn stopped needing input (ask_caller). If so,
                        // the next user send is an ANSWER resuming this turn — it must not
                        // advance the turn clock a second time (see TurnClock).
                        _turnClock.EndTurn(iter.TerminalReason == "needs_input");
                        return;

                    case LoopIterationKind.ShouldReTrigger:
                        if (cts.Token.IsCancellationRequested) return;
                        // Never the input box. The fallback was unreachable (all three
                        // MakeShouldReTrigger sites in LoopDriver pass a synthetic prompt,
                        // SyntheticPrompts.Continue being the default) and would have been a
                        // bug if it ever fired: the CLI reads stdin for the NEXT turn, so
                        // taking it here would consume a prompt the user has not finished.
                        currentPrompt = iter.NextContextualMessage ?? SyntheticPrompts.Continue;
                        break;
                }
            }
        }

        // ── Direct PATCH routing (CLI equivalent of extension's input.StartsWith("PATCH ")) ──

        static async Task RunDirectPatchAsync(string patchInput, ConsoleAgenticHost host,
            CancellationToken ct)
        {
            IAgenticHost agenticHost = host;

            var (resolved, resolveFailure) = await agenticHost.ResolvePatchAsync(patchInput, fromToolCall: false);
            if (resolved == null)
            {
                Console.Error.WriteLine(string.IsNullOrEmpty(resolveFailure)
                    ? "[PATCH] Resolve failed — check file name and FIND/REPLACE syntax."
                    : $"[PATCH] Resolve failed: {resolveFailure}");
                return;
            }

            try
            {
                var approved = await agenticHost.ShowDiffPreviewAsync(
                    new List<PatchResolveResult> { resolved }, ct);

                if (approved.Contains(0))
                    await agenticHost.ApplyResolvedPatchAsync(resolved);
                else
                    Console.WriteLine("[PATCH] Skipped.");
            }
            catch (OperationCanceledException)
            {
                Console.WriteLine("\n[PATCH] Cancelled.");
            }
        }

        // ── System prompt assembly (mirrors extension's SendToLlm combinedSystemPrompt block) ──

        /// <summary>
        /// Build command for run_build: explicit --build-command / devmind.json override,
        /// else auto-detected from the working directory (cached per directory).
        /// </summary>
        static string ResolveBuildCommand(CliOptions options)
            => !string.IsNullOrWhiteSpace(options.BuildCommand)
                ? options.BuildCommand
                : BuildCommandResolver.Resolve(options.WorkingDirectory,
                    warn => Console.Error.WriteLine($"[BUILD] Warning: {warn}"));

       internal static string BuildCombinedSystemPrompt(CliOptions options, string devMindContext)
        {
            // projectNamespace is null in CLI context — no VS project loaded.
            string llmDirective = LoopHelpers.BuildToolUsePrompt(
                buildCommand: ResolveBuildCommand(options), projectNamespace: null,
                workingDirectory: options.WorkingDirectory);

            // Precedence: an explicit --system-prompt beats the authored global file
            // (%APPDATA%\devmind\system-prompt.md), which beats options.SystemPrompt (the
            // configured or built-in default). Absence of the file is normal. The explicit
            // prompt needs its own field because options.SystemPrompt is always populated,
            // so this site cannot otherwise tell a typed prompt from a default.
            // Resolved HERE, inside the builder, so both callers — the session-lifetime
            // build and the per-turn closure — follow the same rule, and so editing the
            // file in another editor takes effect on the next turn (hot-reload), exactly
            // as in the TUI and the headless agent.
            string basePrompt = SystemPromptFile.Resolve(
                options.ExplicitSystemPrompt, SystemPromptFile.Load(), options.SystemPrompt);

            string combined = $"{basePrompt}\n\n{llmDirective}";

            if (!string.IsNullOrEmpty(devMindContext))
               combined += $"\n\n--- Project Context (AGENTS.md) ---\n{devMindContext}\n---";

            // Best-effort memory index injection (same as extension)
            try
            {
                var memMgr = new MemoryManager(options.WorkingDirectory);
                string memoryIndex = memMgr.LoadIndex();
                if (!string.IsNullOrWhiteSpace(memoryIndex))
                    combined += $"\n\n--- Session Memory (MEMORY.md) ---\n{memoryIndex}\n---";
            }
            catch { }

            return combined;
        }

        // ── Context file discovery (replaces DTE solution-directory lookup) ──────

        static string LoadContextFile(string workingDir)
        {
            // Check working directory first, then walk up to git root.
            var searchDirs = new List<string> { workingDir };
            string gitRoot = FindGitRoot(workingDir);
            if (gitRoot != null &&
                !string.Equals(gitRoot, workingDir, StringComparison.OrdinalIgnoreCase))
                searchDirs.Add(gitRoot);

           foreach (string dir in searchDirs)
            {
                string path = Path.Combine(dir, "AGENTS.md");
                if (!File.Exists(path)) continue;

                try
                {
                    string content = File.ReadAllText(path);
                    Console.Error.WriteLine($"[CONTEXT] Loaded AGENTS.md from {dir}");
                    return content;
                }
                catch { }
            }

            return null;
        }

        // ── Helpers ───────────────────────────────────────────────────────────────

        static string FindGitRoot(string dir)
        {
            while (!string.IsNullOrEmpty(dir))
            {
                if (Directory.Exists(Path.Combine(dir, ".git"))) return dir;
                string parent = Path.GetDirectoryName(dir);
                if (parent == dir) break;
                dir = parent;
            }
            return null;
        }

        static bool HasFlag(string[] args, string flag)
            => Array.IndexOf(args, flag) >= 0;

        static void PrintBanner(CliOptions options, bool contextLoaded)
        {
            Console.WriteLine("DevMind CLI v1.0  |  iOnline Consulting LLC");
            Console.WriteLine($"Endpoint : {options.EndpointUrl}");
            Console.WriteLine($"Model    : {(string.IsNullOrEmpty(options.ModelName) ? "(server default)" : options.ModelName)}");
            Console.WriteLine($"Directory: {options.WorkingDirectory}");
            Console.WriteLine($"MaxDepth : {options.AgenticLoopMaxDepth}  |  Eviction: {options.ContextEviction}");
            if (!contextLoaded)
               Console.Error.WriteLine("[CONTEXT] No AGENTS.md found.");
            Console.WriteLine("Commands: /restart  exit  quit  |  Ctrl+C cancels current turn");
        }

        static void PrintUsage()
        {
            Console.WriteLine("DevMind CLI — local LLM coding assistant");
            Console.WriteLine();
            Console.WriteLine("Usage:");
            Console.WriteLine("  DevMind.Cli [options]");
            Console.WriteLine();
            Console.WriteLine("Options:");
            Console.WriteLine("  --endpoint <url>        LLM endpoint base URL (default: http://127.0.0.1:1234/v1)");
            Console.WriteLine("  --api-key <key>         Bearer token (default: lm-studio)");
            Console.WriteLine("  --model <name>          Model name (default: server default)");
            Console.WriteLine("  --dir <path>            Working directory for file operations (default: CWD)");
            Console.WriteLine("  --build-command <cmd>   Build command for run_build (default: auto-detect from working directory)");
            Console.WriteLine("  --max-depth <n>         Agentic loop max depth (default: 5)");
            Console.WriteLine("  --always-confirm        Pause for diff preview on all PATCH blocks");
            Console.WriteLine("  --context-size <n>      Override context window size (default: auto-detect)");
            Console.WriteLine("  --eviction <mode>       Context eviction: Off, Balanced, Aggressive (default: Balanced)");
            Console.WriteLine("  --server-type <type>    Server type: LlamaServer, LmStudio, Custom (default: LlamaServer)");
            Console.WriteLine("  --system-prompt <text>  Override system prompt (wins over system-prompt.md)");
            Console.WriteLine("  --timeout <minutes>     Request timeout in minutes (default: 10)");
            Console.WriteLine("  --debug                 Enable debug output");
            Console.WriteLine("  --thinking              Show <think> tokens");
            Console.WriteLine("  --brainwash             Enable micro-compact brainwash escalation");
            Console.WriteLine("  --no-budget             Suppress context budget display");
            Console.WriteLine("  --help, -h              Show this help");
            Console.WriteLine();
            Console.WriteLine("Config file:");
            Console.WriteLine("  Place devmind.json in the working directory to set persistent defaults.");
            Console.WriteLine("  Command-line args override devmind.json values.");
            Console.WriteLine();
            Console.WriteLine("REPL commands:");
            Console.WriteLine("  /restart    Clear conversation history and reset session");
            Console.WriteLine("  /context    (v1: not yet implemented)");
            Console.WriteLine("  exit / quit Exit");
            Console.WriteLine("  Ctrl+C      Cancel current LLM generation (session stays alive)");
            Console.WriteLine();
            Console.WriteLine("Direct PATCH:");
            Console.WriteLine("  Paste a PATCH block (starting with 'PATCH <filename>') to apply");
            Console.WriteLine("  directly with diff preview — no LLM round-trip needed.");
        }
    }
}
