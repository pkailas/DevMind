// File: SlashCommand.cs  v1.6
// Copyright (c) iOnline Consulting LLC. All rights reserved.
//
// Slash-command registry and dispatcher for DevMind.TUI.
// Ported from DevMindShell's commands/registry.ts + commands/builtins.ts.
//
// Architecture:
//   * Commands are intercepted at the input boundary (before the agentic
//     turn runs) so a slash command never burns model tokens.
//   * The registry is a Dictionary<name, RegisteredCommand>. Adding a
//     command is one RegisterCommand call — no dispatcher edits.
//   * Handlers receive a CommandContext with mutator callbacks for the
//     pieces of runtime state they need. Direct state access from
//     handlers would couple them to Program's internals.
//   * CommandResult carries a message string + an isError flag. The
//     dispatcher does no rendering — that's Program's job.
//   * Errors in handlers are caught and converted to error CommandResults
//     so a buggy handler doesn't crash the TUI.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

namespace DevMind
{
    /// <summary>
    /// Result of executing a slash command.
    /// </summary>
    public sealed class CommandResult
    {
        public string Message { get; set; } = string.Empty;
        public bool IsError { get; set; }
    }

   /// <summary>
    /// Context passed to command handlers. Provides callbacks into the
    /// TUI's runtime state without exposing internal types directly.
    /// </summary>
    public sealed class CommandContext
    {
        /// <summary>Current agentic loop max depth setting.</summary>
        public int DepthCap { get; set; }

        /// <summary>Whether thinking (reasoning) display is currently enabled.</summary>
        public bool ThinkingEnabled { get; set; }

        /// <summary>The current system prompt text.</summary>
        public string SystemPrompt { get; set; } = string.Empty;

       /// <summary>Called to reset the conversation (clear history, reset state).</summary>
        public Action ResetConversation { get; set; }

        /// <summary>Called to set the depth cap.</summary>
        public Action<int> SetDepthCap { get; set; }

        /// <summary>The approval mode currently in force.</summary>
        public ApprovalMode ApprovalMode { get; set; }

        /// <summary>
        /// Called to change the approval mode. Wired to the same helper the Shift+Tab
        /// binding uses, so the command and the key cannot diverge.
        /// </summary>
        public Action<ApprovalMode> SetApprovalMode { get; set; }

        /// <summary>Current context-window utilization limit, percent (0 = off).</summary>
        public int ContextLimitPercent { get; set; }

        /// <summary>Called to set the context-window limit percent (0 disables).</summary>
        public Action<int> SetContextLimitPercent { get; set; }

        /// <summary>Transcript line cap for tool output (0 = uncapped).</summary>
        public int OutputLineCap { get; set; }

        /// <summary>Called to set the tool-output line cap and persist it.</summary>
        public Action<int> SetOutputLineCap { get; set; }

        /// <summary>
        /// Appends what the transcript hid — the last collapsed thought or capped tool
        /// output — and reports what it found. Null in a host that has no transcript.
        /// </summary>
        public Func<string, ExpandResult> Expand { get; set; }

        /// <summary>Called to toggle thinking mode.</summary>
        public Action<bool> SetThinking { get; set; }

        // -- History (session persistence) --------------------------------------

        /// <summary>History store for session management commands. Null when history is disabled.</summary>
        public IHistoryStore HistoryStore { get; set; }

        /// <summary>Current session ID (for /title, /resume).</summary>
        public string SessionId { get; set; } = "";

        /// <summary>Machine name for history queries.</summary>
        public string MachineName { get; set; } = "";

        /// <summary>
        /// True while an agentic turn (or a long host operation like /digest) is running.
        /// /rewind refuses mid-turn — forking the session out from under a live loop would
        /// split its saves across two session ids.
        /// </summary>
        public bool IsTurnRunning { get; set; }

        /// <summary>
        /// Put text into the input box WITHOUT sending it, caret at the end. Used by /rewind
        /// to hand back the prompt the fork is about to redo. Null in a host with no input box.
        /// </summary>
        public Action<string> SetInputBoxText { get; set; }

        /// <summary>
        /// Make the running host use the given session id for turns from now on. Must be the
        /// host's single adoption point — the id is cached by consumers, so a late switch
        /// would fork the live session across two ids (the same hazard SessionId.Adopt guards
        /// at launch). Null in a host that cannot switch sessions.
        /// </summary>
        public Action<string> AdoptSessionId { get; set; }

        /// <summary>
        /// Run an action on the UI thread; the Task completes once it has run. Handlers that
        /// touch terminal views or UI state (the input box, the transcript, the session reset)
        /// after an await MUST route through this: Terminal.Gui's plain SynchronizationContext
        /// resumes the handler on a pool thread, and views are not thread-checked, so an
        /// off-thread touch silently races the main loop. Awaitable so ordered effects stay
        /// ordered (the reset must finish before the fork's id is adopted and its rows load).
        /// Program.cs wires it to TuiTurnTeardown.RunOnUiAsync. Null in a host with no UI
        /// thread (tests run the action inline instead, and assert the effect only happens
        /// through this seam).
        /// </summary>
        public Func<Action, Task> RunOnUiThread { get; set; }

       /// <summary>Prepend messages into the conversation history (for /resume).</summary>
        public Action<string[], string[]> PrependMessages { get; set; }

        /// <summary>
        /// Draw those same messages into the transcript. Separate from
        /// <see cref="PrependMessages"/> because they answer to different people — one tells
        /// the model what happened, the other tells the operator — but they are always given
        /// the same pairs, so the screen cannot disagree with the context behind it. Null in a
        /// host with no transcript.
        /// </summary>
        public Action<string[], string[]> ReplayTranscript { get; set; }

       /// <summary>Set to true by /t to enable one-shot thinking for the next turn only.</summary>
        public bool OneShotThinking { get; set; }

        // -- Behavioral rules -----------------------------------------------------

        /// <summary>Current behavioral rules text (from TuiConfig).</summary>
        public string BehavioralRules { get; set; } = "";

        /// <summary>Called to set behavioral rules and persist them.</summary>
        public Action<string> SetBehavioralRules { get; set; }

       /// <summary>Called to rebuild the system prompt after rules change.</summary>
        public Func<string> RebuildSystemPrompt { get; set; }

        /// <summary>
        /// The saved prompt profile (/prompt &lt;name&gt;) selected for this session, or null
        /// for none. Read live so the /prompt listing can mark the active entry.
        /// </summary>
        public string ActivePromptProfile { get; set; }

        /// <summary>
        /// Switch the session's system prompt to a saved profile (null clears it back to
        /// the default chain). Session state only — the setter writes TuiOptions, never
        /// devmind.json, and touches no conversation history.
        /// </summary>
        public Action<string> SetActivePromptProfile { get; set; }

        // -- Working directory ----------------------------------------------------

        /// <summary>Current working directory.</summary>
        public string WorkingDirectory { get; set; } = "";

        /// <summary>Called to change the working directory and reload context.</summary>
        public Action<string> SetWorkingDirectory { get; set; }

        /// <summary>Opens an interactive directory-only picker starting at the given path and
        /// returns the chosen directory, or null if the user cancelled (or no picker is wired).</summary>
        public Func<string, string> BrowseForDirectory { get; set; }

        // -- Training log ---------------------------------------------------------

        /// <summary>Whether training-turn capture is currently enabled.</summary>
        public bool TrainingLogEnabled { get; set; }

        /// <summary>The folder training logs actually land in (resolved, never blank).</summary>
        public string TrainingLogFolder { get; set; } = "";

        /// <summary>Last-write time (UTC) of the newest training log file, or null if none yet.</summary>
        public DateTime? TrainingLogLastWriteUtc { get; set; }

        /// <summary>Enable/disable capture live and persist the choice to config.</summary>
        public Action<bool> SetTrainingLogEnabled { get; set; }

        /// <summary>Retarget the log folder live and persist it to config.</summary>
        public Action<string> SetTrainingLogFolder { get; set; }

        // -- Merge conflict resolution --------------------------------------------

        /// <summary>Resolve a pending three-way-merge conflict
        /// (accept_proposed|accept_current|cancel). Returns a status message.
        /// Null when no conflict machinery is wired into the host.</summary>
        public Func<string, string> ResolveConflict { get; set; }

        // -- Debugging (DAP / netcoredbg) -----------------------------------------

        /// <summary>Run a /debug subcommand (args after "/debug"). Returns an
        /// immediate status line; breakpoint hits and debuggee output stream
        /// asynchronously through AppendOutput. Null when no host wires it.</summary>
        public Func<string[], Task<string>> DebugCommand { get; set; }

        // -- UI: clear screen (/cls) ----------------------------------------------

        /// <summary>Clear the output view only — no effect on conversation, context,
        /// or session state. Null when no host wires it.</summary>
        public Action ClearScreen { get; set; }

        // -- Nearline cache (/cache) ----------------------------------------------

        /// <summary>The LLM's nearline cache (trimmed tool results), for the /cache command.
        /// Null when no host wires it.</summary>
        public NearlineCache NearlineCache { get; set; }

        /// <summary>The session's external MCP servers, for /mcp. Null when none are configured.</summary>
        public IMcpClientManager McpClients { get; set; }

        // -- Memory checkpoints (/rewind part 2a) -----------------------------------

        /// <summary>Root of the per-session memory checkpoints (%LOCALAPPDATA%\devmind\checkpoints
        /// in production, an injected temp dir in tests). Null disables /rewind's memory
        /// restore — the conversation fork still happens, and the message says memory was
        /// left unchanged.</summary>
        public string MemoryCheckpointRoot { get; set; }

        /// <summary>The repo root holding the memory set (MEMORY.md + .devmind/memory) — the
        /// working directory the MemoryManager reads and writes. Null disables /rewind's
        /// memory restore.</summary>
        public string MemoryRoot { get; set; }

        // -- File checkpoints (/rewind part 2b) -----------------------------------

        /// <summary>
        /// Where <see cref="FileRestorePlan"/> lives. The host builds a NEW context per
        /// slash command, so the plan /rewind N stages must outlive that context: the TUI
        /// passes ONE slot for the whole session into every context. Defaults to a fresh
        /// slot, so a context built without one behaves as a self-contained unit.
        /// </summary>
        public FileRestorePlanSlot FileRestorePlanSlot { get; init; } = new FileRestorePlanSlot();

        /// <summary>
        /// The pending file-restore plan from the last /rewind N: which repo, which
        /// checkpoint commit, and which paths to restore. Set by /rewind N (after the
        /// conversation fork and memory restore), consumed and cleared by /rewind files.
        /// Null when no /rewind N has run in this process, or when /rewind files
        /// already applied it. The plan is process-state only — a /rewind in a new
        /// process has no pending plan and says so. Reads and writes go through
        /// <see cref="FileRestorePlanSlot"/>.
        /// </summary>
        public PendingFileRestorePlan FileRestorePlan
        {
            get => FileRestorePlanSlot.Plan;
            set => FileRestorePlanSlot.Plan = value;
        }

        // -- Multimodal (/image) ----------------------------------------------------

        /// <summary>Stages an image data URI on the LLM client so the next user message is
        /// sent as multimodal content (text + image). Null when no host wires it or the
        /// endpoint has no vision support. Arguments: (dataUri, label) — the label names the
        /// host's saved copy of the image (the file name, or "&lt;pdf name&gt; p&lt;N&gt;").</summary>
        public Action<string, string> StagePendingImage { get; set; }

        /// <summary>Stages a video clip like <see cref="StagePendingImage"/>, but with the
        /// clip's ORIGINAL path as its recorded path: clips are never copied to the
        /// session image folder. (dataUri, fullPath). Null falls back to
        /// <see cref="StagePendingImage"/> with the full path as the label.</summary>
        public Action<string, string> StagePendingVideo { get; set; }

        /// <summary>Whether the model server can read video (LlmClient.SupportsVideo).
        /// Null = unknown, stage and let the send decide after detection.</summary>
        public Func<bool> SupportsVideo { get; set; }

        /// <summary>Waits for startup video-capability detection before a clip is
        /// judged (LlmClient.WaitForVideoDetectionAsync). Null = decide on the
        /// current SupportsVideo value.</summary>
        public Func<Task> WaitForVideoDetection { get; set; }

        /// <summary>Stages a rendered PDF page like <see cref="StagePendingImage"/>, also recording
        /// its source: (dataUri, label, pdfPath, page). Null falls back to
        /// <see cref="StagePendingImage"/> (no source recorded).</summary>
        public Action<string, string, string, int> StagePdfPage { get; set; }

        /// <summary>Estimated prompt tokens free for the next message, given N images that will
        /// join it but are not staged yet (<c>LlmClient.EstimateFreeContextTokens</c>, no pending
        /// text). /image refuses a PDF page range that does not fit. Null, or a null result,
        /// means unknown and the fit check is skipped.</summary>
        public Func<int, int?> FreeContextTokens { get; set; }

        // -- Context window size (/prompt) --------------------------------------

        /// <summary>Current RAW context window in tokens — <c>LlmClient.EffectiveContextWindow</c>:
        /// the server-reported n_ctx once detection has run, else the local fallback. The
        /// system-prompt size warning uses the same accessor, so /prompt and the warning always
        /// report the same percentage for the same prompt. 0 only if a non-positive manual
        /// context size was configured; the handler falls back to "window not yet determined".</summary>
        public int ContextWindowSize { get; set; }
    }

    /// <summary>
    /// Holds the pending file-restore plan across slash commands (the host builds a new
    /// <see cref="CommandContext"/> per command). A pending plan is only meant for
    /// "rewind the conversation, then optionally restore files to that point" — applied
    /// later it would overwrite work done since — so the host clears it when a model turn
    /// starts and when the conversation is reset (/new, /clear, /resume; /rewind N stages
    /// its plan AFTER its own reset).
    /// </summary>
    public sealed class FileRestorePlanSlot
    {
        public PendingFileRestorePlan Plan { get; set; }

        /// <summary>Drop any pending plan.</summary>
        public void Clear() => Plan = null;
    }

    /// <summary>
    /// The pending file-restore plan a /rewind N stages for /rewind files to apply:
    /// the repo root, the checkpoint commit, the turn number (for the report line),
    /// and the list of paths to restore (A/M/D from the diff, memory set excluded).
    /// </summary>
    public sealed class PendingFileRestorePlan
    {
        public string SessionId { get; set; } = string.Empty;
        public string RepoRoot { get; set; } = string.Empty;
        public string CheckpointCommit { get; set; } = string.Empty;
        public int TurnNumber { get; set; }
        public List<FileCheckpoint.FileDiffEntry> Paths { get; set; } = new();
    }

   /// <summary>
    /// Signature for a command handler.
    /// </summary>
    /// <param name="args">Parsed arguments (space-separated tokens after the command name).</param>
    /// <param name="ctx">Runtime context with callbacks.</param>
    /// <returns>Result with message and error flag.</returns>
    public delegate Task<CommandResult> CommandHandler(string[] args, CommandContext ctx);

   /// <summary>
    /// A registered slash command with metadata.
    /// </summary>
    public sealed class RegisteredCommand
    {
        public string Name { get; set; } = string.Empty;
        public string Description { get; set; } = string.Empty;
        public string Usage { get; set; } = string.Empty;
       public CommandHandler Handler { get; set; } = (args, ctx) => Task.FromResult(new CommandResult { Message = "not implemented" });
    }

    /// <summary>
    /// Slash command registry and dispatcher.
    /// All builtin commands are registered at startup.
    /// </summary>
    public static class SlashCommand
    {
        static readonly Dictionary<string, RegisteredCommand> _commands =
            new Dictionary<string, RegisteredCommand>(StringComparer.OrdinalIgnoreCase);

        static SlashCommand()
        {
            RegisterBuiltinCommands();
        }

        /// <summary>
        /// Register a slash command. Re-registering the same name overwrites.
        /// </summary>
        public static void RegisterCommand(
            string name,
            string description,
            string usage,
            CommandHandler handler)
        {
            if (!name.StartsWith("/"))
                throw new ArgumentException($"command name must start with '/': got {name}");

            _commands[name] = new RegisteredCommand
            {
                Name = name,
                Description = description,
                Usage = usage,
                Handler = handler,
            };
        }

        /// <summary>
        /// Returns all registered commands in registration order.
        /// </summary>
        public static RegisteredCommand[] ListCommands()
        {
            return _commands.Values.ToArray();
        }

        /// <summary>
        /// True when input begins with '/'. Used by the input handler to decide
        /// whether to dispatch instead of starting an LLM turn.
        /// </summary>
        public static bool IsSlashCommand(string input)
        {
            return !string.IsNullOrEmpty(input) && input.Trim().StartsWith("/");
        }

        /// <summary>
        /// Parse a raw input line into command name + args. Splits on whitespace.
        /// Returns null if the input is not a slash command.
        /// </summary>
        static (string name, string[] args)? ParseInput(string input)
        {
            string trimmed = input.Trim();
            if (!trimmed.StartsWith("/")) return null;

            int firstWs = trimmed.IndexOfAny(new[] { ' ', '\t' });
            if (firstWs < 0)
                return (trimmed, Array.Empty<string>());

            string name = trimmed.Substring(0, firstWs);
            string rawArgs = trimmed.Substring(firstWs).Trim();

            if (string.IsNullOrEmpty(rawArgs))
                return (name, Array.Empty<string>());

            // Simple whitespace split — commands that need text-with-spaces
            // can recombine args internally.
            string[] args = rawArgs.Split((char[])null, StringSplitOptions.RemoveEmptyEntries);
            return (name, args);
        }

       /// <summary>
        /// Dispatch a slash command. Caller has already determined the input
        /// starts with '/'. Returns a CommandResult; the TUI renders it.
        /// Unknown commands produce an error result suggesting /help.
        /// Handler exceptions are caught and converted to error results.
        /// </summary>
        public static async Task<CommandResult> Dispatch(string input, CommandContext context)
        {
            var parsed = ParseInput(input);
            if (parsed == null)
                return new CommandResult
                {
                    Message = $"not a slash command: {input}",
                    IsError = true,
                };

            var (name, args) = parsed.Value;

            if (!_commands.TryGetValue(name, out var cmd))
                return new CommandResult
                {
                    Message = $"unknown command: {name}. Try /help for the list.",
                    IsError = true,
                };

            try
            {
                return await cmd.Handler(args, context);
            }
            catch (Exception ex)
            {
                return new CommandResult
                {
                    Message = $"{name} failed: {ex.GetType().Name}: {ex.Message}",
                    IsError = true,
                };
            }
        }

        // -- Builtin command handlers ----------------------------------------------

        static void RegisterBuiltinCommands()
        {
            RegisterCommand("/new",
                "Start a new session (clears conversation, resets state)",
                "/new",
                NewHandler);

            RegisterCommand("/clear",
                "Clear screen and reset conversation",
                "/clear",
                ClearHandler);

            RegisterCommand("/think",
                "Toggle session thinking mode (reasoning display) on/off",
                "/think on|off",
                ThinkHandler);

            RegisterCommand("/depth-cap",
                "Show or set agentic depth cap (1-300)",
                "/depth-cap [N]",
                DepthCapHandler);

            RegisterCommand("/context-limit",
                "Show or set the context-window % at which the loop pauses to ask",
                "/context-limit [1-99|off]",
                ContextLimitHandler);

            RegisterCommand("/system_prompt",
                "Display the assembled system prompt",
                "/system_prompt",
                SystemPromptHandler);

            RegisterCommand("/cache",
                "Show nearline cache stats (in-memory + disk tiers, session counters)",
                "/cache",
                CacheHandler);

           RegisterCommand("/help",
                "Show this list",
                "/help",
                HelpHandler);

            // /restart is an alias for /new — kept for backward compatibility.
            RegisterCommand("/restart",
                "Restart session (alias for /new)",
                "/restart",
                NewHandler);

           // -- History commands -------------------------------------------------

            RegisterCommand("/history",
                "List past sessions from history (20 most recent by default; a-b lists sessions a through b)",
                HistoryUsage,
                HistoryHandler);

            RegisterCommand("/resume",
                "Resume a past session by number (from /history listing)",
                "/resume <n>",
                ResumeHandler);

            RegisterCommand("/title",
                "Set the current session's title",
                "/title <text>",
                TitleHandler);

            RegisterCommand("/rewind",
                "Fork this session to before a user turn (the original is kept)",
                "/rewind [n]",
                RewindHandler);

           RegisterCommand("/compact",
                "Force a context compaction pass now",
                "/compact",
                (args, ctx) => Task.FromResult(new CommandResult
                {
                    Message = "/compact: not yet implemented in TUI — requires context summarizer.",
                    IsError = false,
                }));

           RegisterCommand("/t",
                "One-shot: send a message with thinking ON (does not change the /think default)",
                "/t <message>",
                OneShotThinkHandler);

            RegisterCommand("/reasoning",
                "Toggle reasoning display (alias for /think)",
                "/reasoning on|off",
                ThinkHandler);

            RegisterCommand("/rules",
                "Show, set, or clear behavioral rules",
                "/rules [text|clear]",
                RulesHandler);

            RegisterCommand("/mode",
                "Show or set the approval mode: auto applies mutations, manual asks first (Shift+Tab toggles)",
                "/mode [auto|manual]",
                ModeHandler);

            RegisterCommand("/steer",
                "Fold a suggestion into the RUNNING turn at its next iteration boundary (plain text does the same)",
                "/steer <text>",
                SteerHandler);

            RegisterCommand("/override",
                "Redirect the RUNNING turn at its next iteration boundary - stop the current approach and change course",
                "/override <text>",
                SteerHandler);

            RegisterCommand("/prompt",
                "Show system-prompt state, or switch this session to a saved prompt profile",
                "/prompt [name|default]",
                PromptHandler);

            RegisterCommand("/mcp",
                "List external MCP servers (state, tools, allowlist), list one server's tools, or restart one",
                "/mcp [tools <name> | restart <name>]",
                (args, ctx) => McpTui.HandleAsync(args, ctx.McpClients));

            RegisterCommand("/lsp",
                "Show or enable/disable language server tools",
                "/lsp on|off",
                (args, ctx) => Task.FromResult(new CommandResult
                {
                    Message = "/lsp: not yet implemented in TUI — LSP not wired in TUI.",
                    IsError = false,
                }));

            RegisterCommand("/image",
                "Attach an image, video clip or rasterized PDF pages to your next message (vision model + mmproj; clips need a video-capable server); p=N chunks N pages at a time",
                "/image <path> [page|first-last|all|p=N]",
                ImageHandler);

            // /digest is intercepted and executed by the HOST input handler (it drives
            // many model turns — the agentic-turn pattern, not a quick registry command).
            // Registered here only so /help lists it; this handler is a defensive fallback
            // for hosts that don't wire the interception.
            // /quit and /exit are intercepted by the host input loop BEFORE dispatch — they
            // have to work while a turn is running, and Ctrl+Q is XON flow control on many
            // terminals and never arrives. They are registered here only so /help lists them:
            // the status bar has said "F10 or /quit" all along, and the one place that
            // enumerates the commands did not mention either.
            RegisterCommand("/quit",
                "Quit DevMind",
                "/quit",
                (args, ctx) => Task.FromResult(new CommandResult
                {
                    Message = "/quit is handled by the host input loop — this host has not wired it.",
                    IsError = true,
                }));

            RegisterCommand("/exit",
                "Quit DevMind (alias for /quit)",
                "/exit",
                (args, ctx) => Task.FromResult(new CommandResult
                {
                    Message = "/exit is handled by the host input loop — this host has not wired it.",
                    IsError = true,
                }));

            RegisterCommand("/digest",
                "Chunk-summarize an entire PDF on a side conversation, then inject the digest into this session",
                "/digest <path-to-pdf> [p=N]",
                (args, ctx) => Task.FromResult(new CommandResult
                {
                    Message = "/digest is handled by the host input loop — this host has not wired it.",
                    IsError = true,
                }));

            // /library is intercepted and executed by the HOST input loop (SQL Server 2025
            // vector RAG: ingest drives many model turns; questions become augmented turns).
            // Registered here only so /help lists it.
            RegisterCommand("/library",
                "Ask or manage the RAG document library (SQL 2025 vector store): add, replace, list, remove, or question",
                "/library [add <pdf|md|txt|docx> [p=N] | replace <pdf> r=n-n [p=N] | list | remove <id> | <question>]",

                (args, ctx) => Task.FromResult(new CommandResult
                {
                    Message = "/library is handled by the host input loop — this host has not wired it.",
                    IsError = true,
                }));

           RegisterCommand("/dir",
                "Change working directory",
                "/dir [path|-b]",
                DirHandler);

            RegisterCommand("/output-lines",
                "Show or set the transcript line cap for tool output (0 = uncapped)",
                "/output-lines [N]",
                OutputLinesHandler);

            RegisterCommand("/expand",
                "Show what the transcript hid: the last collapsed thought or capped tool output",
                "/expand [thought|output]",
                ExpandHandler);

            RegisterCommand("/training-log",
                "Show training-log status (enabled/folder/last write), or toggle it",
                "/training-log [on|off|folder <path>]",
                TrainingLogHandler);

            RegisterCommand("/training-delete-last",
                "Delete the training log for the current session",
                "/training-delete-last",
                (args, ctx) => Task.FromResult(new CommandResult
                {
                    Message = "/training-delete-last: not yet implemented in TUI.",
                    IsError = false,
                }));

            RegisterCommand("/resolve",
                "Resolve a pending merge conflict (accept proposed/current, or cancel)",
                "/resolve accept_proposed|accept_current|cancel",
                ResolveHandler);

            RegisterCommand("/debug",
                "Debug via netcoredbg (launch/attach, breakpoints, stepping, inspect/eval)",
                "/debug launch <proj> | attach <pid|name> | break [clear] <file> <line> | continue | step | stepin | stepout | inspect <var> | stack | eval <expr> | detach | stop",
                DebugHandler);

            RegisterCommand("/cls",
                "Clear the screen only — keeps conversation, context, and session (UI reset)",
                "/cls",
                ClsHandler);
        }

        // -- /new ------------------------------------------------------------------

       static Task<CommandResult> NewHandler(string[] args, CommandContext ctx)
        {
            ctx.ResetConversation();
            return Task.FromResult(new CommandResult { Message = "New session started." });
        }

        // -- /clear ----------------------------------------------------------------

       static Task<CommandResult> ClearHandler(string[] args, CommandContext ctx)
        {
            ctx.ResetConversation();
            return Task.FromResult(new CommandResult { Message = "Conversation cleared." });
        }

        // -- /think on|off ---------------------------------------------------------

       static Task<CommandResult> ThinkHandler(string[] args, CommandContext ctx)
        {
            if (args.Length == 0)
            {
                return Task.FromResult(new CommandResult
                {
                    Message = $"Thinking mode: {(ctx.ThinkingEnabled ? "on" : "off")} (session). Usage: /think on|off",
                });
            }

            string arg = args[0]?.Trim().ToLowerInvariant() ?? "";
            if (arg != "on" && arg != "off")
                return Task.FromResult(new CommandResult
                {
                    Message = "Usage: /think on|off",
                    IsError = true,
                });

            bool next = arg == "on";
            ctx.SetThinking(next);

            return Task.FromResult(new CommandResult
            {
                Message = next
                    ? "Thinking mode ON for this session — reasoning renders in output. Use /think off to disable."
                    : "Thinking mode OFF for this session.",
            });
        }

       // -- /t <message> ----------------------------------------------------------

        static Task<CommandResult> OneShotThinkHandler(string[] args, CommandContext ctx)
        {
            if (args.Length == 0)
                return Task.FromResult(new CommandResult
                {
                    Message = "Usage: /t <message> — send with thinking ON for this turn only.",
                    IsError = true,
                });

            ctx.OneShotThinking = true;
            return Task.FromResult(new CommandResult
            {
                Message = "Thinking enabled for this turn only.",
            });
        }

       // -- /rules [text|clear] ---------------------------------------------------

        static Task<CommandResult> RulesHandler(string[] args, CommandContext ctx)
        {
            if (args.Length == 0)
            {
                // Show current rules.
                if (string.IsNullOrEmpty(ctx.BehavioralRules))
                    return Task.FromResult(new CommandResult { Message = "No rules set." });
                string top = "--- Behavioral Rules ---";
                string bot = "------------------------";
                return Task.FromResult(new CommandResult
                {
                    Message = $"{top}\n{ctx.BehavioralRules}\n{bot}",
                });
            }

            // Reconstruct the full text from args (preserves spaces within the rule text).
            string text = string.Join(" ", args);

            if (text.Equals("clear", StringComparison.OrdinalIgnoreCase))
            {
                ctx.SetBehavioralRules("");
                ctx.RebuildSystemPrompt();
                return Task.FromResult(new CommandResult { Message = "Behavioral rules cleared." });
            }

            ctx.SetBehavioralRules(text);
            ctx.RebuildSystemPrompt();
            return Task.FromResult(new CommandResult { Message = $"Behavioral rules set ({text.Length} chars)." });
        }

        // -- /mode -----------------------------------------------------------------

        /// <summary>
        /// Shows the approval mode, or sets it. Changing it goes through ctx.SetApprovalMode,
        /// which is the same helper Shift+Tab calls — the command owns no part of the change
        /// itself, so the two routes cannot end up doing different things.
        /// </summary>
        static Task<CommandResult> ModeHandler(string[] args, CommandContext ctx)
        {
            string requested = args != null && args.Length > 0 ? args[0] : null;

            if (string.IsNullOrWhiteSpace(requested))
            {
                return Task.FromResult(new CommandResult
                {
                    Message = $"Approval mode: {ApprovalModeText.Format(ctx.ApprovalMode)}. " +
                              "auto applies mutations without asking; manual asks before every " +
                              "file write, delete, rename and shell command, and routes every patch " +
                              "through the diff card; plan refuses every mutation (analyze only). " +
                              "Use /mode auto|manual|plan, or press Shift+Tab to cycle.",
                });
            }

            if (!ApprovalModeText.TryParse(requested, out ApprovalMode mode))
            {
                return Task.FromResult(new CommandResult
                {
                    Message = $"Unknown mode \"{requested}\". Use /mode auto, /mode manual or /mode plan.",
                });
            }

            ctx.SetApprovalMode?.Invoke(mode);

            // The caller reports the change (transcript line + status flash) through the
            // shared helper, so this says only that the command was understood.
            return Task.FromResult(new CommandResult { Message = null });
        }

        // -- /steer, /override -----------------------------------------------------

        /// <summary>
        /// Reached ONLY when no turn is running. While a turn IS running the input handler
        /// routes these (and plain text) straight to the steer mailbox via SteerInputRouter,
        /// because a steer has to reach the running loop, not the command dispatcher.
        /// <para>
        /// So this handler has exactly one job: say why nothing happened. Same refusal
        /// devmind_task_steer gives a caller who steers a job that is not running - a steer
        /// with no turn is a mistake worth naming, not a message to queue for later.
        /// </para>
        /// </summary>
        static Task<CommandResult> SteerHandler(string[] args, CommandContext ctx)
        {
            return Task.FromResult(new CommandResult
            {
                Message = "No turn is running - nothing to steer. Send it as a message to start one. " +
                          "While a turn IS running, type a message to fold in a suggestion, " +
                          "or /override <text> to change course.",
            });
        }

        // -- /prompt ---------------------------------------------------------------

        /// <summary>
        /// /prompt               — system-prompt state: the standing file, the active saved
        ///                         profile, the saved-profile listing, assembled size, and
        ///                         authoring guidance.
        /// /prompt &lt;name&gt;      — switch THIS session's base prompt to
        ///                         %APPDATA%\devmind\prompts\&lt;name&gt;.md. Session state only:
        ///                         nothing is persisted and conversation history is untouched
        ///                         (the prompt is rebuilt per turn from TuiOptions, so the
        ///                         next turn simply carries the new text).
        /// /prompt default       — clear the profile, back to the default chain.
        /// "default" is reserved: a default.md file can never be selected, because the
        /// clear-word and the profile name would be the same token.
        /// </summary>
        static Task<CommandResult> PromptHandler(string[] args, CommandContext ctx)
        {
            string path = SystemPromptFile.Path;
            bool exists = File.Exists(path);

            string savedDir = PromptProfiles.ProfilesDir;
            string[] savedNames = PromptProfiles.ListProfiles();
            bool defaultFileExists = savedNames.Any(n => n.Equals("default", StringComparison.OrdinalIgnoreCase));

            string assembled = ctx.SystemPrompt ?? "";
            int promptTokens = (assembled.Length / 4) + 4;
            int window = ctx.ContextWindowSize;

            string sizeLine;
            if (window > 0)
            {
                double pct = promptTokens * 100.0 / window;
                sizeLine = $"Assembled prompt: {promptTokens:N0} tokens ({pct:F1}% of {window:N0} window)";
            }
            else
            {
                sizeLine = $"Assembled prompt: {promptTokens:N0} tokens (window not yet determined)";
            }

            string fileStatus = exists ? "exists" : "absent (using default persona)";

            string guidance =
                "Standing rules only — repo-specific context goes in the repo's AGENTS.md,\n" +
                "  task-specific guidance goes in the brief.\n" +
                "One rule per line. Most important first.\n" +
                "Say what to do, not what to avoid.\n" +
                "Make rules checkable (\"0 warnings\" beats \"write quality code\").\n" +
                "Keep paths, versions and ports out — they go stale, and the model will\n" +
                "  trust them over what it finds on disk.\n" +
                "Don't restate tool rules — the tool directive is injected separately.\n" +
                "Add a rule after you see the model get it wrong, not before.\n" +
                "Avoid blanket emphasis — if half the lines are CRITICAL, none are.\n" +
                "Contradictions fail silently; the model picks one, unpredictably.\n" +
                "Budget: 5% of the loaded context window.";

            // Argless: state, then guidance. The active profile is part of the state —
            // what the model is currently being told includes it, and "which one am I on"
            // is the question the listing has to answer.
            if (args == null || args.Length == 0)
            {
                var sb = new System.Text.StringBuilder();
                sb.AppendLine($"System prompt file: {path}");
                sb.AppendLine($"  {fileStatus}");

                string active = ctx.ActivePromptProfile;
                if (active == null)
                {
                    sb.AppendLine("Active prompt profile: none (default chain)");
                }
                else if (PromptProfiles.LoadProfile(active) == null)
                {
                    // Deleted or blanked mid-session: the next turn silently falls back to
                    // the default chain — say so rather than let the operator find out from
                    // the model's behaviour.
                    sb.AppendLine($"Active prompt profile: {active} (file missing, using default chain)");
                }
                else
                {
                    sb.AppendLine($"Active prompt profile: {active}");
                }

                sb.AppendLine($"Saved prompts: {savedDir}");
                sb.AppendLine($"  {SavedPromptListing(savedNames, active)}");
                if (defaultFileExists)
                    sb.AppendLine("  Note: default.md is ignored — \"default\" is reserved for clearing the profile.");

                sb.AppendLine(sizeLine);
                sb.AppendLine();
                sb.AppendLine("Guidance for authoring the file:");
                sb.AppendLine(guidance);

                return Task.FromResult(new CommandResult { Message = sb.ToString().TrimEnd() });
            }

            string requested = args[0];

            if (requested.Equals("default", StringComparison.OrdinalIgnoreCase))
            {
                ctx.SetActivePromptProfile?.Invoke(null);
                ctx.RebuildSystemPrompt?.Invoke();
                return Task.FromResult(new CommandResult { Message = "Prompt profile cleared — using the default chain (session only; history kept)." });
            }

            if (!PromptProfiles.IsValidName(requested))
                return Task.FromResult(new CommandResult
                {
                    Message = $"Invalid profile name \"{requested}\" — a saved-prompt name uses only letters, digits, '-' and '_'.\n"
                            + $"Saved prompts: {SavedPromptListing(savedNames, ctx.ActivePromptProfile)}",
                    IsError = true,
                });

            // Resolve case-insensitively against the on-disk listing and store the
            // canonical name, so "Rigorous" and "rigorous" select the same file and the
            // state displays what /prompt would list.
            string canonical = savedNames.FirstOrDefault(
                n => n.Equals(requested, StringComparison.OrdinalIgnoreCase));
            if (canonical == null)
            {
                // A "default" request can never land here: the clear-word branch above
                // matches it case-insensitively first, which is exactly what makes
                // default.md unselectable — and the argless listing says so when the
                // file exists.
                return Task.FromResult(new CommandResult
                {
                    Message = $"No saved prompt \"{requested}\" in {savedDir}.\n"
                            + $"Saved prompts: {SavedPromptListing(savedNames, ctx.ActivePromptProfile)}",
                    IsError = true,
                });
            }

            // Exists but empty/whitespace — SystemPromptFile maps that to null. Switching
            // to an empty prompt is not a capability anyone asked for; refuse and say why.
            if (PromptProfiles.LoadProfile(canonical) == null)
                return Task.FromResult(new CommandResult
                {
                    Message = $"Saved prompt \"{canonical}\" is empty — write text into "
                            + $"{Path.Combine(savedDir, canonical + PromptProfiles.Extension)} before selecting it.",
                    IsError = true,
                });

            ctx.SetActivePromptProfile?.Invoke(canonical);
            ctx.RebuildSystemPrompt?.Invoke();
            return Task.FromResult(new CommandResult
            {
                Message = $"System prompt: {canonical} (session only; history kept). " +
                          "/prompt default restores the default chain.",
            });
        }

        /// <summary>
        /// The saved-profile names for /prompt output, the active one marked. One helper
        /// so the state view and the error view can never drift in how they present the
        /// same listing.
        /// </summary>
        static string SavedPromptListing(string[] savedNames, string active)
        {
            if (savedNames.Length == 0)
                return $"none saved (add {PromptProfiles.ProfilesDirName}\\<name>{PromptProfiles.Extension})";

            return string.Join(", ", savedNames.Select(
                n => n == active ? $"[{n}]" : n));
        }

        // -- /image <path> [page|first-last|all] --------------------------------
        //
        // Stages an image for the NEXT typed message. Staging (not sending) keeps the
        // "slash commands never burn model tokens" rule: the user attaches, then asks
        // their question as a normal message, and that message goes out as multimodal
        // content. The image travels via LlmClient.StagePendingImage → SendMessageAsync
        // (ContentParts), never through the tool-result path, so no truncation applies.
        // Staged images ACCUMULATE until the next message, so repeated /image calls —
        // or a PDF page range — all attach to one message.
        // PDFs are rasterized (vision encoders consume raster images, and llama-server
        // has no PDF media type): page spec is a page number, "first-last", or "all".
        // The file's content decides its type, never its extension: %PDF- is a PDF
        // (PdfPageAttachments), anything else must sniff as an image within the 10 MB cap
        // (ImagePathScanner.TryValidate), whose MIME type is the one sent.

        // No fixed page cap: a PDF range must fit the context room left
        // (CommandContext.FreeContextTokens). A rendered page costs ~1K prompt tokens on Strata
        // (measured ~990 at 1240×1754; Strata caps image tokens, so a larger render costs no
        // more), priced at PdfAttachFlow.TokensPerPage. The fit check also bounds memory: the
        // pages a context can hold are what gets rendered.

        /// <summary>
        /// Per-document reading cursor for /image's p=N chunk mode: full path → last page
        /// attached this session. Every PDF attach (explicit range or chunk) advances it,
        /// so "/image doc.pdf 1-5" followed by "/image doc.pdf p=5" continues at page 6.
        /// Session-lifetime by design — a document's reading position is orthogonal to
        /// conversation resets. Dispatch is single-threaded, so a plain Dictionary is fine.
        /// </summary>
        static readonly Dictionary<string, int> _pdfCursors =
            new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        static async Task<CommandResult> ImageHandler(string[] args, CommandContext ctx)
        {
            if (ctx.StagePendingImage == null)
                return new CommandResult
                {
                    Message = "Image attach is not available in this host.",
                    IsError = true,
                };

            if (args.Length == 0)
                return new CommandResult
                {
                    Message = "Usage: /image <path> [page|first-last|all|p=N]  (PNG, JPG, JPEG, GIF, WEBP, BMP, " +
                              "MP4, MOV, M4V, WebM, MKV or AVI (video servers only), or PDF — " +
                              "PDFs attach rasterized pages, default page 1, as many as fit the context left; " +
                              "p=N attaches the next N unread pages each time you repeat the command)",
                    IsError = true,
                };

            // Paths may contain spaces — recombine the whitespace-split args. A trailing
            // page spec ("3", "2-5", "all") selects PDF pages: try the full string as a
            // path first, so a file literally named "scan 2.png" still wins over
            // "scan.pdf page 2" ambiguity.
            string pageSpec = null;
            string raw = string.Join(" ", args).Trim().Trim('"');
            string path = ResolveExistingFile(raw, ctx);
            if (path == null && args.Length > 1 && LooksLikePageSpec(args[args.Length - 1]))
            {
                string withoutSpec = string.Join(" ", args, 0, args.Length - 1).Trim().Trim('"');
                string candidate = ResolveExistingFile(withoutSpec, ctx);
                if (candidate != null)
                {
                    path = candidate;
                    pageSpec = args[args.Length - 1];
                }
            }

            if (path == null)
                return new CommandResult
                {
                    Message = $"Image file not found: {raw}",
                    IsError = true,
                };

            bool isPdf;
            try
            {
                isPdf = PdfPageAttachments.IsPdf(path);
            }
            catch (Exception ex)
            {
                return new CommandResult
                {
                    Message = $"Failed to read image: {ex.Message}",
                    IsError = true,
                };
            }

            // ── PDF branch: rasterize the requested pages, stage each as an image ──
            if (isPdf)
            {
                PdfRenderResult render;
                int first, last;
                bool chunkMode = false;
                try
                {
                    int pageCount = PdfRasterizer.GetPageCount(path);

                    if (TryParseChunkSpec(pageSpec, out int chunkSize))
                    {
                        // p=N: attach the next N unread pages, resuming from this
                        // session's cursor for the document.
                        chunkMode = true;
                        _pdfCursors.TryGetValue(path, out int lastAttached);
                        var chunk = PdfRasterizer.NextChunk(lastAttached, chunkSize, pageCount);
                        if (chunk == null)
                        {
                            _pdfCursors.Remove(path);
                            return new CommandResult
                            {
                                Message = $"All {pageCount} pages of {Path.GetFileName(path)} have already been attached. " +
                                          "Cursor reset — run the command again to start over from page 1.",
                            };
                        }
                        (first, last) = chunk.Value;
                    }
                    else
                    {
                        (first, last) = PdfRasterizer.ParsePageSpec(pageSpec, pageCount);
                    }

                    // Fit check before rendering: the cursor is not advanced on a refusal.
                    string fitError = PdfFitError(ctx, Path.GetFileName(path), first, last, pageCount);
                    if (fitError != null)
                        return new CommandResult { Message = fitError, IsError = true };

                    render = PdfPageAttachments.Render(path, first, last);
                }
                catch (InvalidOperationException ex)
                {
                    // Bad page spec / out of range — message already user-presentable.
                    return new CommandResult { Message = ex.Message, IsError = true };
                }
                catch (Exception ex)
                {
                    return PdfRasterizeFailed(ex.Message);
                }

                switch (render.Failure)
                {
                    case PdfRenderFailure.OutOfRange:
                        return new CommandResult { Message = render.Message, IsError = true };
                    case PdfRenderFailure.Unreadable:
                        return PdfRasterizeFailed(render.Message);
                    case PdfRenderFailure.PageTooLarge:
                        return new CommandResult
                        {
                            Message = $"A rasterized page is too large: {render.FailedPageBytes / (1024.0 * 1024.0):F1} MB (max 10 MB).",
                            IsError = true,
                        };
                }

                var pages = render.Pages;
                foreach (RenderedPdfPage page in pages)
                {
                    string pageUri = PdfPageAttachments.BuildPngDataUri(page.PngBytes);
                    string saveLabel = $"{Path.GetFileName(path)} p{page.PageNumber}";
                    if (ctx.StagePdfPage != null)
                        ctx.StagePdfPage(pageUri, saveLabel, path, page.PageNumber);
                    else
                        ctx.StagePendingImage(pageUri, saveLabel);
                }

                // Every PDF attach advances the reading cursor, so explicit ranges and
                // p=N chunks compose ("1-5" then "p=5" continues at page 6).
                _pdfCursors[path] = last;

                string pageLabel = first == last ? $"page {first}" : $"pages {first}-{last}";
                string chunkHint = "";
                if (chunkMode)
                {
                    chunkHint = last >= pages[0].PageCount
                        ? " That was the final chunk — the cursor resets on the next run."
                        : $" Next run continues at page {last + 1}.";
                }
                return new CommandResult
                {
                    Message = $"PDF {pageLabel} of {pages[0].PageCount} rasterized and staged: {Path.GetFileName(path)} " +
                              $"({pages.Count} image(s), {render.TotalBytes / 1024.0:F0} KB total). " +
                              "All staged images attach to your next message." + chunkHint,
                };
            }

            if (pageSpec != null)
                return new CommandResult
                {
                    Message = "A page spec is only supported for PDF files.",
                    IsError = true,
                };

            // Magic bytes give the MIME type; a text file renamed .png is refused here.
            if (!ImagePathScanner.TryValidate(path, out DetectedImage image, out string why))
                return new CommandResult
                {
                    Message = $"Cannot attach {Path.GetFileName(path)}: {why}.",
                    IsError = true,
                };

            string dataUri;
            try
            {
                dataUri = ImagePathScanner.BuildDataUri(image);
            }
            catch (Exception ex)
            {
                return new CommandResult
                {
                    Message = $"Failed to read image: {ex.Message}",
                    IsError = true,
                };
            }

            if (ImagePathScanner.IsVideo(image.MimeType))
            {
                // Wait for the /props answer here only: before detection finishes
                // the capability is unknown, not "no" — the auto-attach path does
                // the same. Images and PDFs never pay this wait.
                if (ctx.WaitForVideoDetection != null)
                    await ctx.WaitForVideoDetection();
                if (ctx.SupportsVideo != null && !ctx.SupportsVideo())
                    return new CommandResult
                    {
                        Message = $"Cannot attach {Path.GetFileName(path)}: this model server can't read video; dm-beauty can.",
                        IsError = true,
                    };
                if (ctx.StagePendingVideo != null)
                    ctx.StagePendingVideo(dataUri, path);
                else
                    ctx.StagePendingImage(dataUri, path);
                return new CommandResult
                {
                    Message = $"Video staged: {Path.GetFileName(path)} ({image.MimeType}, {image.SizeBytes / 1024.0:F0} KB). " +
                              "It will be attached to your next message. Requires a model server with video support.",
                };
            }

            ctx.StagePendingImage(dataUri, Path.GetFileName(path));

            return new CommandResult
            {
                Message = $"Image staged: {Path.GetFileName(path)} ({image.MimeType}, {image.SizeBytes / 1024.0:F0} KB). " +
                          "It will be attached to your next message. Requires a vision model with mmproj loaded.",
            };
        }

        /// <summary>/image's message for a PDF PDFium cannot open or render.</summary>
        static CommandResult PdfRasterizeFailed(string message) => new CommandResult
        {
            Message = $"Failed to rasterize PDF (corrupt or password-protected?): {message}",
            IsError = true,
        };

        /// <summary>
        /// /image's fit check: null when pages <paramref name="first"/>..<paramref name="last"/>
        /// fit the context left (or the room is unknown), else the refusal, with the largest
        /// range from <paramref name="first"/> that does fit.
        /// </summary>
        static string PdfFitError(CommandContext ctx, string name, int first, int last, int pageCount)
        {
            int? free = ctx.FreeContextTokens?.Invoke(0);
            if (!free.HasValue)
                return null;
            int requested = last - first + 1;
            int cost = requested * PdfAttachFlow.TokensPerPage;
            if (cost <= free.Value)
                return null;

            int fit = free.Value / PdfAttachFlow.TokensPerPage;
            var (costText, freeText) = PdfAttachFlow.FormatCostAndFree(cost, free.Value);
            string head = $"That's {requested} page(s) (~{costText} tokens); only ~{freeText} free in the context.";
            if (fit < 1)
                return head + " There is no room for another page — start a new conversation (/new) first.";
            return head + $" Attach at most {fit} (e.g. /image \"{name}\" {first}-{first + fit - 1}, " +
                          $"or chunk through with p={fit}). The PDF has {pageCount} page(s).";
        }

        /// <summary>True when the token could be a /image PDF page spec: a positive
        /// integer, an integer range "first-last", "all", or a chunk spec "p=N".</summary>
        static bool LooksLikePageSpec(string token)
        {
            if (string.IsNullOrEmpty(token)) return false;
            if (token.Equals("all", StringComparison.OrdinalIgnoreCase)) return true;
            if (TryParseChunkSpec(token, out _)) return true;
            if (int.TryParse(token, out int page)) return page > 0;
            int dash = token.IndexOf('-');
            return dash > 0
                && int.TryParse(token.Substring(0, dash), out int first) && first > 0
                && int.TryParse(token.Substring(dash + 1), out int last) && last > 0;
        }

        /// <summary>Parses a chunk spec "p=N" (case-insensitive, N ≥ 1) for /image's
        /// sequential-chunk mode.</summary>
        static bool TryParseChunkSpec(string spec, out int chunkSize)
        {
            chunkSize = 0;
            if (spec == null || spec.Length < 3) return false;
            if (spec[0] != 'p' && spec[0] != 'P') return false;
            if (spec[1] != '=') return false;
            return int.TryParse(spec.Substring(2), out chunkSize) && chunkSize > 0;
        }

        /// <summary>Resolves a raw /image argument (absolute, or relative to the working
        /// directory) to an existing file's full path; null when it doesn't exist.</summary>
        static string ResolveExistingFile(string raw, CommandContext ctx)
        {
            if (string.IsNullOrWhiteSpace(raw)) return null;
            string path = Path.IsPathRooted(raw)
                ? raw
                : Path.GetFullPath(Path.Combine(ctx.WorkingDirectory ?? ".", raw));
            return File.Exists(path) ? path : null;
        }

       // -- /dir [path] ------------------------------------------------------------

        static Task<CommandResult> DirHandler(string[] args, CommandContext ctx)
        {
            if (args.Length == 0)
            {
                return Task.FromResult(new CommandResult { Message = $"Working directory: {ctx.WorkingDirectory}" });
            }

            // -b: pick the directory interactively instead of typing it. The chosen path is
            // routed through the exact same change logic as "/dir <path>" below (no duplication).
            if (args.Length == 1 && string.Equals(args[0], "-b", StringComparison.OrdinalIgnoreCase))
            {
                if (ctx.BrowseForDirectory == null)
                    return Task.FromResult(new CommandResult { Message = "Directory picker is not available.", IsError = true });

                string picked = ctx.BrowseForDirectory(ctx.WorkingDirectory);
                if (string.IsNullOrEmpty(picked))
                    return Task.FromResult(new CommandResult { Message = "Directory pick cancelled — working directory unchanged." });

                return DirHandler(new[] { picked }, ctx);
            }

            string path = Path.GetFullPath(string.Join(" ", args));

            if (!Directory.Exists(path))
                return Task.FromResult(new CommandResult
                {
                    Message = $"Directory not found: {path}",
                    IsError = true,
                });

            ctx.SetWorkingDirectory(path);
            return Task.FromResult(new CommandResult { Message = $"Working directory changed to: {path}" });
        }

        // -- /depth-cap [N] ------------------------------------------------

        const int DepthCapMin = 1;
        const int DepthCapMax = 300;
       static Task<CommandResult> DepthCapHandler(string[] args, CommandContext ctx)
        {
            if (args.Length == 0)
            {
                return Task.FromResult(new CommandResult { Message = $"Current depth cap: {ctx.DepthCap}" });
            }

            if (!int.TryParse(args[0], out int n))
                return Task.FromResult(new CommandResult
                {
                    Message = $"Usage: /depth-cap [{DepthCapMin}-{DepthCapMax}]",
                    IsError = true,
                });

            if (n < DepthCapMin || n > DepthCapMax)
                return Task.FromResult(new CommandResult
                {
                    Message = $"Usage: /depth-cap [{DepthCapMin}-{DepthCapMax}]",
                    IsError = true,
                });

            ctx.SetDepthCap(n);
            return Task.FromResult(new CommandResult { Message = $"Depth cap set to {n}" });
        }

        // -- /output-lines [N] ---------------------------------------------------
        // How many lines of a tool's output the TRANSCRIPT shows. Not a limit on the output
        // itself: the model and the history always get every line.

        const int OutputLinesMax = 1000;
        static Task<CommandResult> OutputLinesHandler(string[] args, CommandContext ctx)
        {
            if (args.Length == 0)
                return Task.FromResult(new CommandResult { Message = DescribeCap(ctx.OutputLineCap) });

            if (!int.TryParse(args[0], out int n) || n < 0 || n > OutputLinesMax)
                return Task.FromResult(new CommandResult
                {
                    Message = $"Usage: /output-lines [0-{OutputLinesMax}]   (0 = uncapped)",
                    IsError = true,
                });

            ctx.SetOutputLineCap?.Invoke(n);
            return Task.FromResult(new CommandResult { Message = DescribeCap(n) });
        }

        static string DescribeCap(int cap)
        {
            if (cap <= 0) return "Tool output is uncapped in the transcript.";
            var (head, tail) = CappedOutputWriter.Split(cap);
            return $"Tool output capped at {cap} transcript lines ({head} head + {tail} tail) — /expand shows the rest.";
        }

        // -- /expand [thought|output] --------------------------------------------
        static Task<CommandResult> ExpandHandler(string[] args, CommandContext ctx)
        {
            if (ctx.Expand == null)
                return Task.FromResult(new CommandResult
                {
                    Message = "/expand is not wired in this host.",
                    IsError = true,
                });

            ExpandResult result = ctx.Expand(args.Length > 0 ? args[0] : string.Empty);
            return Task.FromResult(new CommandResult { Message = result.Message, IsError = result.IsError });
        }

        // -- /context-limit [PCT|off] --------------------------------------------
        // Context-window utilization %; the loop pauses to ask once a round reaches it.
        static Task<CommandResult> ContextLimitHandler(string[] args, CommandContext ctx)
        {
            if (args.Length == 0)
            {
                string cur = ctx.ContextLimitPercent > 0 ? $"{ctx.ContextLimitPercent}%" : "off";
                return Task.FromResult(new CommandResult { Message = $"Current context limit: {cur}" });
            }

            int value;
            if (args[0].Equals("off", StringComparison.OrdinalIgnoreCase) || args[0] == "0")
                value = 0;
            else
            {
                string raw = args[0].TrimEnd('%');
                if (!int.TryParse(raw, out value) || value < 1 || value > 99)
                    return Task.FromResult(new CommandResult
                    {
                        Message = "Usage: /context-limit [1-99|off]   (% of context window before pausing)",
                        IsError = true,
                    });
            }

            ctx.SetContextLimitPercent(value);
            return Task.FromResult(new CommandResult
            {
                Message = value > 0 ? $"Context limit set to {value}%" : "Context limit disabled",
            });
        }

        // -- /training-log [on|off|folder <path>] ---------------------------------
        // No-args status is the high-value path: one glance confirms capture is enabled,
        // where it writes, and that a file was actually written recently (the guard against
        // silently-not-logging). on/off persists to config so it survives restart.
        static Task<CommandResult> TrainingLogHandler(string[] args, CommandContext ctx)
        {
            if (args.Length == 0)
            {
                var sb = new System.Text.StringBuilder();
                sb.AppendLine($"Training log: {(ctx.TrainingLogEnabled ? "ON" : "off")}");
                sb.AppendLine($"  Folder: {ctx.TrainingLogFolder}");
                if (ctx.TrainingLogLastWriteUtc is DateTime last)
                {
                    string ago = FormatAgo(DateTime.UtcNow - last);
                    sb.Append($"  Last write: {last.ToLocalTime():yyyy-MM-dd HH:mm:ss} ({ago} ago)");
                }
                else
                {
                    sb.Append("  Last write: never — no training_*.jsonl in folder yet");
                }
                return Task.FromResult(new CommandResult { Message = sb.ToString() });
            }

            string sub = args[0].Trim().ToLowerInvariant();

            if (sub == "on" || sub == "off")
            {
                if (ctx.SetTrainingLogEnabled == null)
                    return Task.FromResult(new CommandResult { Message = "Training-log control is not available.", IsError = true });

                bool enable = sub == "on";
                ctx.SetTrainingLogEnabled(enable);
                return Task.FromResult(new CommandResult
                {
                    Message = enable
                        ? $"Training log ON — capturing to {ctx.TrainingLogFolder}"
                        : "Training log off.",
                });
            }

            if (sub == "folder")
            {
                if (args.Length < 2)
                    return Task.FromResult(new CommandResult { Message = "Usage: /training-log folder <path>", IsError = true });
                if (ctx.SetTrainingLogFolder == null)
                    return Task.FromResult(new CommandResult { Message = "Training-log control is not available.", IsError = true });

                string path = string.Join(" ", args.Skip(1));
                ctx.SetTrainingLogFolder(path);
                return Task.FromResult(new CommandResult { Message = $"Training log folder set: {path}" });
            }

            return Task.FromResult(new CommandResult
            {
                Message = "Usage: /training-log [on|off|folder <path>]   (no args: show status)",
                IsError = true,
            });
        }

        // Compact "time ago" for the training-log status line.
        static string FormatAgo(TimeSpan d)
        {
            if (d < TimeSpan.Zero) d = TimeSpan.Zero;
            if (d.TotalSeconds < 60) return $"{(int)d.TotalSeconds}s";
            if (d.TotalMinutes < 60) return $"{(int)d.TotalMinutes}m";
            if (d.TotalHours   < 24) return $"{(int)d.TotalHours}h";
            return $"{(int)d.TotalDays}d";
        }

        // -- /system_prompt --------------------------------------------------------

       static Task<CommandResult> SystemPromptHandler(string[] args, CommandContext ctx)
        {
            string prompt = ctx.SystemPrompt ?? "(not available)";
            string top = "--- Current System Prompt ---";
            string bot = "-----------------------------";
            return Task.FromResult(new CommandResult { Message = $"{top}\n{prompt}\n{bot}" });
        }

        // -- /cache ----------------------------------------------------------------

        static Task<CommandResult> CacheHandler(string[] args, CommandContext ctx)
        {
            if (ctx.NearlineCache == null)
                return Task.FromResult(new CommandResult { Message = "Nearline cache not available.", IsError = true });

            var s = ctx.NearlineCache.CacheStats;
            double diskMb = s.DiskBytes / (1024.0 * 1024.0);

            var sb = new System.Text.StringBuilder();
            sb.AppendLine($"In-memory entries: {s.MemoryEntries} / 50");
            sb.AppendLine($"Disk entries: {s.DiskEntries} / 1000");
            sb.AppendLine($"Disk usage: {diskMb:F1} MB / 500 MB");
            sb.AppendLine($"Handle index: {s.HandleEntries} entries");
            sb.Append($"Session stats: {s.MemoryHits} memory hits, {s.DiskHits} disk hits, " +
                $"{s.EvictionsToDisk} spilled to disk, {s.DiskEvictions} disk evictions, {s.DiskWriteFailures} write failures");

            return Task.FromResult(new CommandResult { Message = sb.ToString() });
        }

        // -- /help -----------------------------------------------------------------

        /// <summary>
        /// Grouping for /help, in display order. A command not listed here falls into
        /// "Other" — so adding a command never silently drops it from the listing.
        /// </summary>
        static readonly (string Title, string[] Commands)[] HelpGroups =
        {
            ("Session",    new[] { "/new", "/restart", "/clear", "/cls", "/compact", "/history", "/resume", "/title", "/steer", "/override", "/mode", "/quit", "/exit" }),
            ("Model",      new[] { "/think", "/t", "/reasoning", "/rules", "/prompt", "/system_prompt" }),
            ("Context",    new[] { "/depth-cap", "/context-limit", "/cache", "/output-lines", "/expand" }),
            ("Workspace",  new[] { "/dir", "/lsp", "/mcp", "/resolve", "/debug" }),
            ("Documents",  new[] { "/image", "/digest", "/library" }),
            ("Training",   new[] { "/training-log", "/training-delete-last" }),
            ("Help",       new[] { "/help" }),
        };

        /// <summary>Width of the left (usage) column in /help. Usages longer than this
        /// drop to their own "usage:" line rather than stretching the column for everyone.</summary>
        const int HelpUsageColumn = 26;

        /// <summary>Total wrap width for /help description text.</summary>
        const int HelpWrapWidth = 96;

       static Task<CommandResult> HelpHandler(string[] args, CommandContext ctx)
        {
            var all = ListCommands();
            var byName = all.ToDictionary(c => c.Name, StringComparer.OrdinalIgnoreCase);
            var lines = new System.Text.StringBuilder();
            lines.AppendLine("Available commands:");

            var emitted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var (title, names) in HelpGroups)
            {
                var group = names.Where(byName.ContainsKey).Select(n => byName[n]).ToArray();
                if (group.Length == 0) continue;

                lines.AppendLine();
                lines.AppendLine($"{title}:");
                foreach (var c in group)
                {
                    AppendHelpEntry(lines, c);
                    emitted.Add(c.Name);
                }
            }

            var rest = all.Where(c => !emitted.Contains(c.Name)).ToArray();
            if (rest.Length > 0)
            {
                lines.AppendLine();
                lines.AppendLine("Other:");
                foreach (var c in rest)
                    AppendHelpEntry(lines, c);
            }

           return Task.FromResult(new CommandResult { Message = lines.ToString().TrimEnd() });
        }

        /// <summary>
        /// Renders one command as "  /name <args>   description", wrapping the description
        /// under a hanging indent. When the usage string is too wide for the column, the
        /// command name alone heads the entry and the full usage follows on its own line.
        /// </summary>
        static void AppendHelpEntry(System.Text.StringBuilder sb, RegisteredCommand c)
        {
            const string indent = "  ";
            string hanging = new string(' ', indent.Length + HelpUsageColumn + 2);
            bool usageFits = c.Usage.Length <= HelpUsageColumn;
            string left = usageFits ? c.Usage : c.Name;

            var desc = WrapText(c.Description, HelpWrapWidth - hanging.Length);
            sb.AppendLine($"{indent}{left.PadRight(HelpUsageColumn)}  {desc[0]}");
            for (int i = 1; i < desc.Count; i++)
                sb.AppendLine($"{hanging}{desc[i]}");

            if (!usageFits)
            {
                foreach (string line in WrapText($"usage: {c.Usage}", HelpWrapWidth - hanging.Length))
                    sb.AppendLine($"{hanging}{line}");
            }
        }

        /// <summary>Greedy word wrap. Always returns at least one (possibly empty) line.</summary>
        static List<string> WrapText(string text, int width)
        {
            var result = new List<string>();
            if (width < 8) width = 8;
            text = (text ?? string.Empty).Trim();
            if (text.Length == 0) { result.Add(string.Empty); return result; }

            var current = new System.Text.StringBuilder();
            foreach (string word in text.Split((char[])null, StringSplitOptions.RemoveEmptyEntries))
            {
                if (current.Length > 0 && current.Length + 1 + word.Length > width)
                {
                    result.Add(current.ToString());
                    current.Clear();
                }
                if (current.Length > 0) current.Append(' ');
                current.Append(word);
            }
            if (current.Length > 0) result.Add(current.ToString());
            return result;
        }

        // -- /history [count|all|a-b] --------------------------------------------------

        /// <summary>How many sessions /history lists when no count is given.</summary>
        internal const int DefaultHistoryCount = 20;

        /// <summary>The registered usage and the error text both come from here.</summary>
        internal const string HistoryUsage = "/history [count|all|a-b]";

        /// <summary>
        /// Which sessions /history lists: <see cref="Start"/> through <see cref="End"/>, 1-based
        /// and inclusive in the most-recent-first numbering /resume &lt;n&gt; uses.
        /// <see cref="End"/> may exceed the list (the handler clamps it).
        /// </summary>
        internal readonly record struct HistorySelection(int Start, int End, bool IsRange);

        /// <summary>
        /// /history's optional argument: none → 1-<see cref="DefaultHistoryCount"/>, a positive
        /// integer n → 1-n, "all" → every session, "a-b" (1 ≤ a ≤ b) → sessions a through b.
        /// Null when the argument is invalid.
        /// </summary>
        internal static HistorySelection? ParseHistorySelection(string[] args)
        {
            if (args == null || args.Length == 0) return new HistorySelection(1, DefaultHistoryCount, false);
            string arg = args[0];
            if (string.Equals(arg, "all", StringComparison.OrdinalIgnoreCase))
                return new HistorySelection(1, int.MaxValue, false);

            var range = System.Text.RegularExpressions.Regex.Match(arg, @"^(\d+)-(\d+)$");
            if (range.Success)
            {
                if (int.TryParse(range.Groups[1].Value, out int a) && int.TryParse(range.Groups[2].Value, out int b)
                    && a >= 1 && b >= a)
                    return new HistorySelection(a, b, true);
                return null;
            }

            return int.TryParse(arg, out int n) && n > 0 ? new HistorySelection(1, n, false) : null;
        }

        /// <summary>
        /// The session list /history numbers and /resume indexes — one source, so the number
        /// shown by any /history listing (default, count or all) resolves to the same session.
        /// </summary>
        static Task<SessionSummary[]> ListSessionsAsync(CommandContext ctx)
            => ctx.HistoryStore.ListSessionsAsync(ctx.MachineName);

        static async Task<CommandResult> HistoryHandler(string[] args, CommandContext ctx)
        {
            if (ctx.HistoryStore == null)
                return new CommandResult { Message = "History is not enabled.", IsError = true };

            HistorySelection? parsed = ParseHistorySelection(args);
            if (parsed == null)
                return new CommandResult
                {
                    Message = $"Usage: {HistoryUsage}  (count: a positive integer; all: every session; " +
                              "a-b: sessions a through b, e.g. 21-40, with 1 <= a <= b)",
                    IsError = true,
                };
            HistorySelection sel = parsed.Value;

            try
            {
                var sessions = await ListSessionsAsync(ctx);
                if (sel.IsRange && sel.Start > sessions.Length)
                    return new CommandResult { Message = $"No sessions in that range ({sessions.Length} total)." };
                int end = Math.Min(sessions.Length, sel.End);   // 1-based, inclusive
                if (end == 0)
                    return new CommandResult { Message = "No past sessions found." };

                var sb = new System.Text.StringBuilder();
                sb.AppendLine("Past sessions (most recent first):");
                for (int i = sel.Start - 1; i < end; i++)
                {
                    var s = sessions[i];
                    string title = string.IsNullOrEmpty(s.Title) ? "(untitled)" : s.Title;
                    // The store's LastActiveAt is UTC; the operator reads local wall-clock time
                    // (the same conversion /rewind's turn listing makes).
                    string date = s.LastActiveAt.ToLocalTime().ToString("MMM dd yyyy HH:mm");
                    // The id is here because --resume takes one and this is the only place to
                    // read it. The number stays: it is what /resume <n> takes, and it is
                    // shorter to type when you are already looking at the list.
                    sb.AppendLine($"  [{i + 1}] {title}  |  {date}  |  {s.MessageCount} messages");
                    sb.AppendLine($"      {s.SessionId}");
                }
                if (sel.IsRange)
                    sb.AppendLine($"  sessions {sel.Start}-{end} of {sessions.Length}");
                else if (sessions.Length > end)
                    sb.AppendLine($"  ... and {sessions.Length - end} more (showing {end} most recent) — use /history all to see every session");
                return new CommandResult { Message = sb.ToString().TrimEnd() };
            }
            catch (Exception ex)
            {
                return new CommandResult { Message = $"Failed to list sessions: {ex.Message}", IsError = true };
            }
        }

        // -- /resume <n> -----------------------------------------------------------

        static async Task<CommandResult> ResumeHandler(string[] args, CommandContext ctx)
        {
            if (ctx.HistoryStore == null)
                return new CommandResult { Message = "History is not enabled.", IsError = true };

            if (args.Length == 0)
                return new CommandResult
                {
                    Message = "Usage: /resume <n>  (run /history first to see session numbers)",
                    IsError = true,
                };

            if (!int.TryParse(args[0], out int n) || n < 1)
                return new CommandResult
                {
                    Message = "Usage: /resume <n>  (n must be a positive integer from /history listing)",
                    IsError = true,
                };

            try
            {
                // The FULL list, not the /history display cap: a number shown by
                // "/history 50" or "/history all" must resolve here too.
                var sessions = await ListSessionsAsync(ctx);
                if (n > sessions.Length)
                    return new CommandResult
                    {
                        Message = sessions.Length == 0
                            ? "No past sessions found."
                            : $"Session #{n} not found. Valid range: 1-{sessions.Length} (run /history to refresh).",
                        IsError = true,
                    };

                var session = sessions[n - 1];
                var messages = await ctx.HistoryStore.LoadSessionMessagesAsync(session.SessionId);
               if (messages.Length == 0)
                {
                    string sessionTitle = string.IsNullOrEmpty(session.Title) ? "(untitled)" : session.Title;
                    return new CommandResult { Message = $"Session \"{sessionTitle}\" has no messages to load." };
                }

                // The pairing lives in Core so the launch flag (--resume / --continue) and
                // this command run the same filter. It used to be inline here, which meant the
                // one piece of resume logic with any subtlety in it — segments, synthetic
                // rows, decoration stripping — was reachable only by typing into a terminal.
                var (roles, contents, skipped) = SessionResume.PairMessages(messages);
                int pairedCount = roles.Length;

                if (pairedCount == 0)
                {
                    string sessionTitle = string.IsNullOrEmpty(session.Title) ? "(untitled)" : session.Title;
                    return new CommandResult
                    {
                        Message = $"Session \"{sessionTitle}\" had {messages.Length} messages, but all were filtered out ({skipped} skipped)."
                    };
                }

                // PrependMessages is the LlmClient (no views); the transcript is a view and
                // the awaits above resumed this on a pool thread, so the replay is marshalled.
                ctx.PrependMessages(roles, contents);
                if (ctx.ReplayTranscript != null)
                    await RunOnUiAsync(ctx, () => ctx.ReplayTranscript(roles, contents));

                string title = string.IsNullOrEmpty(session.Title) ? "(untitled)" : session.Title;
                return new CommandResult
                {
                    Message = $"Resumed session: {title} ({pairedCount} messages loaded, {skipped} skipped)."
                            + "\n  " + SessionResume.ToolStateCaveat
                };
            }
            catch (Exception ex)
            {
                return new CommandResult { Message = $"Failed to resume session: {ex.Message}", IsError = true };
            }
        }

        // -- /title <text> ---------------------------------------------------------

        static async Task<CommandResult> TitleHandler(string[] args, CommandContext ctx)
        {
            if (ctx.HistoryStore == null)
                return new CommandResult { Message = "History is not enabled.", IsError = true };

            if (args.Length == 0)
                return new CommandResult { Message = "Usage: /title <text>", IsError = true };

           string text = string.Join(" ", args);
            if (string.IsNullOrWhiteSpace(text))
                return new CommandResult { Message = "Title cannot be empty.", IsError = true };

            try
            {
                await ctx.HistoryStore.SetSessionTitleAsync(ctx.SessionId, text.Trim());
                return new CommandResult { Message = $"Session title set: {text.Trim()}" };
            }
            catch (Exception ex)
            {
                return new CommandResult { Message = $"Failed to set title: {ex.Message}", IsError = true };
            }
        }

        // -- /rewind [n] ----------------------------------------------------------
        // Rewind is a FORK, not a delete: /rewind N copies everything before user turn N
        // into a NEW session and leaves the original in the store, recoverable with
        // /resume. The cut and the numbering are RewindPlanner's (pure, table-tested);
        // this handler does the I/O and reuses the EXACT /resume load path —
        // ResetConversation (what /new does) then PrependMessages + ReplayTranscript (what
        // /resume does) — so the forked context and transcript cannot drift from a resume
        // of the new session.

        static async Task<CommandResult> RewindHandler(string[] args, CommandContext ctx)
        {
            // /rewind files: apply the pending file-restore plan from the last /rewind N.
            // This is a user command (not a model tool), so it is allowed in Plan mode
            // and does not need the history store — it operates on the working tree.
            if (args.Length > 0 && args[0].Equals("files", StringComparison.OrdinalIgnoreCase))
                return await RewindFilesHandler(ctx);

            if (ctx.HistoryStore == null)
                return new CommandResult { Message = "History is not enabled.", IsError = true };

            // The listing is read-only, so it is allowed mid-turn; the fork is not.
            if (args.Length == 0)
            {
                try
                {
                    var messages = await ctx.HistoryStore.LoadSessionMessagesAsync(ctx.SessionId);
                    return new CommandResult { Message = RewindPlanner.ListTurnsText(messages) };
                }
                catch (Exception ex)
                {
                    return new CommandResult { Message = $"Failed to list turns: {ex.Message}", IsError = true };
                }
            }

            if (!int.TryParse(args[0], out int n) || n < 1)
                return new CommandResult
                {
                    Message = "Usage: /rewind [n|files]  (no argument lists turns; n rewinds to BEFORE turn n; files restores the pending file plan)",
                    IsError = true,
                };

            if (ctx.IsTurnRunning)
                return new CommandResult
                {
                    Message = "/rewind is not available while a turn is running — Esc to cancel it first.",
                    IsError = true,
                };

            if (ctx.AdoptSessionId == null)
                return new CommandResult
                {
                    Message = "Session switching is not available in this host.",
                    IsError = true,
                };

            try
            {
                var messages = await ctx.HistoryStore.LoadSessionMessagesAsync(ctx.SessionId);

                // The fork gets a fresh id BEFORE the plan is cut. Nothing has read it yet —
                // ctx.SessionId is a snapshot taken when the command context was built, and
                // the live writers resolve SessionId.Get() per turn — so adopting it here
                // splits nothing. The planner stamps the copy with it (and the write time),
                // so the rows that reach the store are exactly the rows the plan says.
                string newId = SessionId.NewId();
                var plan = RewindPlanner.Build(messages, n, newId, DateTime.UtcNow, out string error);
                if (plan == null)
                    return new CommandResult { Message = error, IsError = true };

                if (plan.MessagesToCopy.Length > 0)
                    await ctx.HistoryStore.SaveMessagesAsync(plan.MessagesToCopy);
                await ctx.HistoryStore.UpsertSessionAsync(newId, ctx.MachineName);
                // The fork's title names its origin — the turn AND the original session's
                // short id — so it is findable in /history (a bare "#2" says nothing about
                // which session #2 was in).
                await ctx.HistoryStore.SetSessionTitleAsync(
                    newId, RewindPlanner.BuildTitle(
                        await CurrentSessionTitle(ctx), messages, n, ShortId(ctx.SessionId)));

                // The original is untouched in the store from here on: a fork, recoverable
                // with /history + /resume. Files on disk are never touched by this command.

                // Reset exactly what /new resets, then adopt the fork's id before anything
                // loads into the fresh context. The reset clears the transcript model and
                // swaps UI-owned state, so it runs on the UI thread — and is AWAITED: it
                // deletes SessionId.Get()'s image folder and resets the id, so it must finish
                // (on the OLD id) before the adopt, and its ClearHistory before the prepend.
                await RunOnUiAsync(ctx, () => ctx.ResetConversation());
                ctx.AdoptSessionId(newId);

                // Load-into-context + replay-into-transcript through the SAME path /resume
                // uses, with the planned rows — not a second read, so the transcript cannot
                // disagree with the context behind it.
                var (roles, contents, skipped) = SessionResume.PairMessages(plan.MessagesToCopy);
                if (roles.Length > 0)
                {
                    // PrependMessages is the LlmClient (thread-safe); the transcript is a
                    // terminal view, so it goes through the UI-thread seam — the awaits above
                    // resumed this on a pool thread.
                    ctx.PrependMessages(roles, contents);
                    if (ctx.ReplayTranscript != null)
                        await RunOnUiAsync(ctx, () => ctx.ReplayTranscript(roles, contents));
                }

                // Turn N's prompt goes BACK into the input box — not sent — so it can be
                // edited and re-sent as the fork's first new turn. The input box is a view:
                // same seam, same reason.
                if (ctx.SetInputBoxText != null)
                    await RunOnUiAsync(ctx, () => ctx.SetInputBoxText(plan.RestoredPrompt));

                // ── Repo memory: the conversation fork cut the rows; this cuts the files ──
                // The rows of the abandoned turns may have called save_memory, which wrote a
                // topic file + an index entry — and the index is in EVERY conversation's
                // system prompt, so the abandoned branch would leak back in through memory.
                // Restore the ORIGINAL session's turn-N checkpoint (memory as it was BEFORE
                // turn N ran), and hand the fork turns 1..N-1 so a later /rewind inside the
                // fork works. File IO only — no views touched, so no UI-thread seam needed.
                // Absent roots (a host that does not wire them) leave memory unchanged and
                // the message says so. Failures never break the fork: the conversation is
                // already cut when this runs.
                string memoryLine;
                try
                {
                    if (string.IsNullOrEmpty(ctx.MemoryCheckpointRoot) ||
                        string.IsNullOrEmpty(ctx.MemoryRoot))
                    {
                        memoryLine = "Memory: checkpoints unavailable — unchanged.";
                    }
                    else
                    {
                        var checkpoints = new MemoryCheckpoint(
                            ctx.MemoryCheckpointRoot, ctx.SessionId, ctx.MemoryRoot);
                        // The fork gets the original's checkpoints for turns 1..N-1 first:
                        // the fork's own turn numbering starts after what it inherited, so a
                        // later /rewind inside the fork restores from ITS copies of the
                        // original's early turns.
                        checkpoints.CopyCheckpoints(ctx.SessionId, newId, n - 1);
                        // The file-tree twin (part 2b): the fork gets the original's file
                        // checkpoint REFS for turns 1..N-1 — the same commits, just re-pointed
                        // under the fork's session id, so a /rewind inside the fork restores
                        // from them. The manifests are copied by CopyCheckpoints above.
                        var fileCp = new FileCheckpoint(
                            ctx.MemoryCheckpointRoot, ctx.SessionId, ctx.WorkingDirectory);
                        fileCp.CopyRefs(ctx.SessionId, newId, n - 1);
                        var restored = checkpoints.Restore(ctx.SessionId, n);
                        memoryLine = restored != null
                            ? restored.Value.detail
                            : $"Memory: no checkpoint for turn {n} — unchanged";
                    }
                }
                catch (Exception mex)
                {
                    memoryLine = $"Memory restore failed ({mex.Message}) — unchanged.";
                }

                // ── Git file checkpoints (part 2b): list the working-file diff ──
                // The conversation fork cut the rows; the memory restore cut the memory
                // files; this lists the WORKING-FILE diff between now and the original
                // session's turn-N file checkpoint. The user can then /rewind files to
                // apply it. Nothing is written yet — the plan is staged in TUI state.
                // Absent roots or a non-repo working directory leave files unchanged and
                // the message says so. Failures never break the fork.
                string fileLine;
                try
                {
                    if (string.IsNullOrEmpty(ctx.MemoryCheckpointRoot) ||
                        string.IsNullOrEmpty(ctx.WorkingDirectory))
                    {
                        fileLine = "Files: checkpoints unavailable — unchanged.";
                    }
                    else
                    {
                        var fileCp = new FileCheckpoint(
                            ctx.MemoryCheckpointRoot, ctx.SessionId, ctx.WorkingDirectory);
                        var diff = await fileCp.ComputeRestoreDiffAsync(ctx.SessionId, n);
                        if (diff == null)
                        {
                            fileLine = $"Files: no file checkpoint for turn {n} — unchanged.";
                        }
                        else if (diff.Count == 0)
                        {
                            fileLine = "Files: no changes since turn " + n + " — nothing to restore.";
                        }
                        else
                        {
                            // Store the pending restore plan (session id, repo root,
                            // checkpoint commit, path list) in TUI state. /rewind files
                            // will apply it. The repo root and commit come from the
                            // manifest the diff read.
                            var manifest = ManifestForSession(
                                ctx.MemoryCheckpointRoot, ctx.SessionId, n);
                            if (manifest != null && manifest.Status == "ok" &&
                                !string.IsNullOrEmpty(manifest.RepoRoot) &&
                                !string.IsNullOrEmpty(manifest.CommitSha))
                            {
                                // Stamped with the FORK's id: the fork is the session
                                // live when /rewind files runs (adopted above). The repo
                                // root, commit and paths come from the ORIGINAL session's
                                // turn-N manifest.
                                ctx.FileRestorePlan = new PendingFileRestorePlan
                                {
                                    SessionId = newId,
                                    RepoRoot = manifest.RepoRoot,
                                    CheckpointCommit = manifest.CommitSha,
                                    TurnNumber = n,
                                    Paths = new List<FileCheckpoint.FileDiffEntry>(diff),
                                };
                            }

                            fileLine = FormatFileDiffListing(diff, n);
                        }
                    }
                }
                catch (Exception fex)
                {
                    fileLine = $"Files: checkpoint read failed ({fex.Message}) — unchanged.";
                }

                return new CommandResult
                {
                    Message = $"Rewound to before turn {n} (new session {ShortId(newId)}). " +
                              "Original kept — /resume <n> to go back. " +
                              memoryLine + " " +
                              fileLine
                              + (skipped > 0 ? $" ({skipped} rows skipped on load)." : ""),
                };
            }
            catch (Exception ex)
            {
                return new CommandResult { Message = $"Failed to rewind: {ex.Message}", IsError = true };
            }
        }

        // -- /rewind files --------------------------------------------------------
        // Applies the pending file-restore plan from the last /rewind N. Refuses while a
        // turn is running, when no plan is pending, or when the plan belongs to a
        // different session. Allowed in Plan mode (it's a user command, not a model tool).

        static async Task<CommandResult> RewindFilesHandler(CommandContext ctx)
        {
            if (ctx.IsTurnRunning)
                return new CommandResult
                {
                    Message = "/rewind files is not available while a turn is running — Esc to cancel it first.",
                    IsError = true,
                };

            var plan = ctx.FileRestorePlan;
            if (plan == null)
                return new CommandResult
                {
                    Message = "No pending file-restore plan. Run /rewind <n> first to stage one.",
                    IsError = true,
                };

            if (!string.Equals(plan.SessionId, ctx.SessionId, StringComparison.Ordinal))
            {
                ctx.FileRestorePlan = null;
                return new CommandResult
                {
                    Message = $"The pending plan belongs to session {ShortId(plan.SessionId)}, not the current session {ShortId(ctx.SessionId)}. The plan was cleared.",
                    IsError = true,
                };
            }

            if (plan.Paths.Count == 0)
            {
                ctx.FileRestorePlan = null;
                return new CommandResult
                {
                    Message = "The pending plan is empty — nothing to restore.",
                };
            }

            try
            {
                var fileCp = new FileCheckpoint(
                    MemoryCheckpoint.DefaultRoot(), ctx.SessionId, ctx.WorkingDirectory);
                var (restored, deleted, errors) = await fileCp.ApplyRestoreAsync(
                    plan.RepoRoot, plan.CheckpointCommit, plan.Paths);

                ctx.FileRestorePlan = null; // clear the plan

                string msg = $"Restored {restored} file(s), deleted {deleted} file(s) to turn {plan.TurnNumber}.";
                if (errors.Length > 0)
                    msg += $" Some files had problems: {errors}";
                return new CommandResult { Message = msg };
            }
            catch (Exception ex)
            {
                return new CommandResult
                {
                    Message = $"File restore failed: {ex.Message}",
                    IsError = true,
                };
            }
        }

        /// <summary>
        /// Format the file-diff listing for the /rewind N output: one line per differing
        /// path with A/M/D status, a flag on paths that also differ from the newest
        /// checkpoint ("possibly your own edit"), capped at 30 lines.
        /// </summary>
        static string FormatFileDiffListing(IReadOnlyList<FileCheckpoint.FileDiffEntry> diff, int turnNumber)
        {
            const int maxLines = 30;
            var sb = new System.Text.StringBuilder();
            sb.AppendLine($"Files changed since turn {turnNumber}:");

            int shown = 0;
            foreach (var entry in diff)
            {
                if (shown >= maxLines)
                {
                    sb.Append($"  +{diff.Count - maxLines} more");
                    break;
                }
                string flag = entry.PossiblyOwnEdit ? "  [changed since last turn — possibly your own edit]" : "";
                sb.Append($"  {entry.Status}  {entry.Path}{flag}");
                sb.AppendLine();
                shown++;
            }

            sb.Append($"  /rewind files to restore these, or leave them.");
            return sb.ToString().TrimEnd();
        }

        /// <summary>
        /// Load the files-manifest.json for a session's turn, or null when absent.
        /// Exposed for the /rewind N handler to read the repo root and commit sha.
        /// </summary>
        static FileCheckpointFilesManifest ManifestForSession(string checkpointRoot, string sessionId, int turn)
        {
            try
            {
                string dir = Path.Combine(checkpointRoot, sessionId, $"turn-{turn}");
                if (!Directory.Exists(dir)) return null;
                string path = Path.Combine(dir, "files-manifest.json");
                if (!File.Exists(path)) return null;
                var json = File.ReadAllText(path);
                return System.Text.Json.JsonSerializer.Deserialize<FileCheckpointFilesManifest>(json);
            }
            catch { return null; }
        }

        /// <summary>
        /// The files-manifest shape (mirrors FileCheckpoint's internal manifest class).
        /// </summary>
        sealed class FileCheckpointFilesManifest
        {
            public int Turn { get; set; }
            public string SessionId { get; set; }
            public string RepoRoot { get; set; }
            public string CommitSha { get; set; }
            public string TreeSha { get; set; }
            public string Status { get; set; }
            public string TakenAt { get; set; }
            public int SameAsTurn { get; set; }
        }

        /// <summary>
        /// Route a UI effect through the host's UI-thread seam; the Task completes once the
        /// effect has run. When the seam is absent (a test fake with no terminal) the effect
        /// runs inline — the seam, not the handler, is what keeps view access on the UI
        /// thread, so a fake that skips it is the bug the threading-seam tests catch.
        /// </summary>
        static Task RunOnUiAsync(CommandContext ctx, Action action)
        {
            if (ctx.RunOnUiThread != null) return ctx.RunOnUiThread(action) ?? Task.CompletedTask;
            action();
            return Task.CompletedTask;
        }

        /// <summary>
        /// The current session's title, for the fork's title line. Read fresh when the store
        /// allows it; "" (→ the first prompt) when it does not — a title lookup must never
        /// veto a rewind.
        /// </summary>
        static async Task<string> CurrentSessionTitle(CommandContext ctx)
        {
            try
            {
                foreach (var s in await ctx.HistoryStore.ListSessionsAsync(ctx.MachineName))
                    if (s != null && string.Equals(s.SessionId, ctx.SessionId, StringComparison.OrdinalIgnoreCase))
                        return s.Title ?? string.Empty;
            }
            catch { /* best-effort — fall through to the first-prompt title */ }
            return string.Empty;
        }

        /// <summary>The id the way it is read from a listing: the trailing segment after the last dash.</summary>
        static string ShortId(string id)
        {
            int dash = (id ?? string.Empty).LastIndexOf('-');
            return dash < 0 ? id : id.Substring(dash + 1);
        }

        // -- /resolve accept_proposed|accept_current|cancel ------------------------
        // Resolves a pending three-way-merge conflict surfaced when a write was
        // blocked. The host performs the action and returns a status string, which
        // the dispatcher renders — keeping a single output path like every command.
        static Task<CommandResult> ResolveHandler(string[] args, CommandContext ctx)
        {
            if (ctx.ResolveConflict == null)
                return Task.FromResult(new CommandResult
                {
                    Message = "Conflict resolution is not available in this host.",
                    IsError = true,
                });

            if (args.Length == 0)
                return Task.FromResult(new CommandResult
                {
                    Message = "Usage: /resolve accept_proposed | accept_current | cancel",
                    IsError = true,
                });

            string choice = args[0].Trim().ToLowerInvariant();
            if (choice != "accept_proposed" && choice != "accept_current" && choice != "cancel")
                return Task.FromResult(new CommandResult
                {
                    Message = "Usage: /resolve accept_proposed | accept_current | cancel",
                    IsError = true,
                });

            string message = ctx.ResolveConflict(choice);
            bool isError = message != null && message.StartsWith("[MERGE ERROR]", StringComparison.Ordinal);
            return Task.FromResult(new CommandResult { Message = message ?? string.Empty, IsError = isError });
        }

        // -- /debug ... ------------------------------------------------------------
        // Thin pass-through to the host's DAP orchestration. The host returns an
        // immediate status line; live debug output streams via AppendOutput.
        static async Task<CommandResult> DebugHandler(string[] args, CommandContext ctx)
        {
            if (ctx.DebugCommand == null)
                return new CommandResult { Message = "Debugging is not available in this host.", IsError = true };

            if (args.Length == 0)
                return new CommandResult
                {
                    Message = "Usage: /debug launch|attach|break|continue|step|stepin|stepout|inspect|stack|eval|detach|stop",
                    IsError = true,
                };

            string message = await ctx.DebugCommand(args);
            bool isError = message != null &&
                (message.StartsWith("Usage:", StringComparison.Ordinal) ||
                 message.StartsWith("[DEBUG ERROR]", StringComparison.Ordinal) ||
                 message.IndexOf("not available", StringComparison.OrdinalIgnoreCase) >= 0);
            return new CommandResult { Message = message ?? string.Empty, IsError = isError };
        }

        // -- /cls ------------------------------------------------------------------
        // UI-only screen clear. Distinct from /clear, which resets the conversation.
        // The host re-seeds a one-line confirmation, so this returns no message.
        static Task<CommandResult> ClsHandler(string[] args, CommandContext ctx)
        {
            if (ctx.ClearScreen == null)
                return Task.FromResult(new CommandResult { Message = "Clear is not available in this host.", IsError = true });
            ctx.ClearScreen();
            return Task.FromResult(new CommandResult { Message = string.Empty });
        }
    }
}
