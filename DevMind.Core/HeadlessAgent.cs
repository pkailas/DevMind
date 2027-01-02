// File: HeadlessAgent.cs  v2.8
// Copyright (c) iOnline Consulting LLC. All rights reserved.
//
// Headless agentic runner — the engine behind DevMind.McpServer's devmind_task_*
// tools (Claude Code / Claude Desktop delegating whole coding tasks to the local
// model). v2 splits the former one-shot RunAsync into a resumable HeadlessSession:
// the conversation (LlmClient history, host caches, scratchpad) survives between
// turns, so devmind_task_continue can reopen a finished job with full context —
// a bare "continue" picks up exactly where a depth-capped run stopped, no
// re-briefing needed. HeadlessAgent.RunAsync remains as the one-shot wrapper
// (create session → one turn → dispose). NOTHING here may write to Console — in
// the MCP process stdout is the JSON-RPC wire.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace DevMind
{
    /// <summary>Settable <see cref="ILlmOptions"/> for headless runs. Defaults mirror
    /// the CLI's, except AgenticLoopMaxDepth (25 — a delegated task gets room to work).</summary>
    public sealed class HeadlessOptions : ILlmOptions
    {
        public string SystemPrompt             { get; set; } = DefaultPrompts.System;
        public string ModelName                { get; set; } = "";
        public int    RequestTimeoutMinutes    { get; set; } = 10;
        public int    FirstTokenTimeoutMinutes { get; set; } = 5;
        public bool   ShowDebugOutput          { get; set; } = false;
        public bool   ShowContextBudget        { get; set; } = false;
        public bool   ShowLlmThinking          { get; set; } = false;
        /// <summary>The word sent as chat_template_kwargs.reasoning_effort when
        /// <see cref="ShowLlmThinking"/> is on. Null (the default) sends NO reasoning_effort at
        /// all, so the model's or server's own default applies. For a delegated job this is the
        /// WIRE word for that job's effort: devmind_task_start resolves it through the model's
        /// <see cref="ModelProfiles"/> row (H-84) instead of a built-in "medium".</summary>
        public string ReasoningEffort          { get; set; } = null;
        /// <summary>See <see cref="ILlmOptions.ThinkingOffEffort"/>.</summary>
        public string ThinkingOffEffort { get; set; }
        /// <summary>See <see cref="ILlmOptions.ModelProfileAliases"/>.</summary>
        public IDictionary<string, string> ModelProfileAliases { get; set; }
        /// <summary>
        /// DISPLAY switch: whether the model's think blocks stream into the transcript.
        /// This does NOT control generation — that is <see cref="ShowLlmThinking"/>
        /// (the enable_thinking template switch). null = no explicit per-session setting:
        /// fall back to the DEVMIND_TASK_SHOW_THINKING environment variable. A non-null
        /// value wins over the environment variable.
        /// </summary>
        public bool?  StreamThinkingToTranscript { get; set; }
        /// <summary>
        /// H-58: when the same test(s) fail three runs in a row and <see cref="ShowLlmThinking"/>
        /// is off, the harness turns thinking on (no explicit effort, so the model's own default
        /// applies - H-84) until they pass or 15 requests have run with it. False = never
        /// (devmind_task_start auto_think=false). No effect when thinking is already on.
        /// </summary>
        public bool   AutoThink                { get; set; } = true;
        /// <summary>
        /// H-71: after a response whose reasoning the thinking budget cut off, the next request
        /// carries a one-shot harness note quoting the tail of that reasoning. False = cut-offs
        /// are still counted, no note is sent (devmind_task_start carry_cutoff_reasoning=false).
        /// </summary>
        public bool   CarryCutoffReasoning     { get; set; } = true;
        /// <summary>
        /// H-71: the cut-off markers (devmind.json "reasoningCutoffMarkers"). Null =
        /// <see cref="ReasoningCutoff.DefaultMarkers"/>; empty = detection off.
        /// </summary>
        public IReadOnlyList<string> ReasoningCutoffMarkers { get; set; }
        /// <summary>
        /// H-85: cut a single model reply off once it has generated more than this many
        /// tokens (devmind.json "maxReplyTokens"). 0 or less = no limit.
        /// Default <see cref="ReplyLengthGuard.DefaultMaxReplyTokens"/>.
        /// </summary>
        public int    MaxReplyTokens           { get; set; } = ReplyLengthGuard.DefaultMaxReplyTokens;
        /// <summary>
        /// Whether the JOB HARNESS runs the test suite over the solution after the agent
        /// stops (MCP verify_tests). Decides which test-verification regime is written
        /// into the headless addendum: harness-on tells the agent NOT to run the full
        /// suite itself (the harness numbers are the ones reported); harness-off tells it
        /// to run the full suite and report what it actually observed. Prompt-only — no
        /// host guard to mirror. Default false: every non-harness path (TUI/CLI/one-shot
        /// RunAsync) has no harness, and a forgotten flag fails loud (one wasted suite
        /// run) rather than silent (an unverified change shipped as "done").
        /// </summary>
        public bool   HarnessVerifiesTests { get; set; } = false;
        public ContextEvictionMode ContextEviction { get; set; } = ContextEvictionMode.Balanced;
        public int    ManualContextSize        { get; set; } = 0;
        public LlmServerType ServerType        { get; set; } = LlmServerType.LlamaServer;
        public string CustomContextEndpoint    { get; set; } = "";
        public int    MicroCompactThreshold    { get; set; } = 85;
        public int    NearlineIngestThresholdChars { get; set; } = 8_000;
        public bool   MicroCompactSummarize    { get; set; } = true;
        public bool   MicroCompactBrainwash    { get; set; } = false;
        public bool   AlwaysConfirmPatch       { get; set; } = false;

        /// <summary>
        /// Always <see cref="ApprovalMode.Auto"/>, and deliberately get-only: a delegated
        /// job runs unattended, so there is nobody to answer a confirmation. Manual mode
        /// there would not pause for approval — BufferedAgenticHost.ConfirmContinueCoreAsync
        /// auto-continues by design — it would merely print a prompt nobody reads while the
        /// write happens anyway, which is worse than not offering the mode at all.
        /// </summary>
        public ApprovalMode ApprovalMode => ApprovalMode.Auto;
        public int    AgenticLoopMaxDepth      { get; set; } = 25;
        public int    AgenticContextLimitPercent { get; set; } = 78;

        /// <summary>
        /// Raise the depth cap in place when a turn reaches it still converging
        /// (DepthAutoExtender). Default false: only the delegating job runner turns it on
        /// (devmind_task_start auto_extend, default true there), so every other headless
        /// path keeps a fixed cap.
        /// </summary>
        public bool   AutoExtendDepth          { get; set; } = false;

        /// <summary>Most auto-extensions per turn (devmind_task_start max_extensions).</summary>
        public int    MaxDepthExtensions       { get; set; } = 2;
    }

    /// <summary>Outcome of one headless agentic turn (task or continuation).</summary>
    public sealed class HeadlessAgentResult
    {
        /// <summary>The model's final visible message (think tokens filtered).</summary>
        public string Answer { get; set; } = "";
        /// <summary>Audit trail of every mutating host action THIS turn.</summary>
        public IReadOnlyList<HostAction> Actions { get; set; } = Array.Empty<HostAction>();
        public int Iterations { get; set; }
        public double ElapsedSeconds { get; set; }
        public bool HitDepthCap { get; set; }
        /// <summary>The cap in force when the turn ended — the requested cap plus any
        /// auto-extensions.</summary>
        public int EffectiveMaxDepth { get; set; }
        /// <summary>Auto-extensions granted this turn (empty when none, or auto-extend off).</summary>
        public IReadOnlyList<DepthExtension> DepthExtensions { get; set; } = Array.Empty<DepthExtension>();
        public bool Cancelled { get; set; }
        /// <summary>True when the agent called ask_caller: the task is paused on
        /// questions only the caller can answer. Answer contains the questions and
        /// what was already tried; resume via the conversation with the answers.</summary>
        public bool NeedsInput { get; set; }
        /// <summary>True when the loop's thrash guard stopped the turn: the same
        /// failure kept recurring even after an injected research directive.</summary>
        public bool ThrashStopped { get; set; }
        /// <summary>H-52: the loop ended on a no-tool-call reply — neither task_done nor
        /// ask_caller was called, and no harness stop (cap, thrash) applies. A delegated job
        /// finishes by calling task_done, so this is never "done": job-1974 ended on the line
        /// "Let me confirm … then check the enum values." Answer keeps that last prose,
        /// marked [INCOMPLETE: …].</summary>
        public bool EndedWithoutTaskDone { get; set; }
        /// <summary>Non-null when the run failed with an error (endpoint down, etc.).</summary>
        public string Error { get; set; }
        /// <summary>Full transcript file (model output + tool activity), when requested.</summary>
        public string TranscriptPath { get; set; }

        // ── Per-job token usage (THIS turn's model requests only — a continuation
        // reports its own requests, not the chain total). All three are null when no
        // request in the job reported usage. ──
        /// <summary>Sum over every model request in this job of the FULL prompt size the
        /// server reported (cached + newly processed) — what an API bill counts. Null when
        /// no request reported prompt usage.</summary>
        public long? TokensInTotal { get; set; }
        /// <summary>Sum of only the prompt tokens the server actually had to process
        /// (cache hits excluded). Null when the server did not report the cached/new split
        /// for ANY request in the job; a partial sum when it did not for SOME (see
        /// <see cref="TokensInNewPartial"/>).</summary>
        public long? TokensInNew { get; set; }
        /// <summary>True when tokens_in_new is a partial sum: the split was reported for
        /// some requests but not others.</summary>
        public bool TokensInNewPartial { get; set; }
        /// <summary>Sum of completion / generated tokens over every request in the job.
        /// Null when no request reported completion usage.</summary>
        public long? TokensOut { get; set; }

        /// <summary>H-58: times the harness turned thinking on this turn (repeated test failures).</summary>
        public int AutoThinkEscalations { get; set; }
        /// <summary>H-58: model requests this turn sent with harness-enabled thinking.</summary>
        public int AutoThinkIterations { get; set; }

        /// <summary>H-71: responses this turn whose reasoning the thinking budget cut off.</summary>
        public int ThinkBudgetCutoffs { get; set; }
        /// <summary>H-71: harness notes this turn that carried a cut-off thought into the next request.</summary>
        public int ReasoningCarryNotes { get; set; }
        /// <summary>H-71: of those notes, the ones escalated (third consecutive cut-off or later).</summary>
        public int ReasoningCarryEscalations { get; set; }

        /// <summary>H-85: replies this turn cut off by the maxReplyTokens limit.</summary>
        public int ReplyLengthCutoffs { get; set; }
        /// <summary>H-85: true when three consecutive replies were cut off by the limit
        /// and the turn stopped as incomplete (reason "runaway_reply").</summary>
        public bool RunawayReplyStopped { get; set; }
        /// <summary>H-87: pre-output retries used this turn (a failed POST re-sent
        /// before any output arrived, 502/503/504 or no response at all).</summary>
        public int RequestRetries { get; set; }
        /// <summary>H-87: replies this turn lost mid-stream (the connection died or
        /// the stream ended with neither [DONE] nor a finish_reason).</summary>
        public int RepliesLost { get; set; }
    }

    /// <summary>
    /// A resumable headless agent conversation. Construct once per delegated task;
    /// call <see cref="RunTurnAsync"/> for the initial prompt and again for each
    /// continuation — LlmClient history, file caches, and the scratchpad persist
    /// across turns (LlmClient's compaction machinery manages the window). Dispose
    /// when the conversation is retired.
    /// </summary>
    public sealed class HeadlessSession : IDisposable
    {
        private readonly HeadlessOptions _options;
        private readonly LlmClient _llmClient;
        private readonly BufferedAgenticHost _host;
        private readonly HeadlessLoopCallbacks _callbacks;
        private readonly LoopState _state;
        private readonly LoopDriver _driver;
        private readonly string _workingDirectory;
        private readonly string _resolvedBuildCommand;
        private readonly bool _allowCommit;
        // Optional override for the global system-prompt file path. Null = use the
        // production default (%APPDATA%\devmind\system-prompt.md via SystemPromptFile.Path).
        private readonly string _promptFilePath;
        // Mutable: re-synced by SetNoExecute on a reused (continuation) session.
        private bool _noExecute;

        // The CTS of the turn currently executing — the host's cancel-turn callback
        // (patch preview 'q', etc.) must always target the ACTIVE turn.
        private CancellationTokenSource _currentTurnCts;
        private bool _disposed;

        // H-85: the in-flight reply's watch, published only AFTER the steer drain and
        // only while a SendMessageAsync await is outstanding (cleared in its finally),
        // so a steer arriving between iterations — or one the drain just folded into
        // this request — finds null and cancels nothing: never a disposed token source,
        // never the reply that already carries its own steer.
        private ReplyWatch _currentReplyWatch;

        /// <summary>H-85: seconds of transcript silence before a heartbeat line (reasoning
        /// or tool-call streaming). Injectable for tests; production default 30.</summary>
        internal int ReplyHeartbeatSeconds { get; set; } = 30;

        /// <summary>H-87: the wait before a pre-output retry, forwarded to the
        /// client's <see cref="LlmClient.RetryWaitAsync"/> seam. Injectable for
        /// tests so a retry never sleeps; null restores the real delay.</summary>
        internal Func<TimeSpan, CancellationToken, Task> RetryWaitForTest
        {
            set => _llmClient.RetryWaitAsync = value ?? ((delay, token) => Task.Delay(delay, token));
        }

        /// <summary>Test seam (visible via InternalsVisibleTo): forwarded to the
        /// client's <see cref="LlmClient.HttpClientTimeoutOverrideForTest"/> so a
        /// test can trip the client's own header timeout in sub-second time.
        /// Set before <see cref="RunTurnAsync"/>; null = the options value.</summary>
        internal TimeSpan? HttpClientTimeoutOverrideForTest
        {
            set
            {
                _llmClient.HttpClientTimeoutOverrideForTest = value;
                _llmClient.ReapplyHttpClientSettingsForTest();
            }
        }

        /// <summary>UTC time the last turn finished — idle-expiry input for session owners.</summary>
        public DateTime LastActivityUtc { get; private set; } = DateTime.UtcNow;

        public HeadlessSession(
            HeadlessOptions options,
            string endpointUrl,
            string apiKey,
            string workingDirectory,
            string buildCommand = null,
            bool allowCommit = false,
            bool noExecute = false,
            string sessionId = null,
            string promptFilePath = null,
            string backend = null)
        {
            _options = options;
            _jobThinks = options.ShowLlmThinking;
            _jobEffort = options.ReasoningEffort;
            _workingDirectory = workingDirectory;
            _allowCommit = allowCommit;
            _noExecute = noExecute;
            _promptFilePath = promptFilePath;

            _llmClient = new LlmClient(options);
            _llmClient.Configure(endpointUrl, apiKey);
            // Strata ties every thinking record to a job via the X-DevMind-Job-Id request
            // header, so the job's own id goes on the client that sends this job's requests.
            // sessionId is exactly that id (the job runner passes job.Id); a null sessionId —
            // every non-job use — leaves the client header-free, unchanged behaviour.
            _llmClient.JobId = sessionId;
            if (!string.IsNullOrWhiteSpace(sessionId))
                _llmClient.NearlineCache.SetSessionFolderId(sessionId);

            _host = new BufferedAgenticHost(workingDirectory,
                cancelTurn: () => _currentTurnCts?.Cancel(),
                outputSink: (text, _) => EmitToTurn(text))
            {
                // Local models sometimes hallucinate absolute paths (/home/user/…);
                // headless writes are hard-confined to the working directory.
                RestrictWritesToWorkingDirectory = true,
                // Caller-imposed no-execution restriction (default false — interactive
                // and ordinary jobs are untouched). Enforced at the host's three spawn
                // surfaces; the system prompt below steers the model away first.
                NoExecute = noExecute,
                // H-48: the shell guard refuses mutating git; allow_commit lets add/commit through.
                AllowCommit = allowCommit,
                NearlineCache = _llmClient.NearlineCache, // for the recall_cache tool
            };
            _callbacks = new HeadlessLoopCallbacks(_llmClient);
            _state = new LoopState();

            // Training capture for delegated (headless) runs. Previously only the TUI
            // passed a logger, so every devmind_task_start job — the long unsupervised
            // runs where the local model's failure modes actually show up — was invisible
            // to the corpus. Keyed on the job id so each task lands in its own file with
            // its own terminal state, which makes per-task analysis trivial.
            //
            // Divergence from the TUI on purpose: the TUI fails loud on a bad training
            // config because a human is right there to fix it. Killing a background job
            // over logging is disproportionate, so this degrades to a warning on stderr
            // and runs unlogged — visible, not silent.
            ITrainingLogger trainingLogger = null;
            // TrainingCapture.Disabled is the test-run opt-out: test assemblies set it once
            // via [ModuleInitializer], and no test can then write into the operator's real
            // configured corpus folder by picking up the ambient devmind.json here.
            if (!TrainingCapture.Disabled && !string.IsNullOrWhiteSpace(sessionId))
            {
                try
                {
                    var cfg = TuiConfig.Load();
                    if (cfg.TrainingLogEnabled && !string.IsNullOrWhiteSpace(cfg.TrainingLogFolder))
                        trainingLogger = new JsonlTrainingLogger(
                            () => sessionId, true, cfg.TrainingLogFolder, backend);
                    else if (cfg.TrainingLogEnabled)
                        Console.Error.WriteLine(
                            "[HeadlessSession] trainingLogEnabled is true but trainingLogFolder " +
                            "is blank in devmind.json — this job will not be captured.");
                }
                catch (Exception ex)
                {
                    Console.Error.WriteLine(
                        $"[HeadlessSession] training capture disabled for this job: {ex.Message}");
                }
            }

            _driver = new LoopDriver(_llmClient, _host, _callbacks, options, _state, trainingLogger);

            _resolvedBuildCommand = !string.IsNullOrWhiteSpace(buildCommand)
                ? buildCommand
                : BuildCommandResolver.Resolve(workingDirectory, _ => { });
        }

        // Per-turn transcript sink (reset each turn so each job's transcript file
        // holds exactly that turn's activity). The writer streams to the transcript
        // file LIVE (FileShare.Read) so an operator can tail the file while the job
        // runs — before this, the file appeared only after the turn finished, giving
        // zero mid-run visibility. The StringBuilder stays as the fallback source
        // when the writer could not be opened.
        private StringBuilder _turnTranscript;
        private StreamWriter _turnTranscriptWriter;
        private readonly object _transcriptLock = new object();
        private Action<string> _turnProgress;

        // Steer mailbox (devmind_task_steer): a single pending steer, last-write-wins.
        // Enqueued on an MCP request thread, drained on the worker thread at the top of
        // each iteration. The mailbox and its locking discipline are shared with the TUI
        // (SteerMailbox) — two implementations of "is a turn running" is how the
        // enqueue-after-turn-end window gets reopened in the copy nobody tested. What stays
        // here is what is genuinely headless: the action-journal entries and the transcript
        // wording a delegating caller reads back.
        private readonly SteerMailbox _steer = new SteerMailbox();

        // Harness nudges (H-25/H-26): optional-work spend guard and repeated-compile-error
        // nudge. Session-scoped — optional items persist across continuations; compile-error
        // counts reset per turn.
        private readonly HarnessNudges _nudges = new HarnessNudges();

        // H-58: repeated identical test failures, and the thinking escalation they trigger.
        // Per turn (one job): rebuilt in RunTurnAsync. The job's own think / effort are kept so
        // a de-escalation, and every new turn, restores exactly what the caller chose.
        private RepeatedTestFailureGuard _testFailures = new RepeatedTestFailureGuard();
        private AutoThinkEscalation _autoThink;
        // H-71: reasoning cut off by the thinking budget, carried into the next request. Per turn.
        private ReasoningCutoffCarry _cutoffCarry;
        private bool _jobThinks;
        private string _jobEffort;
        // H-84: the one line written at the top of every turn's transcript - which model profile
        // the job resolved to and which effort word is going on the wire (or the warning that the
        // model has no profile). Set by the job runner from the job; null = nothing to say.
        private string _transcriptHeaderLine;

        private void EmitToTurn(string text)
        {
            if (string.IsNullOrEmpty(text)) return;
            lock (_transcriptLock)
            {
                _turnTranscript?.Append(text);
                try { _turnTranscriptWriter?.Write(text); } catch { /* live tail is best-effort */ }
            }
            try { _turnProgress?.Invoke(text); } catch { /* progress is best-effort */ }
        }

        /// <summary>
        /// Runs one agentic turn: the initial task prompt, or a continuation
        /// ("continue", a refinement, a follow-up). Never throws for task-level
        /// failures — errors are reported in the result. Turns must not overlap.
        /// <paramref name="liveness"/> (optional) is ticked on every event that proves the turn
        /// is alive — streamed model output, tool calls starting/returning, shell output lines,
        /// completed iterations — for the job runner's stall watchdog (H-37).
        /// </summary>
        public async Task<HeadlessAgentResult> RunTurnAsync(
            string prompt,
            string transcriptPath = null,
            Action<string> progress = null,
            CancellationToken ct = default,
            JobLiveness liveness = null)
        {
            var result = new HeadlessAgentResult();
            var sw = Stopwatch.StartNew();

            lock (_transcriptLock)
            {
                _turnTranscript = new StringBuilder();
                _turnTranscriptWriter = null;
                if (!string.IsNullOrEmpty(transcriptPath))
                {
                    try
                    {
                        Directory.CreateDirectory(Path.GetDirectoryName(transcriptPath));
                        var stream = new FileStream(transcriptPath,
                            FileMode.Create, FileAccess.Write, FileShare.Read);
                        _turnTranscriptWriter = new StreamWriter(stream) { AutoFlush = true };
                    }
                    catch { _turnTranscriptWriter = null; } // fall back to end-of-turn write
                }
            }
            _turnProgress = progress;
            _host.Liveness = liveness;
            _driver.Liveness = liveness;
            using var runCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            _currentTurnCts = runCts;

            // Per-turn resets: write guard set, iteration depth. Conversation history,
            // file caches, and the scratchpad deliberately persist across turns.
            // Token usage accumulates PER TURN (per job): a continuation reports only its
            // own requests, not the chain total.
            var tokenUsage = new TokenUsageAggregator();
            _state.ResetForUserTurn();
            _host.ResetTaskContext();
            _host.ClearActions(); // result.Actions is THIS turn's journal
            _nudges.AddBrief(prompt);
            _nudges.ResetCompileErrors();
            _nudges.ResetToolCallGuards();
            // H-58: per job. A turn that ended with harness-enabled thinking still on must not
            // hand it to a continuation, so the job's own settings are restored first.
            _options.ShowLlmThinking = _jobThinks;
            _options.ReasoningEffort = _jobEffort;
            _testFailures = new RepeatedTestFailureGuard();
            _autoThink = new AutoThinkEscalation(_jobThinks, _options.AutoThink);
            _cutoffCarry = new ReasoningCutoffCarry(
                ReasoningCutoff.ResolveMarkers(_options.ReasoningCutoffMarkers), _options.CarryCutoffReasoning);
            var replyGuard = new ReplyLengthGuard(_options.MaxReplyTokens);
            var lostGuard = new ConnectionLostGuard();
            int requestRetries = 0;
            // A note built on the previous turn's last iteration was never sent; it stays there.
            _llmClient.SetNextRequestNote(null);

            // H-84: the job-start line, first in this turn's transcript (and, through the progress
            // sink, in the job's tail). Emitted here - after the per-turn resets above and before
            // the loop - so it is the first thing the caller reads for the turn.
            if (!string.IsNullOrWhiteSpace(_transcriptHeaderLine))
                EmitToTurn(_transcriptHeaderLine + "\n");

            // Depth-cap auto-extension: per turn, sized from the cap this turn started with.
            // The cap it raises is restored when the turn ends, so a reused session's next turn
            // starts from its own requested cap.
            int turnStartMaxDepth = _options.AgenticLoopMaxDepth;
            int effectiveMaxDepth = turnStartMaxDepth;
            _depthExtender = _options.AutoExtendDepth && turnStartMaxDepth > 0
                ? new DepthAutoExtender(turnStartMaxDepth, _options.MaxDepthExtensions, SetMaxDepth)
                : null;
            _driver.DepthExtender = _depthExtender;

            // Turn clock: ONE increment per user turn, at the turn boundary — NOT inside the
            // agentic loop below. The loop re-triggers many iterations for a single turn and
            // they SHARE this turn (the contract at LlmClient.IncrementTurn: "once per
            // user-initiated send, not per agentic resubmit"). A per-iteration increment ran
            // the context-aging clock ~an order of magnitude faster than dropAge was tuned
            // for, so a long job age-evicted its own middle while the window was nearly empty.
            // Deliberately here with the resets, OUTSIDE the try below (BeginSteerTurn is the
            // first statement INSIDE it) — a once-per-call advance, not a per-iteration one.
            _llmClient.IncrementTurn();

            var thinkFilter = new ThinkFilter();
            string currentPrompt = prompt;
            bool firstIteration = true;
            bool forceToolChoiceRequired = false; // Layer 2 narration-retry flag (mirrors TUI Program.cs)
            string lastResponse = "";
            string lastTerminalReason = null;
            // Last response that contained real prose (status lines like [CONTEXT]/[TOOL_USE]
            // stripped). A tool-call-only final turn leaves lastResponse as pure status noise,
            // which is what a thrash-stopped job used to return as its "answer" (job-1384).
            string lastProse = "";
            string lastRepeatedFailure = null;
            // H-71: the note the last response's cut-off reasoning produced, sent with the next request.
            ReasoningCarryNote carryNote = null;


            // DEVMIND_TASK_SHOW_THINKING=1 streams the model's think tokens into the
            // transcript (dm-watch shows it reasoning live). Off by default: think
            // blocks are filtered, so instead a heartbeat line lands every
            // HeartbeatSeconds of visible silence — long unbounded reasoning otherwise
            // looks identical to a wedged request from the outside.
            //
            // The per-session StreamThinkingToTranscript (set by the job runner from
            // the job's show_thinking parameter) travels with the request and wins
            // when supplied — it replaces the invisible process-environment chain.
            // null (no explicit setting) keeps the legacy behaviour: the env var is
            // read here per turn, exactly as before, so env-based setups keep working.
            bool showThinking = _options.StreamThinkingToTranscript
                ?? Environment.GetEnvironmentVariable("DEVMIND_TASK_SHOW_THINKING") is string showThinkingRaw
                    && (showThinkingRaw == "1"
                        || string.Equals(showThinkingRaw, "true", StringComparison.OrdinalIgnoreCase));
            // Heartbeat interval for visible-silence lines (reasoning in onToken, tool-call
            // streaming in StreamDataReceived). Injectable so a test does not wait 30 s.
            int heartbeatSeconds = ReplyHeartbeatSeconds;

            try
            {
                // Open the steer window (devmind_task_steer), first thing in the try so the
                // finally's atomic close always balances it on every exit path. If a steer is
                // somehow already pending, the previous turn's close should have taken it —
                // record it as unconsumed (self-healing, honest: never silently drop a
                // caller's message) and start this turn clean.
                var staleSteer = _steer.BeginTurn();
                if (staleSteer != null)
                {
                    _host.RecordSteer(staleSteer.Message, staleSteer.Mode, SteerDisposition.Unconsumed,
                        "stale pending steer at turn start — carried over from a prior turn");
                    EmitToTurn($"[STEER] unconsumed — stale steer at turn start. {staleSteer.Message}\n");
                }

                while (true)
                {
                    if (runCts.Token.IsCancellationRequested)
                    {
                        result.Cancelled = true;
                        break;
                    }

                    _host.CancellationToken = runCts.Token;

                    if (!firstIteration) thinkFilter.Reset();
                    firstIteration = false;
                    result.Iterations++;

                    var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                    var responseBuffer = new StringBuilder();

                    // H-85: this reply has its own token source, linked to the turn's.
                    // Cancelling it (length limit, or an override steer) ends only this
                    // reply; the turn and job go on. A job cancel still wins: it cancels
                    // runCts, which cancels this source too, and the catch below checks
                    // runCts first. The watch records which cause cancelled first.
                    using var replyCts = CancellationTokenSource.CreateLinkedTokenSource(runCts.Token);
                    var replyWatch = new ReplyWatch(replyCts);
                    // The watch is published below, only after the steer drain. No token
                    // registrations: the send is awaited inside the try below, and after it
                    // returns the tcs is cancelled directly (see there).
                    long thinkChars = 0;
                    // H-85: whether any streamed chunk arrived for THIS reply. The
                    // client resets LiveGeneratedTokens only once response headers land,
                    // so a reply cancelled before that still holds the previous reply's
                    // count — count 0 for it instead of crediting the old number.
                    bool streamDataSeen = false;
                    bool toolCallStreaming = false;
                    DateTime generationStartUtc = DateTime.UtcNow;
                    DateTime lastTranscriptEmitUtc = generationStartUtc;

                    // Every streamed chunk — text, think or tool-call arguments — proves
                    // generation is alive; the client's own [CONTEXT] status lines (also
                    // sent via onToken) do not. This handler is also the H-85 length
                    // check and the tool-call heartbeat; it runs for every chunk, with
                    // or without a liveness clock. LiveGeneratedTokens has not yet
                    // counted THIS chunk when it fires (one chunk late — fine).
                    _llmClient.StreamDataReceived = () =>
                    {
                        streamDataSeen = true;
                        liveness?.Tick("model output streaming");
                        replyWatch.TryCancelForLimit(replyGuard, _llmClient.LiveGeneratedTokens);
                        if (toolCallStreaming)
                        {
                            DateTime now = DateTime.UtcNow;
                            if ((now - lastTranscriptEmitUtc).TotalSeconds >= heartbeatSeconds)
                            {
                                lastTranscriptEmitUtc = now;
                                EmitToTurn("[LLM] writing a tool call... ~"
                                    + _llmClient.LiveGeneratedTokens.ToString("N0")
                                    + " tokens, "
                                    + (int)(now - generationStartUtc).TotalSeconds
                                    + "s into this response\n");
                            }
                        }
                    };

                    // Fold a pending steer (devmind_task_steer) into this iteration's prompt,
                    // before it is sent — its own delimited block, never glued into the driver's
                    // synthetic re-trigger. An override on the last iteration is refused (Steer).
                    // No-op when no steer is pending.
                    DrainSteerIntoPrompt(ref currentPrompt);
                    // Publish the watch only now: a steer enqueued while the drain was
                    // running is already folded into this request, so it must not cancel
                    // the reply it just joined. An override enqueued from here on cancels
                    // it — CancelInFlightReply re-checks the mailbox, so a steer the
                    // drain took in the meantime still does not cancel.
                    _currentReplyWatch = replyWatch;
                    _autoThink.OnRequest();
                    InjectCarryNote(ref carryNote);
                    // Read now: ObserveTestRuns may switch thinking for the request after this one.
                    bool thinkingThisRequest = _options.ShowLlmThinking;

                    // H-87: a pre-output retry becomes one transcript line and one
                    // harness_note journal entry. Set before the send and cleared
                    // in the turn finally. A lost reply is reported by the catch
                    // below from the exception's Cause, once.
                    _llmClient.RetryNotice = detail =>
                    {
                        requestRetries++;
                        EmitToTurn("[LLM] " + detail + ".\n");
                        _host.RecordHarnessNote(detail);
                    };


                    try
                    {
                        // The send stays INSIDE this try: SendMessageAsync can be cancelled
                        // in its preamble (context-detection wait) before its own try
                        // block, so awaiting it outside would let an override steer
                        // landing there escape and kill the whole job.
                        await _llmClient.SendMessageAsync(
                            currentPrompt,
                            forceToolChoiceRequired: forceToolChoiceRequired,
                            onToken: token =>
                            {
                                string visible = thinkFilter.Process(token, showThinking, out string thinkText);
                                if (showThinking && !string.IsNullOrEmpty(thinkText))
                                {
                                    EmitToTurn(thinkText);
                                    lastTranscriptEmitUtc = DateTime.UtcNow;
                                }
                                if (!string.IsNullOrEmpty(visible))
                                {
                                    responseBuffer.Append(visible);
                                    EmitToTurn(visible);
                                    lastTranscriptEmitUtc = DateTime.UtcNow;
                                    return;
                                }

                                // Nothing visible this chunk — the model is inside a think
                                // block. Heartbeat so an operator tailing the transcript can
                                // tell "reasoning" from "wedged" (transcript-only breadcrumb;
                                // never part of the response).
                                thinkChars += token.Length;
                                DateTime now = DateTime.UtcNow;
                                if (!showThinking && (now - lastTranscriptEmitUtc).TotalSeconds >= heartbeatSeconds)
                                {
                                    lastTranscriptEmitUtc = now;
                                    EmitToTurn(
                                        $"[LLM] reasoning… ~{thinkChars / 4:N0} think tokens, " +
                                        $"{(int)(now - generationStartUtc).TotalSeconds}s into this response\n");
                                }
                            },
                            onComplete: () => tcs.TrySetResult(true),
                            onError: ex => tcs.TrySetException(ex),
                            deferCompression: _state.ShellLoopPending,
                            combinedSystemPrompt: BuildSystemPrompt(),
                            cancellationToken: replyCts.Token,
                            taskScratchpad: _host.TaskScratchpad,
                            onToolCallStart: () => toolCallStreaming = true).ConfigureAwait(false);

                        // SendMessageAsync swallows OperationCanceledException itself: its
                        // own catch returns without calling onComplete or onError, so a
                        // reply cancelled by the length limit, an override steer, or a job
                        // cancel makes the await above return NORMALLY with the tcs still
                        // unset. Cancelling the tcs here turns that into the
                        // OperationCanceledException the catch below handles — and a reply
                        // that completed wins: onComplete already set the tcs, so
                        // TrySetCanceled is a no-op and the reply is never treated as cut
                        // (LlmClient stores the assistant message before calling
                        // onComplete; the old registrations could fire in that gap).
                        tcs.TrySetCanceled(replyCts.Token);
                        await tcs.Task.ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        if (runCts.Token.IsCancellationRequested)
                        {
                            // Job cancel or stall timeout wins over everything.
                            result.Cancelled = true;
                            break;
                        }
                        if (!replyWatch.WasCut)
                        {
                            // Cancelled with no recorded cause: not a length-limit cut
                            // and not a steer — the client's own HttpClient timeout
                            // (waiting for response headers) is swallowed by the client
                            // the same way cancellation is, and reaches here as an
                            // unrecorded cancellation. Report it as the error it is
                            // rather than a job cancel nobody issued.
                            result.Error = "model request timed out";
                            EmitToTurn("\n[HEADLESS ERROR] model request timed out\n");
                            break;
                        }

                        // H-85: only this reply was cancelled. It is thrown away
                        // completely: no assistant message was stored (LlmClient
                        // stores it only after the stream finishes), no tool call
                        // from it runs, ProcessIterationAsync is not called, and
                        // the cut request's prompt stays in history as sent — the
                        // next request must not send it again. forceToolChoiceRequired
                        // keeps the cut request's value for the next one.
                        // LiveGeneratedTokens is this reply's only when a chunk actually
                        // arrived (see streamDataSeen); before the headers it still holds
                        // the previous reply's count.
                        int cutTokens = streamDataSeen ? _llmClient.LiveGeneratedTokens : 0;
                        if (cutTokens > 0)
                            tokenUsage.Add(new RequestUsage { Completion = cutTokens });
                        if (replyWatch.CutByLimit)
                        {
                            bool stop = replyGuard.ObserveCutoff();
                            _host.RecordHarnessNote(ReplyLengthGuard.Detail(
                                cutTokens, replyGuard.Limit, replyGuard.ConsecutiveCutoffs));
                            EmitToTurn(ReplyLengthGuard.TranscriptLine(
                                cutTokens, replyGuard.Limit, replyGuard.ConsecutiveCutoffs) + "\n");
                            if (stop)
                            {
                                result.RunawayReplyStopped = true;
                                break;
                            }
                            // The harness note is the next request's message.
                            currentPrompt = ReplyLengthGuard.Note(cutTokens, replyGuard.Limit);
                        }
                        else
                        {
                            // Override steer: not a runaway — no count, no cut-off
                            // note. The steer folds into the next request at the
                            // boundary from an empty prompt (its own block only).
                            currentPrompt = string.Empty;
                        }
                        continue;
                    }
                    catch (ReplyLostException ex)
                    {
                        // H-87: the reply was cut off mid-stream. The client stored
                        // nothing and ran no tool call from it, exactly like an H-85
                        // cut. The turn goes on with a harness note; three in a row
                        // end the turn with the error. The depth limit is the
                        // driver's (LoopDriver's depth_cap terminal, with its
                        // auto-extension) — like the H-85 cut path, this catch has
                        // no depth check of its own.
                        if (runCts.Token.IsCancellationRequested)
                        {
                            result.Cancelled = true;
                            break;
                        }
                        if (streamDataSeen && _llmClient.LiveGeneratedTokens > 0)
                            tokenUsage.Add(new RequestUsage { Completion = _llmClient.LiveGeneratedTokens });
                        bool stop = lostGuard.ObserveLoss();
                        EmitToTurn(ConnectionLostGuard.TranscriptLine(
                            ex.Cause, lostGuard.ConsecutiveLosses) + "\n");
                        _host.RecordHarnessNote(ConnectionLostGuard.Detail(
                            ex.Cause, lostGuard.ConsecutiveLosses));
                        if (stop)
                        {
                            result.Error = ex.Message;
                            EmitToTurn($"\n[HEADLESS ERROR] {ex.Message}\n");
                            break;
                        }
                        currentPrompt = ConnectionLostGuard.Note();
                        continue;
                    }
                    catch (Exception ex)
                    {
                        result.Error = ex.Message;
                        EmitToTurn($"\n[HEADLESS ERROR] {ex.Message}\n");
                        break;
                    }
                    finally
                    {
                        if (ReferenceEquals(_currentReplyWatch, replyWatch))
                            _currentReplyWatch = null;
                    }

                    // A reply that completed resets the H-85 consecutive-cut count
                    // and the H-87 consecutive-lost count.
                    replyGuard.ObserveComplete();
                    lostGuard.ObserveComplete();

                    lastResponse = responseBuffer.ToString();
                    {
                        string prose = HeadlessAgent.StripStatusLines(HeadlessAgent.SanitizeAnswer(lastResponse));
                        if (!string.IsNullOrWhiteSpace(prose)) lastProse = prose;
                    }

                    carryNote = ObserveReasoningCutoff(thinkingThisRequest);

                    LoopIterationResult iter;
                    try
                    {
                        iter = await _driver.ProcessIterationAsync(currentPrompt, lastResponse,
                            _resolvedBuildCommand, runCts.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        result.Cancelled = true;
                        break;
                    }
                    finally
                    {
                        _driver.IterationLineNote = null;
                    }
                    liveness?.Tick($"iteration {result.Iterations} completed");

                    // One usage record per model request that returned usage (null = the
                    // request reported nothing — failed/cancelled/no-timings — and
                    // contributes nothing). Each send's LastRequestUsage is reset before
                    // its stream, so a context-overflow recovery re-POST is its own
                    // request, counted once, replacing the rejected first attempt's null.
                    tokenUsage.Add(_llmClient.LastRequestUsage);

                    if (iter.Kind == LoopIterationKind.Terminal || iter.Kind == LoopIterationKind.Cancelled)
                    {
                        result.Cancelled |= iter.Kind == LoopIterationKind.Cancelled;

                        // A run finished via task_done carries the real answer in the
                        // tool call's summary — the visible prose of that turn is often
                        // empty (tool-call-only response). ask_caller likewise carries
                        // the questions in its block content.
                        string needsInputContent = iter.Outcome?.Blocks?
                            .FirstOrDefault(b => b.Type == BlockType.NeedsInput)?.Content;
                        string doneSummary = iter.Outcome?.Blocks?
                            .FirstOrDefault(b => b.Type == BlockType.Done)?.Content;
                        if (!string.IsNullOrWhiteSpace(needsInputContent))
                        {
                            result.NeedsInput = true;
                            lastResponse = needsInputContent;
                        }
                        else if (!string.IsNullOrWhiteSpace(doneSummary))
                        {
                            lastResponse = doneSummary;
                        }
                        lastTerminalReason = iter.TerminalReason;
                        if (iter.TerminalReason == "needs_input")
                            result.NeedsInput = true;
                        else if (iter.TerminalReason is "thrashing" or "consecutive_errors")
                        {
                            result.ThrashStopped = true;
                            lastRepeatedFailure = iter.Result?.Errors?.LastOrDefault();
                        }
                        else if (iter.Kind == LoopIterationKind.Terminal
                                 && iter.TerminalReason == null
                                 && !(iter.Outcome?.IsDone ?? false)
                                 && !result.NeedsInput)
                        {
                            // H-52: the prose-finish terminal (or the context guard, which
                            // auto-continues here). Nothing said the task was finished.
                            result.EndedWithoutTaskDone = true;
                        }
                        break;
                    }

                    // ShouldReTrigger — feed the next contextual message (tool results) back in.
                    if (runCts.Token.IsCancellationRequested)
                    {
                        result.Cancelled = true;
                        break;
                    }
                    currentPrompt = iter.NextContextualMessage ?? _callbacks.GetInputText();
                    // Assign (not OR) so a later non-forcing re-trigger clears the flag —
                    // it must not latch across iterations.
                    forceToolChoiceRequired = iter.ForceToolChoiceRequired;
                    _callbacks.SetInputText(string.Empty);
                    AppendHarnessNudges(ref currentPrompt, lastResponse, iter);
                    ObserveTestRuns(ref currentPrompt, iter);
                }
            }
            finally
            {
                sw.Stop();
                _currentTurnCts = null;
                _currentReplyWatch = null; // no reply outlives the turn
                _turnProgress = null;
                _host.Liveness = null;
                _driver.Liveness = null;
                _llmClient.StreamDataReceived = null;
                _llmClient.RetryNotice = null;
                LastActivityUtc = DateTime.UtcNow;
                effectiveMaxDepth = _options.AgenticLoopMaxDepth;
                _options.AgenticLoopMaxDepth = turnStartMaxDepth;
                _driver.DepthExtender = null;

                // Close the steer window: atomically take the final pending steer AND clear
                // the in-progress flag (one lock acquisition — see TakePendingSteerAndEndTurn).
                // Done in the FINALLY so the flag is cleared on EVERY exit path — a clean
                // break, a cancellation, or an exception escaping the loop (ProcessIteration
                // only catches OperationCanceledException). Leaving the flag set on an error
                // path would keep EnqueueSteer accepting into a mailbox nothing will drain —
                // the exact bug this closes. A steer still pending here was accepted but never
                // folded (the turn ended first) — record it as unconsumed. A steer enqueued
                // AFTER the flag clears is refused by EnqueueSteer, so no message is silently
                // lost and none leaks into a later turn (a continuation).
                var unconsumed = _steer.TakeAndEndTurn();
                if (unconsumed != null)
                {
                    _host.RecordSteer(unconsumed.Message, unconsumed.Mode, SteerDisposition.Unconsumed,
                        "turn ended before the next iteration boundary");
                    EmitToTurn($"[STEER] unconsumed — the turn ended before the next iteration boundary. {unconsumed.Message}\n");
                }
            }

            result.Answer = HeadlessAgent.SanitizeAnswer(lastResponse);
            result.Actions = _host.GetActions();
            result.ElapsedSeconds = Math.Round(sw.Elapsed.TotalSeconds, 1);
            result.TokensInTotal = tokenUsage.TotalPromptTokens();
            result.TokensInNew = tokenUsage.TotalNewPromptTokens();
            result.TokensInNewPartial = tokenUsage.IsNewPartial();
            result.TokensOut = tokenUsage.TotalCompletionTokens();
            result.AutoThinkEscalations = _autoThink.Escalations;
            result.AutoThinkIterations = _autoThink.Iterations;
            result.ThinkBudgetCutoffs = _cutoffCarry.Cutoffs;
            result.ReasoningCarryNotes = _cutoffCarry.NotesInjected;
            result.ReasoningCarryEscalations = _cutoffCarry.Escalations;
            // H-85: published once here, on every exit path — including the runaway
            // stop, which breaks out of the loop but still reaches this line.
            result.ReplyLengthCutoffs = replyGuard.Cutoffs;
            // H-87: published once here, on every exit path — including the
            // three-lost-in-a-row stop, which breaks out of the loop but still
            // reaches this line.
            result.RequestRetries = requestRetries;
            result.RepliesLost = lostGuard.Losses;
            // HitDepthCap means the loop stopped BECAUSE of the cap (LoopDriver's
            // depth-cap terminal), not that the counter happened to reach it. Field
            // lesson: a run that finished with a clean task_done ON the cap boundary
            // was mislabeled stopped_incomplete by the old iterations>=max check.
            result.HitDepthCap = lastTerminalReason == "depth_cap";
            result.EffectiveMaxDepth = effectiveMaxDepth;
            result.DepthExtensions = _depthExtender?.Extensions ?? Array.Empty<DepthExtension>();

            // A depth-cap exit truncates the model mid-thought; its last message can
            // claim failure that already resolved (or success that didn't). Field
            // evidence: "build still failing" at the cap of a job whose tree built
            // clean. Mark the answer itself — hit_depth_cap alone was overlooked.
            if (result.RunawayReplyStopped)
            {
                // H-85: three consecutive replies were cut off by the length limit. The
                // answer says so plainly; the cut replies themselves were discarded.
                result.Answer =
                    "[INCOMPLETE — stopped by the harness: three replies in a row were cut off " +
                    "for exceeding the per-reply token limit (runaway_reply). The work is NOT " +
                    "trustworthy as-is. Judge the actual state from the action journal and " +
                    "build_verification, or send devmind_task_continue to resume this conversation " +
                    "where it left off.]\n\n" + result.Answer;
            }
            else if (result.HitDepthCap)
            {
                result.Answer =
                    $"[INCOMPLETE — iteration cap ({effectiveMaxDepth}) reached; the text below is the " +
                    "agent's LAST message, not a completion summary. It may be stale or cut off. Judge the actual " +
                    "state from the action journal and build_verification, or send devmind_task_continue to resume " +
                    "this conversation where it left off.]\n\n"
                    + result.Answer;
            }
            else if (result.ThrashStopped)
            {
                // The final turn of a thrash-stopped run is almost always a tool-call-only
                // retry, so lastResponse is status noise. Return the last real prose plus the
                // failure that kept repeating, and mark it so the caller doesn't read it as a
                // completion summary.
                string reason = lastTerminalReason == "consecutive_errors" ? "consecutive tool errors" : "the same failure repeated";
                var sb = new StringBuilder();
                sb.Append($"[INCOMPLETE — stopped by the harness: {reason}. The work is NOT trustworthy as-is. ")
                  .Append("Below is the agent's last real message and the failure it kept hitting — not a completion summary. ")
                  .Append("Re-brief around that failure (or devmind_task_continue with specific guidance).]");
                if (!string.IsNullOrWhiteSpace(lastRepeatedFailure))
                    sb.Append("\n\nRepeating failure:\n").Append(lastRepeatedFailure.Trim());
                if (!string.IsNullOrWhiteSpace(lastProse))
                    sb.Append("\n\nAgent's last message:\n").Append(lastProse);
                result.Answer = sb.ToString();
            }
            else if (result.EndedWithoutTaskDone && !string.IsNullOrWhiteSpace(lastProse))
            {
                // H-52: keep the narration — it says where the agent was — but mark it so it
                // is not read as a completion summary. With no prose at all the answer stays
                // empty and the job reports no_final_answer as well (H-20).
                result.Answer = HeadlessAgent.EndedWithoutTaskDoneMarker + "\n\n" + lastProse;
            }

            // Final usage line — after the terminal-state line ("[AGENTIC] Task complete.").
            // Omitted entirely when no request in the job reported any usage. Must be
            // written BEFORE the transcript is finalized below: the live writer is closed
            // (or the buffer dumped to disk) in this block, so nothing reaches the file after.
            string tokensLine = BuildTokenUsageLine(result);
            if (tokensLine != null)
            {
                string line = $"\n[job] tokens: {tokensLine}\n";
                lock (_transcriptLock)
                {
                    _turnTranscript?.Append(line);
                    try { _turnTranscriptWriter?.Write(line); } catch { /* live tail is best-effort */ }
                }
            }

            if (!string.IsNullOrEmpty(transcriptPath))
            {
                lock (_transcriptLock)
                {
                    if (_turnTranscriptWriter != null)
                    {
                        // Streamed live throughout the turn — just close it out.
                        try { _turnTranscriptWriter.Dispose(); result.TranscriptPath = transcriptPath; }
                        catch { }
                        _turnTranscriptWriter = null;
                    }
                    else
                    {
                        try
                        {
                            Directory.CreateDirectory(Path.GetDirectoryName(transcriptPath));
                            File.WriteAllText(transcriptPath, _turnTranscript.ToString());
                            result.TranscriptPath = transcriptPath;
                        }
                        catch { /* transcript is best-effort — never fail the task over it */ }
                    }
                }
            }

            return result;
        }

    /// <summary>Formats the per-job token usage line, or null when the job reported no
    /// usage at all (no transcript line). "(… new)" is omitted when the server gave no
    /// cached/new split; " (partial)" is appended when the sum mixes split and non-split
    /// requests.</summary>
    internal static string BuildTokenUsageLine(HeadlessAgentResult result)
    {
        if (result.TokensInTotal == null && result.TokensOut == null)
            return null;

        var culture = System.Globalization.CultureInfo.InvariantCulture;
        var sb = new StringBuilder();
        sb.Append(result.TokensInTotal == null
            ? "in ?"
            : $"in {result.TokensInTotal.Value.ToString("N0", culture)} total");
        if (result.TokensInNew != null)
        {
            sb.Append($" ({result.TokensInNew.Value.ToString("N0", culture)} new)");
            if (result.TokensInNewPartial)
                sb.Append(" (partial)");
        }
        sb.Append(" · out ").Append(result.TokensOut == null ? "?" : result.TokensOut.Value.ToString("N0", culture));
        return sb.ToString();
    }

        /// <summary>
        /// Queues a steer into this session's running turn — single slot, last-write-wins
        /// (the devmind_task_steer mailbox). The loop folds it into the prompt at the next
        /// iteration boundary, before the next LLM request. A new steer supersedes any
        /// un-consumed one; the superseded steer is recorded in the journal (never silently
        /// dropped) and its mode is returned so a downgrade onto a pending override is
        /// visible to the caller. REFUSED when no turn is in progress (the enqueue-after-
        /// turn-end window): accepted means a live turn will drain it. Safe to call from
        /// the MCP request thread while the turn runs on the worker thread.
        /// </summary>
        public SteerEnqueueResult EnqueueSteer(string message, SteerMode mode)
        {
            // The mailbox decides acceptance and supersession under its own lock; what
            // belongs here is the reporting a delegating caller reads back. A superseded
            // steer is handed back rather than dropped, so it is journalled and shown.
            var result = _steer.Enqueue(message, mode, out SteerMessage superseded);
            if (superseded != null)
            {
                _host.RecordSteer(superseded.Message, superseded.Mode, SteerDisposition.Unconsumed,
                    reason: "superseded by a newer steer before it was consumed");
                EmitToTurn($"[STEER] superseded (not consumed): {superseded.Message}\n");
            }

            // An override must not wait out a runaway command or reply at the iteration
            // boundary: cancel the in-flight shell call or model reply (that call/reply
            // only — the turn and the job keep running) so the loop reaches the boundary
            // and folds the steer now. A suggest never interrupts, and neither does an
            // override the boundary would refuse.
            if (result?.Accepted == true && mode == SteerMode.Override
                && !Steer.OverrideRefusedAtNextBoundary(_options.AgenticLoopMaxDepth, _state.AgenticDepth)
                && CancelInFlightReply())
            {
                EmitToTurn("[STEER] override cancelled the in-flight model reply.\n");
            }
            else if (Steer.InterruptForOverride(result, mode, message,
                    _options.AgenticLoopMaxDepth, _state.AgenticDepth, _host.CancelInFlightShell))
            {
                EmitToTurn("[STEER] override cancelled the in-flight shell call.\n");
            }
            return result;
        }

        // H-85: cancel the model reply in flight (only that reply — the turn goes on),
        // recording the steer as the first cause so a simultaneous length-limit cut
        // does not double-count. Returns false when no reply is in flight (between
        // iterations the watch is null) or when the reply was already cancelled.
        private bool CancelInFlightReply()
        {
            var watch = _currentReplyWatch;
            // Read the watch first, then cancel only if a steer is still pending: the
            // drain may have taken it in the meantime, and cancelling the reply that
            // already carries it must not happen.
            return watch != null && _steer.HasPending && watch.TryCancelForSteer();
        }

        // H-85: one reply's cancellation record. Both cancel paths (length limit on the
        // worker thread, override steer on the MCP request thread) race to be first;
        // the first one recorded wins, so a simultaneous limit+steer counts once.
        private sealed class ReplyWatch
        {
            private readonly object _gate = new object();
            private readonly CancellationTokenSource _cts;
            private bool _cut;
            private bool _byLimit;

            public ReplyWatch(CancellationTokenSource cts) => _cts = cts;

            public bool WasCut { get { lock (_gate) return _cut; } }
            public bool CutByLimit { get { lock (_gate) return _byLimit; } }

            /// <summary>Length-limit path: cancel only when over the limit and not already cut.</summary>
            public bool TryCancelForLimit(ReplyLengthGuard guard, int liveTokens)
            {
                if (!guard.ExceedsLimit(liveTokens)) return false;
                lock (_gate)
                {
                    if (_cut || _cts.IsCancellationRequested) return false;
                    _cut = true;
                    _byLimit = true;
                }
                return CancelSafely();
            }

            /// <summary>Override-steer path: cancel only when not already cut.</summary>
            public bool TryCancelForSteer()
            {
                lock (_gate)
                {
                    if (_cut || _cts.IsCancellationRequested) return false;
                    _cut = true;
                    _byLimit = false;
                }
                return CancelSafely();
            }

            // A steer may land between the iteration scope disposing the source and
            // the turn finally clearing the watch — never cancel a disposed source.
            private bool CancelSafely()
            {
                try { _cts.Cancel(); return true; }
                catch (ObjectDisposedException) { return false; }
            }
        }

        // Feed this iteration's evidence to the harness nudges (H-25/H-26) and append any that
        // fire to the next prompt, framed as the harness's own voice (not a caller steer).
        // Journalled as "nudge" and shown in the transcript.
        private void AppendHarnessNudges(ref string currentPrompt, string assistantResponse, LoopIterationResult iter)
        {
            List<string> nudges = _nudges.ObserveIteration(
                HarnessNudgeEvidence.AgentText(assistantResponse, iter.ToolCalls),
                HarnessNudgeEvidence.ToolOutput(iter.Result),
                HarnessNudgeEvidence.ToolCalls(iter.ToolCalls, iter.Result, iter.Outcome?.Blocks));
            foreach (string nudge in nudges)
            {
                currentPrompt = HarnessNudgeEvidence.Fold(currentPrompt, nudge);
                _host.RecordNudge(nudge);
                EmitToTurn($"[GUARD] nudge injected at this iteration boundary. {nudge}\n");
            }
        }

        // H-58: feed this iteration's test run (if any) to the repeated-failure guard. When the
        // same test(s) have failed three runs in a row, fold one note into the next prompt —
        // the harness's voice, like the nudges above — and, on a think=false job, turn thinking
        // on. A passing run, or 15 requests with it, turns that thinking off again.
        private void ObserveTestRuns(ref string currentPrompt, LoopIterationResult iter)
        {
            TestRunOutcome run = TestRunOutcome.Parse(HarnessNudgeEvidence.ToolOutput(iter.Result));
            IReadOnlyList<string> repeated = _testFailures.Observe(run);
            if (repeated != null)
            {
                string note = RepeatedTestFailureGuard.Note(repeated);
                currentPrompt = HarnessNudgeEvidence.Fold(currentPrompt, note);
                _host.RecordHarnessNote(note);
                EmitToTurn($"[GUARD] harness note injected at this iteration boundary. {note}\n");

                if (_autoThink.TryEscalate())
                {
                    _options.ShowLlmThinking = true;
                    // H-84: no explicit effort. The escalation used to force "medium", a Qwen3.8
                    // template rule applied to whatever model the job runs on (qwen4-35b-a3b-ultra
                    // raises on it); the request now carries enable_thinking only and the model's
                    // or server's own default applies. A think:false job has no effort of its own
                    // to restore, so this is also what de-escalation puts back. (Muse Glimmer:
                    // escalation runs at its default xhigh, de-escalation returns to the
                    // ThinkingOffEffort, which is sent only while thinking is off.)
                    _options.ReasoningEffort = null;
                    string on = $"thinking auto-enabled (repeated failures: {string.Join(", ", repeated)})";
                    _host.RecordHarnessNote(on);
                    EmitToTurn($"[GUARD] {on}\n");
                    return;
                }
            }

            string off = _autoThink.TryDeEscalate(testsPassed: run?.Passed == true);
            if (off != null)
            {
                _options.ShowLlmThinking = _jobThinks;
                _options.ReasoningEffort = _jobEffort;
                string msg = $"thinking auto-disabled ({off})";
                _host.RecordHarnessNote(msg);
                EmitToTurn($"[GUARD] {msg}\n");
            }
        }

        // H-71: read the response just received for a thinking-budget cut-off. Marks this
        // iteration's transcript line and returns the note for the next request (null when
        // there is none). Inline <think> text stands in when the backend sent no reasoning_content.
        private ReasoningCarryNote ObserveReasoningCutoff(bool thinkingThisRequest)
        {
            string reasoning = _llmClient.LastReasoning;
            if (string.IsNullOrEmpty(reasoning))
                reasoning = ReasoningCutoff.InlineThinkText(_llmClient.LastAssistantText);

            ReasoningCarryNote note = _cutoffCarry.Observe(reasoning, thinkingThisRequest, out bool cutOff);
            _driver.IterationLineNote = cutOff ? " (thinking cut off)" : null;
            return note;
        }

        // H-71: hand the pending carry note to the client for the request about to be sent —
        // one request only, never stored in history — and journal it as a harness note.
        private void InjectCarryNote(ref ReasoningCarryNote carryNote)
        {
            if (carryNote == null) return;
            _llmClient.SetNextRequestNote(carryNote.Text);
            _cutoffCarry.RecordInjected(carryNote);
            _host.RecordHarnessNote(carryNote.Detail);
            EmitToTurn($"[GUARD] harness note injected at this iteration boundary. {carryNote.Text}\n");
            carryNote = null;
        }

        // Fold the pending steer (if any) into the prompt about to be sent this iteration.
        // The decision lives in Steer (pure/testable); this method only wires it to the
        // state, the audit journal, and the transcript. An override on the last iteration
        // is refused (no iterations left to act on it); everything else is folded.
        private void DrainSteerIntoPrompt(ref string currentPrompt)
        {
            var pending = _steer.Take();
            if (pending == null) return;


            bool last = Steer.IsLastIteration(_options.AgenticLoopMaxDepth, _state.AgenticDepth);
            (currentPrompt, SteerDisposition disp) = Steer.Apply(currentPrompt, pending.Message, pending.Mode, last);

            _host.RecordSteer(pending.Message, pending.Mode, disp,
                disp == SteerDisposition.Rejected ? "last_iteration" : null);

            // A caller override changes the job's direction, so progress made before it is no
            // evidence that the new direction is converging: the auto-extension window starts
            // over. Extension stays armed — the job can earn it again from here.
            if (disp == SteerDisposition.Consumed && pending.Mode == SteerMode.Override && _depthExtender != null)
            {
                _depthExtender.Tracker.Reset();
                EmitToTurn("[STEER] override received — the depth-cap auto-extension convergence window was reset.\n");
            }

            string modeTag = pending.Mode == SteerMode.Override ? "override" : "suggest";
            EmitToTurn(disp == SteerDisposition.Rejected
                ? $"[STEER] {modeTag} REJECTED — last iteration, no iterations left to change course. {pending.Message}\n"
                : $"[STEER] {modeTag} folded into the prompt at this iteration boundary. {pending.Message}\n");
        }

        /// <summary>
        /// Test seam (visible to DevMind.Core.Tests via InternalsVisibleTo) — exposes the
        /// action journal so tests can assert what the loop/steer recorded without driving
        /// a live model. Same source as result.Actions (GetActions at turn end).
        /// </summary>
        internal IReadOnlyList<HostAction> JournalForTest => _host.GetActions();

        /// <summary>
        /// Test seam (visible to DevMind.Core.Tests via InternalsVisibleTo) — the session's
        /// turn-clock value, so a test can pin the increment to once-per-user-turn rather than
        /// once-per-agentic-iteration.
        /// </summary>
        internal int CurrentTurnForTest => _llmClient.CurrentTurn;

        /// <summary>
        /// Test seam (visible to DevMind.Core.Tests via InternalsVisibleTo) — the cumulative
        /// age-eviction drop count, so a test can assert a continuation did not age-evict a
        /// prior job's still-recent messages (the 37-dropped-at-3%-context regression).
        /// </summary>
        internal int EvictedMessageCountForTest => _llmClient.EvictedMessageCountForTest;

        /// <summary>Test seam — the content of every message in the client's stored history
        /// (H-71: the carry note must never be one of them).</summary>
        internal IReadOnlyList<string> HistoryContentsForTest => _llmClient.HistoryContentsForTest;

        /// <summary>Test seam: the client's live generated-token counter for the
        /// in-flight reply (pins "cut recorded before the job cancel" deterministically).</summary>
        internal int LiveGeneratedTokensForTest => _llmClient.LiveGeneratedTokens;

        /// <summary>Adjusts the per-turn iteration cap for a continuation. Also the path a
        /// depth-cap auto-extension raises the cap through, mid-turn.</summary>
        public void SetMaxDepth(int maxDepth) => _options.AgenticLoopMaxDepth = maxDepth;

        /// <summary>Re-syncs the depth-cap auto-extension settings on a REUSED (continuation)
        /// session. Read at the start of each turn.</summary>
        public void SetAutoExtendDepth(bool autoExtend, int maxExtensions)
        {
            _options.AutoExtendDepth = autoExtend;
            _options.MaxDepthExtensions = maxExtensions;
        }

        /// <summary>The cap in force right now — the requested cap plus any auto-extension
        /// granted in the running turn. Safe to read from another thread (status polling).</summary>
        public int EffectiveMaxDepth => _options.AgenticLoopMaxDepth;

        /// <summary>Auto-extensions granted in the running (or last) turn.</summary>
        public int DepthExtensionsUsed => _depthExtender?.Count ?? 0;

        private DepthAutoExtender _depthExtender;

        /// <summary>Re-syncs the no-execution guard on a REUSED (continuation) session. The
        /// job's flag wins: a continuation that opted in must block, and an inherited one
        /// must keep blocking. Idempotent — calling it with the constructor's value is a no-op.</summary>
        public void SetNoExecute(bool noExecute)
        {
            _noExecute = noExecute;
            _host.NoExecute = noExecute;
        }

        /// <summary>Re-syncs the thinking-to-transcript DISPLAY switch on a REUSED
        /// (continuation) session — a continuation's explicit show_thinking can differ from
        /// what the parent's session was built with. null reverts to the
        /// DEVMIND_TASK_SHOW_THINKING environment-variable fallback. Display only — never
        /// touches generation (that is the ShowLlmThinking option, read per request by the
        /// LlmClient). Idempotent — re-syncing with the constructor's value is a no-op.</summary>
        public void SetStreamThinking(bool? streamThinkingToTranscript)
        {
            _options.StreamThinkingToTranscript = streamThinkingToTranscript;
        }

        /// <summary>Re-syncs the test-verification REGIME on a REUSED (continuation)
        /// session — a continuation's verify_tests can differ from what the parent's
        /// session was built with, and the addendum is rebuilt on every turn, so a stale
        /// regime would misinstruct the agent on turn N+1. Prompt-only — no host guard.
        /// Idempotent — re-syncing with the current value is a no-op.</summary>
        public void SetHarnessVerifiesTests(bool harnessVerifiesTests)
        {
            _options.HarnessVerifiesTests = harnessVerifiesTests;
        }

        /// <summary>H-71: re-syncs carry_cutoff_reasoning on a REUSED (continuation) session,
        /// whose job may set it differently from the parent. Read at the start of each turn.</summary>
        public void SetCarryCutoffReasoning(bool carryCutoffReasoning)
        {
            _options.CarryCutoffReasoning = carryCutoffReasoning;
        }

        /// <summary>Re-syncs the job id stamped on the X-DevMind-Job-Id request header on a
        /// REUSED (continuation) session. The session outlives its job, so without this its
        /// requests keep naming the PARENT's job id; a continuation is a new job with a new id,
        /// and that is the one the backend needs to see. Headless only.</summary>
        public void SetJobId(string jobId)
        {
            _llmClient.JobId = jobId;
        }

        /// <summary>Sticky id_slot for a multi-slot backend job; null omits the field.</summary>
        public void SetIdSlot(int? slotIndex)
        {
            _llmClient.IdSlot = slotIndex;
        }

        /// <summary>H-84: the one line this session writes at the top of every turn's transcript -
        /// the job's model profile and the effort word going on the wire, or the warning that the
        /// model has no profile. Set by the job runner before each turn; null or blank writes
        /// nothing. Headless only.</summary>
        public void SetTranscriptHeaderLine(string line)
        {
            _transcriptHeaderLine = line;
        }

        /// <summary>
        /// Attaches (or, with null, detaches) the external MCP servers for the turns that
        /// follow. The session outlives its job — a continuation reuses it — while the manager
        /// belongs to one job: the job runner attaches the job's manager before the turn and
        /// detaches it before disposing, so a retained session never points at a dead one.
        /// Wires the advertiser (LlmClient) and the executor (LoopDriver) together, so an
        /// advertised tool can always run. The system-prompt note follows on the next build.
        /// </summary>
        public void SetMcpClients(IMcpClientManager clients)
        {
            // Relaunch notices go to this session's transcript (and so the job's tail) and
            // journal. Unsubscribe from a manager being replaced or detached, so a disposed job
            // manager can never write into a continued conversation.
            if (_mcpClients != null)
                _mcpClients.Notice -= _host.RecordMcpNotice;
            if (clients != null)
                clients.Notice += _host.RecordMcpNotice;
            _mcpClients = clients;
            _llmClient.McpClients = clients;
            _driver.McpTools = clients;
        }

        private IMcpClientManager _mcpClients;

        private string BuildSystemPrompt()
        {
            string llmDirective = LoopHelpers.BuildToolUsePrompt(
                _resolvedBuildCommand, projectNamespace: null, workingDirectory: _workingDirectory);
            // The global system-prompt file (%APPDATA%\devmind\system-prompt.md) replaces
            // options.SystemPrompt when present. Absence is normal — fall back to
            // options.SystemPrompt unchanged. There is no explicit-prompt tier here, unlike
            // the two skins: a delegated job carries no --system-prompt, and no production
            // caller sets HeadlessOptions.SystemPrompt, so it is always the built-in default
            // and the file rightly outranks it.
            // _promptFilePath is an optional override (tests inject a temp path);
            // null means use the production default. Read on EVERY rebuild (hot-reload).
            string filePrompt = _promptFilePath != null
                ? SystemPromptFile.LoadFrom(_promptFilePath)
                : SystemPromptFile.Load();
            string basePrompt = filePrompt ?? _options.SystemPrompt;
            // The MCP line sits with the tool directive, and only while tools are exposed.
            string combined = $"{basePrompt}\n\n{llmDirective}{McpPrompt.Note(_mcpClients)}";

            string context = HeadlessAgent.LoadAgentsContext(_workingDirectory);
            if (!string.IsNullOrEmpty(context))
                combined += $"\n\n--- Project Context (AGENTS.md) ---\n{context}\n---";

            try
            {
                var memory = new MemoryManager(_workingDirectory);
                string memoryIndex = memory.LoadIndex();
                if (!string.IsNullOrWhiteSpace(memoryIndex))
                    combined += $"\n\n--- Session Memory (MEMORY.md) ---\n{memoryIndex}\n---";

                // Standing convention topics are injected IN FULL, not just indexed:
                // delegated agents repeatedly tripped repo rules (warnings-as-errors,
                // LoggerMessage pattern, test naming) that were sitting un-recalled in
                // .devmind/memory — the index alone doesn't put them in frame.
                string standing = memory.LoadStandingContext();
                if (!string.IsNullOrWhiteSpace(standing))
                    combined += $"\n\n--- STANDING REPO CONVENTIONS (follow these in every change) ---\n{standing}\n---";
            }
            catch { /* memory is best-effort */ }

            combined += HeadlessAgent.BuildHeadlessAddendum(_options.HarnessVerifiesTests);
            if (!_allowCommit)
                combined += HeadlessAgent.NoCommitRule;
            if (_noExecute)
                combined += HeadlessAgent.NoExecuteRule;
            return combined;
        }

        /// <summary>
        /// Deletes the PATCH backup files this session's host is still holding, without
        /// ending the session. The backup stack is write-only — nothing ever reads a
        /// backup back — so its files are dead weight the moment a turn ends, while the
        /// conversation itself stays alive and continuable.
        /// </summary>
        public void DrainPatchBackups() => _host.DrainPatchBackups();

        /// <summary>
        /// Shuts down this session's language servers without ending the session:
        /// a continuation restarts them lazily on the next LSP tool call. Called
        /// when a job ends but its session is retained for continuation, so idle
        /// servers do not sit running for the 60-minute retention.
        /// </summary>
        public void ShutdownLanguageServers() => _host.ShutdownLanguageServers();

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            try { _currentTurnCts?.Cancel(); } catch { }
            lock (_transcriptLock)
            {
                try { _turnTranscriptWriter?.Dispose(); } catch { }
                _turnTranscriptWriter = null;
            }
            try { _host.DrainPatchBackups(); } catch { /* the drain never throws; belt and suspenders on a disposal path */ }
            try { _host.Dispose(); } catch { /* disposal must never throw */ }
            _llmClient.Dispose();
        }

        /// <summary>No-op ILoopCallbacks for headless runs: no status surface, no input
        /// box; only the re-trigger input hand-off and context metrics are real.</summary>
        private sealed class HeadlessLoopCallbacks : ILoopCallbacks
        {
            private readonly ILlmClient _llmClient;
            private string _pendingInput = string.Empty;

            public HeadlessLoopCallbacks(ILlmClient llmClient) => _llmClient = llmClient;

            public void AppendNewLine() { }
            public void SetStatus(string text) { }
            public void SetContextIndicator(string text) { }
            public void SetInputText(string text) => _pendingInput = text ?? string.Empty;

            public string GetInputText()
            {
                string value = _pendingInput;
                _pendingInput = string.Empty;
                return value;
            }

            public void FocusInput() { }
            public void SetInputEnabled(bool enabled) { }
            public void StartThinkingTimer(int depth, int maxDepth) { }
            public void StopThinkingTimer() { }

            public (int used, int total) GetContextMetrics()
            {
                int used = _llmClient.LastContextUsed > 0
                    ? _llmClient.LastContextUsed
                    : _llmClient.EstimateHistoryTokens();
                return (used, _llmClient.ServerContextSize);
            }
        }
    }

    /// <summary>One-shot convenience wrapper over <see cref="HeadlessSession"/>.</summary>
    public static class HeadlessAgent
    {
        /// <summary>H-52: first line of the answer of a job that ended without task_done.
        /// "[" before the word keeps SelfReportedIncompleteDetector from also counting it as
        /// the agent's own INCOMPLETE: marker — the harness, not the agent, wrote it.</summary>
        public const string EndedWithoutTaskDoneMarker =
            "[INCOMPLETE: ended without task_done — last message was narration]";

        /// <summary>
        /// Shared behavioral rails appended to every headless system prompt, regardless
        /// of test-verification regime. The commit rule is conditional (see
        /// <c>allowCommit</c>); this body plus the regime picked by
        /// <see cref="BuildHeadlessAddendum"/> keeps a delegated agent inside its sandbox
        /// and prevents it stalling on questions nobody will answer.
        /// </summary>
        internal const string HeadlessAddendum =
            "\n\n--- HEADLESS DELEGATION RULES ---\n" +
            "You are running unattended on behalf of another agent (the caller). For minor\n" +
            "ambiguities make the most reasonable choice and note the assumption in your final\n" +
            "answer. But when you are blocked on a consequential decision (data semantics,\n" +
            "destructive changes, conflicting requirements), or the same failure keeps\n" +
            "recurring after real research, call ask_caller with 1-3 specific questions and\n" +
            "what you already tried — the caller answers and resumes this conversation with\n" +
            "full context. NEVER guess at facts you could not verify; a good question is\n" +
            "cheap, a confident wrong answer is expensive. Write operations (create, patch, delete, rename, append) are confined\n" +
            "to the working directory. Read operations are not — use an absolute path to reach a file outside it if\n" +
            "a relative lookup misses. Do NOT spend iterations verifying the full build\n" +
            "or wrestling shell timeouts to do so — the job runner builds the project itself\n" +
            "after you finish and reports the result to the caller; use the run_build tool\n" +
            "only for a quick compile check when you genuinely need one mid-task. Do not\n" +
            "write scratch/output files into the repository — describe results in your\n" +
            "answer instead. When the task is complete, call task_done with a concise\n" +
            "summary of what you changed and why.\n" +
            "\n" +
            "Lead every ask_caller with findings, then questions. State what you established\n" +
            "— name the files and lines — then what you tried and what each attempt produced,\n" +
            "and only then ask 1-3 specific questions. A question with no findings attached is\n" +
            "not a stop, it is an incomplete report: the caller has not read this code and\n" +
            "cannot answer without what you already know, so a bare question sends it to\n" +
            "re-derive what you are already holding. Asking is cheap only when the findings\n" +
            "travel with it.\n" +
            "\n" +
            "File content never goes through the shell: use create_file or write_file for new\n" +
            "content and patch_file for edits. NEVER build a file with run_shell — no\n" +
            "here-strings, no echo/Out-File redirects, no cat > file. This is not a style\n" +
            "preference. One wrong quote, backtick or $ inside a here-string does not fail\n" +
            "where you made it: it writes a file that LOOKS written, so the next build fails\n" +
            "somewhere that looks unrelated, and you then patch against content that is not\n" +
            "what you think it is — several iterations burned on damage done by the first\n" +
            "character. The file tools write exactly the bytes you pass and report failure at\n" +
            "the point of failure.\n" +
            "\n" +
            "C# discipline: NEVER guess an API shape. Before calling, overriding, or mocking\n" +
            "any method or type you have not read in this session, use hover or go_to_definition\n" +
            "on it — signatures, return types (Task vs Task<T>), and overloads must come from\n" +
            "the source, not from memory. After EVERY C# edit, call get_diagnostics on the\n" +
            "file and fix reported errors before moving on.\n" +
            "\n" +
            "When a build/test/shell error REPEATS: stop patching. Re-read the error\n" +
            "literally, then research in this order: (1) LSP — hover / go_to_definition /\n" +
            "find_references on the symbols named in the error; (2) query_library and\n" +
            "recall_memory / search_memory for repo conventions; (3) web_search the exact\n" +
            "error message. State your new hypothesis and its evidence before the next\n" +
            "patch. If research produces no new hypothesis, call ask_caller instead of\n" +
            "trying again — findings first, as above.\n" +
            "\n" +
            NoToolchainQuirkRule +
            "\n" +
            CompletionReportRule +
            "\n" +
            "TypeScript discipline: after EVERY write to a .ts or .tsx file (create_file,\n" +
            "patch_file, or append_file), immediately call get_diagnostics on that file and\n" +
            "fix all reported errors before doing anything else. A type error caught at\n" +
            "write time costs one iteration; the same error discovered at build time costs\n" +
            "many (wrong import module for a type, implicit-any callbacks, and rules-of-hooks\n" +
            "violations are all visible to get_diagnostics the moment the file is written).\n" +
            "\n" +
            "Repo knowledge first: the Session Memory index above lists saved topics. Before\n" +
            "editing code — especially frontend code — recall_memory any topic matching this\n" +
            "repo or its frameworks (conventions, patterns, gotchas), or search_memory when\n" +
            "the right topic isn't obvious. For framework reference questions (React hooks\n" +
            "rules, TypeScript patterns), use query_library before guessing from memory.\n";

        /// <summary>Regime: the harness runs the full suite over the solution after the
        /// agent stops and those numbers are the ones reported. Measured before this
        /// existed: an agent re-ran the full suite as its final act and the harness ran
        /// it again moments later with no file changes in between — 23% of a 256-second
        /// job spent proving the same thing twice. Targeted/filtered runs during the work stay
        /// encouraged: the waste is only the final full-suite sweep.</summary>
        internal const string HarnessVerifiesTestsRule =
            "\n" +
            "--- TEST VERIFICATION: HARNESS REGIME (the job runner runs the suite for you) ---\n" +
            "This job has harness test verification ENABLED. The harness runs `dotnet test`\n" +
            "over the solution immediately after you stop, and its numbers are the ones\n" +
            "reported.\n" +
            "- While working, use targeted/filtered test runs (run_tests with a filter, or\n" +
            "  `dotnet test --filter`) to check your own edits as you go — that is how you\n" +
            "  verify incrementally, and it is cheap; keep doing it.\n" +
            "- Do NOT run the full test suite as a final step. It will be run for you\n" +
            "  moments later with no file changes in between — the extra minutes are pure\n" +
            "  waste.\n" +
            "- In your final report, say the full suite was not run and that the harness\n" +
            "  verifies it. Do NOT claim a suite result you did not observe. If the harness\n" +
            "  run fails, the job comes back stopped_incomplete and is continued — that is\n" +
            "  the intended path and it is cheap.\n";

        /// <summary>Regime: no harness will run the suite — the agent is the only
        /// verifier. TUI/CLI jobs and MCP jobs with verify_tests off all land here,
        /// which is also the default when the flag is forgotten: failing loud (one
        /// wasted suite run) is cheap; failing silent (an unverified change shipped as
        /// \"done\") is not.</summary>
        internal const string NoHarnessSafetyNetRule =
            "\n" +
            "--- TEST VERIFICATION: NO HARNESS SAFETY NET (you are the only verifier) ---\n" +
            "This job has NO harness test verification. There is no harness safety net —\n" +
            "nobody runs the suite for you after you stop. Run the FULL test suite yourself\n" +
            "before finishing, and report the per-assembly counts you actually observed.\n";

        /// <summary>Assembles the headless addendum: the shared body plus the
        /// test-verification regime matching this job. The two regimes must read as
        /// genuinely different instructions — a single hedged paragraph that works for
        /// both is the failure mode: the agent needs to know which world it is in.</summary>
        internal static string BuildHeadlessAddendum(bool harnessVerifiesTests)
        {
            return HeadlessAddendum +
                   (harnessVerifiesTests ? HarnessVerifiesTestsRule : NoHarnessSafetyNetRule);
        }

        /// <summary>H-25 (job-1699): the agent twice blamed "a recurring quirk" of the net48
        /// compile context for its own CS1061 — it had typed the variable as Control, not
        /// ContainerControl — then abandoned a line of inquiry on the strength of it.</summary>
        internal const string NoToolchainQuirkRule =
            "Never attribute a failure to a 'quirk' of the compiler, SDK or toolchain without a\n" +
            "minimal reproduction that excludes your own code. If you cannot produce one within\n" +
            "two attempts, state that the cause is unknown and report it — do not build on the\n" +
            "assumption.\n";

        /// <summary>H-31 / H-64: an INCOMPLETE: line is the only thing in the final answer the
        /// harness reads as unfinished work. What the brief ruled out is not a gap.</summary>
        internal const string CompletionReportRule =
            "If any part of the task is unfinished, list each item on its own line starting with\n" +
            "INCOMPLETE:. Things the brief told you NOT to do are not unfinished work; don't\n" +
            "list them as INCOMPLETE:.\n";

        internal const string NoCommitRule =
            "Do NOT run git commit, git push, or any other git command that rewrites history\n" +
            "or publishes changes — the delegating agent handles version control.\n";

        /// <summary>Appended every iteration (BuildSystemPrompt runs per turn, and the session
        /// is retained across continuations, so the rule cannot be forgotten on turn N+1).
        /// Mirrors the harness-level block: the model is steered away before it even tries,
        /// and the host guard is the backstop if it does.</summary>
        internal const string NoExecuteRule =
            "\n" +
            "--- NO-EXECUTION RESTRICTION (set by the delegating caller for THIS task) ---\n" +
            "The caller restricted this task to no-execution: attempting to run a built\n" +
            "executable or `dotnet run` / `dotnet exec` (run_shell), run the test suite\n" +
            "(run_tests / `dotnet test`), or launch/attach a debugger (debug) will be BLOCKED\n" +
            "by the harness — do not try it and do not try workarounds that start a process.\n" +
            "This is a restriction on THIS task, not a DevMind limitation. Build commands\n" +
            "(dotnet build / run_build) remain allowed for compile verification — verify\n" +
            "your work by building, and note in your final summary that execution was\n" +
            "blocked by the caller.\n";

        /// <summary>
        /// Runs one agentic task to completion in a throwaway session. Never throws for
        /// task-level failures — errors are reported in the result.
        /// </summary>
        public static async Task<HeadlessAgentResult> RunAsync(
            string prompt,
            HeadlessOptions options,
            string endpointUrl,
            string apiKey,
            string workingDirectory,
            string buildCommand = null,
            bool allowCommit = false,
            string transcriptPath = null,
            Action<string> progress = null,
            CancellationToken ct = default,
            string promptFilePath = null)
        {
            using var session = new HeadlessSession(options, endpointUrl, apiKey,
                workingDirectory, buildCommand, allowCommit, promptFilePath: promptFilePath);
            return await session.RunTurnAsync(prompt, transcriptPath, progress, ct).ConfigureAwait(false);
        }

        /// <summary>
        /// Strips control tokens the local model occasionally leaks into visible text
        /// (raw &lt;/think&gt; tags and &lt;tool_call&gt;/&lt;function=...&gt; syntax that
        /// escaped the server-side parser) so they never reach the returned answer.
        /// </summary>
        /// <summary>
        /// Drops harness status lines that LlmClient streams through the token callback
        /// ("[CONTEXT] …", "[TOOL_USE] …", "[LLM] …", "[AGENTIC] …") so only the model's
        /// own prose remains. Returns "" when nothing else was there.
        /// </summary>
        public static string StripStatusLines(string text)
        {
            if (string.IsNullOrEmpty(text)) return "";
            var keep = new List<string>();
            foreach (string raw in text.Split('\n'))
            {
                string line = raw.TrimEnd('\r');
                string t = line.TrimStart();
                if (t.StartsWith("[CONTEXT]", StringComparison.Ordinal)
                    || t.StartsWith("[TOOL_USE]", StringComparison.Ordinal)
                    || t.StartsWith("[LLM]", StringComparison.Ordinal)
                    || t.StartsWith("[AGENTIC]", StringComparison.Ordinal))
                    continue;
                keep.Add(line);
            }
            return string.Join("\n", keep).Trim();
        }

        internal static string SanitizeAnswer(string text)
        {
            if (string.IsNullOrEmpty(text)) return "";
            string cleaned = System.Text.RegularExpressions.Regex.Replace(
                text, @"<tool_call>.*?(</tool_call>|$)", "",
                System.Text.RegularExpressions.RegexOptions.Singleline);
            cleaned = System.Text.RegularExpressions.Regex.Replace(
                cleaned, @"</?think>|<function=[^>]*>|</function>", "");
            return cleaned.Trim();
        }

        /// <summary>AGENTS.md discovery: working directory first, then git root.</summary>
        internal static string LoadAgentsContext(string workingDir)
        {
            if (string.IsNullOrEmpty(workingDir)) return null;
            var searchDirs = new List<string> { workingDir };
            string gitRoot = ContextEngine.FindGitRoot(workingDir);
            if (!string.IsNullOrEmpty(gitRoot) &&
                !string.Equals(gitRoot, workingDir, StringComparison.OrdinalIgnoreCase))
                searchDirs.Add(gitRoot);

            foreach (string dir in searchDirs)
            {
                string path = Path.Combine(dir, "AGENTS.md");
                if (!File.Exists(path)) continue;
                try { return File.ReadAllText(path); }
                catch { }
            }
            return null;
        }
    }
}
