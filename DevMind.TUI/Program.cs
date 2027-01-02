// File: Program.cs  v4.2
// Copyright (c) iOnline Consulting LLC. All rights reserved.
//
// Terminal.Gui v2 TUI for DevMind.
// Drives DevMind.Core's agentic engine through IAgenticHost + ILoopCallbacks.
//
// Layout:
//   Row 0: Output area (gui-cs/Editor, fills remaining space)
//   Row 1: Input box (TuiInputBox, bordered, grows 1..6 rows)
//   Row 2: Status bar (TuiStatusBar, composed labels)
//
// Launch:
//   dotnet run --project DevMind.TUI -- --dir C:\path\to\project
//   dotnet run --project DevMind.TUI -- --endpoint http://127.0.0.1:1234/v1 --api-key lm-studio
//
// Environment variables (same as CLI):
//   DEVMIND_ENDPOINT     — LLM endpoint URL (overrides default)
//   DEVMIND_API_KEY      — API key (overrides default)
//   DEVMIND_SERVER_TYPE  — force backend (vllm|llama|lmstudio|custom); overrides auto-detection

// Suppress obsolete warnings for Terminal.Gui v2 legacy APIs.
#pragma warning disable CS0618

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Terminal.Gui.App;
using Terminal.Gui.Input;
using Terminal.Gui.ViewBase;
using Terminal.Gui.Views;
using Terminal.Gui.Editor.Document;
using GuiEditor = Terminal.Gui.Editor.Editor;

namespace DevMind
{
   internal static class Program
    {
        // Global TUI config — loaded at startup, persisted by slash commands.
        static TuiConfig _config;

        // The session's external MCP servers (null when none are configured). Static like
        // _config because BuildCombinedSystemPrompt is static and adds the MCP line from it.
        static IMcpClientManager _mcpClients;

        // ── Ctrl+C / Esc state machine ──────────────────────────────────────────
        // Tracks whether a turn is currently running (set around RunTurnAsync calls).
        static bool _isTurnRunning;

        // Turns actually written to the history store this session. The exit hint prints
        // only when this is non-zero: the id of a session nobody said anything in is an id
        // for nothing, and offering it invites a --resume that reopens silence.
        static int _turnsSaved;

        /// <summary>How long a transient status-bar message stays up before Ready returns.</summary>
        const int StatusFlashMilliseconds = 2500;

        /// <summary>Supersession token: only the newest flash restores the status bar.</summary>
        static int _statusFlashToken;

        // Steering: the same mailbox the headless agent uses for devmind_task_steer, so the
        // TUI and a delegated job behave identically at an iteration boundary rather than
        // growing two implementations of "is a turn running".
        //
        // Opened and closed inside RunTurnAsync, NOT beside every _isTurnRunning site. That
        // flag is also set for /digest and the two /library operations, which are busy but
        // have no iteration boundaries to fold a steer into — they are not steerable, and
        // their input box stays disabled. RunTurnAsync is the one agentic loop both
        // steerable paths (a plain send and /t) funnel through, so opening the window there
        // cannot drift from the loop's actual lifetime.
        static readonly SteerMailbox _steerMailbox = new SteerMailbox();

        // Turn clock: advances once per user turn at the boundary (TurnClock.BeginTurn),
        // never per agentic-loop iteration, and not again on an ask_caller answer (same turn).
        static TurnClock _turnClock = new();

        // Repo-memory checkpoints for /rewind (part 2a): one MemoryCheckpoint per session,
        // built lazily on the first turn under that session's id — /rewind forks adopt a new
        // id mid-process, so a single field keyed by session id is what keeps the fork's
        // snapshots in the fork's folder from the first of ITS turns on.
        static MemoryCheckpoint _memoryCheckpoints;
        static string _memoryCheckpointsSession;
        static string _memoryRootLastSeen;

        // Git file checkpoints for /rewind (part 2b): the file-tree twin of the
        // memory checkpoints above — same per-session keying, same turn number
        // (RewindPlanner.NextTurnNumber), same turn-start moment, a different
        // payload: a detached git commit of the working tree instead of copied
        // files. The working directory must be inside a git repo; otherwise the
        // capture records "no-repo" and /rewind says so.
        static FileCheckpoint _fileCheckpoints;
        static string _fileCheckpointsSession;
        static string _fileCheckpointsDirLastSeen;

        /// <summary>
        /// The checkpoint writer for the session a turn is about to run under. Rebuilt when
        /// the session id changes (a /rewind fork adopted one) or the working directory does
        /// (/dir moved the memory set). This is only the per-session FOLDER the snapshots
        /// land in; the turn NUMBER is per-session too — RewindPlanner.NextTurnNumber over
        /// the session's stored rows (NOT a process-wide counter), so a fork's turns and a
        /// resumed session's turns are numbered by their own history.
        /// </summary>
        static MemoryCheckpoint GetMemoryCheckpoints(TuiOptions options, string sessionId)
        {
            if (_memoryCheckpoints == null ||
                !string.Equals(_memoryCheckpointsSession, sessionId, StringComparison.Ordinal) ||
                !string.Equals(_memoryRootLastSeen, options.WorkingDirectory, StringComparison.Ordinal))
            {
                _memoryCheckpointsSession = sessionId;
                _memoryRootLastSeen = options.WorkingDirectory;
                _memoryCheckpoints = new MemoryCheckpoint(
                    MemoryCheckpoint.DefaultRoot(), sessionId, options.WorkingDirectory);
            }
            return _memoryCheckpoints;
        }

        /// <summary>
        /// The file-checkpoint writer for the session a turn is about to run under —
        /// rebuilt on a session change (/rewind fork) or a working-directory change
        /// (/dir moved the repo), exactly like <see cref="GetMemoryCheckpoints"/>.
        /// </summary>
        static FileCheckpoint GetFileCheckpoints(TuiOptions options, string sessionId)
        {
            if (_fileCheckpoints == null ||
                !string.Equals(_fileCheckpointsSession, sessionId, StringComparison.Ordinal) ||
                !string.Equals(_fileCheckpointsDirLastSeen, options.WorkingDirectory, StringComparison.Ordinal))
            {
                _fileCheckpointsSession = sessionId;
                _fileCheckpointsDirLastSeen = options.WorkingDirectory;
                _fileCheckpoints = new FileCheckpoint(
                    MemoryCheckpoint.DefaultRoot(), sessionId, options.WorkingDirectory);
            }
            return _fileCheckpoints;
        }
        // Double-press-to-exit: armed after first Ctrl+C when idle.
        static bool _ctrlCArmed;
        static DateTime _ctrlCArmedTime;
        // Armed-state expiry (seconds). Second press must land within this window.
        const int CtrlCArmedExpirySeconds = 3;

        // Clear the armed state and any warning message. Called on any user activity
        // (typing, submitting, state change) so the warning doesn't persist.
        /// <summary>
        /// The one route by which the approval mode changes: /mode and the Shift+Tab binding
        /// both come through here. Applies it to the live options the executor reads at its
        /// next dispatch, persists it, and reports it twice — a timed status-bar flash, and a
        /// transcript line.
        /// <para>
        /// Both reports are deliberate. The flash is gone in seconds, so an accidental
        /// Shift+Tab would otherwise be silent, leaving someone wondering why the agent
        /// started stopping at every write. The transcript line is the record that survives,
        /// positioned in the conversation at the moment it changed.
        /// </para>
        /// </summary>
        static void ApplyApprovalMode(
            ApprovalMode mode, TuiOptions options, TuiAgenticHost host,
            TuiStatusBar statusBar, IApplication app)
        {
            ApprovalModeControl.Apply(mode, options, _config);

            host.AppendOutputLocal(
                ApprovalModeControl.TranscriptLine(mode),
                mode == ApprovalMode.Auto ? OutputColor.Dim : OutputColor.Warning);

            statusBar.SetApprovalMode(mode);
            FlashStatus(app, statusBar, ApprovalModeControl.StatusFlash(mode));
        }

        /// <summary>
        /// Shows a message in the status bar and restores the previous state after a moment.
        /// Same shape as the Ctrl+C "press again to exit" transient, but time-based rather
        /// than keypress-based: nothing follows a mode toggle to clear it.
        /// <para>
        /// The restore is skipped while a turn is running, because the turn owns the status
        /// text ("Processing…", the iteration chip) and stamping Ready over it mid-stream
        /// would report the session as idle while it is not.
        /// </para>
        /// </summary>
        static void FlashStatus(IApplication app, TuiStatusBar statusBar, string message)
        {
            statusBar.SetBusy(message);

            int token = System.Threading.Interlocked.Increment(ref _statusFlashToken);
            _ = Task.Run(async () =>
            {
                await Task.Delay(StatusFlashMilliseconds).ConfigureAwait(false);

                // A newer flash (or a turn starting) supersedes this one's restore, so two
                // quick toggles do not leave the bar cleared a beat after the second.
                if (System.Threading.Volatile.Read(ref _statusFlashToken) != token) return;
                if (_isTurnRunning) return;

                app.Invoke(() => statusBar.SetReady());
            });
        }

        static void ClearCtrlCArmed(IApplication app, TuiStatusBar statusBar)
        {
            if (_ctrlCArmed)
            {
                _ctrlCArmed = false;
                _ctrlCArmedTime = default;
                app.Invoke(() => statusBar.SetReady());
            }
        }
        /// <summary>
        /// Draw a restored conversation into the transcript.
        /// <para>
        /// Display only. Nothing is re-saved, the turn clock does not move, and
        /// <c>_turnsSaved</c> is untouched — the model's history is exactly what the prepend
        /// built, and this is the same pairs made visible. Questions go through the echo the
        /// input loop uses and answers through the answer path, so the replay renders with the
        /// markdown, tables and ◆ lead a live turn would have had: it should be impossible to
        /// tell a replayed exchange from the one you watched arrive.
        /// </para>
        /// </summary>
        static void ReplayResumed(TuiAgenticHost host, string[] roles, string[] contents)
        {
            IReadOnlyList<ReplayStep> plan = ResumeReplay.Plan(roles, contents);
            if (plan.Count == 0) return;

            foreach (ReplayStep step in plan)
            {
                switch (step.Kind)
                {
                    case ReplayKind.User:
                        host.AppendOutputLocal($"\n> {step.Text}\n", OutputColor.Input);
                        break;

                    case ReplayKind.Answer:
                        host.AppendAnswer(step.Text);
                        break;

                    case ReplayKind.AnswerCollapsed:
                        // The live session collapsed this summary into one dim line because the
                        // model had already streamed it as prose. The replay draws the same thing:
                        // park the summary for /expand and record the collapsed stand-in entry.
                        host.Expansions.ParkAnswer(step.Text);
                        host.AppendCollapsedAnswer(step.Text);
                        break;

                    default:
                        // Everything above is drawn by the same code a live turn uses, so
                        // without this the operator cannot tell what they are adding to from
                        // what they are looking back at.
                        host.AppendOutputLocal("\n" + step.Text + "\n\n", OutputColor.Dim);
                        break;
                }
            }
        }

        /// <summary>
        /// Persist the answer the executor drew at the end of a turn as one more assistant
        /// row. The pairing that rebuilds a resume joins a segment's assistant rows, so this
        /// lands at the end of the exchange it answers. Nothing is written when nothing was
        /// drawn — an empty row on top of the empty row would say nothing twice.
        /// </summary>
        static async Task SaveDrawnAnswerAsync(TuiAgenticHost host, IHistoryStore historyStore,
                                               LlmClient llmClient, string sessionId,
                                               string machineName, CancellationToken token)
        {
            string answer = host.TakeAnswersForHistory();
            if (historyStore == null || string.IsNullOrWhiteSpace(answer) || token.IsCancellationRequested)
                return;

            try
            {
                await historyStore.SaveMessagesAsync(new[]
                {
                    new HistoryMessage
                    {
                        SessionId = sessionId,
                        MachineName = machineName,
                        TurnIndex = llmClient.CurrentTurn,
                        Role = "assistant",
                        Content = answer,
                        CreatedAt = DateTime.UtcNow,
                    },
                });
                await historyStore.UpsertSessionAsync(sessionId, machineName);
            }
            catch
            {
                // Non-fatal, like the per-iteration save: history must never break a turn.
            }
        }

        /// <summary>
        /// What a launch-time resume produced: the lines to print, and the pairs that were
        /// handed to the model. They travel together so the replay cannot be assembled from a
        /// second, differently-filtered read — a transcript that disagreed with the context
        /// behind it would be worse than the blank pane it replaced.
        /// </summary>
        sealed class ResumeOutcome
        {
            public List<(string Text, OutputColor Color)> Report { get; } =
                new List<(string, OutputColor)>();

            public string[] Roles { get; set; }
            public string[] Contents { get; set; }
        }

        /// <summary>
        /// Resolve <c>--resume &lt;id&gt;</c> / <c>--continue</c> at launch: adopt the session id,
        /// load its conversation, and prepend it. Returns the lines to print with the banner and
        /// the pairs the model was given, for the replay.
        /// </summary>
        /// <remarks>
        /// <para>
        /// Every failure here is reported and non-fatal. A flag that silently starts a fresh
        /// session is worse than one that refuses: the operator types their follow-up question
        /// into a conversation that has never heard of the thing they are following up on, and
        /// the first sign is an answer that makes no sense.
        /// </para>
        /// <para>
        /// The id is adopted BEFORE the conversation is loaded, so that a load failure still
        /// leaves the session pointing at the right place — and so that nothing between here
        /// and the first turn can resolve a different one.
        /// </para>
        /// </remarks>
        static ResumeOutcome ResolveResumeAtLaunch(
            TuiOptions options, IHistoryStore historyStore, LlmClient llmClient)
        {
            var outcome = new ResumeOutcome();
            var report = outcome.Report;
            bool wantsResume = !string.IsNullOrWhiteSpace(options.ResumeSessionId);

            if (!wantsResume && !options.ContinueLatest) return outcome;

            if (wantsResume && options.ContinueLatest)
            {
                report.Add(("[RESUME] --resume and --continue both given; they name different " +
                            "sessions. Starting a fresh session.\n", OutputColor.Error));
                return outcome;
            }

            if (historyStore is NullHistoryStore)
            {
                report.Add(("[RESUME] History is not enabled, so there is nothing to resume " +
                            "(set DEVMIND_HISTORY_ENABLED and a provider). Starting a fresh session.\n",
                            OutputColor.Warning));
                return outcome;
            }

            try
            {
                string machine = SessionId.GetMachineName();
                string targetId = options.ResumeSessionId?.Trim();
                SessionSummary[] sessions = historyStore.ListSessionsAsync(machine).GetAwaiter().GetResult();

                // The pick is SessionResume's, not this method's — "the most recent one" is a
                // contract with the store's ordering, and it is the kind of decision that is
                // silently wrong rather than loudly broken.
                SessionSummary target = SessionResume.SelectSession(sessions, targetId, options.ContinueLatest);

                if (target == null)
                {
                    if (options.ContinueLatest)
                    {
                        report.Add(("[RESUME] No past sessions on this machine. Starting a fresh session.\n",
                                    OutputColor.Warning));
                        return outcome;
                    }

                    report.Add(($"[RESUME] No session \"{targetId}\" on this machine. Starting a fresh session.\n",
                                OutputColor.Error));
                    // Naming the recent ids turns a dead end into a correction — the usual
                    // cause is a truncated or mistyped copy from /history.
                    int show = Math.Min(3, sessions.Length);
                    for (int i = 0; i < show; i++)
                        report.Add(($"          most recent: {sessions[i].SessionId}\n", OutputColor.Dim));
                    return outcome;
                }

                SessionId.Adopt(target.SessionId);

                HistoryMessage[] messages =
                    historyStore.LoadSessionMessagesAsync(target.SessionId).GetAwaiter().GetResult();
                var (roles, contents, skipped) = SessionResume.PairMessages(messages);

                string title = string.IsNullOrEmpty(target.Title) ? "(untitled)" : target.Title;

                if (roles.Length == 0)
                {
                    report.Add(($"[RESUME] {title} — {target.SessionId}: nothing to load " +
                                $"({messages.Length} rows, {skipped} skipped). New turns still append to it.\n",
                                OutputColor.Warning));
                    return outcome;
                }

                llmClient.PrependMessages(roles, contents);

                // The same arrays, kept for the replay. Not a copy and not a re-read: what is
                // drawn is exactly what the model was told.
                outcome.Roles = roles;
                outcome.Contents = contents;

                report.Add(($"[RESUME] {title} — {target.SessionId} " +
                            $"({roles.Length} messages loaded, {skipped} skipped)\n", OutputColor.Success));
                report.Add(($"          {SessionResume.ToolStateCaveat}\n", OutputColor.Dim));
                return outcome;
            }
            catch (Exception ex)
            {
                report.Add(($"[RESUME] Could not reach the history store: {ex.Message} " +
                            "Starting a fresh session.\n", OutputColor.Error));
                return outcome;
            }
        }

       static async Task<int> Main(string[] args)
        {
            // Load ~/.devmind.env before any env var reads.
            EnvFileLoader.Load();

            // Load global TUI config from %APPDATA%\devmind\devmind.json.
            _config = TuiConfig.Load();

            // Parse args — same pattern as CLI.
            var options = TuiOptions.FromArgs(args);

            // Apply config working directory (lower priority than CLI --dir).
            if (!string.IsNullOrEmpty(_config.WorkingDirectory) &&
                Directory.Exists(_config.WorkingDirectory))
            {
                // Only apply if --dir was not passed on the command line.
                if (Array.IndexOf(args, "--dir") < 0)
                    options.WorkingDirectory = _config.WorkingDirectory;
            }

            // Apply persisted depth cap (lower priority than CLI --max-depth). 0 means
            // "not set" in config; only override the default when a valid value was saved.
            if (_config.DepthCap > 0 && Array.IndexOf(args, "--max-depth") < 0)
                options.AgenticLoopMaxDepth = _config.DepthCap;

            // Apply persisted context limit (lower priority than CLI --context-limit). -1 means
            // "not set"; 0 = explicitly disabled; 1-99 = the limit percent.
            if (_config.ContextLimitPercent >= 0 && Array.IndexOf(args, "--context-limit") < 0)
                options.AgenticContextLimitPercent = _config.ContextLimitPercent;

            // Reasoning effort sent while /think (or /t) has thinking on: devmind.json
            // "reasoningEffort", else NONE - the request then carries enable_thinking only and the
            // model's or server's own default applies (H-84: the old "medium" fallback was a
            // Qwen3.8 Flash-Next template rule, and qwen4-35b-a3b-ultra raises on it). An
            // unrecognised value reads as none. No slash command — config-only.
            options.ReasoningEffort = ReasoningEffort.NormalizeOrNull(_config.ReasoningEffort);

            // Lets LlmClient recognise a served model with no thinking off switch (Muse Glimmer).
            options.ModelProfileAliases = _config.ModelProfileAliases;

            // Context file discovery.
            string devMindContext = LoadContextFile(options.WorkingDirectory);

           // Construct core objects.
            var llmClient = new LlmClient(options);
            llmClient.Configure(options.EndpointUrl, options.ApiKey);

            // History store — created from DEVMIND_HISTORY_* env vars.
            // Falls back to NullHistoryStore when history is disabled.
            var historyStore = HistoryStoreFactory.Create();
            try { historyStore.InitAsync().Wait(); } catch { /* non-fatal — NullHistoryStore fallback */ }

            // --resume / --continue. This runs HERE, before anything reads SessionId.Get(),
            // because adopting an id after a consumer has cached one splits the session in
            // two — which is the fork this feature exists to remove. Every failure is
            // reported and falls through to a fresh session; the lines are held and printed
            // with the banner, since there is no transcript to write to yet.
            ResumeOutcome resumed = ResolveResumeAtLaunch(options, historyStore, llmClient);

            // Saved copies of user-attached images, one folder per session under
            // %LOCALAPPDATA%\devmind\images. Resolves SessionId per save, so it follows /new.
            var imageStore = new SessionImageStore();

            var cts = new CancellationTokenSource();

            // The pending /rewind files plan, shared by every slash command's context (each
            // command builds a new one). Cleared when a model turn starts and when the
            // conversation resets — a stale plan applied later would overwrite newer work.
            var fileRestorePlanSlot = new FileRestorePlanSlot();

            // ── Terminal.Gui v2 Application ────────────────────────────────────────

            IApplication app = Application.Create();
            app.Init();

            // Input responsiveness. Terminal.Gui 2.4.4 throttles the main loop — which both
            // drains queued input (InputProcessor.ProcessQueue) and redraws — to
            // Application.MaximumIterationsPerSecond (default 25). ApplicationMainLoop.Iteration
            // enforces that cap with an UNCONDITIONAL Task.Delay(1000/IPS - iterationTime).Wait(),
            // so at 25/s a keystroke sits in the input queue up to ~40 ms before it is processed
            // and the field repaints — perceptible per-character lag, present on a fresh session.
            //
            // Verified against the decompiled 2.4.4 assembly (not guessed): a TextField keystroke
            // routes OnKeyDownNotHandled → InsertText(Key) → Text setter → Adjust(), which calls
            // only SetNeedsDraw() — never SetNeedsLayout(). So View.Layout returns false and
            // LayoutAndDraw issues a non-forced View.Draw that repaints ONLY the dirty input field;
            // the WordWrap output TextView is a clean sibling and is skipped (no per-key re-wrap).
            // The lag is therefore the iteration throttle, not a full-screen redraw.
            //
            // Raise the cap so input is serviced within a few ms. 200/s ⇒ a ~5 ms floor:
            // imperceptible, negligible idle CPU (an idle iteration draws nothing), and well clear
            // of the sub-millisecond range where the loop's `delay.Milliseconds > 0` guard would
            // collapse into a CPU-pinning busy spin.
            //
            // 200 (not the previous 750) is the documented sweet spot above: the main loop runs an
            // UNCONDITIONAL Task.Delay(...).Wait() every iteration, so each iteration allocates a Task
            // + timer registration inside Terminal.Gui. At 750/s that is ~5.4M allocations over a 2-hour
            // idle session feeding the framework's loop; 200/s cuts that ~3.75× while keeping the floor
            // at ~5 ms — already below the threshold of perceptible per-keystroke lag. Going lower
            // (30–60 Hz) would reintroduce the ~40 ms input lag this cap was raised to fix.
            Application.MaximumIterationsPerSecond = 200;

            // Paste-pipeline diagnostics (inert unless DEVMIND_TUI_DIAG is set).
            // Three rungs of the bracketed-paste ladder, outermost first:
            //   Driver.Paste  — the driver's input processor parsed ESC[200~…201~
            //   App.Paste     — ApplicationImpl.RaisePasteEvent reached (also logs which
            //                   view is focused — Command.Paste is invoked on THAT view)
            // The remaining rungs (View.Pasting, KeyDown Ctrl+V, InsertAtCaret) are
            // traced inside TuiInputBox. One paste attempt should light up a contiguous
            // prefix of this ladder; where the trace stops is where the chain is broken.
            if (app.Driver != null)
                app.Driver.Paste += (s, text) =>
                    TuiAgenticHost.Diag($"[PASTE] Driver.Paste len={text?.Length ?? -1}");

            // Main window.
            using Window window = new() { Title = "DevMind TUI — Enter send · Ctrl+Enter newline · Ctrl+C copies · Shift+Tab approval mode · F10 quits · Esc interrupts" };

           // Output pane — programmatically-written, non-interactive log (gui-cs/Editor).
            //
            // ReadOnly = true. Editor's ReadOnly is a COMMAND guard only — it blocks user
            // edit commands but NOT direct document mutation, so TuiAgenticHost appends via
            // Document.Insert(Document.TextLength, …) and the pane behaves as a true read-only
            // log. (This is the opposite of TextView 2.4.4, whose ReadOnly short-circuited
            // InsertText and forced the old ReadOnly=false hack.)
            //
            // CanFocus = false keeps the pane out of the tab order (input field is the only
            // tab stop) and non-interactive. WordWrap = true soft-wraps long lines; Editor
            // wraps per-viewport lazily (rope + incremental visual lines), so appends do not
            // re-wrap the whole transcript the way TextView did.
            //
            // Document MUST be assigned — Editor's backing TextDocument is null by default and
            // every append/CaretOffset call guards on it.
            GuiEditor outputView = new()
            {
                ReadOnly = true,
                CanFocus = false,
                Document = new TextDocument(), // assign before WordWrap so the wrap map builds against a real doc
                WordWrap = true,
                X = 0, Y = 0,
                Width = Dim.Fill(),
                Height = Dim.Fill() - 2, // leave room for input + status rows
            };

            // Black background. Editor's draw resolves the base/fill attribute from
            // GetAttributeForRole(Normal) (its Scheme.Normal); unstyled cells and the fill use
            // it. Pin Normal/Editable to light-gray-on-black so the pane is black; the per-span
            // colors set by OffsetColorTransformer take their black background from this same
            // scheme (TuiAgenticHost.ResolveAttribute reads Scheme.Normal.Background).
            var outputFg = new Terminal.Gui.Drawing.Color(0xCC, 0xCC, 0xCC);
            var outputBg = new Terminal.Gui.Drawing.Color(0x00, 0x00, 0x00);
            outputView.SetScheme(new Terminal.Gui.Drawing.Scheme(outputView.GetScheme())
            {
                Normal   = new Terminal.Gui.Drawing.Attribute(outputFg, outputBg),
                Editable = new Terminal.Gui.Drawing.Attribute(outputFg, outputBg),
            });


            // Multi-line bordered input box: Enter submits, Ctrl+Enter inserts a newline,
            // grows 1..6 content rows. Border blue when active.
            var inputBox = new TuiInputBox();

            // Shell-style prompt history: Up recalls submitted prompts, Down walks
            // forward. Persists as JSON Lines in the global dir (next to devmind.json);
            // the caller passes the resolved path so the class stays testable.
            inputBox.History = new PromptHistory(
                Path.Combine(DevMindPaths.GlobalDir, "prompt-history.jsonl"));

            // Output pane fills everything above the input box + status row.
            // The Dim.Height reference keeps the layout correct as the input box grows.
            outputView.Height = Dim.Fill(Dim.Height(inputBox.View) + 1);

            // WT bracketed-paste consumption (app level). Windows Terminal owns Ctrl+V
            // and injects the clipboard as a bracketed paste (ESC[200~…201~); the
            // keystroke never reaches the app. With the aligned 2.4.3/2.5.2 pairing,
            // Editor's own Command.Paste handler replaces core's DefaultPasteHandler
            // and reads the DRIVER clipboard, ignoring the bracketed payload — an
            // unnecessary failure surface. Consume the payload here instead:
            // IApplication.Paste fires before routing to the focused view and its
            // PasteEventArgs is cancellable, so insert the payload text directly into
            // the input box and mark the event handled. While a turn is running the
            // input is disabled (CanFocus=false) and the paste is swallowed.
            app.Paste += (s, e) =>
            {
                TuiAgenticHost.Diag($"[PASTE] App.Paste len={e.Text?.Length ?? -1} " +
                    $"focused={app.Navigation?.GetFocused()?.GetType().Name ?? "(null)"}");
                e.Handled = true;
                if (inputBox.View.CanFocus)
                    inputBox.InsertAtCaret(e.Text);
            };

            // Construct the host first — the status bar needs its LSP availability.
            var host = new TuiAgenticHost(options.WorkingDirectory, outputView, () => cts.Cancel());
            host.NearlineCache = llmClient.NearlineCache; // for the recall_cache tool

            // After a modal confirm dialog closes, the host hands focus back to the input box so
            // keys work again. (The non-blocking dialog is the real fix for the focus-loss freeze;
            // this just lands the cursor where the operator expects it.)
            host.FocusInputView = inputBox.View;

            // The patch card asks in Manual mode, so it needs the mode — read live from the
            // same options object ApprovalModeControl.Apply writes and the executor consults
            // at each dispatch. A value captured here would be the mode at launch, and /mode
            // or Shift+Tab mid-session would leave the card answering for the old one.
            host.ApprovalModeProvider = () => options.ApprovalMode;

            // Persisted tool-output line cap. -1 means "not set", so the host's own default
            // stands; 0 is a deliberate "uncapped" and must survive a restart like any other
            // setting.
            if (_config.OutputLineCap >= 0)
                host.OutputLineCap = _config.OutputLineCap;

            // Persisted prose width cap. 0 (or negative) is a deliberate "uncapped" and
            // must survive a restart like any other setting, so it is applied unconditionally.
            host.ProseMaxWidth = _config.ProseMaxWidth;

            // Status bar: composed-Labels row — state + hints left, LSP chip + context meter right.
            var (lspEnabled, lspLanguages) = host.GetLspStatus();
            var statusBar = new TuiStatusBar(ToolRegistry.ToolCount, lspEnabled, lspLanguages);

            // Add views to window.
            window.Add(outputView, inputBox.View, statusBar.Root);

            // "Jump to bottom" toast — appears at the bottom-right of the transcript while
            // the scroll pin is engaged (user wheeled up), mirroring Claude Code's hint.
            // Added AFTER outputView so it draws on top. Ctrl+End (below) and sending a
            // message both jump + resume following; the toast hides on the pin-release edge.
            var jumpToast = new Label
            {
                Text = " ▼ scrolled up — click or Ctrl+End: jump to bottom ",
                Visible = false,
            };
            // Left-click on the toast does exactly what Ctrl+End does. The Label's
            // default mouse binding forwards clicks to the next view when CanFocus
            // is false, so we handle the click in the View.MouseEvent event before
            // it gets there and mark it handled to stop propagation. Only the
            // LeftButtonClicked flag (a distinct MouseFlags value: press+release
            // with no repeat) is matched, so a double-click — which arrives as
            // LeftButtonDoubleClicked — does not re-trigger the jump.
            jumpToast.MouseEvent += (_, m) =>
            {
                if (m.Flags.HasFlag(Terminal.Gui.Input.MouseFlags.LeftButtonClicked))
                {
                    host.ScrollOutputToEnd();
                    m.Handled = true;
                }
            };
            jumpToast.X = Pos.AnchorEnd(jumpToast.Text.Length + 1);
            jumpToast.Y = Pos.Top(inputBox.View) - 1;
            jumpToast.SetScheme(new Terminal.Gui.Drawing.Scheme(jumpToast.GetScheme())
            {
                Normal = new Terminal.Gui.Drawing.Attribute(
                    new Terminal.Gui.Drawing.Color(0x00, 0x00, 0x00),
                    new Terminal.Gui.Drawing.Color(0xE0, 0xA8, 0x00)), // black on amber
            });
            window.Add(jumpToast);
            host.ScrollPinChanged += pinned =>
            {
                jumpToast.Visible = pinned;
                window.SetNeedsDraw();
            };

            // ── Slash-command autocomplete popup ────────────────────────────────
            // Drawn directly above the input box, on top of the transcript and the
            // toast (added last → highest Z). Driven by the input box's
            // SlashCompletion state machine; re-evaluated on every text change.
            var slashPopup = new SlashCompletionPopup();
            slashPopup.View.X = 0;
            slashPopup.View.Width = Dim.Fill();

            void UpdateSlashPopup()
            {
                // Available rows above the input box: from row 0 (window top border)
                // to the row just above the input box's top edge.
                int inputTop = (int)inputBox.View.Frame.Y;
                int available = Math.Max(0, inputTop - 1); // -1 for the window top border row
                slashPopup.Update(inputBox.Completion, available);
                slashPopup.PositionAboveInput(inputTop);
                window.SetNeedsDraw();
            }

            inputBox.CompletionChanged += UpdateSlashPopup;
            window.Add(slashPopup.View);

            // Build-version chip, pinned to the FAR RIGHT of the window's top border
            // (the title row). Lets the user confirm which binary is running — the git
            // short-hash in the suffix distinguishes builds. Read from the running .exe's
            // AssemblyInformationalVersion (git-stamped in Directory.Build.props, e.g.
            // "1.0.232+cb7a7927"). The border view is accessed the same way TuiInputBox
            // does (Border?.GetOrCreateView), and right-aligned with Pos.AnchorEnd like
            // TuiStatusBar's right group; dim gray on black matches the other chrome.
            string buildVersion = Assembly.GetEntryAssembly()?
                .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?
                .InformationalVersion;
            if (!string.IsNullOrEmpty(buildVersion))
            {
                string verText = "v" + buildVersion;
                View titleBar = window.Border?.GetOrCreateView();
                if (titleBar != null)
                {
                    var verLabel = new Label
                    {
                        Text = verText,
                        // Left edge at (Width - len - 1): text ends one column shy of the
                        // right corner glyph, which is left intact.
                        X = Pos.AnchorEnd(verText.Length + 1),
                        Y = 0,
                        Width = Dim.Auto(DimAutoStyle.Text, null, null),
                        Height = 1,
                        CanFocus = false,
                    };
                    verLabel.SetScheme(new Terminal.Gui.Drawing.Scheme(verLabel.GetScheme())
                    {
                        Normal = new Terminal.Gui.Drawing.Attribute(
                            new Terminal.Gui.Drawing.Color(0x88, 0x88, 0x88),
                            new Terminal.Gui.Drawing.Color(0x00, 0x00, 0x00)),
                    });
                    titleBar.Add(verLabel);
                }
            }

            // Construct callbacks with references to TUI views.
            var callbacks = new TuiLoopCallbacks(llmClient, statusBar, host, inputBox.View);
            var state = new LoopState();
            // Training-turn capture: Core owns the WHEN/call; the host supplies the logger from
            // config. Session id resolves at write time (so /new rolls to a fresh file).
            // Fails loudly at startup if enabled with a blank folder.
            JsonlTrainingLogger trainingLogger;
            try
            {
                trainingLogger = new JsonlTrainingLogger(
                    SessionId.Get, _config.TrainingLogEnabled, _config.TrainingLogFolder);
            }
            catch (ArgumentException ex)
            {
                Console.Error.WriteLine($"[ERROR] {ex.Message}");
                Environment.Exit(1);
                throw; // unreachable but satisfies flow analysis
            }
            var driver = new LoopDriver(llmClient, host, callbacks, options, state, trainingLogger);

            // External MCP servers (devmind.json "mcpServers"): ONE manager for the whole TUI
            // process, wired into the loop the same way as headless (LlmClient advertises,
            // LoopDriver executes). Parsing the config starts nothing. autoStart servers start in
            // the background once the window is up (window.Initialized, below the banner), so
            // startup never waits on one — and a dead server never delays it.
            var mcpConfigWarnings = new List<string>();
            var mcpConfigs = McpServerConfig.Load(mcpConfigWarnings.Add);
            McpClientManager mcpClients = mcpConfigs.Count > 0 ? new McpClientManager(mcpConfigs) : null;
            if (mcpClients != null)
            {
                llmClient.McpClients = mcpClients;
                driver.McpTools = mcpClients;
                _mcpClients = mcpClients;
                // /mcp restart re-reads the server's entry, so an edited allowlist takes effect.
                mcpClients.ConfigReloader = name =>
                {
                    foreach (var c in McpServerConfig.Load())
                        if (c.Name == name) return c;
                    return null;
                };
                // Relaunches (after a crash, or /mcp restart) and "not restarted" land in the
                // transcript the same way the autostart ready/failed lines do.
                mcpClients.Notice += notice =>
                    app.Invoke(() => host.AppendOutputLocal(notice.Text + "\n", OutputColor.Warning));
                var autoStartNames = McpTui.AutoStartNames(mcpConfigs);
                if (autoStartNames.Count > 0)
                    window.Initialized += (s, e) => _ = McpTui.BeginAutoStart(mcpClients, autoStartNames,
                        (line, color) => app.Invoke(() => host.AppendOutputLocal(line, color)));
            }

            // Word wrap is set directly at construction (WordWrap = true). Unlike TextView
            // 2.4.4 — whose wrap setter at viewport width 0 degenerated the wrap map and forced
            // a deferred SubViewsLaidOut enable plus an InsertionPoint reset — Editor computes
            // its wrap map lazily per draw against the live viewport, so enabling it before the
            // first layout is harmless. The SubViewsLaidOut re-fix handler is gone with the
            // reflection-based color stamping: OffsetColorTransformer re-applies colors during
            // every visual-line build, so wrap re-layouts (including window resize) recolor
            // automatically with no extra wiring.

            // Diagnostic self-test (active only when DEVMIND_TUI_DIAG is set): append colored
            // sample lines through the exact streaming path (background thread → App.Invoke)
            // shortly after startup, so the color pipeline can be verified end to end in the
            // real app without an LLM turn.
            if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DEVMIND_TUI_DIAG")))
            {
                _ = Task.Run(async () =>
                {
                    await Task.Delay(1500);
                    host.AppendOutputLocal("[DIAG] success green\n", OutputColor.Success);
                    host.AppendOutputLocal("[DIAG] error red\n", OutputColor.Error);
                    host.AppendOutputLocal("[DIAG] input blue\n", OutputColor.Input);
                    host.AppendOutputLocal(
                        "[DIAG] warning amber, long line to test wrapping: " + new string('x', 200) + "\n",
                        OutputColor.Warning);

                    // After the next draw, dump the DRIVER's screen buffer — ground truth of
                    // what was actually painted, including per-cell foreground colors.
                    await Task.Delay(1500);
                    app.Invoke(() =>
                    {
                        var contents = app.Driver?.Contents;
                        if (contents == null)
                        {
                            TuiAgenticHost.Diag("[SCREEN] driver Contents is null");
                            return;
                        }
                        int rows = contents.GetLength(0);
                        int cols = contents.GetLength(1);
                        for (int r = 0; r < Math.Min(rows, 18); r++)
                        {
                            var rowText = new StringBuilder();
                            var fgs = new System.Collections.Generic.HashSet<string>();
                            for (int c = 0; c < cols; c++)
                            {
                                var cell = contents[r, c];
                                rowText.Append(cell.Grapheme);
                                if (cell.Attribute.HasValue)
                                    fgs.Add(cell.Attribute.Value.Foreground.ToString());
                            }
                            string txt = rowText.ToString().TrimEnd();
                            if (txt.Length > 60) txt = txt.Substring(0, 60);
                            TuiAgenticHost.Diag($"[SCREEN] row={r} fgs=[{string.Join(",", fgs)}] \"{txt}\"");
                        }
                    });
                });
            }

            // Resolve --prompt NOW, before the first prompt is built, so the very first turn
            // carries the chosen profile and the operator sees the bad-value warning under
            // the banner rather than finding out from the model's behaviour. "A silent no-op
            // is not acceptable" — the same argument the mcpServers warnings below make.
            var promptProfileWarnings = new List<string>();
            options.ActivePromptProfile = ResolvePromptProfile(
                options.ActivePromptProfile, PromptProfiles.ProfilesDir, promptProfileWarnings.Add);

           // Build combined system prompt (initial — scratchpad is empty at startup).
             string combinedSystemPrompt = BuildCombinedSystemPrompt(options, devMindContext, _config.BehavioralRules, host.TaskScratchpad);

            // Banner. All output MUST go through the host (never outputView.InsertText
            // directly) - TuiAgenticHost tracks the logical append position for color
            // stamping, and a bypassing insert would desync it.
            host.AppendOutputLocal(
                $"DevMind TUI  ·  {options.EndpointUrl}  ·  {options.WorkingDirectory}\n",
                OutputColor.Dim);
            host.AppendOutputLocal($"{TuiAgenticHost.ScrollbackCapDescription}\n", OutputColor.Dim);

            // What --resume / --continue did, or why it did nothing.
            foreach (var (text, color) in resumed.Report)
                host.AppendOutputLocal(text, color);

            // Bad "mcpServers" entries were skipped; say which, once, under the banner.
            foreach (string warning in mcpConfigWarnings)
                host.AppendOutputLocal($"[MCP] {warning}\n", OutputColor.Warning);

            // A --prompt value that cannot be honoured: the session runs on the default
            // chain, and the operator is told that in those words — naming the bad value
            // and the prompts that DO exist. Same one-shot-under-the-banner pattern.
            foreach (string warning in promptProfileWarnings)
                host.AppendOutputLocal($"[PROMPT] {warning}\n", OutputColor.Warning);

            host.AppendOutputLocal("\n", OutputColor.Dim);

            // …and then the conversation itself, so the operator can see what the model now
            // knows rather than having to ask it. Deferred to the main loop: drawn here, before
            // the window has been laid out, the output view reports no width and every table
            // and wrapped line in the replay fits itself to the fallback instead of the screen.
            // Queued from Initialized so it still lands before the first keystroke is handled.
            if (resumed.Roles != null)
                window.Initialized += (s, e) =>
                    app.Invoke(() => ReplayResumed(host, resumed.Roles, resumed.Contents));

            // Focus the input field. Setting focus before the loop runs is unreliable in
            // Terminal.Gui v2 (layout/focus is resolved during app.Run), so also re-assert it
            // once the window is initialized. With outputView non-focusable and the status
            // bar non-focusable, the input box is the only tab stop - but this guarantees
            // the cursor lands there on startup.
            inputBox.View.SetFocus();
            window.Initialized += (s, e) => inputBox.View.SetFocus();

            // Ctrl+C state machine + Esc handler (app-wide, bound on the instance keyboard).
            // Ctrl+C: (a) copy selection, (b) cancel turn, (c) double-press to exit.
            // Esc: cancel turn if running, otherwise no-op (must NOT quit).
            app.Keyboard.KeyDown += (s, key) =>
            {
                // ── Quit ── F10 or Ctrl+Q, unconditional, in any state (idle or mid-turn).
                // F10 is the dependable one: Ctrl+Q is XON flow-control on many terminals and may
                // be swallowed before it reaches the app. (/quit and /exit also work as commands.)
                if (key.KeyCode == Key.F10.KeyCode || key.KeyCode == Key.Q.WithCtrl.KeyCode)
                {
                    key.Handled = true;
                    cts.Cancel();        // ask any running turn to stop
                    app.RequestStop();   // exit the main loop → process returns
                    return;
                }

                // ── Ctrl+O — expand what the transcript hid ─────────────────────
                // Qwen Code's key for the same job, and free here: nothing in this app binds
                // it, and the input box's own binding (if the Editor grows one) is pre-empted
                // because app-level KeyDown runs first and this marks the key handled. Same
                // path as /expand, so the key and the command cannot diverge.
                if (key.KeyCode == Key.O.WithCtrl.KeyCode)
                {
                    key.Handled = true;
                    ExpandResult expanded = host.Expand(string.Empty);
                    if (expanded.Lines.Count == 0)
                        host.AppendOutputLocal(expanded.Message + "\n", OutputColor.Dim);
                    return;
                }

                // ── Ctrl+End — jump to bottom & resume following ────────────────
                // Releases the scroll pin, clears any stale selection, moves the
                // caret to the newest line; the frozen backlog flushes on the next
                // render-pump tick (≤100 ms).
                if (key.KeyCode == Key.End.WithCtrl.KeyCode)
                {
                    key.Handled = true;
                    host.ScrollOutputToEnd();
                    return;
                }

                // ── Shift+navigation — extend selection in OUTPUT pane ──────────
                //
                // The output Editor (ReadOnly, CanFocus=false) has native Extend* command
                // handlers that work perfectly for selection — they are exempt from the
                // ReadOnly guard (same reason mouse-drag selection works). We invoke them
                // directly via View.InvokeCommand, which does not require the view to have
                // focus. The first shifted keypress anchors the selection at the current
                // caret (end-of-doc when following the stream); subsequent presses extend.
                //
                // Routing rules (to avoid stealing keys the input box needs):
                //   Shift+Up/Down/PageUp/PageDown → ALWAYS forward to outputView
                //     (the input box is a short multi-line box; vertical shift-select there is not needed)
                //   Shift+Left/Right/Home/End → forward ONLY when outputView.HasSelection
                //     (an output-selection session is in progress); otherwise leave them
                //     for the input box's normal horizontal shift-selection of typed text.
                if (key.IsShift)
                {
                    Command? cmd = null;

                    // Vertical navigation keys: ALWAYS forward to output pane
                    // (the input box is a short multi-line box; vertical shift-select there is not needed)
                    if (key.KeyCode == Key.CursorUp.WithShift.KeyCode)
                        cmd = Command.UpExtend;
                    else if (key.KeyCode == Key.CursorDown.WithShift.KeyCode)
                        cmd = Command.DownExtend;
                    else if (key.KeyCode == Key.PageUp.WithShift.KeyCode)
                        cmd = Command.PageUpExtend;
                    else if (key.KeyCode == Key.PageDown.WithShift.KeyCode)
                        cmd = Command.PageDownExtend;
                    // Horizontal keys: forward ONLY when an output-selection session is in progress
                    else if (outputView.HasSelection)
                    {
                        if (key.KeyCode == Key.CursorLeft.WithShift.KeyCode)
                            cmd = Command.LeftExtend;
                        else if (key.KeyCode == Key.CursorRight.WithShift.KeyCode)
                            cmd = Command.RightExtend;
                        else if (key.KeyCode == Key.Home.WithShift.KeyCode)
                            cmd = Command.LeftStartExtend;
                        else if (key.KeyCode == Key.End.WithShift.KeyCode)
                            cmd = Command.RightEndExtend;
                    }

                    if (cmd.HasValue)
                    {
                        key.Handled = true;
                        outputView.InvokeCommand(cmd.Value);
                        return;
                    }
                }

                // ── Ctrl+C ──────────────────────────────────────────────────────
                if (key.KeyCode == Key.C.WithCtrl.KeyCode)
                {
                    key.Handled = true;

                    // (a) If output pane has a text selection → copy to clipboard.
                    if (!string.IsNullOrEmpty(outputView.SelectedText))
                    {
                        CopySelectionToClipboard(outputView, host);
                        ClearCtrlCArmed(app, statusBar);
                        return;
                    }

                    // (b) If a turn is running → cancel it.
                    if (_isTurnRunning)
                    {
                        cts.Cancel();
                        ClearCtrlCArmed(app, statusBar);
                        return;
                    }

                    // (c) Idle, no selection → double-press to exit.
                    if (_ctrlCArmed && (DateTime.UtcNow - _ctrlCArmedTime).TotalSeconds < CtrlCArmedExpirySeconds)
                    {
                        // Second press within window → exit.
                        _ctrlCArmed = false;
                        app.RequestStop();
                        return;
                    }

                    // First press → arm the warning.
                    _ctrlCArmed = true;
                    _ctrlCArmedTime = DateTime.UtcNow;
                    statusBar.SetBusy("Press Ctrl+C again to exit");
                }

                // ── Shift+Tab / F2 — toggle the approval mode ───────────────────
                // Bound HERE, on the instance keyboard, for the same reason Ctrl+C and Esc
                // are: this layer fires whatever has focus, so it wins over the live input
                // box (brief 05 left it focusable during a turn). Handled = true stops the
                // key reaching that box, so no tab character is inserted.
                //
                // Shift+Tab is Tab|ShiftMask in Terminal.Gui 2.4.17 (measured: 268435465 vs
                // 9 for bare Tab), a distinct code — so this cannot fire on bare Tab, which
                // stays the input box's own key. Never Ctrl+Tab: Windows Terminal consumes
                // it for its own tab switching and the app never sees it.
                //
                // F2 is bound alongside as a fallback, because some terminals deliver
                // Shift+Tab as CSI Z and some swallow it entirely, and an operator whose
                // terminal does that would otherwise have no key at all. F10 already
                // establishes function keys as the dependable tier here.
                if (key.KeyCode == Key.Tab.WithShift.KeyCode || key.KeyCode == Key.F2.KeyCode)
                {
                    key.Handled = true;
                    ApplyApprovalMode(
                        ApprovalModeControl.Next(options.ApprovalMode),
                        options, host, statusBar, app);
                    return;
                }

                // ── Esc ─────────────────────────────────────────────────────────
                if (key.KeyCode == Key.Esc.KeyCode)
                {
                    // A text prompt (the PDF page-range dialog) owns Esc: this handler runs
                    // before the dialog sees the key, so handling it here would make the
                    // prompt impossible to dismiss.
                    if (TuiTextPrompt.IsTopmost(app))
                        return;

                    key.Handled = true;

                    // Slash-completion popup open: Esc closes the popup only —
                    // does NOT clear the input, does NOT cancel a turn.
                    // (Handled = true stops the key from reaching the input box's
                    //  own KeyDown, so this is the single point of Esc handling.)
                    if (inputBox.Completion.IsOpen)
                    {
                        inputBox.Completion.Dismiss();
                        slashPopup.Close();
                        window.SetNeedsDraw();
                        return;
                    }

                    if (_isTurnRunning)
                    {
                        cts.Cancel();
                        return;
                    }

                    // Idle: clear output selection if active, otherwise clear input if non-empty.
                    if (outputView.HasSelection)
                    {
                        outputView.ClearSelection();
                    }
                    else if (!string.IsNullOrEmpty(inputBox.Text?.Trim()))
                    {
                        inputBox.Clear();
                        inputBox.History?.ResetBrowsing();
                    }
                }
            };

            // Clear Ctrl+C armed state on any keystroke in the input box — EXCEPT Ctrl+C
            // itself. The app-level handler arms the exit on Ctrl+C; if this handler then
            // cleared it on the same keystroke, the second press would re-arm instead of
            // exiting (the "Ctrl+C to exit is hijacked" bug). Only a DIFFERENT key disarms.
            inputBox.View.KeyDown += (s, key) =>
            {
                if (key.KeyCode == Key.C.WithCtrl.KeyCode) return;
                ClearCtrlCArmed(app, statusBar);
            };

            // ── UI-thread marshal for the input handler below ───────────────────
            // Terminal.Gui 2.4.17's Init installs a plain SynchronizationContext (Post goes to
            // the thread pool), so an await in the handler resumes on a POOL thread, not the UI
            // thread. Every view touch or UI-state write after an await goes through OnUiAsync:
            // inline when already on the UI thread, otherwise queued to the main loop; the
            // handler awaits it, so the block has run before the handler goes on (or returns).
            Task OnUiAsync(Action action) => TuiTurnTeardown.RunOnUiAsync(app, action);

            void ShowReady()
            {
                statusBar.SetReady();
                statusBar.ClearIteration();
            }

            // The ONE end-of-busy teardown for every long operation the handler starts (agentic
            // turn, /t, /digest, /library add|replace), so the copies cannot drift. resetStatus
            // is the path's status tail; revert is plain state to restore first (the /t path's
            // thinking flag) — run on the UI thread too, so it lands before the box re-enables
            // and is serialized with CommandContext.SetThinking's writes. _isTurnRunning clears before the box
            // re-enables (TuiTurnTeardown.EndBusy's order).
            Task EndBusyAsync(Action resetStatus, Action revert = null) => OnUiAsync(() =>
            {
                revert?.Invoke();
                TuiTurnTeardown.EndBusy(
                    () => { _isTurnRunning = false; host.SetStreaming(false); },
                    inputBox, resetStatus);
            });

            // The agentic turn's start, shared by the /t and normal paths. Both can run after an
            // await (slash dispatch; a /library question falling through), so it is marshalled.
            // The box stays live during the turn: typing is a steer (SteerInputRouter).
            Task BeginTurnAsync() => OnUiAsync(() =>
            {
                // A new turn changes the working tree; a pending /rewind files plan from
                // before it would overwrite that work.
                fileRestorePlanSlot.Clear();
                statusBar.SetBusy("Processing...");
                _isTurnRunning = true;  host.SetStreaming(true);
                callbacks.BeginTurn();
            });

           // Handle Enter in input field — submit to LLM.
            inputBox.View.Accepting += async (s, e) =>
            {
                // Any user activity clears the Ctrl+C armed state.
                ClearCtrlCArmed(app, statusBar);

                // Mark the Accept command handled so it does not bubble to the SuperView.
                // In Terminal.Gui v2, an unhandled Accepting raises Command.Accept on the
                // SuperView (per View.RaiseAccepting), which can trigger a default-button /
                // toplevel Accept we don't want. We own Enter on this field.
                e.Handled = true;

                string input = inputBox.Text?.Trim() ?? "";
                if (string.IsNullOrEmpty(input)) return;

                // Record every non-empty submission — slash commands and steers
                // included — BEFORE the /quit check and steer routing.
                inputBox.History?.Add(input);

                // Clear input.
                inputBox.Clear();

                // Echo user input (through the host — keeps the stamping tracker in sync).
                // Sending a message resumes stream-following if the user had scrolled up
                // (FlushPending's scroll lock) — typing implies wanting to see the reply.
                host.ScrollOutputToEnd();
                host.AppendOutputLocal($"\n> {input}\n", OutputColor.Input);

                // ── Reliable exit ───────────────────────────────────────────────
                // Ctrl+Q is XON flow-control on many terminals and never reaches the app, so a
                // typed command is the dependable way out. Submitted as normal input → no special-
                // key interception possible. Checked BEFORE the steer routing: quitting must
                // work while a turn runs, and it is not a thing to fold into a prompt.
                if (input.Equals("/quit", StringComparison.OrdinalIgnoreCase) ||
                    input.Equals("/exit", StringComparison.OrdinalIgnoreCase))
                {
                    cts.Cancel();        // stop any running turn
                    app.RequestStop();   // exit the main loop → process returns
                    return;
                }

                // Refresh CTS after a cancelled turn.
                if (cts.IsCancellationRequested)
                {
                    var old = cts;
                    cts = new CancellationTokenSource();
                    old.Dispose();
                }

                // ── Steering a running turn ─────────────────────────────────────
                // The input box now stays live during an agentic turn, so Enter means one of
                // two things and SteerInputRouter decides which. Keyed on the MAILBOX, not on
                // _isTurnRunning: that flag is also set for /digest and the two /library
                // operations, which are busy but have no iteration boundaries to fold a steer
                // into. Esc and Ctrl+C keep their meaning — steering never cancels.
                var route = SteerInputRouter.Route(input, _steerMailbox.IsTurnOpen);
                switch (route.Action)
                {
                    case SteerInputAction.Steer:
                    {
                        var steerResult = _steerMailbox.Enqueue(route.Message, route.Mode, out var superseded);
                        if (!steerResult.Accepted)
                        {
                            // The turn ended between the routing and the enqueue. Refused
                            // rather than queued for a turn that will never drain it.
                            host.AppendOutputLocal(
                                "[STEER] not queued — the turn ended before it could be accepted.\n",
                                OutputColor.Warning);
                            return;
                        }

                        // A displaced steer is reported, never silently dropped.
                        if (superseded != null)
                            host.AppendOutputLocal(
                                $"[STEER] superseded (not consumed): {superseded.Message}\n",
                                OutputColor.Warning);

                        string queuedTag = route.Mode == SteerMode.Override ? "override" : "suggest";
                        host.AppendOutputLocal(
                            $"[STEER] {queuedTag} queued — folds in at the next iteration boundary.\n",
                            OutputColor.Dim);
                        callbacks.ShowSteerQueued(route.Mode);

                        // An override must not wait out a running shell/build/test call: cancel
                        // that call (never the turn — Esc and Ctrl+C are untouched) so the turn
                        // reaches the boundary and folds the steer now. Skipped for a suggest and
                        // for an override the next boundary would refuse. The depth is read here
                        // (the turn's worker thread writes it; an int read is atomic, and a stale
                        // value only shifts the refusal check by one boundary). Off the UI
                        // thread: the cancel runs the runner's taskkill synchronously. The host
                        // prints the "↳ override steer cancelled" line when the call ends.
                        int depthNow = state.AgenticDepth;
                        int maxDepthNow = options.AgenticLoopMaxDepth;
                        string steerMessage = route.Message;
                        SteerMode steerMode = route.Mode;
                        _ = Task.Run(() => Steer.InterruptForOverride(
                            steerResult, steerMode, steerMessage, maxDepthNow, depthNow, host.CancelInFlightShell));
                        return;
                    }

                    case SteerInputAction.RefuseCommandDuringTurn:
                        host.AppendOutputLocal(
                            $"[STEER] {route.Message} is not available while a turn is running. " +
                            "Type a message to fold in a suggestion, /override <text> to change course, or Esc to cancel.\n",
                            OutputColor.Warning);
                        return;

                    case SteerInputAction.Ignore:
                        return;

                    case SteerInputAction.RefuseNoTurn:
                        // Falls through to the registered /steer and /override commands, so
                        // the refusal has ONE owner and those commands are real rather than
                        // documentation for a path that never runs.
                        break;
                }

                // ── /digest — host-driven, long-running ─────────────────────────
                // Unlike registry slash commands (quick, token-free, UI-thread),
                // /digest drives MANY model turns, so it follows the agentic-turn
                // pattern: input disabled, work off the UI thread, guaranteed
                // teardown. It runs on a PRIVATE LlmClient conversation so page
                // images never consume this session's context; only the final
                // digest is injected into the conversation for follow-ups.
                if (input.StartsWith("/digest", StringComparison.OrdinalIgnoreCase))
                {
                    string digestArgs = input.Length > 7 ? input.Substring(7).Trim() : "";
                    int digestChunk = 5;
                    string digestPathRaw = digestArgs;
                    string[] digestToks = digestArgs.Split((char[])null, StringSplitOptions.RemoveEmptyEntries);
                    if (digestToks.Length >= 2)
                    {
                        string lastTok = digestToks[digestToks.Length - 1];
                        if (lastTok.StartsWith("p=", StringComparison.OrdinalIgnoreCase)
                            && int.TryParse(lastTok.Substring(2), out int pz) && pz > 0)
                        {
                            digestChunk = pz;
                            digestPathRaw = string.Join(" ", digestToks, 0, digestToks.Length - 1);
                        }
                    }
                    digestPathRaw = digestPathRaw.Trim().Trim('"');
                    string digestPdf = string.IsNullOrEmpty(digestPathRaw)
                        ? null
                        : Path.IsPathRooted(digestPathRaw)
                            ? digestPathRaw
                            : Path.GetFullPath(Path.Combine(options.WorkingDirectory ?? ".", digestPathRaw));

                    if (digestPdf == null || !File.Exists(digestPdf)
                        || !digestPdf.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase))
                    {
                        host.AppendOutputLocal(
                            "Usage: /digest <path-to-pdf> [p=N]  — chunk-summarizes the ENTIRE PDF on a side " +
                            "conversation (default 5 pages per chunk; one model call per chunk, so large " +
                            "documents take a while), then injects the digest into this session for follow-ups." +
                            (digestPdf != null ? $"\nNot found or not a PDF: {digestPdf}" : "") + "\n",
                            OutputColor.Error);
                        return;
                    }
                    if (digestChunk > 20)
                    {
                        host.AppendOutputLocal("Chunk size is capped at 20 pages (p=20).\n", OutputColor.Error);
                        return;
                    }

                    inputBox.View.CanFocus = false;
                    inputBox.SetActive(false);
                    statusBar.SetBusy("Digesting...");
                    _isTurnRunning = true;  host.SetStreaming(true);
                    try
                    {
                        await Task.Run(async () =>
                        {
                            var digestResult = await DocumentDigester.RunAsync(
                                options, options.EndpointUrl, options.ApiKey, digestPdf, digestChunk,
                                line => host.AppendOutputLocal(line, OutputColor.Dim),
                                cts.Token);

                            host.AppendOutputLocal("\n" + digestResult.Digest + "\n", OutputColor.Normal);

                            // Persist beside the PDF (fallback: working directory).
                            string digestOut = Path.ChangeExtension(digestPdf, ".digest.md");
                            try { File.WriteAllText(digestOut, digestResult.Digest); }
                            catch
                            {
                                digestOut = Path.Combine(options.WorkingDirectory ?? ".",
                                    Path.GetFileNameWithoutExtension(digestPdf) + ".digest.md");
                                try { File.WriteAllText(digestOut, digestResult.Digest); }
                                catch { digestOut = null; }
                            }

                            // Inject into THIS conversation (as an early exchange, /resume-style)
                            // so follow-up questions can reference the digest.
                            llmClient.PrependMessages(
                                new[] { "user", "assistant" },
                                new[]
                                {
                                    $"Please digest the document: {Path.GetFileName(digestPdf)}",
                                    $"[DOCUMENT DIGEST — {Path.GetFileName(digestPdf)}, {digestResult.PageCount} pages]\n{digestResult.Digest}",
                                });

                            host.AppendOutputLocal(
                                $"\n[DIGEST] Complete — {digestResult.ChunksProcessed} chunk(s), {digestResult.PageCount} pages." +
                                (digestOut != null ? $" Saved to {digestOut}." : "") +
                                " The digest is now in this conversation's context — ask follow-up questions normally.\n",
                                OutputColor.Dim);
                        });
                    }
                    catch (OperationCanceledException)
                    {
                        host.AppendOutputLocal("\n[DIGEST] Cancelled.\n", OutputColor.Error);
                    }
                    catch (Exception ex)
                    {
                        host.AppendOutputLocal($"\n[DIGEST] Failed: {ex.Message}\n", OutputColor.Error);
                    }
                    finally
                    {
                        // The await above resumed on a pool thread — the teardown is marshalled.
                        await EndBusyAsync(ShowReady);
                    }
                    return;
                }

                // ── /library — host-driven RAG over ingested PDFs ───────────────
                // add: long-running vision ingest (agentic-turn pattern, like /digest).
                // list/remove: quick DB round trips. A bare question retrieves the
                // nearest chunks and REWRITES the input so it falls through to a
                // normal model turn with the excerpts injected.
                if (input.StartsWith("/library", StringComparison.OrdinalIgnoreCase))
                {
                    string libConn = _config.LibraryConnectionString;
                    string libEmbed = _config.LibraryEmbeddingEndpoint;
                    if (string.IsNullOrWhiteSpace(libConn) || string.IsNullOrWhiteSpace(libEmbed))
                    {
                        host.AppendOutputLocal(
                            "/library is not configured — set libraryConnectionString (SQL Server 2025+) and " +
                            "libraryEmbeddingEndpoint in devmind.json.\n", OutputColor.Error);
                        return;
                    }

                    string libArgs = input.Length > 8 ? input.Substring(8).Trim() : "";

                    // Dedicated vision endpoint for PDF ingest (env overrides devmind.json).
                    string libVisionEp = Environment.GetEnvironmentVariable("DEVMIND_LIBRARY_VISION_ENDPOINT");
                    if (string.IsNullOrWhiteSpace(libVisionEp)) libVisionEp = _config.LibraryVisionEndpoint;
                    string libVisionModel = Environment.GetEnvironmentVariable("DEVMIND_LIBRARY_VISION_MODEL");
                    if (string.IsNullOrWhiteSpace(libVisionModel)) libVisionModel = _config.LibraryVisionModel;
                    string libVisionKey = Environment.GetEnvironmentVariable("DEVMIND_LIBRARY_VISION_API_KEY");
                    if (string.IsNullOrWhiteSpace(libVisionKey)) libVisionKey = _config.LibraryVisionApiKey;

                    // For a PDF add/replace: decide whether to route page images to the
                    // dedicated vision endpoint. Probes it; if down, warns and asks whether to
                    // fall back to the (slow) main model. Returns proceed=false if the user
                    // cancels, useVision=true when the dedicated endpoint should be used.
                    async Task<(bool proceed, bool useVision)> ResolveVisionRouteAsync()
                    {
                        if (string.IsNullOrWhiteSpace(libVisionEp))
                            return (true, false);
                        host.AppendOutputLocal($"[LIBRARY] Checking vision endpoint {libVisionEp} ...\n", OutputColor.Dim);
                        bool up = await VisionNoteClient.IsReachableAsync(
                            libVisionEp, libVisionKey, TimeSpan.FromSeconds(3), cts.Token);
                        if (up)
                        {
                            host.AppendOutputLocal(
                                $"[LIBRARY] Using dedicated vision model {libVisionModel} @ {libVisionEp} (1 image/request).\n",
                                OutputColor.Dim);
                            return (true, true);
                        }
                        bool fallback = await ((IAgenticHost)host).ConfirmContinueAsync(
                            $"Dedicated vision endpoint is unreachable:\n  {libVisionEp}\n\n" +
                            "Fall back to the main chat model for this PDF? It is much slower on dense\n" +
                            "pages and can leave some pages with empty notes.\n\n" +
                            "Continue = use the main model     Stop = cancel this add");
                        if (!fallback)
                            return (false, false);
                        host.AppendOutputLocal(
                            "[LIBRARY] Vision endpoint down — falling back to the main chat model.\n", OutputColor.Error);
                        return (true, false);
                    }

                    // ── /library  (list) ─────────────────────────────────────
                    if (libArgs.Length == 0 || libArgs.Equals("list", StringComparison.OrdinalIgnoreCase))
                    {
                        try
                        {
                            var store = new LibraryStore(libConn);
                            await store.EnsureSchemaAsync(cts.Token);
                            var docs = await store.ListDocumentsAsync(cts.Token);
                            if (docs.Count == 0)
                            {
                                host.AppendOutputLocal(
                                    "Library is empty. Add a document: /library add <pdf|md|txt|docx> [p=N]\n", OutputColor.Dim);
                            }
                            else
                            {
                                var sb = new System.Text.StringBuilder("Library documents:\n");
                                foreach (var d in docs)
                                    sb.AppendLine($"  [{d.Id}] {d.Name} — {d.Pages} pages, {d.ChunkCount} chunks, ingested {d.IngestedAtUtc:yyyy-MM-dd HH:mm}Z");
                                sb.AppendLine("Ask a question with: /library <question>   Remove with: /library remove <id>");
                                host.AppendOutputLocal(sb.ToString(), OutputColor.Dim);
                            }
                        }
                        catch (Exception ex)
                        {
                            host.AppendOutputLocal($"/library failed: {ex.Message}\n", OutputColor.Error);
                        }
                        return;
                    }

                    // ── /library remove <id> ─────────────────────────────────
                    if (libArgs.StartsWith("remove ", StringComparison.OrdinalIgnoreCase))
                    {
                        string idArg = libArgs.Substring(7).Trim();
                        if (!int.TryParse(idArg, out int docId))
                        {
                            host.AppendOutputLocal("Usage: /library remove <id>   (ids from /library list)\n", OutputColor.Error);
                            return;
                        }
                        try
                        {
                            bool removed = await new LibraryStore(libConn).RemoveDocumentAsync(docId, cts.Token);
                            host.AppendOutputLocal(removed
                                ? $"Removed document {docId} and its chunks.\n"
                                : $"No document with id {docId}.\n", removed ? OutputColor.Dim : OutputColor.Error);
                        }
                        catch (Exception ex)
                        {
                            host.AppendOutputLocal($"/library remove failed: {ex.Message}\n", OutputColor.Error);
                        }
                        return;
                    }

                    // ── /library replace <pdf> r=<start>-<end> [p=N] ──────────
                    if (libArgs.StartsWith("replace ", StringComparison.OrdinalIgnoreCase))
                    {
                        string replaceArgs = libArgs.Substring(8).Trim();
                        int repChunk = 5;
                        int repStart = 0, repEnd = 0;
                        bool repHasRange = false;
                        string repPathRaw = replaceArgs;
                        string[] repToks = replaceArgs.Split((char[])null, StringSplitOptions.RemoveEmptyEntries);

                        // Find and strip r= and p= flags (in any order)
                        var repPathToks = new System.Collections.Generic.List<string>();
                        foreach (string tok in repToks)
                        {
                            if (tok.StartsWith("r=", StringComparison.OrdinalIgnoreCase))
                            {
                                string rangeStr = tok.Substring(2);
                                int dashIdx = rangeStr.IndexOf('-');
                                if (dashIdx > 0 && int.TryParse(rangeStr.Substring(0, dashIdx), out int rs)
                                    && int.TryParse(rangeStr.Substring(dashIdx + 1), out int re)
                                    && rs >= 1 && re >= rs)
                                {
                                    repStart = rs;
                                    repEnd = re;
                                    repHasRange = true;
                                }
                            }
                            else if (tok.StartsWith("p=", StringComparison.OrdinalIgnoreCase))
                            {
                                if (int.TryParse(tok.Substring(2), out int rp) && rp > 0)
                                    repChunk = rp;
                            }
                            else
                            {
                                repPathToks.Add(tok);
                            }
                        }

                        repPathRaw = string.Join(" ", repPathToks).Trim().Trim('"');

                        if (!repHasRange)
                        {
                            host.AppendOutputLocal(
                                "Usage: /library replace <pdf-path> r=<start>-<end> [p=N]\n" +
                                "  Re-ingests a page range within an already-ingested PDF.\n" +
                                "  r=1-10  pages to replace (start and end inclusive)\n" +
                                "  p=5     chunk size (default 5)\n",
                                OutputColor.Error);
                            return;
                        }

                        string repPdf = string.IsNullOrEmpty(repPathRaw)
                            ? null
                            : Path.IsPathRooted(repPathRaw)
                                ? repPathRaw
                                : Path.GetFullPath(Path.Combine(options.WorkingDirectory ?? ".", repPathRaw));

                        if (repPdf == null || !File.Exists(repPdf))
                        {
                            host.AppendOutputLocal(
                                $"Not found: {repPdf ?? repPathRaw}\n", OutputColor.Error);
                            return;
                        }

                        if (!repPdf.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase))
                        {
                            host.AppendOutputLocal(
                                "/library replace only supports PDFs (use /library add for .md/.txt/.docx).\n",
                                OutputColor.Error);
                            return;
                        }

                        var (repProceed, repUseVision) = await ResolveVisionRouteAsync();
                        if (!repProceed)
                        {
                            host.AppendOutputLocal("[LIBRARY] Replace cancelled.\n", OutputColor.Error);
                            return;
                        }

                        // ResolveVisionRouteAsync may have resumed this on a pool thread.
                        await OnUiAsync(() =>
                        {
                            inputBox.View.CanFocus = false;
                            inputBox.SetActive(false);
                            statusBar.SetBusy("Replacing library range...");
                            _isTurnRunning = true;  host.SetStreaming(true);
                        });
                        try
                        {
                            await Task.Run(async () =>
                            {
                                var replaceResult = await DocumentLibrarian.ReplaceRangeAsync(
                                    options, options.EndpointUrl, options.ApiKey,
                                    libEmbed, libConn, repPdf, repStart, repEnd, repChunk,
                                    line => host.AppendOutputLocal(line, OutputColor.Dim),
                                    cts.Token,
                                    repUseVision ? libVisionEp : null,
                                    repUseVision ? libVisionModel : null,
                                    repUseVision ? libVisionKey : null);
                                host.AppendOutputLocal(
                                    $"[LIBRARY] Done — pages {repStart}-{repEnd} of {Path.GetFileName(repPdf)} replaced " +
                                    $"({replaceResult.Chunks} chunk(s)). Ask: /library <question>\n",
                                    OutputColor.Dim);
                            });
                        }
                        catch (OperationCanceledException)
                        {
                            host.AppendOutputLocal("\n[LIBRARY] Replace cancelled.\n", OutputColor.Error);
                        }
                        catch (Exception ex)
                        {
                            host.AppendOutputLocal(
                                $"\n[LIBRARY] Replace failed: {ex.Message}\n" +
                                "Is the embedding server running? Start it with llm-launchers\\start-qwen3-embedding.bat\n",
                                OutputColor.Error);
                        }
                        finally
                        {
                            await EndBusyAsync(ShowReady);
                        }
                        return;

                    }

                    // ── /library add <path> [p=N] ────────────────────────────
                    if (libArgs.StartsWith("add ", StringComparison.OrdinalIgnoreCase))

                    {
                        string addArgs = libArgs.Substring(4).Trim();
                        int libChunk = 5;
                        string libPathRaw = addArgs;
                        string[] libToks = addArgs.Split((char[])null, StringSplitOptions.RemoveEmptyEntries);
                        if (libToks.Length >= 2)
                        {
                            string lastTok = libToks[libToks.Length - 1];
                            if (lastTok.StartsWith("p=", StringComparison.OrdinalIgnoreCase)
                                && int.TryParse(lastTok.Substring(2), out int lz) && lz > 0)
                            {
                                libChunk = lz;
                                libPathRaw = string.Join(" ", libToks, 0, libToks.Length - 1);
                            }
                        }
                        libPathRaw = libPathRaw.Trim().Trim('"');
                        string libPdf = string.IsNullOrEmpty(libPathRaw)
                            ? null
                            : Path.IsPathRooted(libPathRaw)
                                ? libPathRaw
                                : Path.GetFullPath(Path.Combine(options.WorkingDirectory ?? ".", libPathRaw));
                        bool libIsPdf = libPdf != null
                            && libPdf.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase);
                        bool libIsText = libPdf != null && TextDocumentReader.IsTextDocument(libPdf);
                        if (libPdf == null || !File.Exists(libPdf) || !(libIsPdf || libIsText))
                        {
                            host.AppendOutputLocal(
                                "Usage: /library add <path> [p=N]  — ingests the document into the library.\n" +
                                "PDFs are vision-ingested (one model call per N pages; needs the chat AND " +
                                "embedding servers running). .md/.txt/.docx are text-ingested (embedding " +
                                "server only)." +
                                (libPdf != null ? $"\nNot found or unsupported type: {libPdf}" : "") + "\n",
                                OutputColor.Error);
                            return;
                        }

                        // PDFs may route to the dedicated vision endpoint; text docs never do.
                        bool addUseVision = false;
                        if (libIsPdf)
                        {
                            var (addProceed, uv) = await ResolveVisionRouteAsync();
                            if (!addProceed)
                            {
                                host.AppendOutputLocal("[LIBRARY] Add cancelled.\n", OutputColor.Error);
                                return;
                            }
                            addUseVision = uv;
                        }

                        // ResolveVisionRouteAsync may have resumed this on a pool thread.
                        await OnUiAsync(() =>
                        {
                            inputBox.View.CanFocus = false;
                            inputBox.SetActive(false);
                            statusBar.SetBusy("Ingesting...");
                            _isTurnRunning = true;  host.SetStreaming(true);
                        });
                        try
                        {
                            await Task.Run(async () =>
                            {
                                var ingest = await DocumentLibrarian.IngestAsync(
                                    options, options.EndpointUrl, options.ApiKey,
                                    libEmbed, libConn, libPdf, libChunk,
                                    line => host.AppendOutputLocal(line, OutputColor.Dim),
                                    cts.Token,
                                    addUseVision ? libVisionEp : null,
                                    addUseVision ? libVisionModel : null,
                                    addUseVision ? libVisionKey : null);
                                string libExtent = libIsPdf
                                    ? $"{ingest.Chunks} chunks, {ingest.Pages} pages"
                                    : $"{ingest.Chunks} section(s)";
                                host.AppendOutputLocal(
                                    $"[LIBRARY] Done — {Path.GetFileName(libPdf)} is searchable " +
                                    $"({libExtent}). Ask: /library <question>\n",
                                    OutputColor.Dim);
                            });
                        }
                        catch (OperationCanceledException)
                        {
                            host.AppendOutputLocal("\n[LIBRARY] Ingest cancelled.\n", OutputColor.Error);
                        }
                        catch (Exception ex)
                        {
                            host.AppendOutputLocal(
                                $"\n[LIBRARY] Ingest failed: {ex.Message}\n" +
                                "Is the embedding server running? Start it with llm-launchers\\start-qwen3-embedding.bat\n",
                                OutputColor.Error);
                        }
                        finally
                        {
                            await EndBusyAsync(ShowReady);
                        }
                        return;
                    }

                    // ── /library <question> — retrieve, then fall through to a turn ──
                    try
                    {
                        statusBar.SetBusy("Searching library...");
                        var hits = await DocumentLibrarian.QueryAsync(
                            libEmbed, libConn, libArgs, DocumentLibrarian.DefaultTopK, cts.Token);
                        if (hits.Count == 0)
                        {
                            host.AppendOutputLocal(
                                "Library returned no matches (is it empty? /library list).\n", OutputColor.Error);
                            statusBar.SetReady();
                            statusBar.ClearIteration();
                            return;
                        }
                        host.AppendOutputLocal(
                            $"[LIBRARY] {hits.Count} excerpt(s) retrieved — answering...\n", OutputColor.Dim);
                        // Rewrite the input and FALL THROUGH: the augmented prompt no longer
                        // starts with '/', so it flows into the normal agentic turn below.
                        input = DocumentLibrarian.BuildAugmentedPrompt(libArgs, hits);
                    }
                    catch (Exception ex)
                    {
                            host.AppendOutputLocal(
                                $"/library query failed: {ex.Message}\n" +
                                "Is the embedding server running? Start it with llm-launchers\\start-qwen3-embedding.bat\n",
                                OutputColor.Error);
                            statusBar.SetReady();
                            statusBar.ClearIteration();
                            return;
                    }
                }

                // ── Auto-attach typed image and PDF paths ───────────────────────
                // A message mentioning an existing image file (quoted or bare path,
                // validated by magic bytes) stages it as multimodal content without
                // an explicit /image. A PDF path pauses the send for a choice per PDF
                // (PdfAttachFlow): a PDF with a text layer defaults to text (Enter = nothing
                // staged; a small PDF's text is appended to the message, a larger one gets a
                // "NOT yet read" note so the model uses read_pdf); a page range is rendered,
                // saved and staged as images; Esc skips that PDF. PDFs are asked about BEFORE
                // the typed images are staged, and the free figure counts those images
                // explicitly. Echoes what it attached so nothing is silent; config autoAttachImages=false opts out of both. Returns
                // the message to send (the typed text plus any reading notes), or null only
                // when the send was cancelled while a prompt was open (the session token —
                // F10/Ctrl+Q quit): nothing is staged and the caller does not send. The note
                // is part of the user message from here on: history, the saved session row,
                // the training log and _originalTaskPrompt all carry it (intended — the model
                // needs the path, or the text, on later turns too; included text is capped at
                // PdfAttachFlow.InlineTextMaxTokens).
                //
                // Threading: past the first prompt's await this runs on a POOL thread. Every
                // call made there is thread-safe: llmClient.StagePendingImage (locks its list),
                // imageStore.Save (locks its gate), host.AppendOutputLocal, host.PromptTextAsync
                // (marshals the dialog itself), PDF rendering, and EstimateFreeContextTokens
                // (reads history; no turn is running yet, so nothing writes it). No view is
                // touched directly, so no OnUiAsync is needed here.
                async Task<string> AutoAttachTypedAsync(string text)
                {
                    if (!_config.AutoAttachImages)
                        return text;
                    string toSend = text;
                    TypedAttachments found;
                    try
                    {
                        found = ImagePathScanner.ScanAttachments(text, options.WorkingDirectory);
                    }
                    catch (Exception ex)
                    {
                        host.AppendOutputLocal($"[auto-attach skipped: {ex.Message}]\n", OutputColor.Dim);
                        return text;
                    }

                    if (found.Pdfs.Count > 0)
                    {
                        var flow = new PdfAttachFlow
                        {
                            FreeTokens = extra => llmClient.EstimateFreeContextTokens(text, extra),
                            Prompt = (title, message, validate, ct) =>
                                // No bottom hint: the message already says what Enter and Esc do.
                                host.PromptTextAsync(title, message, "", validate, ct, hint: null),
                            Save = (dataUri, label) => imageStore.Save(dataUri, label),
                            Stage = (dataUri, savedPath, pdfPath, page) =>
                                llmClient.StagePendingImage(dataUri, savedPath, transient: false, page: page, sourcePdf: pdfPath),
                            Echo = line => host.AppendOutputLocal(line + "\n", OutputColor.Dim),
                        };
                        try
                        {
                            PdfAttachOutcome outcome = await flow.RunAsync(found.Pdfs.ConvertAll(p => p.FullPath), found.Images.Count, cts.Token);
                            if (!outcome.Send)
                            {
                                host.AppendOutputLocal("[send cancelled]\n", OutputColor.Dim);
                                return null;
                            }
                            toSend = PdfAttachFlow.AppendNotes(text, outcome.ReadingNotes);
                        }
                        catch (Exception ex)
                        {
                            // Never let PDF attach kill the turn — the text still goes out.
                            host.AppendOutputLocal($"[PDF attach skipped: {ex.Message}]\n", OutputColor.Dim);
                        }
                    }

                    // Oversize clips are reported, not silently dropped; the text
                    // still goes out below. Images over their cap stay silent.
                    foreach (var rejected in found.RejectedVideos)
                        host.AppendOutputLocal(
                            $"[not attached: {Path.GetFileName(rejected.FullPath)} - {rejected.Reason}]\n",
                            OutputColor.Dim);

                    var stagedClips = new List<DetectedImage>();
                    try
                    {
                        bool videoChecked = false;
                        foreach (var img in found.Images)
                        {
                            if (ImagePathScanner.IsVideo(img.MimeType))
                            {
                                // Wait for the /props answer before deciding (the
                                // send awaits detection too, but the echo must not
                                // claim an attachment that will be dropped).
                                if (!videoChecked)
                                {
                                    videoChecked = true;
                                    await llmClient.WaitForVideoDetectionAsync(cts.Token);
                                }
                                if (!llmClient.SupportsVideo)
                                {
                                    host.AppendOutputLocal(
                                        $"[not attached: {Path.GetFileName(img.FullPath)} - this model server can't read video; dm-beauty can]\n",
                                        OutputColor.Dim);
                                    continue;
                                }
                                // Clips are NOT copied to the session folder: the
                                // original path is the recorded path (V5).
                                llmClient.StagePendingImage(ImagePathScanner.BuildDataUri(img), img.FullPath);
                                stagedClips.Add(img);
                            }
                            else
                            {
                                string dataUri = ImagePathScanner.BuildDataUri(img);
                                llmClient.StagePendingImage(dataUri,
                                    imageStore.Save(dataUri, Path.GetFileName(img.FullPath)));
                            }
                            host.AppendOutputLocal(
                                $"[attached: {Path.GetFileName(img.FullPath)} ({img.MimeType}, {img.SizeBytes / 1024.0:F0} KB)]\n",
                                OutputColor.Dim);
                        }
                    }
                    catch (Exception ex)
                    {
                        // Never let attach detection kill the turn — the text still goes out.
                        host.AppendOutputLocal($"[auto-attach skipped: {ex.Message}]\n", OutputColor.Dim);
                    }
                    // Tell the model the clips ride this request, so it does not
                    // re-open them with view_image and pay for them twice.
                    return ClipAttachNotes.AppendAttachedClipNotes(toSend, stagedClips);
                }

                // ── Slash-command dispatch ──────────────────────────────────────
                // Intercept slash commands at the input boundary so they never
                // burn model tokens. The dispatcher routes to registered handlers.
                if (SlashCommand.IsSlashCommand(input))
                {
                   // Build the command context with callbacks into TUI state.
                    var cmdCtx = new CommandContext
                    {
                        DepthCap = options.AgenticLoopMaxDepth,
                        ContextLimitPercent = options.AgenticContextLimitPercent,
                        ThinkingEnabled = options.ShowLlmThinking,
                        SystemPrompt = llmClient.SystemPromptContent ?? BuildCombinedSystemPrompt(options, devMindContext, _config.BehavioralRules, host.TaskScratchpad),
                        // The RAW window, same accessor the system-prompt size warning uses —
                        // NOT MaxPromptTokens, which before context detection is the window
                        // minus response headroom and made /prompt report a percentage the
                        // warning disagreed with.
                        ContextWindowSize = llmClient.EffectiveContextWindow,
                        FileRestorePlanSlot = fileRestorePlanSlot,
                       ResetConversation = () =>
                        {
                            // /new, /clear and /resume drop a pending /rewind files plan;
                            // /rewind N stages its own AFTER this reset.
                            fileRestorePlanSlot.Clear();
                            state.ResetForUserTurn();
                            llmClient.ClearHistory();
                            // Images staged but not yet sent belong to the discarded
                            // conversation; their saved copies are deleted just below.
                            llmClient.StagePendingImage(null);
                            host.ResetSession();
                            // Drop the discarded conversation's saved images. /new, /clear,
                            // /resume and /rewind all come through here; later attachments
                            // go to the next session id's folder (resolved per save).
                            imageStore.DeleteSession(SessionId.Get());
                            SessionId.Reset(); // new session ID for next turn
                            var oldCts = cts;
                            cts = new CancellationTokenSource();
                            oldCts.Dispose();
                        },
                        SetDepthCap = (n) =>
                        {
                            options.AgenticLoopMaxDepth = n;
                            _config.DepthCap = n;
                            _config.Save();
                        },
                        SetContextLimitPercent = (n) =>
                        {
                            options.AgenticContextLimitPercent = n;
                            _config.ContextLimitPercent = n;
                            _config.Save();
                        },
                        OutputLineCap = host.OutputLineCap,
                        SetOutputLineCap = (n) =>
                        {
                            host.OutputLineCap = n;
                            _config.OutputLineCap = n;
                            _config.Save();
                        },
                        Expand = (arg) => host.Expand(arg),
                        SetThinking = (on) => { options.ShowLlmThinking = on; },
                        ApprovalMode = options.ApprovalMode,
                        SetApprovalMode = (m) => ApplyApprovalMode(m, options, host, statusBar, app),
                        // History fields.
                        HistoryStore = historyStore,
                        SessionId = SessionId.Get(),
                        MachineName = SessionId.GetMachineName(),
                        // /rewind: refuses mid-turn, hands the prompt back into the input box
                        // without sending it, and adopts the fork's id through SessionId's
                        // single adoption point (Reset cleared the cache, so Adopt is legal).
                        IsTurnRunning = _isTurnRunning,
                        SetInputBoxText = (text) =>
                        {
                            inputBox.Clear();
                            inputBox.InsertAtCaret(text);   // inserts at the caret and leaves it at the end
                            inputBox.View.SetFocus();
                        },
                        AdoptSessionId = (id) => SessionId.Adopt(id),
                        // /resume's and /rewind's post-await UI effects (session reset,
                        // transcript replay, input box) run through this seam: their awaits
                        // resume on a pool thread. Awaitable, so the handler's ordering holds
                        // (reset before adopt/prepend) — the same marshal as the handler's own.
                        RunOnUiThread = OnUiAsync,
                       PrependMessages = (roles, contents) => llmClient.PrependMessages(roles, contents),
                        ReplayTranscript = (roles, contents) => ReplayResumed(host, roles, contents),
                        // Nearline cache (for the /cache command).
                        NearlineCache = llmClient.NearlineCache,
                        // External MCP servers (for /mcp).
                        McpClients = mcpClients,
                        // Multimodal: /image stages an image on the client; the next
                        // typed message is sent as multimodal content (text + image).
                        // The image is saved to the session's image folder first; its path
                        // travels with it into history (null if the save failed).
                        StagePendingImage = (dataUri, label) =>
                            llmClient.StagePendingImage(dataUri, imageStore.Save(dataUri, label)),
                        // Clips are never copied to the session folder: the original
                        // path is the recorded path (V5).
                        StagePendingVideo = (dataUri, fullPath) =>
                            llmClient.StagePendingImage(dataUri, fullPath),
                        SupportsVideo = () => llmClient.SupportsVideo,
                        WaitForVideoDetection = () => llmClient.WaitForVideoDetectionAsync(),
                        // /image <pdf>: a page also carries its source PDF and page number, so
                        // its placeholder names the PDF as well as the saved PNG.
                        StagePdfPage = (dataUri, label, pdfPath, page) =>
                            llmClient.StagePendingImage(dataUri, imageStore.Save(dataUri, label),
                                transient: false, page: page, sourcePdf: pdfPath),
                        // /image's PDF fit check: room left for the next message.
                        FreeContextTokens = extra => llmClient.EstimateFreeContextTokens(null, extra),
                        // Behavioral rules.
                        BehavioralRules = _config.BehavioralRules,
                        SetBehavioralRules = (rules) =>
                        {
                            _config.BehavioralRules = rules;
                            _config.Save();
                        },
                      RebuildSystemPrompt = () =>
                         {
                             return BuildCombinedSystemPrompt(options, devMindContext, _config.BehavioralRules, host.TaskScratchpad);
                         },
                        // Prompt profiles (/prompt <name>). Session state on options — the
                        // per-turn closures re-read it, so no history rewrite is needed. No
                        // _config.Save(): a profile chosen mid-session belongs to the session,
                        // not to devmind.json.
                        ActivePromptProfile = options.ActivePromptProfile,
                        SetActivePromptProfile = (name) => { options.ActivePromptProfile = name; },
                        // Working directory.
                        WorkingDirectory = options.WorkingDirectory,
                       SetWorkingDirectory = (dir) =>
                        {
                            options.WorkingDirectory = dir;
                            _config.WorkingDirectory = dir;
                            _config.Save();
                            // Reload AGENTS.md from new directory.
                            devMindContext = LoadContextFile(dir);
                            // Update the host's shell runner working directory.
                             host.SetWorkingDirectory(dir);
                             // Rebuild system prompt with new context.
                             // (The captured Func<string> in RunTurnAsync will pick this up automatically.)
                        },
                        // /rewind (part 2a): the repo-memory checkpoint roots. The memory set
                        // lives in the working directory (MEMORY.md + .devmind/memory), so
                        // MemoryRoot tracks /dir; the checkpoint root is machine-level and
                        // fixed for the process. Null here would make /rewind skip the memory
                        // restore and say so — it does not veto the conversation fork.
                        MemoryCheckpointRoot = MemoryCheckpoint.DefaultRoot(),
                        MemoryRoot = options.WorkingDirectory,
                        // /dir -b: interactive directory-only picker, run modally on the UI thread.
                        // Returns the chosen directory, or null on cancel/Esc (handler no-ops).
                        BrowseForDirectory = (startDir) =>
                        {
                            string start = !string.IsNullOrEmpty(startDir) && Directory.Exists(startDir)
                                ? startDir : Directory.GetCurrentDirectory();
                            using var dlg = new OpenDialog
                            {
                                Title = "Select working directory",
                                OpenMode = OpenMode.Directory,
                                AllowsMultipleSelection = false,
                                Path = start,
                            };
                            app.Run(dlg);
                            return dlg.Canceled || string.IsNullOrEmpty(dlg.Path) ? null : dlg.Path;
                        },
                        // Training log — status snapshot + live/persisted toggles.
                        TrainingLogEnabled = trainingLogger.Enabled,
                        TrainingLogFolder = trainingLogger.ResolvedFolder,
                        TrainingLogLastWriteUtc = trainingLogger.GetLastWriteUtc(),
                        SetTrainingLogEnabled = (on) =>
                        {
                            try
                            {
                                trainingLogger.Enabled = on;      // live, this session
                            }
                            catch (ArgumentException ex)
                            {
                                throw new InvalidOperationException(ex.Message, ex);
                            }
                            _config.TrainingLogEnabled = on;  // persist across restart
                            _config.Save();
                        },
                        SetTrainingLogFolder = (path) =>
                        {
                            try
                            {
                                trainingLogger.Folder = path;     // live, this session
                            }
                            catch (ArgumentException ex)
                            {
                                throw new InvalidOperationException(ex.Message, ex);
                            }
                            _config.TrainingLogFolder = path;
                            _config.Save();
                        },
                        // Merge conflict resolution (/resolve).
                        ResolveConflict = (choice) => host.ResolvePendingConflict(choice),
                        // DAP debugging (/debug).
                        DebugCommand = (dargs) => host.HandleDebugCommandAsync(dargs),
                        // UI-only screen clear (/cls).
                        ClearScreen = () => host.ClearOutputView(),
                    };

                   CommandResult result = await SlashCommand.Dispatch(input, cmdCtx);

                    // Render the result.
                    OutputColor resultColor = result.IsError ? OutputColor.Error : OutputColor.Dim;
                    host.AppendOutputLocal($"{result.Message}\n", resultColor);

                    // /t: one-shot thinking — run the agentic turn with thinking ON, then revert.
                    if (cmdCtx.OneShotThinking)
                    {
                        // Extract the message from "/t <message>".
                        string message = input.Substring(2).Trim();
                        if (!string.IsNullOrEmpty(message))
                        {
                            // Echo the actual message — as typed. A PDF reading note is not
                            // echoed (same as the normal path, whose echo precedes the prompt):
                            // the dim "[PDF for reading: …]" line already says what was added.
                            host.AppendOutputLocal($"\n> {message}\n", OutputColor.Input);
                            string toSend = await AutoAttachTypedAsync(message);
                            if (toSend == null)
                            {
                                // Cancelled at a PDF prompt: no turn, nothing staged.
                                await OnUiAsync(() =>
                                {
                                    TuiTurnTeardown.RestoreInput(inputBox);
                                    ShowReady();
                                });
                                return;
                            }

                            // Enable thinking for this turn. Plain state, read by the turn worker;
                            // written before Task.Run, which publishes it to that thread.
                            bool previousThinking = options.ShowLlmThinking;
                            options.ShowLlmThinking = true;

                            // Dispatch's await may have resumed this on a pool thread.
                            await BeginTurnAsync();

                            try
                            {
                                // Run off the UI thread so synchronous tool I/O (FIND/READ/LIST)
                                // can't block the main loop and freeze the spinner. This await
                                // resumes the finally on a POOL thread (Terminal.Gui's plain
                                // SynchronizationContext), so the teardown is marshalled.
                                await Task.Run(() => RunTurnAsync(toSend, options, llmClient, host, driver, state,
                                    callbacks, () => BuildCombinedSystemPrompt(options, devMindContext, _config.BehavioralRules, host.TaskScratchpad), cts, app,
                                    historyStore, SessionId.Get(), SessionId.GetMachineName()));
                            }
                            finally
                            {
                                // Guaranteed teardown on completion, cancellation, AND
                                // exception — EndTurn disposes the turn ticker (otherwise
                                // it re-orphans and "Generating" returns) and shows Ready.
                                // The one-shot thinking revert runs first, before the box
                                // re-enables, so the next prompt never inherits it.
                                await EndBusyAsync(callbacks.EndTurn,
                                    revert: () => options.ShowLlmThinking = previousThinking);
                            }
                            return;
                        }
                    }

                    // /restart is an alias handled by the /new handler internally,
                    // but keep backward compatibility by registering it explicitly.
                    // (The /new handler already does the full reset.)

                    // Dispatch's await may have resumed this on a pool thread.
                    await OnUiAsync(() =>
                    {
                        TuiTurnTeardown.RestoreInput(inputBox);
                        ShowReady();
                    });
                    return;
                }

                // The typed text plus any PDF reading notes; the "> input" echo above stays as typed.
                string inputToSend = await AutoAttachTypedAsync(input);
                if (inputToSend == null)
                {
                    // Cancelled at a PDF prompt: no turn, nothing staged.
                    await OnUiAsync(() =>
                    {
                        TuiTurnTeardown.RestoreInput(inputBox);
                        ShowReady();
                    });
                    return;
                }

                // The box stays live during agentic processing: typing is a steer
                // (SteerInputRouter), not a new prompt. Esc/Ctrl+C still cancel. A /library
                // question reaches here after an await, so the start is marshalled too.
                await BeginTurnAsync();

                try
                {
                    // Run the agentic turn OFF the UI thread — synchronous tool I/O
                    // (FIND/READ/LIST/GREP) would otherwise block the main loop and freeze the
                    // animated spinner. This await resumes the finally on a POOL thread
                    // (Terminal.Gui's plain SynchronizationContext), so the teardown is marshalled.
                    await Task.Run(() => RunTurnAsync(inputToSend, options, llmClient, host, driver, state,
                        callbacks, () => BuildCombinedSystemPrompt(options, devMindContext, _config.BehavioralRules, host.TaskScratchpad), cts, app,
                        historyStore, SessionId.Get(), SessionId.GetMachineName()));
                }
                finally
                {
                    // Guaranteed teardown on completion, cancellation, AND exception.
                    // EndTurn disposes the turn ticker (otherwise a cancelled turn
                    // re-orphans it and "Generating" comes right back), syncs the
                    // context meter to server truth, publishes the turn's tok/s, and
                    // shows Ready.
                    await EndBusyAsync(callbacks.EndTurn);
                }
            };

            // Start the UI render pump before the loop runs: a recurring main-loop timeout that
            // drains streamed output on the UI thread at a fixed cadence. This is what keeps the
            // spinner animating and text flowing during a turn — a background thread's App.Invoke
            // does not reliably wake the parked Windows input-wait, but an AddTimeout does.
            host.StartRenderPump(app);

            // Fire-and-forget: prune repo-memory checkpoints left by previous runs — sessions
            // older than 14 days drop entirely, each surviving session keeps its 100 most
            // recent turns. Runs off the startup path, never blocks the UI, and a failure is
            // housekeeping noise, not a fault. (The current session's folder is safe: it is
            // being written THIS process, so its newest turn is now — well inside 14 days.)
            _ = Task.Run(() =>
            {
                try
                {
                    string root = MemoryCheckpoint.DefaultRoot();
                    // The pruner drops whole session folders — which deletes the
                    // files-manifest.json files that record each session's repo root
                    // and turns. So the repo root and turn numbers for every session
                    // are captured BEFORE PruneAll runs; the pruner then reports which
                    // sessions it dropped, and their file checkpoint refs
                    // (refs/devmind/checkpoints/<session>/turn-*) are deleted from the
                    // repos the manifests recorded — a pruned session with live refs
                    // would keep orphaned commits reachable forever.
                    var refsToClean = new Dictionary<string, (string repoRoot, List<int> turns)>(StringComparer.Ordinal);
                    if (Directory.Exists(root))
                    {
                        foreach (var sessionDir in Directory.GetDirectories(root))
                        {
                            string sid = Path.GetFileName(sessionDir);
                            var repoRoots = new HashSet<string>(StringComparer.Ordinal);
                            var turns = new List<int>();
                            foreach (var d in Directory.GetDirectories(sessionDir))
                            {
                                string name = Path.GetFileName(d);
                                if (!name.StartsWith("turn-")) continue;
                                if (!int.TryParse(name.Substring(5), out int k) || k < 1) continue;
                                turns.Add(k);
                                try
                                {
                                    string mpath = Path.Combine(d, "files-manifest.json");
                                    if (!File.Exists(mpath)) continue;
                                    var m = System.Text.Json.JsonSerializer.Deserialize<
                                        System.Text.Json.JsonElement>(File.ReadAllText(mpath));
                                    string status = m.TryGetProperty("Status", out var s) ? s.GetString() : null;
                                    string rr = m.TryGetProperty("RepoRoot", out var r) ? r.GetString() : null;
                                    if (status == "ok" && !string.IsNullOrEmpty(rr))
                                        repoRoots.Add(rr);
                                }
                                catch { /* unreadable manifest — no repo recorded */ }
                            }
                            if (repoRoots.Count == 1 && turns.Count > 0)
                                refsToClean[sid] = (System.Linq.Enumerable.First(repoRoots), turns);
                        }
                    }
                    var pruned = MemoryCheckpoint.PruneAll(root, DateTime.UtcNow);
                    foreach (var s in pruned)
                    {
                        if (refsToClean.TryGetValue(s, out var info))
                            FileCheckpoint.DeleteSessionRefs(info.repoRoot, s, info.turns);
                    }
                }
                catch { /* best-effort cleanup — must never affect startup */ }
            });

            // Fire-and-forget: prune nearline spill folders left by previous runs whose session is
            // not resumable from history. Runs off the startup path so it never blocks the UI.
            _ = Task.Run(async () =>
            {
                try
                {
                    var keep = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                    {
                        SessionId.Get() // never touch the current session's folder
                    };
                    var sessions = await historyStore.ListSessionsAsync(SessionId.GetMachineName());
                    foreach (var s in sessions)
                        keep.Add(s.SessionId);
                    NearlineCache.CleanupOrphaned(keep);
                }
                catch { /* best-effort cleanup — must never affect startup */ }
            });

            // Fire-and-forget: delete saved-image folders of dead or week-old sessions. Off the
            // startup path; SweepOrphans never throws and keeps any live process's folder.
            _ = Task.Run(() => imageStore.SweepOrphans());

            // Run the application.
            app.Run(window);

            // Tear the TUI down before anything else writes. IApplication is IDisposable and
            // nothing disposed it before — the terminal was restored by process exit instead,
            // which was invisible while nothing needed to print afterwards. The exit hint
            // does: written while the alternate screen is still up it lands on the TUI
            // surface and is erased with it, so the ordering here IS the feature.
            try { app.Dispose(); }
            catch { /* teardown is best-effort — never turn a clean exit into a crash */ }

            // The UI exited — drop the session's PATCH backups with it. Without this
            // the undo stack's files outlive the process, orphaned in %TEMP%\DevMind.
            host.DrainPatchBackups();

            // Stop the MCP servers. Their job objects already guarantee they die with this
            // process; disposing is for a clean shutdown in the logs. Bounded so a wedged server
            // cannot hold the exit.
            if (mcpClients != null)
            {
                try { mcpClients.DisposeAsync().AsTask().Wait(TimeSpan.FromSeconds(15)); }
                catch { /* teardown is best-effort */ }
            }

            // How to get back here. Only when the store actually holds this session.
            string hint = ResumeHint.Build(
                historyEnabled: !(historyStore is NullHistoryStore),
                turnsSaved: _turnsSaved,
                sessionId: SessionId.Get());
            if (hint != null) Console.Out.WriteLine(hint);

            return 0;
        }

        // ── Agentic turn loop ─────────────────────────────────────────────────────

    static async Task RunTurnAsync(
             string userInput,
             TuiOptions options,
             LlmClient llmClient,
             TuiAgenticHost host,
             LoopDriver driver,
             LoopState state,
             TuiLoopCallbacks callbacks,
             Func<string> buildSystemPrompt,
             CancellationTokenSource cts,
             IApplication app,
             IHistoryStore historyStore,
             string sessionId,
             string machineName)
        {
            state.ResetForUserTurn();
            host.ResetTaskContext();

            // Turn clock: advance ONCE per user turn, at this boundary — NOT per iteration of
            // the agentic loop below (see TurnClock). Every re-trigger shares the turn, and an
            // answer to a pending ask_caller question resumes the SAME turn rather than
            // advancing a second time. A per-iteration increment ran the context-aging clock
            // ~an order of magnitude faster than dropAge was tuned for.
            bool advances = _turnClock.BeginTurn();
            if (advances)
                llmClient.IncrementTurn();

            // Repo-memory checkpoint for /rewind (part 2a): snapshot the memory set
            // (MEMORY.md + .devmind/memory) at the START of the turn, BEFORE the prompt is
            // sent, so the turn-k snapshot is memory as it was before turn k ran.
            //
            // k is the number REWINDPLANNER will assign this turn's user row: the count of
            // non-synthetic user rows already in THIS session's history, + 1. It is computed
            // from the same source RewindPlanner.ListTurns reads (the session's stored rows),
            // so it CANNOT drift from the number /rewind uses to cut. This is what makes it
            // fork- and resume-correct where TurnClock.Advances was not: Advances is a
            // process-wide counter, so a fork (turn 2 of its own history) would have been
            // stamped turn-4, and a --resume (clock reset to 0) would have clobbered the
            // session's turn-1 snapshot. The stored count is per-session and durable across
            // both. The current turn's row is not saved yet (it lands after the LLM response,
            // line ~2220), so "already in history" excludes it — exactly the +1 RewindPlanner
            // will take when it lists the session after this turn completes.
            //
            // ask_caller answers and synthetic prompts do not advance the turn clock, so they
            // do not get a snapshot here either (advances == false) — they are not turns.
            // A store read that fails simply means no snapshot this turn; a later /rewind says
            // "no checkpoint for turn k — unchanged". Never blocks the turn.
            try
            {
                if (advances && historyStore != null)
                {
                    var sessionRows = await historyStore.LoadSessionMessagesAsync(sessionId);
                    // The number RewindPlanner will assign this turn's row — the same source
                    // the /rewind cut reads, so the two cannot drift (see NextTurnNumber).
                    int turnNumber = RewindPlanner.NextTurnNumber(sessionRows);
                    GetMemoryCheckpoints(options, sessionId).SnapshotAtTurnStart(turnNumber);
                    // The file-tree twin (part 2b): the same turn number k, the same
                    // moment (BEFORE the prompt is sent), a git capture of the working
                    // tree. Time-boxed and exception-swallowed inside; a non-repo
                    // working directory records "no-repo" and a later /rewind says so.
                    await GetFileCheckpoints(options, sessionId).SnapshotAtTurnStartAsync(turnNumber);
                }
            }
            catch
            {
                // Never block or break a turn over a checkpoint — see MemoryCheckpoint.
            }

            // Open the steer window for this turn. A steer pending here is an invariant
            // violation — the previous turn's atomic close must have taken it — so it is
            // reported rather than silently dropped, and this turn starts clean.
            var staleSteer = _steerMailbox.BeginTurn();
            if (staleSteer != null)
                host.AppendOutputLocal(
                    $"[STEER] unconsumed — stale steer at turn start. {staleSteer.Message}\n",
                    OutputColor.Warning);
            callbacks.ShowSteerQueued(null);

            try
            {

           var thinkFilter = new ThinkFilter();
            string currentPrompt = userInput;
            bool firstIteration = true;
            bool forceToolChoiceRequired = false; // Layer 2 narration-retry flag
            bool isSyntheticPrompt = false;       // true when currentPrompt was auto-injected by the loop

            // Both questions the token path asks about a streamed token — "is this the engine
            // talking?" and "should the transcript show it?" — live in TranscriptNoise, where
            // they are reachable by a test. Inline here they were reachable only by running
            // the app and reading the screen, which is how the second one came to be applied
            // to the wrong door for as long as it was.
            static bool IsInternalStatusLine(string token) => TranscriptNoise.IsInternalStatusLine(token);

            while (true)
            {
                if (cts.Token.IsCancellationRequested) return;

                host.CancellationToken = cts.Token;

                if (!firstIteration) thinkFilter.Reset();
                firstIteration = false;

                // Reset the per-iteration prose counter so the terminal iteration's task_done
                // summary is judged against THIS iteration's prose, not a running total.
                ((TuiAgenticHost)host).BeginProseIteration();

                var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                var responseBuffer = new StringBuilder();
                bool timerStopped = false;
                bool suppressDisplay = false;
                string lineAccum = string.Empty;

                // Collapsed reasoning (thinking display off): the text is accumulated rather
                // than dropped, a live "∵ Thinking… Ns" line ticks in its place, and that same
                // line becomes the dim "∴ Thought for …" summary once the reasoning ends.
                // /expand can still produce the text. One response, one summary.
                var thought = new ThoughtCollapse(options.ShowLlmThinking);
                var thoughtClock = new Stopwatch();
                bool thoughtSummarized = false;
                int liveSecond = -1;

                void FlushThoughtSummary()
                {
                    if (thoughtSummarized) return;
                    thoughtClock.Stop();
                    string summary = thought.Summarize(thoughtClock.Elapsed);
                    if (summary == null) return;   // nothing was collapsed

                    thoughtSummarized = true;
                    ((TuiAgenticHost)host).ClearLiveTail();
                    ((TuiAgenticHost)host).Expansions.ParkThought(thought.Text);
                    ((TuiAgenticHost)host).AppendThoughtSummary(summary + "\n");
                    ((TuiAgenticHost)host).MarkThoughtBoundary();
                }

                // Render prose live (per completed line, so inline markdown — headings,
                // **bold**, `code` — can be styled with markers consumed), but buffer
                // ```lang fenced blocks and emit them syntax-highlighted (markers hidden).
                // One instance per LLM iteration. Prose and code both marshal to the UI
                // thread inside the host (FIFO), so order is preserved. Thinking text does
                // NOT pass through this streamer — it is appended directly below.
                var codeStreamer = new CodeBlockStreamer(
                    prose: text => ((TuiAgenticHost)host).AppendProse(text),
                    code:  (code, lang, blockStart) => ((TuiAgenticHost)host).AppendCodeLine(code, lang, blockStart));

                // Fold any queued steer into the prompt for THIS iteration, before the
                // request goes out. Same decision logic as the headless drain (Steer.Apply
                // with the same last-iteration predicate), so a TUI steer and a delegated
                // one behave identically; only the reporting differs, because the TUI has
                // no action journal and a transcript line is its record.
                var pendingSteer = _steerMailbox.Take();
                if (pendingSteer != null)
                {
                    // The decision and its wording live in SteerFold so they can be tested
                    // without standing up Terminal.Gui; what stays here is the UI act.
                    var fold = SteerFold.Fold(
                        currentPrompt, pendingSteer.Message, pendingSteer.Mode,
                        options.AgenticLoopMaxDepth, state.AgenticDepth);

                    currentPrompt = fold.Prompt;
                    host.AppendOutputLocal(fold.TranscriptLine, fold.Color);
                    callbacks.ShowSteerQueued(null);
                }

                callbacks.StartThinkingTimer(state.AgenticDepth, options.AgenticLoopMaxDepth);

                using var cancelReg = cts.Token.Register(() => tcs.TrySetCanceled(cts.Token));

               await llmClient.SendMessageAsync(
                    currentPrompt,
                    forceToolChoiceRequired: forceToolChoiceRequired,
                    onToken: token =>
                    {
                        // DevMind injects its own status/diagnostic lines ([CONTEXT], [LLM],
                        // [TOOL_USE], [DIAG…], [DROPPED], …) through this same callback — some
                        // BEFORE the model streams a single token. They must not be counted as
                        // output, nor flip the thinking→generating phase. Only real model tokens
                        // drive the counter and the transition.
                        bool isStatus = IsInternalStatusLine(token);

                        // Feed the live token counter (drives the status bar's "N tok ·
                        // X tok/s" suffix) for real model tokens only; counts thinking and
                        // visible alike, matching the engine's LastGeneratedTokens.
                        if (!isStatus) callbacks.OnStreamToken();

                        // Ask for the reasoning text unconditionally. With thinking display on
                        // it is appended inline exactly as before; with it off it used to be
                        // discarded inside the filter, which left the transcript silent for the
                        // whole reasoning phase — indistinguishable from a hang. It is now kept
                        // so one line can say it happened and /expand can show it. Which of the
                        // two happens is ThoughtCollapse's decision, not this lambda's.
                        string visible = thinkFilter.Process(token, showThinking: true,
                            out string thinkText);

                        // Real visible model content marks the start of generation. Reasoning
                        // is still thinking, and DevMind's own status lines must not flip the
                        // phase either, so "Thinking…" covers prompt processing AND reasoning.
                        if (!timerStopped && StreamPhase.EndsThinking(isStatus, thinkText, visible))
                        {
                            callbacks.StopThinkingTimer();
                            timerStopped = true;
                        }

                       if (!string.IsNullOrEmpty(thinkText))
                        {
                            if (!thoughtClock.IsRunning && !thought.HasThought) thoughtClock.Restart();

                            string inline = thought.Route(thinkText);
                            if (inline != null)
                            {
                                // Thinking text — append to output in the muted Thinking color.
                                // No App.Invoke: AppendOutputLocal buffers and the render pump drains it.
                                ((TuiAgenticHost)host).AppendOutputLocal(inline, OutputColor.Thinking);
                            }
                            else
                            {
                                // Redraw the live line only when the second it shows changes —
                                // it is rewritten in place, and rewriting it per token would
                                // put a document edit on the streaming path for no visible
                                // difference.
                                int second = (int)thoughtClock.Elapsed.TotalSeconds;
                                if (second != liveSecond)
                                {
                                    liveSecond = second;
                                    ((TuiAgenticHost)host).SetLiveTail(
                                        ThoughtCollapse.Live(thoughtClock.Elapsed));
                                }
                            }
                        }

                        if (string.IsNullOrEmpty(visible)) return;

                        responseBuffer.Append(visible);

                        // The other door. The engine's per-iteration churn — [LLM], [CONTEXT],
                        // [TOOL_USE], [AGENTIC] Iteration — arrives HERE, not through
                        // IAgenticHost.AppendOutput, so the host-side filter never saw it and
                        // it rendered as prose. The status bar already carries every number
                        // those lines hold, so they are pushed there and kept out of the
                        // transcript. responseBuffer is deliberately still fed: the loop driver
                        // parses the raw response, and what the model said is not a display
                        // question.
                        if (!TranscriptNoise.ShouldRenderToken(visible, isStatus, TranscriptNoise.Verbose))
                        {
                            callbacks.PublishSuppressedStatus();
                            return;
                        }

                        // A visible token ends the reasoning phase — summarize it first so the
                        // one-line stand-in sits above the prose it preceded.
                        if (!isStatus) FlushThoughtSummary();

                        // FILE: / END_FILE suppression.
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
                        {
                            // Route through the code-block streamer: prose appends live,
                            // fenced code is buffered and emitted highlighted on close.
                            codeStreamer.Feed(visible);
                        }
                    },
                    // The model stopped reasoning and started a tool call. Its arguments never
                    // reach onToken, so without this a reasoning → tool-call turn would read
                    // "Thinking…" until the call finished streaming. Same thread as onToken;
                    // everything here is already safe from it.
                    onToolCallStart: () =>
                    {
                        if (StreamPhase.EndsThinkingAtToolCall(timerStopped))
                        {
                            callbacks.StopThinkingTimer();
                            timerStopped = true;
                        }
                        // The thought ended in a call, not prose: close the live tail and draw
                        // its summary now rather than when the turn's finally gets to it.
                        FlushThoughtSummary();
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
                    app.Invoke(() =>
                    {
                        ((TuiAgenticHost)host).AppendOutputLocal("\n[Stopped]\n", OutputColor.Dim);
                    });
                    return;
                }
                catch (Exception ex)
                {
                    if (!timerStopped) callbacks.StopThinkingTimer();
                    app.Invoke(() =>
                    {
                        ((TuiAgenticHost)host).AppendOutputLocal($"\n[ERROR] {ex.Message}\n", OutputColor.Error);
                    });
                    return;
                }
                finally
                 {
                     if (!timerStopped) callbacks.StopThinkingTimer();
                     // A response that reasoned and then produced nothing visible (a pure
                     // tool-call turn) still gets its one line.
                     FlushThoughtSummary();
                     // Release any buffered code block / held prose (terminated or not).
                     codeStreamer.Flush();
                     // …and release any table the streamer's last lines were building. A
                     // table that ends a response has nothing after it to close it.
                     ((TuiAgenticHost)host).FlushProse();
                 }

                // Save this turn to history (user message + assistant response).
                if (historyStore != null && !cts.Token.IsCancellationRequested)
                {
                    try
                    {
                        string userMsg = currentPrompt;
                        // Use raw assistant text from the LLM client (no TUI decorations).
                        string assistantMsg = llmClient.LastAssistantText ?? responseBuffer.ToString();
                        var messages = new[]
                        {
                            new HistoryMessage
                            {
                                SessionId = sessionId,
                                MachineName = machineName,
                                TurnIndex = llmClient.CurrentTurn,
                                Role = "user",
                                Content = userMsg,
                                CreatedAt = DateTime.UtcNow,
                                IsSynthetic = isSyntheticPrompt,
                            },
                            new HistoryMessage
                            {
                                SessionId = sessionId,
                                MachineName = machineName,
                                TurnIndex = llmClient.CurrentTurn,
                                Role = "assistant",
                                Content = assistantMsg,
                                CreatedAt = DateTime.UtcNow,
                            },
                        };
                        await historyStore.SaveMessagesAsync(messages);
                        // Upsert the session record.
                        await historyStore.UpsertSessionAsync(sessionId, machineName);

                        // Counted after both writes returned, rather than when the turn
                        // ended: the hint promises a session that is on disk, and a save
                        // that threw lands in the catch below without touching this.
                        _turnsSaved++;
                    }
                    catch
                    {
                        // Non-fatal — history save failures should not break the turn.
                    }
                }

                LoopIterationResult iter;
                try
                {
                    iter = await driver.ProcessIterationAsync(currentPrompt, responseBuffer.ToString(),
                        ResolveBuildCommand(options), cts.Token);
                }
              catch (OperationCanceledException)
                {
                    app.Invoke(() =>
                    {
                        ((TuiAgenticHost)host).AppendOutputLocal("[Stopped]\n", OutputColor.Dim);
                    });
                    return;
                }

                switch (iter.Kind)
                {
                    case LoopIterationKind.Terminal:
                    case LoopIterationKind.Cancelled:
                        // The answer itself — task_done's summary or ask_caller's questions —
                        // was drawn by the executor just now, AFTER this iteration's row was
                        // saved above. Without this row the turn's assistant text is whatever
                        // prose preceded the tools, usually nothing, and a resume rebuilt from
                        // history reopens a session that has forgotten what it last said.
                        await SaveDrawnAnswerAsync((TuiAgenticHost)host, historyStore, llmClient,
                                                   sessionId, machineName, cts.Token);

                        // Record whether this turn stopped needing input (ask_caller). If so,
                        // the next user send is an ANSWER resuming this turn — it must not
                        // advance the turn clock a second time (see TurnClock).
                        _turnClock.EndTurn(iter.TerminalReason == "needs_input");
                        return;

                   case LoopIterationKind.ShouldReTrigger:
                        if (cts.Token.IsCancellationRequested) return;
                        // The input box is NOT a prompt source. It used to be the fallback
                        // here, which is now actively wrong: the box stays live during a turn
                        // and holds the user's half-typed steer, so reading it would send that
                        // as the next prompt and blank it.
                        //
                        // The fallback was also unreachable. All three MakeShouldReTrigger call
                        // sites in LoopDriver pass a synthetic prompt (SyntheticPrompts.Continue
                        // is the default), so NextContextualMessage is never null on a
                        // re-trigger. Continue is what an absent one would mean anyway: the
                        // driver wants another iteration and has nothing particular to say.
                        currentPrompt = iter.NextContextualMessage ?? SyntheticPrompts.Continue;
                        isSyntheticPrompt = iter.IsSyntheticPrompt;
                        forceToolChoiceRequired = iter.ForceToolChoiceRequired;
                        break;
                }
            }
            }
            finally
            {
                // Close the steer window: take the final pending steer AND clear the
                // in-progress flag in one lock acquisition (see SteerMailbox.TakeAndEndTurn).
                // In the FINALLY so it happens on every exit path — a clean break, a return
                // from a cancellation check, or an exception. Leaving the window open would
                // keep accepting steers into a mailbox nothing will drain.
                var unconsumed = _steerMailbox.TakeAndEndTurn();
                if (unconsumed != null)
                    host.AppendOutputLocal(
                        $"[STEER] unconsumed — the turn ended before the next iteration boundary. {unconsumed.Message}\n",
                        OutputColor.Warning);
                callbacks.ShowSteerQueued(null);

                // Release this turn's images from context. Here, in RunTurnAsync's own finally,
                // because both the normal and the /t turn converge on it, on every exit path
                // (final answer, cancellation, error), and on the turn's own thread — so it
                // cannot race the next send. Every iteration of the turn already saw the
                // images; the saved copies on disk keep them.
                string released = ReleaseTurnImages(llmClient, _config?.ReleaseImagesAfterTurn ?? true);
                if (released != null)
                    host.AppendOutputLocal(released, OutputColor.Dim);
            }
        }

        /// <summary>
        /// End-of-turn image release: when <paramref name="enabled"/>, replaces every image in
        /// <paramref name="client"/>'s history with a text placeholder
        /// (<see cref="ILlmClient.DropImagesFromHistory"/>) and returns the dim echo line, or
        /// null when nothing was removed or the feature is off (config releaseImagesAfterTurn).
        /// </summary>
        internal static string ReleaseTurnImages(ILlmClient client, bool enabled)
        {
            if (!enabled || client == null)
                return null;
            int removed = client.DropImagesFromHistory();
            return removed > 0 ? $"[images released from context: {removed}]\n" : null;
        }

       // ── Copy selection to the Windows clipboard ───────────────────────────────
        //
        // The output Editor's in-process clipboard needs an STA thread and its context-menu Copy
        // is gated on ReadOnly, so we shell out instead. The mouse-drag SelectedText keeps working
        // under ReadOnly = true (selection commands are exempt from the ReadOnly guard), so we read
        // it and pipe it as UTF-8 into a one-shot STA PowerShell that calls Set-Clipboard. That
        // process reads the RAW stdin byte stream and decodes it as UTF-8 itself, so box-drawing
        // glyphs and code survive (plain clip.exe in the console codepage mangles them), and
        // streaming via stdin handles arbitrary length. ShellRunner is not used here: it closes the
        // child's stdin immediately for EOF, and its env-var clipboard path caps at the ~32 KB
        // per-variable limit.
        static void CopySelectionToClipboard(GuiEditor outputView, TuiAgenticHost host)
        {
            // The selection is read BEFORE the copy, because the copy below clears it.
            // Both offsets are document offsets on the document's '\n' basis — the same
            // coordinate the host's color spans (and their non-copyable flag) are on.
            int start = outputView.SelectionStart;
            int end = outputView.SelectionEnd;
            string docText = outputView.Document?.Text ?? string.Empty;
            string text = CopyText.Build(docText, start, end, host.IsNonCopyableAt);
            if (string.IsNullOrEmpty(text))
            {
                host.AppendOutputLocal("Nothing selected to copy.\n", OutputColor.Dim);
                return;
            }

            // Kill the selection ANCHOR, not just the highlight. ClearSelection nulls the
            // Editor's _selectionAnchor; without this the anchor survives the copy, and every
            // render-pump CaretOffset = TextLength then re-extends the selection from that
            // stale anchor to the end of the document — the "everything streamed after a copy
            // is highlighted" bug.
            outputView.ClearSelection();

            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = "powershell",
                    Arguments = "-NoProfile -NonInteractive -STA -Command " +
                                "\"$ms = New-Object System.IO.MemoryStream; " +
                                "[Console]::OpenStandardInput().CopyTo($ms); " +
                                "Set-Clipboard -Value ([System.Text.Encoding]::UTF8.GetString($ms.ToArray()))\"",
                    RedirectStandardInput = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    StandardInputEncoding = new UTF8Encoding(false),
                };

                using var proc = Process.Start(psi);
                proc.StandardInput.Write(text);
                proc.StandardInput.Close();
                proc.WaitForExit(5000);

                host.AppendOutputLocal($"Copied {text.Length} chars to clipboard.\n", OutputColor.Dim);
            }
            catch (Exception ex)
            {
                host.AppendOutputLocal($"[ERROR] Clipboard copy failed: {ex.Message}\n", OutputColor.Error);
            }
        }

       // ── Context file loading ──────────────────────────────────────────────────

static string LoadContextFile(string workingDirectory)
{
    if (string.IsNullOrEmpty(workingDirectory)) return null;

    // Search working dir + git root (if different)
    var searchDirs = new List<string> { workingDirectory };
    string gitRoot = ContextEngine.FindGitRoot(workingDirectory);
    if (!string.IsNullOrEmpty(gitRoot) &&
        !string.Equals(gitRoot, workingDirectory, StringComparison.OrdinalIgnoreCase))
        searchDirs.Add(gitRoot);

    foreach (string dir in searchDirs)
    {
        string path = Path.Combine(dir, "AGENTS.md");
        if (!File.Exists(path)) continue;
        try
        {
            string content = File.ReadAllText(path);
            return content;
        }
        catch { }
    }

    return null;
}

        // ── System prompt builder ─────────────────────────────────────────────────

   /// <summary>
    /// Build command for run_build: explicit --build-command override, else
    /// auto-detected from the working directory (cached per directory, so the
    /// per-iteration call in RunTurnAsync is cheap and /dir changes re-detect).
    /// </summary>
    static string ResolveBuildCommand(TuiOptions options)
        => !string.IsNullOrWhiteSpace(options.BuildCommand)
            ? options.BuildCommand
            : BuildCommandResolver.Resolve(options.WorkingDirectory);

    /// <summary>
    /// The system-prompt chain for one assembly, profile on top:
    ///
    ///   1. the active saved profile (/prompt &lt;name&gt; or --prompt) — the most recent
    ///      explicit operator choice, so it beats --system-prompt;
    ///   2. the --system-prompt argument this invocation typed;
    ///   3. the authored system-prompt.md;
    ///   4. options.SystemPrompt (devmind.json, else the built-in default).
    ///
    /// The profile is re-read on EVERY assembly (same hot-reload property as
    /// system-prompt.md): a profile deleted or blanked mid-session yields null here and the
    /// turn falls back to the chain rather than breaking it. The default chain below is
    /// byte-for-byte what it was before profiles existed.
    /// </summary>
    internal static string ResolveBaseSystemPrompt(TuiOptions options)
    {
        string profileText = options.ActivePromptProfile == null
            ? null
            : PromptProfiles.LoadProfile(options.ActivePromptProfile);

        string basePrompt = profileText ?? SystemPromptFile.Resolve(
            options.ExplicitSystemPrompt, SystemPromptFile.Load(), options.SystemPrompt);

        return basePrompt;
    }

    /// <summary>
    /// Resolve the --prompt launch flag into a usable session profile (null = default
    /// chain), warning the caller through <paramref name="warn"/> instead of silently
    /// dropping the operator's choice. Three failure modes get a warning each: a name the
    /// validator rejects (it names the rule), a name with no matching file (it names the
    /// saved prompts, so the fix is obvious), and a file that is empty (it names the file
    /// to fill in). "default" is already mapped to null by the parser and never arrives.
    /// </summary>
    internal static string ResolvePromptProfile(string requested, string profilesDir, Action<string> warn)
    {
        if (requested == null) return null;

        if (!PromptProfiles.IsValidName(requested))
        {
            warn($"--prompt \"{requested}\" is not a valid profile name (letters, digits, '-' and '_' only) — using the default chain. "
                 + $"Saved prompts: {ProfileListing(PromptProfiles.ListProfilesIn(profilesDir))}.");
            return null;
        }

        // Resolve case-insensitively against the on-disk listing and keep the canonical
        // spelling — the same rule /prompt <name> applies, so the two routes to a profile
        // cannot end up displaying different names for one file.
        string canonical = PromptProfiles.ListProfilesIn(profilesDir)
            .FirstOrDefault(n => n.Equals(requested, StringComparison.OrdinalIgnoreCase));
        if (canonical == null)
        {
            warn($"--prompt \"{requested}\" was not found in {profilesDir} — using the default chain. "
                 + $"Saved prompts: {ProfileListing(PromptProfiles.ListProfilesIn(profilesDir))}.");
            return null;
        }

        if (PromptProfiles.LoadProfileIn(profilesDir, canonical) == null)
        {
            warn($"--prompt \"{canonical}\" is empty — using the default chain. "
                 + $"Write text into {System.IO.Path.Combine(profilesDir, canonical + PromptProfiles.Extension)} to use it.");
            return null;
        }

        return canonical;
    }

    /// <summary>The saved-profile names for the startup warning, or the plain statement
    /// when there are none.</summary>
    static string ProfileListing(string[] names)
        => names.Length == 0 ? "none saved" : string.Join(", ", names);

    /// <summary>
    /// The plan-mode note appended to the TUI's system prompt while the mode is Plan —
    /// short on purpose: the per-mutation [PLAN MODE] refusal is the enforcement, this is
    /// the heads-up so the model plans instead of discovering the wall tool by tool.
    /// <para>
    /// Assembled per turn (the prompt is rebuilt on every turn), so a /mode or Shift+Tab
    /// out of Plan removes it on the very next turn without any extra plumbing: the note
    /// exists only while <paramref name="mode"/> is Plan.
    /// </para>
    /// </summary>
    internal static string PlanModePromptNote(ApprovalMode mode)
        => mode == ApprovalMode.Plan
            ? "\n\n--- PLAN MODE ---\n" +
              "The user has DevMind in plan mode: analyze and propose changes, don't make them. " +
              "Every mutating tool is refused. End with a concrete plan: files, changes, order, " +
              "and how you'll verify.\n---\n"
            : "";

    static string BuildCombinedSystemPrompt(TuiOptions options, string devMindContext, string behavioralRules, string scratchpad = "")
    {
        // The directive is reassembled per turn, so a /dir mid-session is reflected in the
        // very next one — the model is told where it is now, not where it started.
        string llmDirective = LoopHelpers.BuildToolUsePrompt(
            buildCommand: ResolveBuildCommand(options),
            projectNamespace: null,
            workingDirectory: options.WorkingDirectory);

        // Plan mode: the prompt is rebuilt per turn, so reading options.ApprovalMode here is
        // the same freshness guarantee the /mode and Shift+Tab flips rely on — the note is
        // present exactly while the mode is Plan, and gone the turn after it changes.
        string planNote = PlanModePromptNote(options.ApprovalMode);

        // Precedence: an explicit --system-prompt beats the authored global file
        // (%APPDATA%\devmind\system-prompt.md), which beats options.SystemPrompt (the
        // configured or built-in default). Absence of the file is normal. The explicit
        // prompt needs its own field because options.SystemPrompt is always populated,
        // so this site cannot otherwise tell a typed prompt from a default.
        // The file is read on EVERY assembly, so editing it takes effect next turn.
        string basePrompt = ResolveBaseSystemPrompt(options);

        var sb = new StringBuilder();
        sb.Append(basePrompt);
        sb.Append("\n\n");
        sb.Append(llmDirective);
        // Present only while a server exposes tools: the prompt is rebuilt per turn, so the
        // line appears the turn after a server reports ready and goes when none is running.
        sb.Append(McpPrompt.Note(_mcpClients));
        sb.Append(planNote);

        // Behavioral rules — after base prompt, before project context.
        if (!string.IsNullOrEmpty(behavioralRules))
        {
            sb.Append("\n\n--- BEHAVIORAL RULES ---\n");
            sb.Append(behavioralRules);
            sb.Append("\n---");
        }

        if (!string.IsNullOrEmpty(devMindContext))
        {
            sb.Append("\n\n--- PROJECT CONTEXT ---\n");
            sb.Append(devMindContext);
            sb.Append("\n---");
        }

        try
        {
            var memMgr = new MemoryManager(options.WorkingDirectory);
            string memoryIndex = memMgr.LoadIndex();
            if (!string.IsNullOrWhiteSpace(memoryIndex))
            {
                sb.Append("\n\n--- Session Memory (MEMORY.md) ---\n");
                sb.Append(memoryIndex);
                sb.Append("\n---");
            }
        }
        catch { }

        return sb.ToString();
    }
    }
}
