// File: LlmClient.cs  v7.36
// Copyright (c) iOnline Consulting LLC. All rights reserved.

using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace DevMind
{
    /// <summary>
    /// Tracks token budget allocation across named buckets for a single LLM context window.
    /// Buckets are percentages of loaded_context_length and are tuned via the const fields.
    /// ResponseHeadroom is a hard reservation — history must never consume it.
    /// </summary>
    internal class ContextBudget
    {
        // Bucket percentages of loaded_context_length — easy to tune.
        public const double SystemPromptPct     = 0.25;
        public const double ResponseHeadroomPct = 0.15;
        public const double ProtectedTurnsPct   = 0.15;
        public const double WorkingHistoryPct   = 0.45;

        /// <summary>Maximum context window size in tokens.</summary>
        public int TotalLimit           { get; }
        /// <summary>Token budget allocated for the system prompt.</summary>
        /// <returns>System prompt token limit.</returns>
        public int SystemPromptLimit    => (int)(TotalLimit * SystemPromptPct);
        /// <summary>Token budget reserved for LLM response generation.</summary>
        /// <returns>Response headroom token limit.</returns>
        public int ResponseHeadroomLimit=> (int)(TotalLimit * ResponseHeadroomPct);
        /// <summary>Token budget for protected conversation turns.</summary>
        /// <returns>Protected turns token limit.</returns>
        public int ProtectedTurnsLimit  => (int)(TotalLimit * ProtectedTurnsPct);
        /// <summary>Token budget for working conversation history.</summary>
        /// <returns>Working history token limit.</returns>
        public int WorkingHistoryLimit  => (int)(TotalLimit * WorkingHistoryPct);


        // Hard ceiling for all history combined (system + turns + current).
        // History MUST NOT exceed this — the remainder is reserved for response generation.
        public int HistoryHardLimit     => TotalLimit - ResponseHeadroomLimit;

        // Current usage per bucket — populated by Assess().
        public int SystemPromptUsed    { get; private set; }
        public int WorkingHistoryUsed  { get; private set; }
        public int ProtectedTurnsUsed  { get; private set; }

        // Soft trigger: working history is 80% full → squeeze encouraged but not forced.
        public bool IsWorkingHistoryOverSoft => WorkingHistoryUsed > (int)(WorkingHistoryLimit * 0.80);
        // Hard trigger: working history is 95% full → squeeze required.
        public bool IsWorkingHistoryOverHard => WorkingHistoryUsed > (int)(WorkingHistoryLimit * 0.95);

        public ContextBudget(int totalContextLength)
        {
            TotalLimit = totalContextLength > 0 ? totalContextLength : 13372;
        }

        /// <summary>
        /// Measures token usage per bucket from the current conversation history.
        /// Layout: [0]=system, [1..lastIndex-ProtectedPairs*2-1]=working history,
        ///         [lastIndex-ProtectedPairs*2..lastIndex-1]=protected turns, [lastIndex]=current user.
        /// "Protected turns" = last 2 prior user/assistant pairs before current message.
        /// "Working history" = everything between system and protected turns.
        /// Current user message tokens are NOT counted here (tracked separately via EstimateTokens).
        /// </summary>
        internal void Assess(List<ChatMessage> history, Func<string, int> estimateTokens)
        {
            SystemPromptUsed   = 0;
            WorkingHistoryUsed = 0;
            ProtectedTurnsUsed = 0;

            if (history == null || history.Count == 0) return;

            // [0] = system prompt
            SystemPromptUsed = estimateTokens(history[0].Content);

            int lastIndex = history.Count - 1; // current (pending) user message
            // Prior complete pairs: indices [1..lastIndex-1], in pairs of user+assistant.
            // We protect the last 2 pairs = 4 messages at indices [lastIndex-4..lastIndex-1].
            const int ProtectedPairs = 2;
            int protectedMessages = ProtectedPairs * 2;
            int protectedStart = lastIndex - protectedMessages; // first protected message index

            for (int i = 1; i < lastIndex; i++)
            {
                int tokens = estimateTokens(history[i].Content);
                if (i >= protectedStart)
                    ProtectedTurnsUsed += tokens;
                else
                    WorkingHistoryUsed += tokens;
            }
        }
    }

    /// <summary>
    /// HTTP client for communicating with OpenAI-compatible /v1/chat/completions endpoints
    /// using Server-Sent Events (SSE) for streaming responses.
    /// </summary>
    public sealed class LlmClient : ILlmClient, IDisposable
    {
        private readonly ILlmOptions _options;
        private HttpClient _httpClient;
        private readonly List<ChatMessage> _conversationHistory;
        private readonly List<string> _pendingDebugLog = new List<string>();
        // Last resort: an ILlmOptions implementation that supplies a blank prompt. The
        // three shipped Options classes all default to the same constant, so in practice
        // this is reached only by a custom implementation - it must not hold its own copy.
        private const string DefaultSystemPrompt = DefaultPrompts.System;
        private readonly FileContentCache _fileCache = new FileContentCache();

        /// <summary>
        /// Nearline RAM cache for content trimmed by MicroCompactToolResults.
        /// Allows instant recall of trimmed tool results and READ blocks.
        /// </summary>
        public NearlineCache NearlineCache { get; } = new NearlineCache();

        /// <summary>
        /// Invoked for every SSE data chunk the server streams — content, reasoning AND
        /// tool-call argument deltas (a long create_file body streams only the latter).
        /// Not invoked for the client's own status lines. Headless stall watchdog (H-37).
        /// </summary>
        public Action StreamDataReceived { get; set; }

        /// <summary>
        /// H-87: invoked once per pre-output retry of a chat POST, with the detail
        /// string (cause, attempt, wait) — the headless loop turns it into one
        /// <c>[LLM]</c> transcript line and one harness_note journal entry. Null
        /// (the default for non-headless callers) falls back to an <c>onToken</c>
        /// line, so the retry is visible there too. Cleared by the headless loop
        /// when the turn ends, like <see cref="StreamDataReceived"/>.
        /// </summary>
        public Action<string> RetryNotice { get; set; }



        /// <summary>
        /// H-87: the wait before a pre-output retry. Defaults to <see cref="Task.Delay(TimeSpan, CancellationToken)"/>;
        /// a test seam (visible via InternalsVisibleTo) so retry tests record the
        /// delays instead of sleeping. The cancellation token is the send's, so a
        /// job cancel or an override steer ends the wait at once.
        /// </summary>
        internal Func<TimeSpan, CancellationToken, Task> RetryWaitAsync { get; set; }
            = (delay, token) => Task.Delay(delay, token);

        /// <summary>
        /// External MCP servers whose tools are advertised alongside the static catalogue
        /// (only servers already started; see <see cref="McpClientManager.GetExposedTools"/>).
        /// Null — the default — means none. Property-injected like <see cref="StreamDataReceived"/>;
        /// the same manager goes to <see cref="LoopDriver.McpTools"/> so the calls can execute.
        /// </summary>
        public IMcpClientManager McpClients { get; set; }

        /// <summary>The request header that names the headless job a request belongs to.</summary>
        public const string JobIdHeaderName = "X-DevMind-Job-Id";

        /// <summary>
        /// The headless job this client is working for (e.g. <c>job-2297</c>). When set, every
        /// chat/completions request this client sends carries <see cref="JobIdHeaderName"/>, so
        /// the backend can tie its per-request records to the job. Null - the default - sends no
        /// header at all, which is the unchanged behaviour of the TUI, the CLI, the document
        /// digester and every other non-job use.
        /// <para>
        /// Mutable because a <see cref="HeadlessSession"/> outlives the job that created it:
        /// devmind_task_continue reuses the conversation, and the CONTINUATION's own job id is
        /// the one that belongs on the wire from that turn on.
        /// </para>
        /// </summary>
        public string JobId { get; set; }

        /// <summary>Sticky server slot index for a multi-slot backend job (llama.cpp -np N).
        /// Null = omit <c>id_slot</c> entirely (slots == 1, "default" backend, TUI/CLI).</summary>
        public int? IdSlot { get; set; }

        private string _taskScratchpad = "";
        private const int ScratchpadMaxTokens = 200;

        /// <summary>
        /// H-83: estimated tokens of history appended after the latest scratchpad copy before an
        /// UNCHANGED scratchpad is re-appended as a reminder, so it is never buried far back in a
        /// long job. Sized from the 5 Dec Strata jobs 35-38: the model updated its scratchpad
        /// only 1-3 times per job, with gaps of 30-95 iterations and 50K-165K tokens; history grew
        /// ~4-10K tokens per iteration while reading and ~1-2K later. 32K gives a reminder every
        /// ~4-8 early or ~16-30 late iterations, i.e. 2-5 in the longest gap, and a scratchpad
        /// of the observed 350-3,800 chars (~100-950 tokens) then adds at most ~3% to the prompt.
        /// Every reminder is a pure append, so on a prefix-only cache it costs only its own tokens.
        /// </summary>
        internal const int ScratchpadReminderTokens = 32_000;
        // H-71: a one-shot harness note for the next request only (SetNextRequestNote).
        private string _pendingHarnessNote;

        /// <summary>Floor for the watermark a forced compaction may drive itself to.</summary>
        private const int MinForcedWatermarkPct = 5;
        private int _currentTurn;

        // Per-send reasoning accumulator (delta.reasoning_content deltas, llama-server's
        // native reasoning channel). Fed to LastReasoning at send end — the training
        // corpus reads it upstream of ThinkFilter, so capture is display-switch-agnostic.
        private readonly System.Text.StringBuilder _reasoningBuilder = new System.Text.StringBuilder();

        /// <summary>
        /// After the first compaction, stores the working-budget percentage target.
        /// Subsequent compactions trim until at or below this watermark.
        /// 0 means no watermark set yet (first compaction targets 40%).
        /// Reset to 0 on ClearHistory().
        /// </summary>
        private int _microCompactWatermark;

        /// <summary>
        /// Last error from GenerateSummaryAsync, surfaced in MicroCompact log output.
        /// </summary>
        internal string _lastSummaryError;

        /// <summary>
        /// Rolling store of the most recent compaction summaries generated this session
        /// (capped at <see cref="MaxCompactionSummaries"/>). Used by GenerateSummaryAsync to build
        /// cumulative context across compactions. Capped so it cannot grow unbounded over a long
        /// session in either heap or per-request token usage — see <see cref="AddCompactionSummary"/>.
        /// </summary>
        private readonly List<string> _compactionSummaries = new List<string>();

        /// <summary>Maximum number of compaction summaries retained; oldest are dropped past this.</summary>
        private const int MaxCompactionSummaries = 5;

        /// <summary>
        /// Appends a compaction summary, dropping the oldest entries so at most
        /// <see cref="MaxCompactionSummaries"/> are retained. All read sites iterate this list,
        /// so the cap is honored everywhere the summaries are concatenated into prompts/context.
        /// </summary>
        private void AddCompactionSummary(string summary)
        {
            if (string.IsNullOrEmpty(summary)) return;
            _compactionSummaries.Add(summary);
            while (_compactionSummaries.Count > MaxCompactionSummaries)
                _compactionSummaries.RemoveAt(0);
        }

        /// <summary>
        /// The user's original task prompt, captured on the first non-continuation user message.
        /// Preserved across brainwash resets for synthetic conversation reconstruction.
        /// </summary>
        private string _originalTaskPrompt;

        /// <summary>Number of compactions in recent turns. Reset on brainwash or after 3 clean turns.</summary>
        private int _recentCompactionCount;

        /// <summary>Turn number of the last compaction. Used for thrashing detection.</summary>
        private int _lastCompactionTurn;

        /// <summary>
        /// Files whose findings have been written to the output file (e.g., CodeReview.md).
        /// Updated whenever append_file targets a markdown file. Used by the summarizer
        /// and brainwash to distinguish completed work from in-progress work.
        /// Persists across brainwashes.
        /// </summary>
        private readonly List<string> _completedFiles = new List<string>();

        /// <summary>Maximum number of completed-file names retained; oldest are dropped past this.</summary>
        private const int MaxCompletedFiles = 50;

        /// <summary>
        /// Cumulative count of messages evicted by <see cref="EvictStaleContext"/> this session.
        /// Surfaced through a SINGLE rolling [DROPPED] marker rather than one pinned system entry
        /// per evicting turn (which previously grew the history floor unbounded). Reset on /new and
        /// brainwash.
        /// </summary>
        private int _droppedMessageCount;

        /// <summary>Most recent eviction snippets shown in the rolling [DROPPED] marker (bounded).</summary>
        private readonly List<string> _recentDropSnippets = new List<string>();

        /// <summary>
        /// Test seam (visible via InternalsVisibleTo) — the cumulative EvictStaleContext drop
        /// count, so a test can assert age-based eviction did (or did not) fire. Counts ONLY
        /// age eviction, not token-budget trimming — the exact mechanism the per-user-turn
        /// clock governs.
        /// </summary>
        internal int EvictedMessageCountForTest => _droppedMessageCount;

        /// <summary>Test seam: the content of every message in the stored history, in order.</summary>
        internal IReadOnlyList<string> HistoryContentsForTest
        {
            get
            {
                var contents = new List<string>(_conversationHistory.Count);
                foreach (var m in _conversationHistory) contents.Add(m.Content);
                return contents;
            }
        }

        /// <summary>
        /// Test seam (visible via InternalsVisibleTo) — the compaction counters the thrash
        /// detector reads, so a test can assert a FORCED compaction is accounted for exactly
        /// as a normal one is. A recovery pass that skipped this bookkeeping would be
        /// invisible to IsThrashing, which is how a compaction loop stops being detected as
        /// one.
        /// </summary>
        internal int RecentCompactionCountForTest => _recentCompactionCount;

        /// <summary>Test seam (visible via InternalsVisibleTo) — see <see cref="RecentCompactionCountForTest"/>.</summary>
        internal int LastCompactionTurnForTest => _lastCompactionTurn;

        /// <summary>Maximum eviction snippets kept in the rolling [DROPPED] marker.</summary>
        private const int MaxDropSnippets = 12;

        private static readonly Regex _completedFileHeaderPattern =
            new Regex(@"^##\s+(?:File:\s*)?(.+\.(?:vb|cs|vbproj|csproj|xaml|json|xml|md|txt))",
                RegexOptions.Multiline | RegexOptions.IgnoreCase | RegexOptions.Compiled);

        /// <summary>
        /// Tracks filenames (case-insensitive) that have been fully read this session.
        /// When a file IS in this set, subsequent READs produce an outline instead of full content.
        /// Cleared on ClearHistory().
        /// </summary>
        private readonly HashSet<string> _filesReadThisSession = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private string _baseUrl;
        private string _apiKey;
        private int _contextSize = 13372; // fallback default
        // The model id startup detection read (/v1/models id, else /props model_alias): the
        // ModelProfiles key BuildTemplateKwargs looks up. Null when no probe named one.
        private string _serverModelId;
        private ContextBudget _budget;
        private Task _contextDetectionTask; // awaited in SendMessageAsync to ensure accurate budget on first message

        /// <summary>
        /// Images staged by <see cref="StagePendingImage"/> (data: URIs or raw base64),
        /// accumulated across calls (e.g. several /image commands, or a rasterized PDF
        /// page range) and ALL consumed by the next <see cref="SendMessageAsync"/> as
        /// image_url parts of that one message. Guarded by its own lock so a concurrent
        /// send cannot attach the same images twice. The list itself is the lock object.
        /// Each entry carries the path of the image's saved copy on disk (null when the
        /// image is not a saved user attachment), which becomes the message's
        /// <see cref="ChatMessage.ImagePaths"/> entry, and whether it is transient (view_image:
        /// sent in that one request only — <see cref="ChatMessage.TransientImages"/>), and for a
        /// PDF page its 1-based page number (<see cref="ChatMessage.ImagePages"/>), and for a
        /// user-attached PDF page the source PDF (<see cref="ChatMessage.ImageSourcePdfs"/>).
        /// </summary>
        private readonly List<(string DataUri, string SavedPath, bool Transient, int? Page, string SourcePdf)> _pendingImages = new List<(string DataUri, string SavedPath, bool Transient, int? Page, string SourcePdf)>();

        /// <summary>
        /// Estimated prompt tokens per image content part, used wherever history size is
        /// estimated from message text. A Qwen3-VL-class merger emits (size/patch)²/merge²
        /// tokens — 576 for a 768×768 image, more for larger inputs before server-side
        /// downscaling. 1,024 is a deliberate mid-range flat estimate: close enough for
        /// budget/eviction math without decoding the image, erring high to protect context.
        /// Measured on Strata (Oct 2026): a 1240×1754 rendered PDF page costs ~990 prompt tokens;
        /// Strata caps image tokens, so a larger render costs no more. Public so hosts can price
        /// a PDF page range before attaching it.
        /// </summary>
        public const int ImageTokenEstimatePerPart = 1024;

        /// <summary>Flat prompt-token estimate per video_url part (V6). Measured on
        /// Basalt: a 12 s clip costs ~3,300 tokens, capped at 256/s — 4,096 covers
        /// clips up to ~16 s and errs high for shorter ones, same discipline as the
        /// image estimate. Own constant: a clip's cost does not scale with its bytes.</summary>
        public const int VideoTokenEstimatePerPart = 4096;

        /// <summary>True only when a /props body listed "video" under
        /// basalt.capabilities. False until detection has parsed a /props body
        /// (undetected is NOT assumed capable — a clip is never sent on a guess).</summary>
        public bool SupportsVideo { get; private set; }

        /// <summary>Whether a /props body has been parsed yet, so a false
        /// <see cref="SupportsVideo"/> means "server said no", not "not asked".</summary>
        public bool VideoCapabilityKnown { get; private set; }

        /// <summary>True when a content-part type carries media (image or video).</summary>
        internal static bool IsMediaPart(string type)
            => type == "image_url" || type == "video_url";

        /// <summary>The content-part type for a data: URI's MIME type: video/* → video_url,
        /// everything else image_url (as before).</summary>
        internal static string MediaPartTypeForDataUri(string dataUri)
        {
            if (dataUri != null && dataUri.StartsWith("data:video/", StringComparison.OrdinalIgnoreCase))
                return "video_url";
            return "image_url";
        }

        /// <summary>Reads basalt.capabilities out of a /props body: true only when
        /// "video" is listed. Absent / malformed shapes read as no capability.</summary>
        internal static bool PropsSupportVideo(JObject props)
        {
            try
            {
                if (props?["basalt"]?["capabilities"] is JArray caps)
                    return caps.Any(c => string.Equals(c?.ToString(), "video", StringComparison.OrdinalIgnoreCase));
            }
            catch { /* malformed capability shape — no video */ }
            return false;
        }

        private void ApplyVideoCapability(JObject props)
        {
            VideoCapabilityKnown = true;
            SupportsVideo = PropsSupportVideo(props);
        }

        /// <summary>Awaits the in-flight startup detection (same 5 s bound as the
        /// first send) so a caller deciding whether to attach a clip acts on the
        /// /props answer instead of guessing. No-op once detection has run.</summary>
        public async Task WaitForVideoDetectionAsync(CancellationToken cancellationToken = default)
        {
            if (_contextDetectionTask != null && !_contextDetectionTask.IsCompleted)
                await Task.WhenAny(_contextDetectionTask, Task.Delay(5000, cancellationToken)).ConfigureAwait(false);
            if (!VideoCapabilityKnown)
                await ProbeVideoCapabilityAsync(cancellationToken).ConfigureAwait(false);
        }

        /// <summary>Reads video capability from /props on demand — the manual-size
        /// branch skips the startup probe, so the first clip decision fetches it
        /// here instead. A failure leaves the capability unknown: this clip is
        /// dropped with a line and the next clip asks again (the server may have been
        /// restarting). Only clips ever get here, so nothing else pays for it.</summary>
        private async Task ProbeVideoCapabilityAsync(CancellationToken cancellationToken)
        {
            if (VideoCapabilityKnown) return;
            // Startup detection still running: it will resolve the capability
            // itself — probing in parallel would race it (and duplicate /props).
            if (_contextDetectionTask != null && !_contextDetectionTask.IsCompleted) return;
            string serverRoot = _baseUrl.EndsWith("/v1", StringComparison.OrdinalIgnoreCase)
                ? _baseUrl.Substring(0, _baseUrl.Length - 3)
                : _baseUrl;
            try
            {
                // Bounded like the detection wait: a /props that never answers
                // must leave the capability unknown, not hang the send.
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeout.CancelAfter(TimeSpan.FromSeconds(5));
                var response = await _httpClient.GetAsync(serverRoot + "/props", timeout.Token).ConfigureAwait(false);
                if (response.IsSuccessStatusCode)
                    ApplyVideoCapability(JObject.Parse(await response.Content.ReadAsStringAsync().ConfigureAwait(false)));
                else if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
                    VideoCapabilityKnown = true; // no /props at all: a settled no
            }
            catch (Exception ex)
            {
                DevMindLog.Write($"[DevMind] Video-capability probe (/props) skipped ({ex.GetType().Name}: {ex.Message})");
            }
        }

        private const int MaxConversationTurns = 4;

        // MaxPromptTokens = hard limit for all history (leaves ResponseHeadroom for LLM output).
        public int MaxPromptTokens => ServerContextSize > 0
            ? ServerContextSize
            : (_budget?.HistoryHardLimit ?? (int)(_contextSize * 0.85));

        /// <summary>
        /// The RAW context window: the server-reported n_ctx once detection has run, else the
        /// local fallback. This is the denominator for "what percentage of the window does X
        /// occupy" — the system-prompt size warning and the TUI's /prompt command both use it,
        /// so they cannot report different percentages for the same text.
        ///
        /// NOT interchangeable with <see cref="MaxPromptTokens"/>. Before detection completes
        /// that property returns <c>HistoryHardLimit</c> (= window − response headroom, i.e.
        /// 11,367 of the 13,372 fallback), which is the ceiling for HISTORY, not the window.
        /// Using it as a percentage denominator silently overstates every figure by ~18%.
        /// 0 only if a caller constructs with a non-positive manual size.
        /// </summary>
        public int EffectiveContextWindow => ServerContextSize > 0 ? ServerContextSize : _contextSize;

        // Tokens reserved for LLM response generation — never consumed by history.
        public int ResponseHeadroomTokens => _budget?.ResponseHeadroomLimit ?? (int)(_contextSize * 0.15);

        /// <summary>
        /// Parsed tool calls from the last LLM response, or null if the response
        /// contained no tool_calls. Set during <see cref="SendMessageAsync"/>.
        /// </summary>
        public List<ToolCallResult> LastToolCalls { get; private set; }

        /// <summary>The raw assistant text from the last LLM response (content only, no TUI decorations).
        /// Set during <see cref="SendMessageAsync"/>. Null until the first response completes.</summary>
        public string LastAssistantText { get; private set; }

        /// <summary>The model's reasoning text from the last response, captured upstream of ThinkFilter.
        /// Empty string when no reasoning was generated (the model produced no
        /// <c>reasoning_content</c> deltas). Set during <see cref="SendMessageAsync"/>.
        /// Unlike <see cref="LastAssistantText"/> this is never null — an empty string is
        /// the positive signal that the turn generated no reasoning.</summary>
        public string LastReasoning { get; private set; } = "";

        // ── Server-reported timings from last SSE response ──────────────────
    public int LastPromptTokens { get; private set; }
    public int LastGeneratedTokens { get; private set; }

    /// <summary>
    /// Server-reported token usage for the LAST model request, or null when that request
    /// returned no usage (server sent no timings/usage, the request failed, or the send was
    /// cancelled). Reset to null at the start of every send, so a request without usage can
    /// never re-add the PREVIOUS request's counts — the accumulator keys off null.
    /// </summary>
    public RequestUsage LastRequestUsage { get; private set; }
        public double LastPromptMs { get; private set; }
        public double LastGeneratedMs { get; private set; }
        public int LastContextUsed { get; private set; }   // n_past

        /// <summary>cache_n from the last response's server timings — prompt tokens the KV
        /// cache already held. 0 when the backend reports no cache_n; reset with
        /// LastContextUsed so /new and compaction cannot show a stale cached figure.</summary>
        public int LastCachedPromptTokens { get; private set; }

        public int ServerContextSize { get; private set; } // n_ctx

        /// <summary>Raised once context-size detection has resolved for the first message,
        /// so a UI skin can refresh its context meter without waiting for a response.</summary>
        public event Action ContextSizeDetected;
        public int LastContextDelta { get; private set; }  // n_past growth since previous response

        /// <summary>Rolling prompt-cache reuse measurement (prompt_n vs cache_n on append-only turns).</summary>
        public CacheReuseMonitor CacheReuse { get; } = new CacheReuseMonitor();

        // True when this send's preamble rewrote or removed already-sent history
        // (micro-compact, brainwash, eviction, system-prompt change) — the server
        // must re-prefill, so the turn is excluded from cache-reuse sampling.
        private bool _historyMutatedThisSend;

        // Set by mutations that happen BETWEEN sends (ClearHistory via /new). SendMessageAsync
        // resets _historyMutatedThisSend at entry, so out-of-send mutations carry over here
        // and taint the next send instead of being wiped by the reset.
        private bool _historyMutatedBetweenSends;

        // ── Context strategy (transformer vs hybrid compaction policy) ──────
        private ContextStrategy? _configuredContextStrategy; // lazy env read, cached
        private bool _modelNameHintsHybrid;                  // set during context detection

        /// <summary>
        /// The <c>DEVMIND_CONTEXT_STRATEGY</c> env override (<c>auto</c> | <c>transformer</c> |
        /// <c>hybrid</c>, case-insensitive). Unset/unrecognized → Auto. Mirrors the
        /// DEVMIND_SERVER_TYPE convention.
        /// </summary>
        private ContextStrategy ConfiguredContextStrategy
        {
            get
            {
                if (_configuredContextStrategy == null)
                {
                    string raw = Environment.GetEnvironmentVariable("DEVMIND_CONTEXT_STRATEGY")?.Trim().ToLowerInvariant();
                    switch (raw)
                    {
                        case "transformer": _configuredContextStrategy = ContextStrategy.Transformer; break;
                        case "hybrid":      _configuredContextStrategy = ContextStrategy.Hybrid;      break;
                        default:            _configuredContextStrategy = ContextStrategy.Auto;        break;
                    }
                }
                return _configuredContextStrategy.Value;
            }
        }

        /// <summary>
        /// The context strategy in force this turn. Env override wins; otherwise measured
        /// cache reuse decides; before enough samples exist, the model-name hint from
        /// context detection seeds the choice (avoids paying the expensive learning turns
        /// on a known-hybrid model).
        /// </summary>
        public ContextStrategy EffectiveContextStrategy
        {
            get
            {
                if (ConfiguredContextStrategy != ContextStrategy.Auto)
                    return ConfiguredContextStrategy;

                // Measured reuse can DEMOTE a backend to hybrid (append-only turns that
                // re-prefill everything), but it cannot promote a known-hybrid model to
                // transformer: append-only reuse works on recurrent backends too (the slot's
                // state already sits at end-of-prompt), while mid-prefix edits still cost a
                // near-full re-prefill because a recurrent state cannot roll back. The
                // model-name hint therefore stays sticky under a Reusing verdict.
                if (_modelNameHintsHybrid || CacheReuse.Verdict == CacheReuseVerdict.NotReusing)
                    return ContextStrategy.Hybrid;
                return ContextStrategy.Transformer;
            }
        }

        // Families with linear/recurrent layers (fixed-size state, no rollback): any prefix
        // edit forces a full re-prefill, so they start on the hybrid policy until measured
        // reuse says otherwise. Substring match against the served model name/path.
        private static readonly string[] _hybridModelHints =
        {
            "qwen3.5", "qwen3.6", "qwen3-next", "qwen3next", "deltanet",
            "mamba", "jamba", "zamba", "rwkv", "granite-h", "falcon-h", "nemotron-h", "lfm2",
        };

        private void ApplyModelNameHint(string modelName)
        {
            if (string.IsNullOrEmpty(modelName)) return;
            string lower = modelName.ToLowerInvariant();
            foreach (string hint in _hybridModelHints)
            {
                if (lower.Contains(hint))
                {
                    _modelNameHintsHybrid = true;
                    DevMindLog.Write($"[DevMind] Context strategy hint: '{modelName}' matches '{hint}' — starting on hybrid policy (auto mode).");
                    return;
                }
            }
        }

        // ── Live running usage for the in-progress response (per-chunk usage.*) ───
        // Reliable across content / reasoning / tool_call chunks; the live status-bar
        // counter reads these instead of counting content deltas (which are null on
        // tool-call and reasoning turns). Reset per send; finalized from timings.
        public int LiveGeneratedTokens { get; private set; }
        public int LivePromptTokens { get; private set; }

        /// <summary>
        /// Server-true cumulative generation rate (tokens/second) from the in-progress response,
        /// read from llama-server's per-chunk <c>timings.predicted_per_second</c> when the request
        /// sets <c>timings_per_token</c>. This is the authoritative live tok/s — it accounts for
        /// speculative decoding, which chunk-counting on the client undercounts 5-12x. 0 when the
        /// server reports per-chunk usage but no timings (vLLM), so the TUI falls back to wall-clock.
        /// When the server reports no live data at all (Strata), a client chunk-count estimate
        /// fills it during the stream (see UpdateClientLiveFallback) until the terminal timings land.
        /// Reset per send; guarded against the first-token divide-by-near-zero garbage.
        /// </summary>
        public double LiveTokensPerSecond { get; private set; }

        // ── Effective server type (configured, overridable by startup auto-detection) ──
        private LlmServerType? _serverTypeOverride;

        /// <summary>
        /// Effective LLM server type. Defaults to the configured <see cref="ILlmOptions.ServerType"/>
        /// but startup auto-detection may override it (vLLM, identified via /v1/models
        /// <c>owned_by == "vllm"</c>; Strata, via a /props <c>build_info</c> of "Strata …"). Read this — not <c>_options.ServerType</c> — wherever the
        /// streaming/detection paths need to branch on the backend.
        /// </summary>
        public LlmServerType ServerType
        {
            get => _serverTypeOverride ?? _options.ServerType;
            private set => _serverTypeOverride = value;
        }

        /// <summary>
        /// The server root: the configured endpoint with a trailing <c>/v1</c> stripped
        /// (same normalization as the health/props probes). Base for endpoints that live
        /// outside the OpenAI-compatible prefix, e.g. Strata's <c>/metrics</c>.
        /// </summary>
        public string ServerRoot
        {
            get
            {
                string baseUrl = _baseUrl ?? string.Empty;
                return baseUrl.EndsWith("/v1", StringComparison.OrdinalIgnoreCase)
                    ? baseUrl.Substring(0, baseUrl.Length - 3)
                    : baseUrl;
            }
        }

        // ── vLLM wall-clock generation timing ───────────────────────────────
        // vLLM (unlike ik_llama.cpp) does not report server-side timings; we measure
        // tok/s on the client by stamping the first SSE chunk (Environment.TickCount64,
        // monotonic ms) and dividing usage.completion_tokens by the elapsed wall time on
        // the terminal chunk. 0 = not yet stamped for the in-flight stream.
        private long _streamStartMs;

        // ── Client-side live tok/s fallback ─────────────────────────────────
        // Some llama-server-protocol backends (Strata) ignore timings_per_token and send no
        // per-chunk timings or usage: only the terminal chunk carries them. Without a fallback
        // LiveGeneratedTokens / LiveTokensPerSecond sit at 0 for the whole stream and the TUI
        // divides its onToken count by wall time — which misses every tool_call delta, so an
        // agentic round reads ~5 tok/s against a true ~150. When (and only when) the server has
        // supplied no live data this stream, count token-bearing chunks (reasoning, content,
        // tool_calls — one chunk is ~one token on these backends) against a monotonic clock
        // started at the first one. Server values win the moment any arrive, and the terminal
        // chunk's timings still finalize the numbers. All three reset per send.
        private bool _serverLiveDataSeen;
        private int _clientLiveChunks;
        private long _clientFirstTokenMs;

        // ── Predictive context growth tracking ──────────────────────────────
        private readonly List<int> _contextDeltas = new List<int>();
        private int _previousContextUsed;

        // ── System-prompt size warning (one-shot per distinct text) ─────────────
        // UpdateSystemPrompt runs every turn; an unguarded warning would spam the
        // pane on every response. These fields track whether a warning has already
        // been emitted for the current prompt text, and what that text was.
        // Reset when the text changes so editing the file down clears the warning.
        private bool _systemPromptWarned;
        private string _systemPromptWarnedText;

        /// <summary>
        /// Conversation history count at the time LastContextUsed was last updated.
        /// Messages at indices &gt;= this value have not yet been counted by the server.
        /// </summary>
        private int _lastServerCountIndex;

        private static int EstimateTokens(string text) => (text?.Length ?? 0) / 4 + 4;

        /// <summary>
        /// Estimated prompt size of the next send, for the pre-send guard in
        /// <see cref="SendMessageAsync"/>. With a server count (n_past), that count covers every
        /// message before <see cref="_lastServerCountIndex"/> (images included) and only the
        /// messages added since are estimated; without one, the whole history is estimated.
        /// Uses <see cref="EstimateMessageTokens"/> so image parts count — the text-only
        /// estimate let an image-heavy message pass the guard and be rejected by the server.
        /// </summary>
        private int EstimatePromptTotal()
        {
            int total;
            if (LastContextUsed > 0 && ServerContextSize > 0)
            {
                // Estimate tokens for ALL messages added since the last server response.
                // _lastServerCountIndex marks how many messages were in history when n_past was captured.
                // Everything from that index onward is new and not yet counted by the server.
                total = LastContextUsed;
                for (int i = _lastServerCountIndex; i < _conversationHistory.Count; i++)
                    total += EstimateMessageTokens(_conversationHistory[i]);
            }
            else
            {
                // No server data yet (first turn) — fall back to full estimation
                total = 0;
                foreach (var msg in _conversationHistory)
                    total += EstimateMessageTokens(msg);
            }
            return total;
        }

        /// <summary>
        /// Prompt tokens still free for a message about to be sent: the pre-send guard's ceiling
        /// (<see cref="ServerContextSize"/> when known, else the budget's <c>HistoryHardLimit</c>)
        /// minus <see cref="EstimatePromptTotal"/>, the pending message's text, every image
        /// already staged (<see cref="StagePendingImage(string)"/> — not in history yet, so
        /// EstimatePromptTotal cannot see them) and <paramref name="pendingImageCount"/> images
        /// not staged yet, at <see cref="ImageTokenEstimatePerPart"/> each, minus room for the
        /// reply. The reply reserve is <see cref="ResponseHeadroomTokens"/> when the ceiling is
        /// the raw server window; the HistoryHardLimit fallback already excludes that headroom,
        /// so nothing more is taken. Never negative.
        /// </summary>
        /// <param name="pendingText">The text of the message about to be sent (may be null).</param>
        /// <param name="pendingImageCount">Images that will join the message but are not staged yet.</param>
        public int? EstimateFreeContextTokens(string pendingText, int pendingImageCount)
        {
            // Staged clips cost the flat video estimate, staged images the image
            // estimate; pendingImageCount is image-shaped (PDF pages / typed
            // images), so it keeps the image price.
            long stagedCost = 0;
            lock (_pendingImages)
                foreach (var pending in _pendingImages)
                    stagedCost += MediaPartTypeForDataUri(pending.DataUri) == "video_url"
                        ? VideoTokenEstimatePerPart : ImageTokenEstimatePerPart;

            int ceiling = ServerContextSize > 0 ? ServerContextSize : _budget.HistoryHardLimit;
            int reserve = ServerContextSize > 0 ? ResponseHeadroomTokens : 0;
            long used = (long)EstimatePromptTotal() + EstimateTokens(pendingText)
                        + stagedCost + (long)Math.Max(0, pendingImageCount) * ImageTokenEstimatePerPart;
            long free = ceiling - reserve - used;
            return free < 0 ? 0 : (int)Math.Min(free, int.MaxValue);
        }

        /// <summary>
        /// Estimates a message's prompt-token cost: text estimate plus a flat
        /// <see cref="ImageTokenEstimatePerPart"/> for each image_url content part.
        /// Without the image term, multimodal messages are invisible to budget and
        /// eviction math (the base64 lives in ContentParts, not Content).
        /// </summary>
        internal static int EstimateMessageTokens(ChatMessage msg)
        {
            int total = EstimateTokens(msg.Content);
            if (msg.ContentParts != null)
            {
                foreach (var part in msg.ContentParts)
                {
                    string partType = (string)part["type"];
                    if (partType == "image_url")
                        total += ImageTokenEstimatePerPart;
                    else if (partType == "video_url")
                        total += VideoTokenEstimatePerPart;
                }
            }
            return total;
        }

        public int EstimateHistoryTokens()
        {
            int total = 0;
            foreach (var msg in _conversationHistory)
                total += EstimateMessageTokens(msg);
            return total;
        }

        /// <summary>
        /// Current estimated prompt token usage as a percentage of MaxPromptTokens, clamped 0–100.
        /// </summary>
        public int ContextBudgetPercent
        {
            get
            {
                int budget = MaxPromptTokens;
                if (budget <= 0) return 100;
                int pct = (int)(EstimateHistoryTokens() * 100.0 / budget);
                return pct < 0 ? 0 : pct > 100 ? 100 : pct;
            }
        }

        /// <summary>
        /// Initializes a new instance of the <see cref="LlmClient"/> class.
        /// </summary>
        public LlmClient(ILlmOptions options)
        {
            _options = options;
            // Every request opens a fresh TCP connection (see CreateHttpClient): a pooled
            // one must never be reused, so no idle-keepalive concern applies here.
            _httpClient = CreateHttpClient();
            _conversationHistory = new List<ChatMessage>
            {
                new ChatMessage("system", GetSystemPrompt())
            };
            _budget = new ContextBudget(_contextSize);
        }

        /// <summary>
        /// Stages an image to be attached to the next <see cref="SendMessageAsync"/> call.
        /// Staged images ACCUMULATE — call once per image (e.g. each page of a PDF range)
        /// and the next send carries all of them as image_url parts of that one message,
        /// consumed exactly once (the send after is text-only again). Pass a data: URI
        /// (e.g. data:image/png;base64,...) or a raw base64 string — llama-server accepts
        /// both in image_url.url.
        /// </summary>
        /// <param name="imageDataUri">The image payload; null/whitespace clears ALL staged images.</param>
        public void StagePendingImage(string imageDataUri) => StagePendingImage(imageDataUri, null);

        /// <summary>
        /// As <see cref="StagePendingImage(string)"/>, also recording where the image's saved
        /// copy lives on disk. The path lands in the sent message's
        /// <see cref="ChatMessage.ImagePaths"/>, aligned with its image part.
        /// </summary>
        /// <param name="imageDataUri">The image payload; null/whitespace clears ALL staged images.</param>
        /// <param name="savedPath">Absolute path of the saved copy, or null.</param>
        public void StagePendingImage(string imageDataUri, string savedPath)
            => StagePendingImage(imageDataUri, savedPath, transient: false);

        /// <summary>
        /// As <see cref="StagePendingImage(string, string)"/>. A <paramref name="transient"/> image
        /// — one the model asked to see with view_image — is in exactly one request: the next send
        /// carries it, and the send after that replaces it with its placeholder before anything
        /// else (<see cref="ReleaseTransientImages"/>), so a folder sweep never piles images up in
        /// history. Non-transient (user-attached) images keep their lifetime: released at the end
        /// of the TUI turn (<see cref="DropImagesFromHistory"/>).
        /// </summary>
        /// <param name="imageDataUri">The image payload; null/whitespace clears ALL staged images.</param>
        /// <param name="savedPath">Absolute path of the image on disk (its saved copy, or for
        /// view_image the file itself), or null.</param>
        /// <param name="transient">True for a view_image image.</param>
        public void StagePendingImage(string imageDataUri, string savedPath, bool transient)
            => StagePendingImage(imageDataUri, savedPath, transient, page: null);

        /// <summary>
        /// As <see cref="StagePendingImage(string, string, bool)"/>, for a view_image PDF page:
        /// <paramref name="savedPath"/> is the PDF itself and <paramref name="page"/> the 1-based
        /// page the image was rendered from, which lands in <see cref="ChatMessage.ImagePages"/> so
        /// the page's placeholder says how to render it again (nothing is saved to disk).
        /// </summary>
        /// <param name="imageDataUri">The image payload; null/whitespace clears ALL staged images.</param>
        /// <param name="savedPath">Absolute path of the image on disk (or the PDF), or null.</param>
        /// <param name="transient">True for a view_image image.</param>
        /// <param name="page">The PDF page number, or null for an ordinary image.</param>
        public void StagePendingImage(string imageDataUri, string savedPath, bool transient, int? page)
            => StagePendingImage(imageDataUri, savedPath, transient, page, sourcePdf: null);

        /// <summary>
        /// As <see cref="StagePendingImage(string, string, bool, int?)"/>, for a user-attached PDF
        /// page: <paramref name="savedPath"/> is the saved PNG, <paramref name="page"/> the 1-based
        /// page and <paramref name="sourcePdf"/> the PDF it was rendered from, which land in
        /// <see cref="ChatMessage.ImagePages"/> and <see cref="ChatMessage.ImageSourcePdfs"/> so the
        /// page's placeholder names both the saved file and the PDF.
        /// </summary>
        /// <param name="imageDataUri">The image payload; null/whitespace clears ALL staged images.</param>
        /// <param name="savedPath">Absolute path of the image on disk (or the PDF), or null.</param>
        /// <param name="transient">True for a view_image image.</param>
        /// <param name="page">The PDF page number, or null for an ordinary image.</param>
        /// <param name="sourcePdf">Absolute path of the source PDF of a user-attached page, or null.</param>
        public void StagePendingImage(string imageDataUri, string savedPath, bool transient, int? page, string sourcePdf)
        {
            lock (_pendingImages)
            {
                if (string.IsNullOrWhiteSpace(imageDataUri))
                    _pendingImages.Clear();
                else
                    _pendingImages.Add((imageDataUri, savedPath, transient, page, sourcePdf));
            }
        }

        /// <summary>
        /// Configures the client with the specified endpoint URL and API key.
        /// </summary>
        /// <param name="endpointUrl">The base URL for the API endpoint.</param>
        /// <param name="apiKey">The API key for authentication.</param>
        public void Configure(string endpointUrl, string apiKey)
        {
            _baseUrl = NormalizeEndpointUrl(endpointUrl);
            _apiKey  = apiKey;
            string apiKeyState = _apiKey == null ? "null" : _apiKey.Length == 0 ? "empty" : $"set (length={_apiKey.Length})";
            Debug.WriteLine($"[DevMind TRACE] Configure() called — _apiKey is {apiKeyState}, endpoint={_baseUrl}");
            if (_options.ShowDebugOutput)
                _pendingDebugLog.Add($"\n[DEBUG] Configure() — API key: {apiKeyState}, endpoint: {_baseUrl}\n");
            RecreateHttpClient();

            // Apply a manual context-size override SYNCHRONOUSLY, before the detection task
            // is started. Applying it costs no I/O, so making callers wait for a scheduled
            // task to run was pure latency: until it ran, ServerContextSize was 0 and
            // EffectiveContextWindow reported the 13,372 fallback, so the status bar and any
            // context read before the first message showed the wrong window.
            //
            // The detection task still runs, and is NOT redundant when an override is set:
            // it resolves ServerType (DEVMIND_SERVER_TYPE override, else the /v1/models and /props probes)
            // BEFORE the manual branch, and streaming/detection branch on that backend
            // regardless of where the context size came from. It re-enters the same helper,
            // which is then a no-op.
            TryApplyManualContextSize();
            _serverModelId = null; // a new endpoint may serve another model
            SupportsVideo = false; // undetected on the new endpoint — never guess
            VideoCapabilityKnown = false;
            _contextDetectionTask = DetectContextSizeAsync();
        }

        /// <summary>
        /// Applies the manual context-size override (<see cref="ILlmOptions.ManualContextSize"/>)
        /// when one is configured. The single home for that assignment, so the synchronous call
        /// in <see cref="Configure"/> and the branch inside <see cref="DetectContextSizeAsync"/>
        /// cannot drift apart. Pure in-memory — it performs no I/O, which is why it is safe to
        /// run on the configuring thread.
        /// <para>
        /// Re-entering once the values are already in place is a no-op and does not log again,
        /// so the debug line still appears exactly once per <see cref="Configure"/>.
        /// </para>
        /// </summary>
        /// <returns>
        /// <c>true</c> when a manual override is configured (and now in effect); <c>false</c>
        /// when there is none and auto-detection must run.
        /// </returns>
        private bool TryApplyManualContextSize()
        {
            int manual = _options.ManualContextSize;
            if (manual <= 0)
                return false;

            if (_contextSize == manual && ServerContextSize == manual && _budget != null)
                return true;   // already applied for this configuration — do not log twice

            _contextSize = manual;
            _budget = new ContextBudget(_contextSize);
            ServerContextSize = _contextSize;          // surface to the status bar
            DevMindLog.Write($"[DevMind] Using manual context size: {_contextSize}");
            if (_options.ShowDebugOutput)
                _pendingDebugLog.Add($"\n[DEBUG] Manual context override: {_contextSize:N0} tokens\n");
            return true;
        }

        /// <summary>
        /// Normalizes a configured endpoint URL so the OpenAI-compatible API prefix is always
        /// exactly one trailing <c>/v1</c>. The chat request URL is built as
        /// <c>_baseUrl + "/chat/completions"</c>, so <c>_baseUrl</c> must resolve to
        /// <c>&lt;root&gt;/v1</c> for the POST to land on <c>&lt;root&gt;/v1/chat/completions</c>.
        /// <para>
        /// Without normalization the final URL depends on the exact endpoint string the user
        /// supplies, which is the source of the "404 (Not Found) on every LLM call" bug:
        /// </para>
        /// <list type="bullet">
        ///   <item>endpoint ending in <c>/v1/v1</c> (accidental duplication) →
        ///         POST <c>/v1/v1/chat/completions</c> → server 404.</item>
        ///   <item>endpoint with no <c>/v1</c> at all → POST <c>/chat/completions</c>, which some
        ///         OpenAI-compatible servers also reject with 404.</item>
        /// </list>
        /// We collapse any number of trailing <c>/v1</c> segments to one (handles duplication) and
        /// append a single <c>/v1</c> when none is present (handles omission), so the final POST is
        /// always <c>&lt;root&gt;/v1/chat/completions</c> — matching the path the working TS client
        /// (OpenAI SDK with <c>baseURL=&lt;root&gt;/v1</c>) hits. Downstream probes that strip a
        /// single trailing <c>/v1</c> (health/context detection) continue to work unchanged.
        /// </summary>
        internal static string NormalizeEndpointUrl(string endpointUrl)
        {
            string baseUrl = (string.IsNullOrWhiteSpace(endpointUrl)
                ? "http://127.0.0.1:1234/v1"
                : endpointUrl.Trim()).TrimEnd('/');

            while (baseUrl.EndsWith("/v1", StringComparison.OrdinalIgnoreCase))
                baseUrl = baseUrl.Substring(0, baseUrl.Length - 3).TrimEnd('/');

            return baseUrl + "/v1";
        }

        /// <summary>
        /// Test seam (visible via InternalsVisibleTo): overrides the
        /// <see cref="HttpClient.Timeout"/> derived from
        /// <see cref="ILlmOptions.RequestTimeoutMinutes"/> (whole minutes only),
        /// so a test can trip the client's own header timeout in sub-second
        /// time. Null = the options value. Set before <see cref="Configure"/>.
        /// </summary>
        internal TimeSpan? HttpClientTimeoutOverrideForTest { get; set; }

        /// <summary>Re-applies <see cref="ApplyHttpClientSettings"/> to the live
        /// client — test seam, so <see cref="HttpClientTimeoutOverrideForTest"/>
        /// set after <see cref="Configure"/> takes effect. Visible via
        /// InternalsVisibleTo.</summary>
        internal void ReapplyHttpClientSettingsForTest()
            => ApplyHttpClientSettings(_httpClient);

        private void ApplyHttpClientSettings(HttpClient client)
        {
            client.Timeout = HttpClientTimeoutOverrideForTest
                ?? TimeSpan.FromMinutes(_options.RequestTimeoutMinutes);
            client.DefaultRequestHeaders.Clear();
            client.DefaultRequestHeaders.Add("Accept", "text/event-stream");
            Debug.WriteLine($"[DevMind TRACE] ApplyHttpClientSettings — _apiKey is {(_apiKey == null ? "null" : _apiKey.Length == 0 ? "empty" : $"set (length={_apiKey.Length})")}");
            if (!string.IsNullOrEmpty(_apiKey))
            {
                client.DefaultRequestHeaders.Authorization =
                    new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", _apiKey);
            }
            var authHeader = client.DefaultRequestHeaders.Authorization;
            bool authSet = authHeader != null;
            Debug.WriteLine($"[DevMind TRACE] ApplyHttpClientSettings — Authorization header {(authSet ? $"SET: scheme={authHeader.Scheme}, param length={authHeader.Parameter?.Length ?? 0}" : "NOT SET (null)")}");
            if (_options.ShowDebugOutput)
                _pendingDebugLog.Add($"\n[DEBUG] ApplyHttpClientSettings() — Authorization header: {(authSet ? "SET" : "NOT SET")}\n");
        }

        /// <summary>
        /// Stamps <see cref="JobIdHeaderName"/> on a chat/completions request when this client
        /// is running a headless job. No-op otherwise.
        /// <para>
        /// Per request, NOT on <c>HttpClient.DefaultRequestHeaders</c>: the HttpClient is shared
        /// by every request the client sends (and is recreated by <see cref="Configure"/>), while
        /// the job id changes under a long-lived client — devmind_task_continue reuses a session,
        /// and from that turn on its requests must carry the continuation's id. Stamping at send
        /// time is what makes that true. It also leaves the health/models/props probes
        /// header-free, which is the intent: the header names the job a MODEL request belongs to.
        /// </para>
        /// </summary>
        private void ApplyJobIdHeader(HttpRequestMessage request)
        {
            if (string.IsNullOrWhiteSpace(JobId))
                return;
            request.Headers.TryAddWithoutValidation(JobIdHeaderName, JobId);
        }

        /// <summary>
        /// Stamps <c>id_slot</c> on a chat/completions payload when this client
        /// holds a multi-slot backend slot (<see cref="IdSlot"/>). Null omits it
        /// entirely, so single-slot and default-backend requests are unchanged.
        /// Shared by <see cref="BuildRequestJson"/> and the compaction summary
        /// request in <c>GenerateSummaryAsync</c>: the summary is a chat request
        /// on the same backend, and without the slot it could land on any server
        /// slot and evict another job's prompt cache.
        /// </summary>
        private void ApplyIdSlot(JObject request)
        {
            if (IdSlot is int slotIndex)
                request["id_slot"] = slotIndex;
        }

        /// <summary>
        /// Disposes the current HttpClient and creates a fresh one with the same settings.
        /// Called on <see cref="Configure"/> (a new endpoint may need new settings).
        /// </summary>
        private void RecreateHttpClient()
        {
            var old = _httpClient;
            _httpClient = CreateHttpClient();
            ApplyHttpClientSettings(_httpClient);
            old?.Dispose();
        }

        /// <summary>
        /// Creates an <see cref="HttpClient"/> backed by a <see cref="SocketsHttpHandler"/>.
        /// <see cref="SocketsHttpHandler.PooledConnectionLifetime"/> is
        /// <see cref="TimeSpan.Zero"/>, so a connection is NEVER reused: every request opens a
        /// fresh TCP connection. This is the fix for the H-87 failures (job-199, job-219):
        /// Basalt answers HTTP/1.0 and closes the socket without a <c>Connection: close</c>
        /// header, so <see cref="SocketsHttpHandler"/> still pooled the closing connection and
        /// the chat POST that followed a probe could go out on it —
        /// <see cref="HttpRequestException"/> wrapping <see cref="HttpIOException"/>
        /// "The response ended prematurely (ResponseEnded)". Measured by probe on 2027-01-02:
        /// GET /health then POST, pooled — 1 of 250 failed on loopback, 44 of 250 over the
        /// LAN; POST only — 0 of 250; a <c>Connection: close</c> request header — still 119 of
        /// 600; <c>PooledConnectionLifetime = TimeSpan.Zero</c> — 0 of 1000 on both. The
        /// health probe that once guarded against a stale pooled connection existed only
        /// for that pooling, and is gone with it. Endpoint-specific settings (timeout,
        /// headers, auth) are still applied by <see cref="ApplyHttpClientSettings"/> after
        /// creation.
        /// </summary>
        private HttpClient CreateHttpClient()
        {
            var handler = new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.Zero,
            };
            return new HttpClient(handler)
            {
                Timeout = TimeSpan.FromMinutes(_options.RequestTimeoutMinutes),
            };
        }

        /// <summary>
        /// Detects the context window size using an endpoint appropriate for the configured server type.
        /// Falls back to the hardcoded default (13372) and logs a warning if detection fails.
        /// </summary>
        public async Task DetectContextSizeAsync()
        {
            string serverRoot = _baseUrl.EndsWith("/v1", StringComparison.OrdinalIgnoreCase)
                ? _baseUrl.Substring(0, _baseUrl.Length - 3)
                : _baseUrl;

            // Server-type resolution (before anything else, so streaming/detection branch on the
            // right backend even when context size is manually overridden below):
            //   1. DEVMIND_SERVER_TYPE env override wins outright.
            //   2. Otherwise probe /v1/models for vLLM, then /props for Strata.
            // The /props body the probe read, if any, is reused below for the context size.
            JObject probedProps = null;
            if (TryGetServerTypeOverride(out LlmServerType forcedType))
            {
                ServerType = forcedType;
                DevMindLog.Write($"[DevMind] Server type forced via DEVMIND_SERVER_TYPE: {forcedType}");
            }
            else
            {
                probedProps = await DetectServerTypeAsync(serverRoot).ConfigureAwait(false);
            }

            // A manual override short-circuits detection. Configure() has normally already
            // applied it synchronously, in which case this is a no-op; calling
            // DetectContextSizeAsync() directly (tests, a re-probe) still applies it here.
            // ServerType resolution above has already happened either way — that part is
            // needed whether or not the context size was overridden.
            if (TryApplyManualContextSize())
            {
                // The manual size skips the context probe. Video capability is
                // read lazily by WaitForVideoDetectionAsync when a clip decision
                // actually needs it — the auto-detect probe above usually has
                // already fetched /props, and sessions that never send a clip
                // pay no extra request.
                return;
            }

            if (_options.ShowDebugOutput)
                _pendingDebugLog.Add($"\n[DEBUG] DetectContextSizeAsync() — auto-detecting context size (no manual override)\n");

            LlmServerType serverType = ServerType;

            try
            {
                int detected = 0;
                string url;

                switch (serverType)
                {
                    // Strata mirrors llama-server's /props (default_generation_settings.n_ctx).
                    // Either way, the server-type probe's /props body is reused when it got one.
                    case LlmServerType.LlamaServer:
                        url = serverRoot + "/props";
                        DevMindLog.Write($"[DevMind] Context detection: server=llama-server, endpoint={url}, reused={probedProps != null}");
                        detected = probedProps != null
                            ? ReadLlamaProps(probedProps)
                            : await DetectFromLlamaPropsAsync(url).ConfigureAwait(false);
                        break;

                    case LlmServerType.Strata:
                        url = serverRoot + "/props";
                        DevMindLog.Write($"[DevMind] Context detection: server=Strata, endpoint={url}, reused={probedProps != null}");
                        detected = probedProps != null
                            ? ReadLlamaProps(probedProps)
                            : await DetectFromLlamaPropsAsync(url).ConfigureAwait(false);
                        break;

                    case LlmServerType.LmStudio:
                        url = serverRoot + "/api/v0/models";
                        DevMindLog.Write($"[DevMind] Context detection: server=LM Studio, endpoint={url}");
                        detected = await DetectFromLmStudioModelsAsync(url).ConfigureAwait(false);
                        break;

                    case LlmServerType.Vllm:
                        url = serverRoot + "/v1/models";
                        DevMindLog.Write($"[DevMind] Context detection: server=vLLM, endpoint={url}");
                        detected = await DetectFromVllmModelsAsync(url).ConfigureAwait(false);
                        break;

                    case LlmServerType.Custom:
                        string customPath = _options.CustomContextEndpoint?.Trim() ?? "";
                        url = string.IsNullOrEmpty(customPath)
                            ? serverRoot + "/props"
                            : (customPath.StartsWith("http", StringComparison.OrdinalIgnoreCase)
                                ? customPath
                                : serverRoot + (customPath.StartsWith("/", StringComparison.Ordinal) ? customPath : "/" + customPath));
                        DevMindLog.Write($"[DevMind] Context detection: server=Custom, endpoint={url}");
                        detected = await DetectFromCustomEndpointAsync(url).ConfigureAwait(false);
                        break;

                    default:
                        DevMindLog.Write($"[DevMind] Context detection: unknown server type, using default {_contextSize}");
                        return;
                }

                if (detected > 0)
                {
                    _contextSize = detected;
                    _budget = new ContextBudget(_contextSize);
                    ServerContextSize = detected;          // surface to the status bar
                    DevMindLog.Write($"[DevMind] Context detection: n_ctx={_contextSize}");
                }
                else
                {
                    DevMindLog.Write($"[DevMind] Context detection WARNING: could not read n_ctx from endpoint, using fallback {_contextSize}");
                }
            }
            catch (Exception ex)
            {
                DevMindLog.Write($"[DevMind] Context detection WARNING: exception during detection ({ex.GetType().Name}: {ex.Message}), using fallback {_contextSize}");
            }
        }

        /// <summary>Reads n_ctx from llama-server's GET /props → default_generation_settings.n_ctx.</summary>
        private async Task<int> DetectFromLlamaPropsAsync(string url)
        {
            using var response = await _httpClient.GetAsync(url).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) return 0;
            var content = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
            return ReadLlamaProps(JObject.Parse(content));
        }

        /// <summary>
        /// Takes the model-name hint from a llama-server-style /props body and returns
        /// default_generation_settings.n_ctx, or 0 when it is absent.
        /// </summary>
        private int ReadLlamaProps(JObject data)
        {
            ApplyModelNameHint(data?["model_path"]?.ToString() ?? data?["model_alias"]?.ToString());
            _serverModelId ??= data?["model_alias"]?.ToString();
            if (data != null)
                ApplyVideoCapability(data);
            return data?["default_generation_settings"]?["n_ctx"]?.Value<int>() ?? 0;
        }

        /// <summary>Reads loaded_context_length from LM Studio's GET /api/v0/models for the loaded model.</summary>
        private async Task<int> DetectFromLmStudioModelsAsync(string url)
        {
            using var response = await _httpClient.GetAsync(url).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) return 0;
            var content = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
            var data = JObject.Parse(content);
            if (data?["data"] is JArray models)
            {
                foreach (var model in models)
                {
                    var modelObj = model as JObject;
                    if (modelObj?["state"]?.ToString() == "loaded")
                    {
                        ApplyModelNameHint(modelObj["id"]?.ToString());
                        int? ctx = modelObj["loaded_context_length"]?.Value<int>();
                        if (ctx.HasValue && ctx.Value > 0) return ctx.Value;
                    }
                }
            }
            return 0;
        }

        /// <summary>
        /// Reads max_model_len from vLLM's GET /v1/models. vLLM tags each served model with
        /// <c>owned_by == "vllm"</c>; when the first model carries that tag, its
        /// <c>max_model_len</c> is the context window. Returns 0 if the tag is absent or the
        /// field is missing, so the caller falls back to the default context size.
        /// </summary>
        private async Task<int> DetectFromVllmModelsAsync(string url)
        {
            using var response = await _httpClient.GetAsync(url).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) return 0;
            var content = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
            var data = JObject.Parse(content);
            if (data?["data"] is JArray models && models.Count > 0)
            {
                var first = models[0] as JObject;
                if (first?["owned_by"]?.ToString() == "vllm")
                {
                    ApplyModelNameHint(first["id"]?.ToString());
                    int? ctx = first["max_model_len"]?.Value<int>();
                    if (ctx.HasValue && ctx.Value > 0) return ctx.Value;
                }
            }
            return 0;
        }

        /// <summary>
        /// Reads the <c>DEVMIND_SERVER_TYPE</c> environment override
        /// (<c>vllm</c> | <c>llama</c> | <c>lmstudio</c> | <c>custom</c> | <c>strata</c>, case-insensitive).
        /// Returns <c>true</c> with the mapped <see cref="LlmServerType"/> when set to a recognized
        /// value — taking precedence over startup auto-detection. Returns <c>false</c> when unset,
        /// blank, or unrecognized, in which case auto-detection runs instead. Follows the existing
        /// <c>DEVMIND_ENDPOINT</c> / <c>DEVMIND_API_KEY</c> env convention.
        /// </summary>
        private bool TryGetServerTypeOverride(out LlmServerType serverType)
        {
            serverType = default;
            string raw = Environment.GetEnvironmentVariable("DEVMIND_SERVER_TYPE")?.Trim().ToLowerInvariant();
            if (string.IsNullOrEmpty(raw)) return false;
            switch (raw)
            {
                case "vllm":     serverType = LlmServerType.Vllm;        return true;
                case "llama":    serverType = LlmServerType.LlamaServer; return true;
                case "lmstudio": serverType = LlmServerType.LmStudio;    return true;
                case "custom":   serverType = LlmServerType.Custom;      return true;
                case "strata":   serverType = LlmServerType.Strata;      return true;
                default:
                    DevMindLog.Write($"[DevMind] DEVMIND_SERVER_TYPE='{raw}' not recognized " +
                        "(use vllm|llama|lmstudio|custom|strata) — falling back to auto-detection.");
                    return false;
            }
        }

        /// <summary>
        /// Auto-detects the backend. First GET /v1/models: any model with
        /// <c>owned_by == "vllm"</c> sets <see cref="ServerType"/> to <see cref="LlmServerType.Vllm"/>.
        /// Otherwise GET /props: a <c>build_info</c> starting with "Strata" sets
        /// <see cref="LlmServerType.Strata"/>. Best-effort: each probe leaves the configured server
        /// type untouched on any HTTP/parse failure, so other backends are unaffected.
        /// </summary>
        /// <returns>
        /// The parsed /props body when that probe got one, so llama-server-style context detection
        /// can reuse it instead of fetching /props again; otherwise null.
        /// </returns>
        private async Task<JObject> DetectServerTypeAsync(string serverRoot)
        {
            try
            {
                string url = serverRoot + "/v1/models";
                using var response = await _httpClient.GetAsync(url).ConfigureAwait(false);
                if (response.IsSuccessStatusCode)
                {
                    var content = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                    var data = JObject.Parse(content);
                    if (data?["data"] is JArray models)
                    {
                        _serverModelId = models.Select(m => (m as JObject)?["id"]?.ToString())
                            .FirstOrDefault(id => !string.IsNullOrWhiteSpace(id));
                        foreach (var model in models)
                        {
                            if ((model as JObject)?["owned_by"]?.ToString() == "vllm")
                            {
                                ServerType = LlmServerType.Vllm;
                                DevMindLog.Write("[DevMind] Server type auto-detected: vLLM (owned_by=vllm)");
                                return null;
                            }
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                DevMindLog.Write($"[DevMind] Server type auto-detect skipped ({ex.GetType().Name}: {ex.Message})");
            }

            // Not vLLM. Strata answers /props like llama-server but stamps build_info "Strata <version>".
            try
            {
                string url = serverRoot + "/props";
                using var response = await _httpClient.GetAsync(url).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode) return null;
                var content = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                var props = JObject.Parse(content);
                ApplyVideoCapability(props);
                string buildInfo = props["build_info"]?.Type == JTokenType.String ? (string)props["build_info"] : null;
                if (IsStrataBuildInfo(buildInfo))
                {
                    ServerType = LlmServerType.Strata;
                    DevMindLog.Write($"[DevMind] Server type auto-detected: Strata (build_info={buildInfo})");
                }
                return props;
            }
            catch (Exception ex)
            {
                DevMindLog.Write($"[DevMind] Server type auto-detect (/props) skipped ({ex.GetType().Name}: {ex.Message})");
                return null;
            }
        }

        /// <summary>True when a /props <c>build_info</c> names Strata ("Strata 0.9.1").</summary>
        private static bool IsStrataBuildInfo(string buildInfo)
            => buildInfo != null && buildInfo.StartsWith("Strata", StringComparison.OrdinalIgnoreCase);

        /// <summary>
        /// Reads n_ctx from a custom endpoint — tries root n_ctx first, then
        /// default_generation_settings.n_ctx as a fallback.
        /// </summary>
        private async Task<int> DetectFromCustomEndpointAsync(string url)
        {
            using var response = await _httpClient.GetAsync(url).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) return 0;
            var content = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
            var data = JObject.Parse(content);
            // A custom endpoint that mirrors /props carries the same basalt block.
            ApplyVideoCapability(data);
            int? ctx = data?["n_ctx"]?.Value<int>();
            if (ctx.HasValue && ctx.Value > 0) return ctx.Value;
            ctx = data?["default_generation_settings"]?["n_ctx"]?.Value<int>();
            return ctx.HasValue && ctx.Value > 0 ? ctx.Value : 0;
        }

        /// <summary>
        /// Sends a user message to the LLM and streams the response tokens via callbacks.
        /// </summary>
        /// <param name="userMessage">The user's message text.</param>
        /// <param name="onToken">Called for each streamed token fragment.</param>
        /// <param name="onComplete">Called when the full response has been received.</param>
        /// <param name="onError">Called if an error occurs during the request.</param>
        /// <param name="deferCompression">When true, eviction and budget management are skipped.
        /// Pass true during agentic iterations to preserve the KV cache prefix.</param>
        /// <param name="combinedSystemPrompt">Pre-built combined system prompt (user prompt +
        /// tool catalog + DevMind.md context). When non-null, preferred over
        /// DevMindOptions.Instance.SystemPrompt. Pass null to use the options value (legacy path).</param>
        /// <param name="cancellationToken">Cancellation token to abort the request.</param>
        /// <param name="onToolCallStart">Called at most once per request, on the first streamed
        /// tool_calls delta: the model has stopped reasoning and started a tool call, which no
        /// onToken chunk says. Null (the default) for callers with no use for it.</param>
        public async Task SendMessageAsync(
             string userMessage,
             Action<string> onToken,
             Action onComplete,
             Action<Exception> onError,
             bool deferCompression = false,
             string combinedSystemPrompt = null,
             CancellationToken cancellationToken = default,
             bool forceToolChoiceRequired = false,
             string imageBase64 = null,
             int maxTokens = 0,
             string taskScratchpad = null,
             Action onToolCallStart = null)
        {
            System.Diagnostics.Debug.WriteLine($"[DevMind TRACE] SendMessageAsync ENTER — userMessage length={userMessage?.Length ?? 0}, deferCompression={deferCompression}");

            _historyMutatedThisSend = _historyMutatedBetweenSends;
            _historyMutatedBetweenSends = false;

            // The scratchpad travels as its own message, not inside the system prompt. H-83: a
            // copy is APPENDED when it changes (or as a periodic reminder) just before the
            // request is built, and stays in history like any other message — nothing already
            // sent is moved or removed. See AppendScratchpadCopyIfNeeded.
            // null means "no scratchpad plumbed on this path" (a private side-conversation
            // client) and leaves the stored value alone; "" clears it.
            if (taskScratchpad != null)
                _taskScratchpad = taskScratchpad.Trim();

            // view_image images live for one request: the one that just went out carried them,
            // so they become placeholders now, before compaction and the budget math see history
            // and before this send's own (possibly new transient) images are appended.
            ReleaseTransientImages();

            // H-71: the harness note queued for this request is taken now, so it travels with
            // this send only — whatever happens to the send, the next one does not repeat it.
            string harnessNote = _pendingHarnessNote;
            _pendingHarnessNote = null;

            // Ensure context-size detection has completed before computing budget math.
            // If detection is still in-flight (common on the first message after launch),
            // wait up to 5 seconds. If it times out or the send is cancelled first,
            // proceed with the fallback default and log a warning token.
            bool awaitedDetection = _contextDetectionTask != null;
            if (_contextDetectionTask != null && !_contextDetectionTask.IsCompleted)
            {
                await Task.WhenAny(_contextDetectionTask, Task.Delay(5000, cancellationToken)).ConfigureAwait(false);
                if (!_contextDetectionTask.IsCompleted)
                    onToken($"\n[CONTEXT] Warning: context-size detection timed out — using fallback {_contextSize:N0} tokens.\n");
            }
            _contextDetectionTask = null; // clear after first message; re-set on next Configure()
            if (awaitedDetection) ContextSizeDetected?.Invoke(); // refresh the meter without waiting for a response

            // Resolve the video capability before the drain: the manual-size
            // path skips the startup /props read, so fetch it on demand here —
            // detection has just finished, so this is at most one /props fetch.
            // The drop itself (and its announcement) happens at the drain,
            // where a clip actually stops reaching the model. Read under the
            // lock: the drain clears the list, and a concurrent
            // StagePendingImage must not race this snapshot.
            bool hasVideo = false;
            lock (_pendingImages)
                hasVideo = _pendingImages.Any(p => MediaPartTypeForDataUri(p.DataUri) == "video_url");
            if (hasVideo && !VideoCapabilityKnown)
                await ProbeVideoCapabilityAsync(cancellationToken).ConfigureAwait(false);

            // Flush buffered debug messages from Configure/DetectContextSize/ApplyHttpClientSettings.
            if (_pendingDebugLog.Count > 0)
            {
                foreach (string msg in _pendingDebugLog)
                    onToken(msg);
                _pendingDebugLog.Clear();
            }

            string promptWarning = UpdateSystemPrompt(combinedSystemPrompt);
            if (promptWarning != null)
                onToken(promptWarning);

            // ── Append-only context management ─────────────────────────────────────
            // What you store is what you send. What you send is what the cache sees.
            // No post-append modifications. Budget managed by DROP (removing turns)
            // and pre-append truncation only.

            // Tier 1: Trim stale tool result content in-place — runs ALWAYS, including agentic resubmits
            // If thrashing is detected, escalate to brainwash (full context replacement).
            // The hybrid strategy enables brainwash implicitly: on a backend that re-prefills
            // everything after any edit, deep+rare replacement is the cheap option, not the
            // aggressive one — that is the strategy's core trade.
            bool allowBrainwash = _options.MicroCompactBrainwash
                || EffectiveContextStrategy == ContextStrategy.Hybrid;
            if (allowBrainwash && IsThrashing())
            {
                bool showDebug = _options.ShowDebugOutput;
                string brainwashMsg = await BrainwashContextAsync(showDebug).ConfigureAwait(false);
                if (brainwashMsg != null)
                    onToken(brainwashMsg);
            }
            else
            {
                string compactMsg = await MicroCompactToolResultsAsync().ConfigureAwait(false);
                if (compactMsg != null)
                    onToken(compactMsg);
            }

            // Reset thrashing counter if 3+ turns have passed without compaction
            if (_currentTurn - _lastCompactionTurn >= 3)
                _recentCompactionCount = 0;

            // Drop stale turns before adding the new message. On the hybrid strategy,
            // removals only piggyback on turns that already rebuilt the prefix
            // (compaction/brainwash above) — a standalone eviction would force a full
            // re-prefill just to drop a few stale messages.
            if (!deferCompression
                && (EffectiveContextStrategy != ContextStrategy.Hybrid || _historyMutatedThisSend))
            {
                string evictionMsg = EvictStaleContext();
                if (evictionMsg != null)
                    onToken(evictionMsg);
            }

            // Pre-append budget guard: truncate oversized READs before adding to history
            if (!deferCompression)
            {
                string budgetMsg = null;
                userMessage = ApplyPreAppendBudgetGuard(userMessage, out budgetMsg);
                if (budgetMsg != null)
                    onToken(budgetMsg);
            }

            // Capture the original task prompt on the first real user message
            if (_originalTaskPrompt == null && !userMessage.TrimStart().StartsWith("Continue", StringComparison.OrdinalIgnoreCase))
            {
                _originalTaskPrompt = userMessage;
            }

            // Collect this message's images: the explicit imageBase64 argument first, then
            // everything staged via StagePendingImage (accumulated /image calls, PDF page
            // ranges). The staged list is drained under its lock so a racing send cannot
            // attach the same images twice.
            // The explicit argument has no saved copy, so its path entry is null.
            List<(string DataUri, string SavedPath, bool Transient, int? Page, string SourcePdf)> images = null;
            if (imageBase64 != null)
                images = new List<(string DataUri, string SavedPath, bool Transient, int? Page, string SourcePdf)> { (imageBase64, null, false, null, null) };
            lock (_pendingImages)
            {
                if (_pendingImages.Count > 0)
                {
                    (images ?? (images = new List<(string DataUri, string SavedPath, bool Transient, int? Page, string SourcePdf)>(_pendingImages.Count))).AddRange(_pendingImages);
                    _pendingImages.Clear();
                }
            }

            // Append user message — immutable from this point forward
            if (images != null)
            {
                // Build multimodal content parts array (OpenAI format): text part first,
                // then one image_url part per image, in staging order.
                var parts = new JArray
                {
                    new JObject { ["type"] = "text", ["text"] = userMessage }
                };
                var imagePaths = new List<string>(images.Count);
                var transient = new List<bool>(images.Count);
                var pages = new List<int?>(images.Count);
                var sources = new List<string>(images.Count);
                int droppedClips = 0;
                foreach (var image in images)
                {
                    string partType = MediaPartTypeForDataUri(image.DataUri);
                    // A clip the server cannot read is dropped here — after the
                    // detection await above — with its aligned sidecar entries, so
                    // ImagePaths/TransientImages/Pages/Sources stay 1:1 with parts.
                    if (partType == "video_url" && !SupportsVideo)
                    {
                        droppedClips++;
                        continue;
                    }
                    var part = new JObject { ["type"] = partType };
                    part[partType] = new JObject { ["url"] = image.DataUri };
                    parts.Add(part);
                    imagePaths.Add(image.SavedPath);
                    transient.Add(image.Transient);
                    pages.Add(image.Page);
                    sources.Add(image.SourcePdf);
                }
                // Flags only when some image is transient (pages only when some image is a PDF
                // page, sources only when some image has a source PDF): a message of plain user
                // image attachments keeps all three null, exactly as before view_image existed.
                if (parts.Count > 1)
                    _conversationHistory.Add(new ChatMessage("user", userMessage, _currentTurn, null, null, parts, imagePaths,
                        transient.Contains(true) ? transient : null,
                        pages.Exists(p => p.HasValue) ? pages : null,
                        sources.Exists(s => s != null) ? sources : null));
                else
                    // Every staged item was a clip the server cannot read: text only.
                    _conversationHistory.Add(new ChatMessage("user", userMessage, _currentTurn));
                // Announce the drop at the drain: this is where a clip
                // actually stops reaching the model (unknown capability after
                // a failed probe counts as no video, and is said so here).
                if (droppedClips > 0)
                    onToken("\n[not attached: this model server can't read video — clips not attached; dm-beauty can]\n");
            }
            else
            {
                _conversationHistory.Add(new ChatMessage("user", userMessage, _currentTurn));
            }

            // ── Always-on budget guard ────────────────────────────────────────────
            // Runs on EVERY call including agentic resubmits (deferCompression=true).
            // Context grows fast during agentic iterations; without this guard the
            // window fills up and crashes before TrimConversationHistory can fire.
            // Tool_use sessions use softer thresholds (70%/85%) because tool_call/result
            // groups are heavier per logical turn — earlier trimming prevents cliff-edge drops.
            {
                // Skip soft/hard trim when MicroCompact is the active strategy.
                // MicroCompact handles context pressure at its own threshold.
                // The soft trim interferes by changing the conversation prefix (breaks KV cache
                // on hybrid models like Mamba) and reclaims too little to prevent server 500s.
                int microCompactThreshold = _options.MicroCompactThreshold;
                if (microCompactThreshold > 0)
                {
                    // Let MicroCompact handle it — skip soft/hard trim entirely
                }
                else
                {
                    // Original soft/hard trim logic for when MicroCompact is disabled
                    _budget.Assess(_conversationHistory, EstimateTokens);
                    int totalHistoryTokens = _budget.SystemPromptUsed + _budget.WorkingHistoryUsed + _budget.ProtectedTurnsUsed
                        + EstimateMessageTokens(_conversationHistory[_conversationHistory.Count - 1]);

                    // Detect tool_use session: any "tool" role message in history
                    bool isToolUseSession = false;
                    for (int ti = 1; ti < _conversationHistory.Count; ti++)
                    {
                        if (_conversationHistory[ti].Role == "tool")
                        {
                            isToolUseSession = true;
                            break;
                        }
                    }

                    double hardPct = isToolUseSession ? 0.85 : 0.95;
                    double softPct = isToolUseSession ? 0.70 : 0.80;
                    bool overHard = totalHistoryTokens > (int)(_budget.HistoryHardLimit * hardPct);
                    bool overSoft = totalHistoryTokens > (int)(_budget.HistoryHardLimit * softPct);

                    if (overHard)
                    {
                        // Hard budget: drop 4 oldest turn-groups aggressively without summaries
                        int trimmed = TrimOldestTurns(4, withSummaries: false);
                        if (trimmed > 0)
                        {
                            int kept = Math.Max(0, (_conversationHistory.Count - 2) / 2);
                            onToken($"\n[CONTEXT] Hard trim: dropped {trimmed} messages — {kept} turns remaining.\n");
                        }
                    }
                    else if (overSoft)
                    {
                        // Soft budget: drop 2 oldest turn-groups with summaries
                        int trimmed = TrimOldestTurns(2, withSummaries: true);
                        if (trimmed > 0)
                        {
                            int kept = Math.Max(0, (_conversationHistory.Count - 2) / 2);
                            onToken($"\n[CONTEXT] Soft trim: dropped {trimmed} messages — {kept} turns remaining.\n");
                        }
                    }
                }
            }

            // Use real server context usage when available
            int grandTotal = EstimatePromptTotal();

            // Compare against server's actual context size when known, otherwise use DevMind's budget.
            // The server knows its own limit — ResponseHeadroom is a DevMind concept, not a server constraint.
            int contextCeiling = ServerContextSize > 0 ? ServerContextSize : _budget.HistoryHardLimit;

            // If the estimated total exceeds the safe ceiling, try MicroCompact before aborting
            if (grandTotal > contextCeiling * 0.85 && _options.MicroCompactThreshold > 0)
            {
                string compactLog = await MicroCompactToolResultsAsync().ConfigureAwait(false);
                if (!string.IsNullOrEmpty(compactLog))
                    onToken(compactLog);

                // Re-estimate after compaction
                grandTotal = EstimatePromptTotal();
            }

            if (grandTotal > contextCeiling)
            {
                onToken($"\n[CONTEXT] CRITICAL: Cannot fit in context window — aborting send\n");
                onError(new InvalidOperationException(
                    "Context window is full. The conversation history exceeds the model's context limit. " +
                    "Please start a new conversation (/restart) or reduce task scope."));
                return;
            }

            // Budget display — real server numbers or estimated fallback
            if (LastContextUsed > 0 && ServerContextSize > 0 && _contextDeltas.Count > 0)
            {
                int avgDelta = 0;
                foreach (var d in _contextDeltas) avgDelta += d;
                avgDelta /= _contextDeltas.Count;
                int maxSafe = ServerContextSize - (avgDelta * 3);
                int pct = (int)(LastContextUsed * 100.0 / ServerContextSize);
                onToken($"\n[CONTEXT] {LastContextUsed:N0} / {ServerContextSize:N0} ({pct}%) | Avg delta: {avgDelta:N0} | Safe ceiling: {maxSafe:N0}\n");
            }
            else if (LastContextUsed > 0 && ServerContextSize > 0)
            {
                int pct = (int)(LastContextUsed * 100.0 / ServerContextSize);
                onToken($"\n[CONTEXT] {LastContextUsed:N0} / {ServerContextSize:N0} ({pct}%)\n");
            }
            else if (ServerContextSize > 0)
            {
                // Post-compaction or pre-first-response — estimate against real server size
                int estimated = 0;
                foreach (var msg in _conversationHistory)
                    estimated += EstimateTokens(msg.Content);
                int pct = (int)(estimated * 100.0 / ServerContextSize);
                onToken($"\n[CONTEXT] ~{estimated:N0} / {ServerContextSize:N0} (~{pct}%) [estimated]\n");
            }
            else
            {
                // True first turn — no server info yet, use old budget as temporary fallback
                _budget.Assess(_conversationHistory, EstimateTokens);
                int workingUsed   = _budget.WorkingHistoryUsed;
                int workingLimit  = _budget.WorkingHistoryLimit;
                int headroomLimit = _budget.ResponseHeadroomLimit;
                int workingPct    = workingLimit > 0 ? (int)(workingUsed * 100.0 / workingLimit) : 0;
                onToken($"\n[CONTEXT] Working: {workingUsed:N0} / {workingLimit:N0} ({workingPct}%) | Response headroom: {headroomLimit:N0} reserved\n");
            }

            // No connection-health probe here: with PooledConnectionLifetime =
            // TimeSpan.Zero every POST opens a fresh TCP connection, so there is no
            // stale pooled connection for a probe to guard against (H-87).
            string modelName = _options.ModelName;

            string url = _baseUrl + "/chat/completions";

            try
            {
                // Serialises and POSTs, and on a context-overflow rejection compacts once and
                // re-sends this same turn. Any other failure comes back as the response it
                // was, so the error handling directly below is reached unchanged.
                using var response = await PostWithOverflowRecoveryAsync(
                    modelName, forceToolChoiceRequired, maxTokens, url, onToken,
                    cancellationToken, harnessNote).ConfigureAwait(false);

                // Surface the request URL and the server's error body instead of a bare status
                // code. EnsureSuccessStatusCode() throws "Response status code does not indicate
                // success: 404 (Not Found)." with no clue WHICH url was hit or WHY the server
                // rejected it — useless for diagnosing endpoint/path/model mismatches. Read the
                // body (OpenAI-compatible servers return a JSON error explaining the 404, e.g. an
                // unknown model or route) and include both in the exception.
                if (!response.IsSuccessStatusCode)
                {
                    string errorBody = string.Empty;
                    try { errorBody = await response.Content.ReadAsStringAsync().ConfigureAwait(false); }
                    catch { /* body may be empty or unreadable — fall back to status only */ }

                    string detail = string.IsNullOrWhiteSpace(errorBody)
                        ? "(empty response body)"
                        : errorBody.Trim();
                    throw new HttpRequestException(
                        $"LLM request failed: {(int)response.StatusCode} {response.ReasonPhrase} " +
                        $"— POST {url} — server said: {detail}");
                }

                using var stream = await response.Content.ReadAsStreamAsync().ConfigureAwait(false);
                using var reader = new StreamReader(stream, Encoding.UTF8);

                var fullResponse = new StringBuilder();
                bool firstTokenReceived = false;
                var firstTokenDeadline = DateTime.UtcNow.AddMinutes(
                    _options.FirstTokenTimeoutMinutes);
                string lastDataLine = null; // Track last SSE data line for tool_calls extraction
                // Reasoning-channel state: llama-server emits thinking on the native
                // delta.reasoning_content field (not inline <think> tags). Track whether
                // we are mid-reasoning so we can re-synthesize <think>…</think> boundaries
                // for ThinkFilter and the live token counter (see ParseReasoningDelta).
                bool inReasoning = false;
                // H-87: a reply that ends with neither [DONE] nor a finish_reason was
                // cut off mid-stream, not finished — it must be discarded, not stored.
                bool sawDone = false;
                bool sawFinishReason = false;
                // H-87: set when a chunk carries a non-null top-level "error"
                // (Basalt's failure-after-headers shape, followed by [DONE]).
                string lostCause = null;

                // Reset live running usage for this response — updated per-chunk from
                // usage.completion_tokens / usage.prompt_tokens (see ParseLiveUsage).
                LiveGeneratedTokens = 0;
                LivePromptTokens = 0;
                LiveTokensPerSecond = 0;

                // Reset the per-request usage record BEFORE reading this response, so a
                // request that returns no usage reports null (not the previous request's
                // counts) and failed/cancelled sends contribute nothing to the job totals.
                LastRequestUsage = null;

                // Reset per-response reasoning accumulator — upstream of ThinkFilter so the
                // corpus captures what the model reasoned regardless of the display switch.
                _reasoningBuilder.Clear();

                // vLLM wall-clock timing — stamped on the first SSE chunk below (0 = unstamped).
                _streamStartMs = 0;

                // Client-side live fallback state (see UpdateClientLiveFallback).
                _serverLiveDataSeen = false;
                _clientLiveChunks = 0;
                _clientFirstTokenMs = 0;

                // Accumulate tool calls across SSE delta chunks.
                // llama-server streams tool_calls incrementally:
                //   chunk 1: id, name, arguments="" (start)
                //   chunk N: arguments partial string (append)
                //   final:   empty delta with finish_reason="tool_calls"
                // We accumulate per-index: id, name, arguments (concatenated).
                JArray accumulatedToolCalls = null;
                // Per-index argument builders — tool call index → accumulated arguments string
                var toolCallArgBuilders = new Dictionary<int, StringBuilder>();
                // Per-index metadata (id, name) — captured from the first chunk for each index
                var toolCallMeta = new Dictionary<int, JObject>();

                try
                {
                while (true)
                {
                    Task<string> readTask = reader.ReadLineAsync();

                    if (!firstTokenReceived)
                    {
                        // Phase 1: race each read against the first-token deadline.
                        var remaining = firstTokenDeadline - DateTime.UtcNow;
                        if (remaining <= TimeSpan.Zero)
                            throw new TimeoutException(
                                $"No response received within {_options.FirstTokenTimeoutMinutes} minute(s). " +
                                "The server may still be processing the prompt. " +
                                "Increase 'First Token Timeout' in Tools > Options > DevMind.");

                        var timeoutTask = Task.Delay(remaining, cancellationToken);
                        var winner = await Task.WhenAny(readTask, timeoutTask).ConfigureAwait(false);

                        if (winner == timeoutTask)
                        {
                            // If user cancelled, ThrowIfCancellationRequested gives clean exit.
                            cancellationToken.ThrowIfCancellationRequested();
                            throw new TimeoutException(
                                $"No response received within {_options.FirstTokenTimeoutMinutes} minute(s). " +
                                "The server may still be processing the prompt. " +
                                "Increase 'First Token Timeout' in Tools > Options > DevMind.");
                        }
                    }

                    // Phase 2 (after first token): race each read against a short
                    // cancellation-aware delay so Stop responds promptly even when
                    // the server holds the connection open between SSE lines.
                    if (firstTokenReceived)
                    {
                        while (!readTask.IsCompleted)
                        {
                            var pollTask = Task.Delay(500, cancellationToken);
                            await Task.WhenAny(readTask, pollTask).ConfigureAwait(false);
                            cancellationToken.ThrowIfCancellationRequested();
                        }
                    }

                    string line = await readTask.ConfigureAwait(false);
                    if (line == null)
                        break;

                    cancellationToken.ThrowIfCancellationRequested();

                    if (!line.StartsWith("data: ", StringComparison.Ordinal))
                        continue;

                    string data = line.Substring(6).Trim();

                    if (data == "[DONE]")
                    {
                        sawDone = true;
                        break;
                    }

                    // H-87: Basalt reports every failure after the headers as a
                    // data chunk with a non-null top-level "error", then [DONE]
                    // — without this, the half-written reply would be stored
                    // (and a half-written tool call run). Stop reading; the lost
                    // check below discards it.
                    if (TryGetServerError(data, out string serverError))
                    {
                        lostCause = "server error: " + serverError;
                        break;
                    }

                    lastDataLine = data;
                    if (HasFinishReason(data)) sawFinishReason = true;
                    StreamDataReceived?.Invoke();

                    // Live running usage — llama-server attaches an incrementing usage object
                    // (completion_tokens / prompt_tokens) to every streamed chunk. This is the
                    // reliable real-time output counter: it advances on content, reasoning, AND
                    // tool_call chunks, where a content-delta count would sit at 0.
                    ParseLiveUsage(data);

                    // vLLM: fold each chunk's usage.prompt_tokens into LastContextUsed (vLLM's
                    // analogue of n_past). ik_llama.cpp paths are untouched — they finalize from
                    // server timings below. (Wall-clock tok/s is stamped at the first token below.)
                    if (ServerType == LlmServerType.Vllm)
                        ParseVllmUsage(data);

                    // Reasoning tokens arrive on delta.reasoning_content; visible tokens on
                    // delta.content. Re-synthesize <think>…</think> boundaries so ThinkFilter
                    // and the live token counter (onToken) see reasoning exactly as they would
                    // an inline-tagged stream. Reasoning is fed through onToken (counted +
                    // displayed) but NOT appended to fullResponse — it stays out of history.
                    string reasoning = ParseReasoningDelta(data);
                    if (reasoning != null)
                    {
                        if (!inReasoning) { inReasoning = true; onToken("\u003Cthink\u003E"); }
                        firstTokenReceived = true;
                        _reasoningBuilder.Append(reasoning);
                        onToken(reasoning);
                    }

                    string token = ParseContentDelta(data);
                    if (token != null)
                    {
                        if (inReasoning) { inReasoning = false; onToken("</think>"); }
                        firstTokenReceived = true;
                        fullResponse.Append(token);
                        onToken(token);
                    }

                    // vLLM wall-clock tok/s: stamp the FIRST chunk that actually yields a token
                    // (content or reasoning), mirroring _firstTokenMs in OnStreamToken. Starting
                    // the clock here (not on the first raw SSE line) excludes prefill/TTFT from the
                    // tok/s denominator, which otherwise drags the rate far below true decode speed.
                    if (ServerType == LlmServerType.Vllm && _streamStartMs == 0 && (reasoning != null || token != null))
                        _streamStartMs = Environment.TickCount64;

                    // Accumulate streamed tool_calls deltas
                    bool hadToolCall = toolCallMeta.Count > 0;
                    bool toolCallDelta = AccumulateToolCallDelta(data, toolCallArgBuilders, toolCallMeta);

                    // Client-side live counter for backends that send no per-chunk timings/usage.
                    // Empty deltas (the role-only opener's content:"") carry no token and are not
                    // counted. Dormant once ParseLiveUsage has seen server live data this stream.
                    if (!string.IsNullOrEmpty(reasoning) || !string.IsNullOrEmpty(token) || toolCallDelta)
                        UpdateClientLiveFallback();

                    // The first tool_calls delta ends the reasoning exactly as a content delta
                    // does: close the synthetic think block (or everything after it — status
                    // lines included — reads as thought), then say a tool call has started, since
                    // its arguments never pass through onToken and nothing else would.
                    if (!hadToolCall && toolCallMeta.Count > 0)
                    {
                        if (inReasoning) { inReasoning = false; onToken("</think>"); }
                        onToolCallStart?.Invoke();
                    }
                }
                }
                catch (IOException ex) when (!cancellationToken.IsCancellationRequested)
                {
                    // H-87: the socket died mid-reply. The partial reply is
                    // discarded — nothing below this point runs, so no assistant
                    // message is stored and no tool call from it executes. The
                    // headless loop writes the transcript line and journal
                    // entry from the exception's Cause, once.
                    throw new ReplyLostException(
                        "Connection lost during the reply: the stream died mid-reply (" + ex.Message + ")",
                        "stream died mid-reply: " + ex.Message, ex);
                }

                // H-87: a server error event, or EOF without a terminal marker,
                // is a lost reply, not a complete one. A server that closes
                // after a finish_reason (no [DONE]) is legitimate and passes on
                // sawFinishReason; a server that sends [DONE] without a
                // finish_reason passes on sawDone. Only a stream with neither
                // (or with a server error) was cut off.
                if (lostCause != null || (!sawDone && !sawFinishReason))
                {
                    if (lostCause == null)
                        lostCause = "stream ended without [DONE] or a finish_reason";
                    throw new ReplyLostException(
                        "Connection lost during the reply: " + lostCause, lostCause);
                }

                // Build accumulated tool calls from streamed deltas
                accumulatedToolCalls = BuildAccumulatedToolCalls(toolCallArgBuilders, toolCallMeta);

                // Check for tool_calls in the SSE stream
                if (_options.ShowDebugOutput)
                    onToken($"\n[DIAG-SSE] lastDataLine: {(lastDataLine?.Length > 500 ? lastDataLine.Substring(0, 500) + "..." : lastDataLine)}\n");
                if (_options.ShowDebugOutput)
                    onToken($"\n[DIAG-TOOLS] Accumulated {accumulatedToolCalls?.Count ?? 0} tool call(s)\n");

                // ── Parse server timings from lastDataLine ────────────────────
                // vLLM reports no server-side timings — finalize tok/s from wall-clock instead.
                if (ServerType == LlmServerType.Vllm)
                    FinalizeVllmTimings(lastDataLine);
                else
                {
                    ParseTimings(lastDataLine);
                    // Fallback for OpenAI-compatible servers that report usage but no
                    // llama.cpp timings block: ParseTimings left LastRequestUsage null,
                    // so read the terminal chunk's usage object directly. When timings
                    // WERE present, ParseTimings already set the record (and wins — its
                    // prompt_n/cache_n/predicted_n are the authoritative per-request split).
                    if (LastRequestUsage == null)
                        ParseFinalChunkUsage(lastDataLine);
                }

                // The client fallback ran this stream (the server sent no live data before its
                // terminal chunk): its chunk count is an estimate that can land a few tokens over
                // the true count, and the monotonic max() in ParseTimings would keep the overshoot.
                // Snap the live counter to the server's authoritative completion count.
                if (_clientLiveChunks > 0 && LastRequestUsage?.Completion is int finalCompletion && finalCompletion > 0)
                    LiveGeneratedTokens = finalCompletion;

                // Emit visible status if model responded with tool calls but no content
                if (accumulatedToolCalls != null && accumulatedToolCalls.Count > 0 && string.IsNullOrWhiteSpace(fullResponse.ToString()))
                    onToken("\n[TOOL_USE] Processing tool call(s)...\n");

                LastToolCalls = null;
                JArray rawToolCalls = null;
                var argumentRepairNotes = new List<string>();

                // Priority 1: Use accumulated tool calls from streamed deltas
                if (accumulatedToolCalls != null && accumulatedToolCalls.Count > 0)
                {
                    LastToolCalls = ParseToolCallsFromArray(accumulatedToolCalls, argumentRepairNotes);
                    rawToolCalls = accumulatedToolCalls;
                }

                // Priority 2: Fallback — check lastDataLine for non-streamed message.tool_calls
                if (LastToolCalls == null && lastDataLine != null)
                {
                    var parseResult = ParseToolCalls(lastDataLine, argumentRepairNotes);
                    if (parseResult != null && parseResult.Count > 0)
                    {
                        LastToolCalls = parseResult;
                        rawToolCalls = ExtractRawToolCalls(lastDataLine);

                        // Non-streamed servers deliver reasoning_content on the single
                        // tool_calls chunk instead of streamed deltas: if the streaming
                        // accumulator is empty, this is the only reasoning this send had.
                        if (_reasoningBuilder.Length == 0)
                        {
                            string thinking = parseResult[0]?.ThinkingText;
                            if (!string.IsNullOrEmpty(thinking))
                                _reasoningBuilder.Append(thinking);
                        }
                    }
                }

                // Surface any argument repair to the operator AND to the durable log. A
                // truncated payload that the ladder quietly rescued is still evidence — a
                // token limit set too low, or a template wrapping arguments in a fence —
                // and repeated repairs are only readable as a pattern if each one is visible.
                foreach (string note in argumentRepairNotes)
                {
                    onToken("\n" + note + "\n");
                    DevMindLog.Write(note);
                }

                // Guarantee history holds only valid-JSON tool-call arguments so a malformed
                // stream (truncated/duplicated fragments, or an Ollama-native object) can't
                // poison later replays to vLLM. See SanitizeToolCallArguments.
                rawToolCalls = SanitizeToolCallArguments(rawToolCalls);

                _conversationHistory.Add(new ChatMessage("assistant", fullResponse.ToString(),
                    _currentTurn, toolCalls: rawToolCalls));

                // Expose raw assistant text for history persistence (no TUI decorations).
                LastAssistantText = fullResponse.ToString();

                // Publish the reasoning captured this send. Empty when the model produced
                // no reasoning_content deltas — that is information, not an error.
                LastReasoning = _reasoningBuilder.ToString();

                // ── Emit server timings status line ─────────────────────────
                if (LastGeneratedTokens > 0
                    && (_options.ShowContextBudget || _options.ShowDebugOutput))
                {
                    double genSec = LastGeneratedMs / 1000.0;
                    double tokPerSec = genSec > 0 ? LastGeneratedTokens / genSec : 0;
                    int ctxTotal = EffectiveContextWindow;
                    int ctxPct = ctxTotal > 0 ? (int)(LastContextUsed * 100.0 / ctxTotal) : 0;
                    string deltaStr = LastContextDelta > 0 ? $" | delta +{LastContextDelta:N0}" : "";
                    string reuseStr = "";
                    if (CacheReuse.LastReuseRatio >= 0)
                    {
                        reuseStr = $" | reuse {CacheReuse.LastReuseRatio * 100:F0}%";
                        if (CacheReuse.LastTurnWasRebuild)
                            reuseStr += " (rebuild)";
                    }
                    onToken($"\n[LLM] {LastGeneratedTokens:N0} tok in {genSec:F1}s ({tokPerSec:F1} tok/s) | Prompt: {LastContextUsed:N0} / {ctxTotal:N0} ({ctxPct}%){deltaStr}{reuseStr}\n");
                }

                onComplete();
            }
            catch (OperationCanceledException)
            {
                // Cancelled by user - don't report as error
            }
            catch (Exception ex)
            {
                // A failed send used to leave one [ERROR] line in the transcript and nothing on
                // disk. When the server itself dies mid-session (a CUDA allocation failing under
                // another process's load, say) the transcript line is gone with the window, and
                // the only record that anything happened is a gap in the training log. The
                // innermost message is the one that names the cause: the socket error under an
                // HttpRequestException, not the wrapper.
                Exception root = ex;
                while (root.InnerException != null) root = root.InnerException;
                DevMindLog.Write($"[DevMind] LLM request FAILED: {ex.GetType().Name}: {ex.Message}"
                    + (ReferenceEquals(root, ex) ? "" : $" <- {root.GetType().Name}: {root.Message}")
                    + $" | endpoint={_baseUrl} n_past={LastContextUsed} turn={_currentTurn}");
                onError(ex);
            }
        }

        /// <summary>
        /// Tests the connection to the configured LLM endpoint by querying the models list.
        /// </summary>
        /// <returns><c>true</c> if the endpoint is reachable; otherwise <c>false</c>.</returns>
        public async Task<bool> TestConnectionAsync()
        {
            try
            {
                string url = _baseUrl + "/models";
                using var response = await _httpClient.GetAsync(url).ConfigureAwait(false);
                return response.IsSuccessStatusCode;
            }
            catch
            {
                return false;
            }
        }

        /// <summary>Gets the current task scratchpad content.</summary>
        public string TaskScratchpad => _taskScratchpad;

        /// <summary>Gets the current turn number.</summary>
        public int CurrentTurn => _currentTurn;

        /// <summary>Gets the last compaction summary (null if no compaction has fired this session).</summary>
        public string LastCompactionSummary => _compactionSummaries.Count > 0 ? _compactionSummaries[_compactionSummaries.Count - 1] : null;

        /// <summary>Gets the system prompt content (index 0 of conversation history).</summary>
        public string SystemPromptContent => _conversationHistory.Count > 0 ? _conversationHistory[0].Content : null;

        /// <summary>
        /// Advances the turn counter. Call this once per user-initiated send from the input box.
        /// Do NOT call for agentic resubmits — those share the current turn.
        /// </summary>
        public void IncrementTurn() => _currentTurn++;

        /// <summary>
        /// Scans appended content for file section headers and tracks them as completed.
        /// Call after a successful append to a markdown output file.
        /// </summary>
        public void TrackCompletedFiles(string appendedContent)
        {
            if (string.IsNullOrEmpty(appendedContent)) return;

            foreach (Match match in _completedFileHeaderPattern.Matches(appendedContent))
            {
                string fileName = match.Groups[1].Value.Trim();
                if (!_completedFiles.Contains(fileName))
                    _completedFiles.Add(fileName);
            }

            // Cap the list so it cannot grow unbounded over a long session (it is also inlined into
            // brainwash/summary prompts). Drop the oldest entries past the cap.
            while (_completedFiles.Count > MaxCompletedFiles)
                _completedFiles.RemoveAt(0);
        }

        /// <summary>
        /// Clears the conversation history and resets to the system prompt only.
        /// </summary>
        /// <param name="preserveScratchpad">When true, the task scratchpad is preserved across the
        /// reset so block-by-block step state survives the context clear between steps.</param>
        public void ClearHistory(bool preserveScratchpad = false)
        {
            _conversationHistory.Clear();
            _conversationHistory.Add(new ChatMessage("system", GetSystemPrompt()));
            _historyMutatedBetweenSends = true; // /new runs between sends; taint the NEXT send
            _filesReadThisSession.Clear();
            NearlineCache.Clear();
            _microCompactWatermark = 0;
            LastContextUsed = 0;
            LastCachedPromptTokens = 0;
            _lastServerCountIndex = 0;
            _previousContextUsed = 0;
            _contextDeltas.Clear();
            _originalTaskPrompt = null;
            _recentCompactionCount = 0;
            _lastCompactionTurn = 0;
            _compactionSummaries.Clear();
            _reasoningBuilder.Clear();
            _completedFiles.Clear();
            _droppedMessageCount = 0;
            _recentDropSnippets.Clear();
            if (!preserveScratchpad)
            {
                _taskScratchpad = "";
                _currentTurn = 0;
            }
        }

       /// <summary>
        /// Prepends messages into the conversation history (after the system prompt).
        /// Used by /resume to load prior session messages into context.
        /// KNOWN LIMITATION: text-only by design — multimodal ContentParts (images) are not
        /// persisted by the history store and are not restored here. A resumed session keeps
        /// the model's prior text analysis of any image but not the image itself; re-attach
        /// with /image if the image is still needed. Persisting megabyte-scale base64 payloads
        /// in the history DB was judged not worth it for a resume path that rarely needs the
        /// raw pixels back.
        /// </summary>
        public void PrependMessages(string[] roles, string[] contents)
        {
            if (roles == null || contents == null || roles.Length != contents.Length) return;
            // Insert after the system prompt (index 0) at the current position 1.
            int insertAt = 1;
            for (int i = 0; i < roles.Length; i++)
            {
                _conversationHistory.Insert(insertAt, new ChatMessage(roles[i], contents[i], _currentTurn));
                insertAt++;
            }
        }

        /// <summary>Snapshot (copy) of the conversation history, for tests that assert on the
        /// stored messages themselves (e.g. <see cref="ChatMessage.ImagePaths"/>), which the
        /// request JSON does not show.</summary>
        internal IReadOnlyList<ChatMessage> HistorySnapshotForTests() => _conversationHistory.ToArray();

        /// <summary>
        /// Replaces every image part in history with a text placeholder naming the image's
        /// saved copy (<see cref="ChatMessage.WithImagesReleased"/>), so images stop being
        /// resent — and stop consuming context — on every later request. The TUI calls this
        /// after each completed turn; the saved files keep the pixels.
        /// <para>
        /// Rewrites in place, as MicroCompact does, on the same single-sender discipline (no
        /// lock: history is only touched by the one in-flight send or between sends). Called
        /// between sends, so it taints the NEXT send's cache-reuse sample the way ClearHistory
        /// does — the prefix changed from the first image message onward and the server
        /// re-prefills from there once. LastContextUsed still counts the images until that
        /// response arrives, so the pre-send estimate is overstated (more conservative) for
        /// one request.
        /// </para>
        /// <para>
        /// Structural harness messages (scratchpad, harness note) are skipped: they are built
        /// text-only and rebuilt every send, so they never carry images, and rewriting one would
        /// drop its marker flag.
        /// </para>
        /// </summary>
        /// <returns>The number of image parts removed; 0 when history holds none (idempotent).</returns>
        public int DropImagesFromHistory()
        {
            int removed = 0;
            for (int i = 0; i < _conversationHistory.Count; i++)
            {
                var msg = _conversationHistory[i];
                if (msg.ContentParts == null || msg.IsScratchpad || msg.IsHarnessNote)
                    continue;
                var released = msg.WithImagesReleased(out int count);
                if (count == 0)
                    continue;
                _conversationHistory[i] = released;
                removed += count;
            }
            if (removed > 0)
                _historyMutatedBetweenSends = true;
            return removed;
        }

        /// <summary>
        /// Replaces every TRANSIENT image in history (staged by view_image, flagged in
        /// <see cref="ChatMessage.TransientImages"/>) with its placeholder, leaving user-attached
        /// images where they are (<see cref="ChatMessage.WithTransientImagesReleased"/>). Runs at
        /// the start of every <see cref="SendMessageAsync"/>: the request that carried a transient
        /// image has been sent, so each one is in exactly one request — the one where the model
        /// first sees it. Same skips and in-place discipline as <see cref="DropImagesFromHistory"/>;
        /// called inside a send, so it taints THIS send's cache-reuse sample.
        /// </summary>
        /// <returns>The number of images released.</returns>
        internal int ReleaseTransientImages()
        {
            int removed = 0;
            for (int i = 0; i < _conversationHistory.Count; i++)
            {
                var msg = _conversationHistory[i];
                if (msg.TransientImages == null || msg.IsScratchpad || msg.IsHarnessNote)
                    continue;
                var released = msg.WithTransientImagesReleased(out int count);
                if (count == 0)
                    continue;
                _conversationHistory[i] = released;
                removed += count;
            }
            if (removed > 0)
                _historyMutatedThisSend = true;
            return removed;
        }

        /// <summary>Read-only access to the file content cache for host-layer operations.</summary>
        public FileContentCache FileCache => _fileCache;

        /// <summary>
        /// Marks a file as read this session. Returns true if the file was already read
        /// (caller should use outline mode); false if this is the first read (send full content).
        /// </summary>
        public bool MarkFileRead(string fileNameOnly)
        {
            bool alreadyRead = _filesReadThisSession.Contains(fileNameOnly);
            _filesReadThisSession.Add(fileNameOnly);
            return alreadyRead;
        }


        /// <summary>
        /// Serialises and sends one chat request, recovering from a context-window rejection
        /// by compacting once and re-sending the same turn. Returns the response the caller
        /// should handle: a successful one, or a failed one that is NOT an overflow, so the
        /// caller's existing error path builds exactly the exception it always built.
        /// </summary>
        /// <remarks>
        /// <para>
        /// Why this exists: a rejection for size is the only failure DevMind can act on
        /// mechanically, and the only moment it is handed a MEASURED prompt size instead of
        /// its own chars/4 estimate. Before this, that rejection reached onError and ended the
        /// turn — the job died holding the exact number that would have told it what to drop.
        /// </para>
        /// <para>
        /// Exactly one recovery attempt, and only when the compaction actually shrank the
        /// prompt. Re-sending a request the compaction did not change is not a retry, it is a
        /// loop against a server that has already answered; and a second rejection means the
        /// mechanical fix was not enough, which the operator needs told rather than retried.
        /// </para>
        /// <para>
        /// The user message is NOT re-appended between attempts. It was added to history
        /// before the send and nothing removes it on failure, so re-adding it would put two
        /// consecutive user turns on the wire.
        /// </para>
        /// <para>
        /// No connection-health probe before the retry — there is none any more (H-87).
        /// The rejection arrives with <c>Connection: close</c>, and every request opens a
        /// fresh connection (<c>PooledConnectionLifetime = TimeSpan.Zero</c>), so the retry
        /// opens a fresh one by itself. The
        /// integration tests run a real HttpClient against a server that closes the connection
        /// on the rejection, so this is measured rather than assumed.
        /// </para>
        /// </remarks>
        private async Task<HttpResponseMessage> PostWithOverflowRecoveryAsync(
            string modelName,
            bool forceToolChoiceRequired,
            int maxTokens,
            string url,
            Action<string> onToken,
            CancellationToken cancellationToken,
            string harnessNote = null)
        {
            int reclaimedOnRetry = 0;

            // Bounded by the attempt check below rather than by the loop condition, so there
            // is no path that leaves the loop without either a response or an exception.
            for (int attempt = 0; ; attempt++)
            {
                // H-87: the pre-output retry safety net. A failure before any output
                // arrived — no response at all, or a 502/503/504 — re-sends the same
                // request after a wait, at most RequestRetryPolicy.MaxRetries times.
                // Its counter is separate from the overflow attempt counter above:
                // one send can recover from an overflow AND use retries. The wait
                // uses the send's token, so a job cancel or an override steer ends
                // it at once, exactly as during a request.
                // After every compaction/eviction pass, and immediately before the
                // request is serialized: whatever those passes dropped, the request
                // carries the current scratchpad (AppendScratchpadCopyIfNeeded).
                // Once per overflow attempt, ABOVE the pre-output retry loop —
                // inside it, every retry of a large new message would append
                // another copy to history.
                AppendScratchpadCopyIfNeeded();

                HttpResponseMessage response = null;
                for (int retry = 0; ; retry++)
                {
                    // The H-71 note is on the wire for this request and nowhere else: inserted
                    // beside the scratchpad, and out of history again as soon as the payload is
                    // built, so no compaction pass and no later request ever sees it. Re-inserted
                    // per retry attempt, so it is on the wire exactly once per attempt.
                    InsertHarnessNoteMessage(harnessNote);
                    string requestJson;
                    try
                    {
                        requestJson = BuildRequestJson(modelName, forceToolChoiceRequired, maxTokens);
                    }
                    finally
                    {
                        RemoveHarnessNoteMessage();
                    }

                    var request = new HttpRequestMessage(HttpMethod.Post, url)
                    {
                        Content = new StringContent(requestJson, Encoding.UTF8, "application/json")
                    };
                    // Stamped inside the loop, so the overflow-recovery retry and every
                    // H-87 retry carry it too.
                    ApplyJobIdHeader(request);

                    System.Diagnostics.Debug.WriteLine($"[DevMind TRACE] About to POST to {url} — requestJson length={requestJson.Length}");

                    try
                    {
                        response = await _httpClient.SendAsync(
                            request,
                            HttpCompletionOption.ResponseHeadersRead,
                            cancellationToken).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (RequestRetryPolicy.IsRetriableException(ex, cancellationToken))
                    {
                        if (retry >= RequestRetryPolicy.MaxRetries)
                        {
                            // The bare HttpRequestException message names no cause;
                            // include the innermost error (the socket failure under
                            // it), unless it says the same thing as the wrapper.
                            throw new HttpRequestException(
                                "LLM request failed after " + (retry + 1) + " attempts: "
                                + InnermostDescription(ex),
                                ex);
                        }
                        await RetryThenWaitAsync(retry, InnermostDescription(ex),
                            onToken, cancellationToken).ConfigureAwait(false);
                        continue;
                    }

                    // A transient gateway status: re-send — unless the retries are
                    // used up, in which case the response goes back exactly as
                    // before and the caller builds its usual status error from it.
                    // No body read before Dispose: there is no cancellation token
                    // on the read and nothing consumes the body.
                    if (RequestRetryPolicy.IsRetriableStatus((int)response.StatusCode)
                        && retry < RequestRetryPolicy.MaxRetries)
                    {
                        string cause = "HTTP " + (int)response.StatusCode + " " + response.ReasonPhrase;
                        response.Dispose();
                        await RetryThenWaitAsync(retry, cause, onToken, cancellationToken).ConfigureAwait(false);
                        continue;
                    }
                    break;
                }

                if (response.IsSuccessStatusCode)
                    return response;

                // Read (and so buffer) the error body here. The caller reads it again to build
                // its exception; HttpContent buffers on the first read, so both see the same
                // bytes and the caller's message is byte-for-byte what it has always been.
                string errorBody = string.Empty;
                try { errorBody = await response.Content.ReadAsStringAsync().ConfigureAwait(false); }
                catch { /* body may be empty or unreadable — TryParse handles that as "not ours" */ }

                if (!ContextOverflow.TryParse((int)response.StatusCode, errorBody, out var info))
                    return response;

                if (attempt >= 1)
                {
                    response.Dispose();
                    throw OverflowRecoveryFailed(info, reclaimedOnRetry, nothingToCompact: false);
                }

                response.Dispose();

                onToken($"\n[CONTEXT] Server rejected the request: {info.PromptTokens:N0} tokens " +
                        $"against {info.ContextSize:N0}. Forcing compaction and retrying once.\n");

                // The scratchpad copy stays in history through this forced compaction: the
                // next attempt's AppendScratchpadCopyIfNeeded re-appends it if the compaction
                // dropped it, and adds nothing if it survived (H-83).



                // How far over the ceiling the server measured this prompt, plus room for the
                // reply. Both numbers absent (an overflow reported without counts) leaves this
                // at 0 and the watermark alone decides.
                int responseHeadroom = maxTokens > 0 ? maxTokens : ResponseHeadroomTokens;
                int needed = info.PromptTokens > 0 && info.ContextSize > 0
                    ? Math.Max(0, info.PromptTokens - info.ContextSize + responseHeadroom)
                    : 0;

                int beforeTokens = EstimateHistoryTokens();
                string compactLog = await MicroCompactToolResultsAsync(force: true, neededTokens: needed)
                    .ConfigureAwait(false);
                if (!string.IsNullOrEmpty(compactLog))
                    onToken(compactLog);
                reclaimedOnRetry = beforeTokens - EstimateHistoryTokens();

                if (reclaimedOnRetry <= 0)
                    throw OverflowRecoveryFailed(info, 0, nothingToCompact: true);

                onToken($"\n[CONTEXT] Reclaimed ~{reclaimedOnRetry:N0} tokens; retrying.\n");
            }
        }

        /// <summary>
        /// H-87: reports one pre-output retry (headless: transcript + journal via
        /// <see cref="RetryNotice"/>; other callers: an <c>onToken</c> line) and
        /// waits <see cref="RequestRetryPolicy.DelayFor(int)"/> for the retry,
        /// on the send's token so a cancel or override steer ends the wait at once.
        /// </summary>
        private async Task RetryThenWaitAsync(int retry, string cause, Action<string> onToken,
            CancellationToken cancellationToken)
        {
            TimeSpan delay = RequestRetryPolicy.DelayFor(retry);
            string detail = "request retry " + (retry + 1) + " of " + RequestRetryPolicy.MaxRetries
                + " after " + delay.TotalSeconds.ToString("0.#", System.Globalization.CultureInfo.InvariantCulture) + "s"
                + " (" + cause + ")";
            if (RetryNotice != null)
                RetryNotice(detail);
            else
                onToken("\n[LLM] " + detail + ".\n");
            await RetryWaitAsync(delay, cancellationToken).ConfigureAwait(false);
        }

        /// <summary>
        /// True when an SSE data chunk carries a non-null, non-empty
        /// <c>choices[0].finish_reason</c> — the terminal marker that makes a
        /// stream ending without <c>[DONE]</c> a complete reply, not a lost one.
        /// </summary>
        private static bool HasFinishReason(string data)
        {
            try
            {
                var choice = JObject.Parse(data)?["choices"]?[0];
                string reason = choice?["finish_reason"]?.ToString();
                return !string.IsNullOrEmpty(reason);
            }
            catch { return false; }
        }

        /// <summary>
        /// True when an SSE data chunk carries a non-null top-level <c>error</c> —
        /// Basalt's shape for every failure after the headers, sent as
        /// <c>data: {"error":{"message":"…"}}</c> (or a plain string) then
        /// <c>[DONE]</c>. Returns the server's message. A chunk with no
        /// <c>error</c>, or an explicit <c>"error":null</c>, is not one.
        /// </summary>
        private static bool TryGetServerError(string data, out string message)
        {
            message = null;
            try
            {
                var root = JObject.Parse(data);
                var error = root["error"];
                if (error == null || error.Type == JTokenType.Null) return false;
                string text = error.Type == JTokenType.String
                    ? (string)error
                    : error["message"]?.ToString();
                // No readable message: show the whole error object rather than miss the failure.
                if (string.IsNullOrWhiteSpace(text) && error.HasValues)
                    text = error.ToString(Formatting.None);
                if (string.IsNullOrWhiteSpace(text)) return false;
                message = text;
                return true;
            }
            catch { return false; }
        }

        /// <summary>
        /// <c>Type: Message</c> of the outermost exception, plus
        /// <c> &lt;- Type: Message</c> for the innermost when it is a different
        /// exception — the socket failure under an HttpRequestException is
        /// the cause an operator reads. When the innermost says exactly what
        /// the outermost already said, it is printed once, not twice.
        /// </summary>
        internal static string InnermostDescription(Exception ex)
        {
            Exception root = ex;
            while (root.InnerException != null) root = root.InnerException;
            if (ReferenceEquals(root, ex)
                || string.Equals(root.Message, ex.Message, StringComparison.Ordinal))
                return ex.GetType().Name + ": " + ex.Message;
            return ex.GetType().Name + ": " + ex.Message
                + " <- " + root.GetType().Name + ": " + root.Message;
        }

        /// <summary>
        /// The failure an operator reads when recovery ran and did not work. It names the
        /// server's own numbers and what was attempted, because the alternative — a bare HTTP
        /// error — reads as a network fault and sends the reader to the wrong problem.
        /// </summary>
        private static InvalidOperationException OverflowRecoveryFailed(
            ContextOverflowInfo info, int reclaimed, bool nothingToCompact)
        {
            string attempted = nothingToCompact
                ? "A forced compaction could reclaim nothing, so the request was not re-sent."
                : $"A forced compaction reclaimed ~{reclaimed:N0} tokens and the retried request was rejected again.";

            return new InvalidOperationException(
                "The server rejected the request as exceeding its context window: " +
                $"{info.PromptTokens:N0} tokens against a context size of {info.ContextSize:N0}. " +
                attempted + " " +
                "Start a new session (/restart), narrow the task, or raise the server's n_ctx.");
        }

        /// <summary>
        /// H-83: appends a copy of the current scratchpad to history when the model does not
        /// already have it recently — and otherwise does nothing. Called just before the
        /// request is built, after every compaction pass. The scratchpad is APPEND-ONLY:
        /// <list type="bullet">
        /// <item>Changed since the latest copy in history (or no copy left, e.g. after a
        /// compaction or eviction dropped it): append an update copy.</item>
        /// <item>Unchanged, but at least <see cref="ScratchpadReminderTokens"/> of history
        /// appended since the latest copy: append a reminder copy.</item>
        /// <item>Empty, or unchanged and recent: append nothing.</item>
        /// </list>
        /// <para>
        /// It used to be removed and re-inserted second-to-last on every send. On an engine
        /// that can only continue a prompt that EXTENDS what it holds (Strata's Qwen4
        /// engine), every scratchpad edit then forced a re-read of the whole prompt, because
        /// the copy it held sat at a position the new prompt no longer had. Now a copy, once
        /// sent, stays where it was until a compaction pass that already rebuilds the prefix,
        /// so the next request always extends the previous one.
        /// </para>
        /// <para>
        /// Placement: immediately before the last message — this send's own user message,
        /// appended moments ago, so the copy is among this request's NEW messages and the
        /// real user message keeps the final position. When no earlier user message exists
        /// (a first send), the copy goes after it instead, so the task prompt stays the
        /// first user message that compaction pins.
        /// </para>
        /// <para>
        /// Stateless by design: it looks for the latest copy in history rather than
        /// remembering what it sent, so every compaction, eviction and history reset is
        /// covered without an exemption in any of them — a dropped copy is simply missing,
        /// and is appended again. Idempotent within one send (the overflow retry calls it twice).
        /// </para>
        /// </summary>
        private void AppendScratchpadCopyIfNeeded()
        {
            if (string.IsNullOrWhiteSpace(_taskScratchpad)) return;
            if (_conversationHistory.Count < 2) return;

            int last = _conversationHistory.Count - 1;
            int latestCopy = -1;
            for (int i = last; i >= 1; i--)
            {
                if (_conversationHistory[i].IsScratchpad) { latestCopy = i; break; }
            }

            bool reminder;
            if (latestCopy < 0
                || !string.Equals(_conversationHistory[latestCopy].ScratchpadContent, _taskScratchpad, StringComparison.Ordinal))
            {
                reminder = false;
            }
            else
            {
                int since = 0;
                for (int i = latestCopy + 1; i < _conversationHistory.Count; i++)
                {
                    var m = _conversationHistory[i];
                    since += EstimateMessageTokens(m);
                    if (m.ToolCalls != null)
                        since += EstimateTokens(m.ToolCalls.ToString(Newtonsoft.Json.Formatting.None));
                }
                if (since < ScratchpadReminderTokens) return;
                reminder = true;
            }

            bool earlierUser = false;
            for (int i = 1; i < last; i++)
            {
                if (_conversationHistory[i].Role == "user") { earlierUser = true; break; }
            }
            int index = earlierUser ? last : _conversationHistory.Count;

            _conversationHistory.Insert(index, ChatMessage.Scratchpad(_taskScratchpad, _currentTurn, reminder));
        }

        /// <summary>
        /// H-71: queues a harness note for the NEXT request only. It is placed like the
        /// scratchpad — immediately before the last message — and never stored in history:
        /// the request after that one does not carry it. Null or blank clears a queued note.
        /// </summary>
        public void SetNextRequestNote(string note)
            => _pendingHarnessNote = string.IsNullOrWhiteSpace(note) ? null : note;

        /// <summary>Inserts the one-shot harness note, if any, immediately before the last message.</summary>
        private void InsertHarnessNoteMessage(string note)
        {
            if (string.IsNullOrWhiteSpace(note)) return;
            if (_conversationHistory.Count == 0) return;

            int index = Math.Max(1, _conversationHistory.Count - 1);
            _conversationHistory.Insert(index, ChatMessage.HarnessNote(note, _currentTurn));
        }

        /// <summary>Removes the one-shot harness note from history.</summary>
        private void RemoveHarnessNoteMessage()
        {
            for (int i = _conversationHistory.Count - 1; i >= 0; i--)
            {
                if (_conversationHistory[i].IsHarnessNote)
                    _conversationHistory.RemoveAt(i);
            }
        }

        /// <summary>
        /// Stores the LLM's latest SCRATCHPAD content, trimming from the top if it exceeds
        /// ScratchpadMaxTokens. Returns a log line if trimming occurred, null otherwise.
        /// </summary>
        public string UpdateScratchpad(string content)
        {
            if (string.IsNullOrWhiteSpace(content))
            {
                _taskScratchpad = "";
                return null;
            }

            // Trim from the top (oldest lines) until within budget
            string trimmed = content;
            string logMsg  = null;
            if (EstimateTokens(trimmed) > ScratchpadMaxTokens)
            {
                string[] lines = trimmed.Split('\n');
                int lo = 0;
                while (lo < lines.Length && EstimateTokens(string.Join("\n", lines, lo, lines.Length - lo)) > ScratchpadMaxTokens)
                    lo++;
                trimmed = string.Join("\n", lines, lo, lines.Length - lo);
                logMsg  = "\n[CONTEXT] Scratchpad trimmed to 200 tokens\n";
            }

            _taskScratchpad = trimmed;
            return logMsg;
        }

        /// <summary>
        /// Releases the HTTP client resources.
        /// </summary>
        public void Dispose()
        {
            _httpClient?.Dispose();
        }

        private string GetSystemPrompt()
        {
            string prompt = _options.SystemPrompt;
            return string.IsNullOrWhiteSpace(prompt) ? DefaultSystemPrompt : prompt;
        }

        /// <summary>
        /// Updates the system prompt in conversation history. Returns a warning
        /// message string if the prompt exceeds 5% of the context window, or
        /// null if no warning is needed. The warning fires once per distinct
        /// prompt text (re-armed when the text changes). Skipped silently when
        /// <see cref="EffectiveContextWindow"/> is 0.
        /// </summary>
        private string UpdateSystemPrompt(string combinedSystemPrompt = null)
        {
            string prompt = !string.IsNullOrEmpty(combinedSystemPrompt)
                ? combinedSystemPrompt
                : GetSystemPrompt();

            // Size warning: fire once per distinct prompt text, past 5% of the window.
            // Denominator is EffectiveContextWindow — the RAW window, shared with the TUI's
            // /prompt command so the two cannot report different percentages for the same
            // text. Deliberately NOT MaxPromptTokens, which before detection is the window
            // minus response headroom and would overstate every figure. When the window is
            // 0 (a non-positive manual size) the check is skipped silently.
            //
            // The warning is accumulated into a local and returned at the END of this
            // method. It must NOT short-circuit the history update below: returning
            // early on a warning leaves _conversationHistory[0] holding the bare
            // constructor default, so the assembled prompt (tool directive, AGENTS.md,
            // standing rules, NoExecuteRule) silently never reaches the request body.
            string warning = null;
            int window = EffectiveContextWindow;
            if (window > 0)
            {
                if (!string.Equals(prompt, _systemPromptWarnedText, StringComparison.Ordinal))
                {
                    // Text changed — re-arm the warning (editing the file down clears it).
                    _systemPromptWarned = false;
                    _systemPromptWarnedText = prompt;
                }

                if (!_systemPromptWarned)
                {
                    int promptTokens = EstimateTokens(prompt);
                    int threshold = (int)(window * 0.05);
                    if (promptTokens > threshold)
                    {
                        double pct = promptTokens * 100.0 / window;
                        _systemPromptWarned = true;
                        warning = $"\n[PROMPT] System prompt {promptTokens:N0} tokens ({pct:F1}% of {window:N0}) — over the 5% guideline.\n";
                    }
                }
            }

            if (_conversationHistory.Count > 0 && _conversationHistory[0].Role == "system")
            {
                // Skip replacement if the prompt text is identical — preserves the KV cache prefix.
                if (string.Equals(_conversationHistory[0].Content, prompt, StringComparison.Ordinal))
                    return warning;

                _conversationHistory[0] = new ChatMessage("system", prompt);
                _historyMutatedThisSend = true;
            }
            else
            {
                _conversationHistory.Insert(0, new ChatMessage("system", prompt));
                // A fresh conversation has no prior context to reuse — the first turn is
                // not evidence about the backend's cache, so exclude it from sampling.
                _historyMutatedThisSend = true;
            }
            return warning;
        }

        private static readonly Regex _reWarnings = new Regex(@"(\d+)\s+Warning", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        // ── Tiered Context Eviction ─────────────────────────────────────────────

        /// <summary>
        /// Drops stale messages based on their age relative to the current turn.
        /// Append-only: messages are only REMOVED, never rewritten. No warm/cold tiers.
        /// Drop summaries are inserted so the model knows what was removed.
        /// Returns a log string to emit via onToken, or null if nothing changed.
        /// </summary>
        public string EvictStaleContext()
        {
            var mode = _options.ContextEviction;
            bool showDebug = _options.ShowDebugOutput;

            var diagLog = new System.Text.StringBuilder();

            if (mode == ContextEvictionMode.Off)
            {
                if (showDebug)
                    diagLog.AppendLine($"\n[CONTEXT] Eviction check: turn={_currentTurn}, mode={mode}, skipped");
                System.Diagnostics.Debug.WriteLine($"[DevMind TRACE] Eviction: mode=Off, skipped");
                return showDebug ? diagLog.ToString() : null;
            }

            // Drop age: messages older than this are removed entirely.
            // No warm/cold tiers — append-only means we only DROP, never rewrite.
            int dropAge = mode == ContextEvictionMode.Aggressive ? 5 : 8;

            // Tool call + tool result pairs are 2-3x heavier per logical turn and carry
            // low residual value once acted upon. Use a shorter drop age for them.
            int toolDropAge = Math.Max(2, dropAge - 3);

            if (showDebug)
            {
                diagLog.AppendLine($"\n[CONTEXT] Eviction check: turn={_currentTurn}, mode={mode}, message count={_conversationHistory.Count}, dropAge={dropAge}, toolDropAge={toolDropAge}");
            }

            int dropped = 0;
            var indicesToRemove = new List<int>();
            var dropSummaryParts = new List<string>();

            for (int i = 1; i < _conversationHistory.Count; i++)
            {
                var msg = _conversationHistory[i];
                int age = _currentTurn - msg.Turn;

                // Tool role messages and assistant messages with tool_calls use a shorter drop age
                bool isToolRelated = msg.Role == "tool"
                    || (msg.Role == "assistant" && msg.ToolCalls != null && msg.ToolCalls.Count > 0);
                int effectiveDropAge = isToolRelated ? toolDropAge : dropAge;

                if (age <= effectiveDropAge) continue;
                if (IsPinnedMessage(msg)) continue;

                // Build snippet before dropping
                string snippet = BuildDropSnippet(msg);
                if (snippet != null) dropSummaryParts.Add(snippet);

                indicesToRemove.Add(i);
                dropped++;
            }

            // Ensure tool call/result pairs are dropped as a unit: if an assistant message
            // with tool_calls is dropped, also drop all immediately following tool role
            // messages (and vice versa). This prevents orphaned tool_calls or tool results.
            var extraIndices = new HashSet<int>();
            foreach (int idx in indicesToRemove)
            {
                var msg = _conversationHistory[idx];

                // Assistant with tool_calls → also drop following tool results
                if (msg.Role == "assistant" && msg.ToolCalls != null && msg.ToolCalls.Count > 0)
                {
                    for (int j = idx + 1; j < _conversationHistory.Count; j++)
                    {
                        if (_conversationHistory[j].Role == "tool")
                            extraIndices.Add(j);
                        else
                            break;
                    }
                }

                // Tool result → also drop the preceding assistant with tool_calls
                if (msg.Role == "tool" && idx > 1)
                {
                    // Walk back to find the assistant message that initiated these tool calls
                    for (int j = idx - 1; j >= 1; j--)
                    {
                        if (_conversationHistory[j].Role == "tool")
                            continue; // skip other tool results in the same batch
                        if (_conversationHistory[j].Role == "assistant"
                            && _conversationHistory[j].ToolCalls != null
                            && _conversationHistory[j].ToolCalls.Count > 0)
                        {
                            extraIndices.Add(j);
                        }
                        break;
                    }
                }
            }

            // Merge extra indices
            foreach (int idx in extraIndices)
            {
                if (!indicesToRemove.Contains(idx) && !IsPinnedMessage(_conversationHistory[idx]))
                {
                    string snippet = BuildDropSnippet(_conversationHistory[idx]);
                    if (snippet != null) dropSummaryParts.Add(snippet);
                    indicesToRemove.Add(idx);
                    dropped++;
                }
            }

            // Sort for reverse removal
            indicesToRemove.Sort();

            // Remove in reverse index order to preserve indices
            if (indicesToRemove.Count > 0)
            {
                _historyMutatedThisSend = true;
                for (int i = indicesToRemove.Count - 1; i >= 0; i--)
                {
                    int idx = indicesToRemove[i];
                    if (idx > 0 && idx < _conversationHistory.Count)
                        _conversationHistory.RemoveAt(idx);
                }

                // Maintain a SINGLE rolling [DROPPED] marker so the model knows what happened.
                // Previously a new pinned system entry was inserted on every evicting turn; because
                // IsPinnedMessage protects all system messages, those accrued one-per-turn and could
                // never be reclaimed. Now we drop the prior marker and re-insert one updated entry
                // carrying a cumulative count plus a bounded tail of recent snippets.
                if (dropSummaryParts.Count > 0)
                {
                    _droppedMessageCount += dropped;
                    _recentDropSnippets.AddRange(dropSummaryParts);
                    while (_recentDropSnippets.Count > MaxDropSnippets)
                        _recentDropSnippets.RemoveAt(0);

                    RemoveRollingDropMarker();
                    string summary = $"[DROPPED] {_droppedMessageCount} message(s) evicted this session "
                        + $"(recent: {string.Join(", ", _recentDropSnippets)})";
                    _conversationHistory.Insert(1, new ChatMessage("system", summary));
                }
            }

            if (dropped == 0)
            {
                if (showDebug)
                    diagLog.AppendLine("[CONTEXT] Eviction result: no messages affected");
                return diagLog.Length > 0 ? diagLog.ToString() : null;
            }

            diagLog.AppendLine($"[CONTEXT] Staleness compaction: {dropped} message(s) older than {dropAge} turn(s) dropped (tool messages: >{toolDropAge})");

            if (showDebug)
            {
                diagLog.AppendLine($"[DEBUG] Dropped indices: [{string.Join(", ", indicesToRemove)}]");
            }

            return diagLog.ToString();
        }

        /// <summary>
        /// Returns true if the message should never be evicted regardless of age.
        /// Pinned: system prompt, DevMind.md content.
        /// </summary>
        private bool IsPinnedMessage(ChatMessage msg)
        {
            if (msg.Role == "system") return true;

            string c = msg.Content;
            if (c.IndexOf("[DevMind.md]", StringComparison.Ordinal) >= 0) return true;

            return false;
        }

        /// <summary>
        /// Removes the rolling [DROPPED] eviction marker(s) from history so a single updated marker
        /// can be re-inserted. These are system messages (pinned, so the age-based eviction loop never
        /// touches them) — this is the only path that reclaims them.
        /// </summary>
        private void RemoveRollingDropMarker()
        {
            for (int i = _conversationHistory.Count - 1; i >= 1; i--)
            {
                var m = _conversationHistory[i];
                if (m.Role == "system" && m.Content != null
                    && m.Content.StartsWith("[DROPPED]", StringComparison.Ordinal))
                    _conversationHistory.RemoveAt(i);
            }
        }

        // ── Tier 1: MicroCompact ─────────────────────────────────────────────
        // Trims the CONTENT of old tool result messages in-place — without removing
        // messages. Preserves conversation structure (tool_call/tool_result pairing)
        // while reclaiming context tokens from bulky payloads that are no longer needed.
        // Tool result messages (Role == "tool") and user messages containing [READ: blocks
        // are eligible. Assistant messages are never modified. The first user message
        // (original task prompt) and the 5 most recent user messages with READ blocks are protected.
        // Returns a log string to emit via onToken, or null if nothing changed.

        /// <summary>Minimum content length before a tool result is eligible for trimming.</summary>
        private const int MicroCompactMinLength = 200;

        /// <summary>Age (in turns) beyond which tool results are pre-tagged as stale.</summary>
        private const int StaleToolAgeTurns = 10;

        /// <summary>
        /// Returns the dynamic keep-recent count based on the current turn.
        /// Turns 1-6: keep 5, Turns 7-12: keep 3, Turns 13+: keep 2.
        /// </summary>
        private int GetSlidingKeepRecent()
        {
            if (_currentTurn <= 6) return 5;
            if (_currentTurn <= 12) return 3;
            return 2;
        }

        /// <summary>
        /// Identifies stale message indices that should be trimmed first during compaction.
        /// Criteria: superseded builds, superseded scratchpads, re-read files, and old tool results.
        /// Rebuilt on every call — not persisted.
        /// </summary>
        private System.Collections.Generic.HashSet<int> PreTagStaleMessages(int firstUserIndex)
        {
            var staleIndices = new System.Collections.Generic.HashSet<int>();
            int histCount = _conversationHistory.Count;

            // Track latest build result, latest scratchpad, and latest read per filename
            int latestBuildIndex = -1;
            int latestScratchpadIndex = -1;
            var latestReadByFile = new System.Collections.Generic.Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

            // Forward scan to find the latest of each category
            for (int i = 1; i < histCount; i++)
            {
                var msg = _conversationHistory[i];
                if (msg.Content == null) continue;

                // Track latest build result (tool or assistant with build output)
                if (msg.Role == "tool" || msg.Role == "assistant")
                {
                    if (msg.Content.IndexOf("Build succeeded", StringComparison.OrdinalIgnoreCase) >= 0
                        || msg.Content.IndexOf("Build FAILED", StringComparison.OrdinalIgnoreCase) >= 0)
                        latestBuildIndex = i;
                }

                // Track latest scratchpad
                if (msg.Content.IndexOf("SCRATCHPAD:", StringComparison.Ordinal) >= 0)
                    latestScratchpadIndex = i;

                // Track latest READ per filename (in user messages)
                if (msg.Role == "user" && msg.Content.IndexOf("[READ:", StringComparison.Ordinal) >= 0)
                {
                    // Extract filenames from [READ: filename] tags
                    int searchFrom = 0;
                    while (searchFrom < msg.Content.Length)
                    {
                        int tagStart = msg.Content.IndexOf("[READ:", searchFrom, StringComparison.Ordinal);
                        if (tagStart < 0) break;
                        int tagEnd = msg.Content.IndexOf(']', tagStart);
                        if (tagEnd < 0) break;
                        string fname = msg.Content.Substring(tagStart + 6, tagEnd - tagStart - 6).Trim();
                        if (fname.Length > 0)
                            latestReadByFile[fname] = i;
                        searchFrom = tagEnd + 1;
                    }
                }
            }

            // Second pass: mark superseded messages as stale
            for (int i = 1; i < histCount; i++)
            {
                if (i == firstUserIndex) continue; // never tag the pinned task prompt

                var msg = _conversationHistory[i];
                if (msg.Content == null) continue;

                // Superseded build outputs
                if (latestBuildIndex > 0 && i < latestBuildIndex
                    && (msg.Role == "tool" || msg.Role == "assistant")
                    && (msg.Content.IndexOf("Build succeeded", StringComparison.OrdinalIgnoreCase) >= 0
                        || msg.Content.IndexOf("Build FAILED", StringComparison.OrdinalIgnoreCase) >= 0))
                {
                    staleIndices.Add(i);
                }

                // Superseded scratchpads
                if (latestScratchpadIndex > 0 && i < latestScratchpadIndex
                    && msg.Content.IndexOf("SCRATCHPAD:", StringComparison.Ordinal) >= 0)
                {
                    staleIndices.Add(i);
                }

                // Re-read files (user messages with READ blocks where a newer READ of the same file exists)
                if (msg.Role == "user" && msg.Content.IndexOf("[READ:", StringComparison.Ordinal) >= 0)
                {
                    int searchFrom = 0;
                    bool allReadsSuperseded = true;
                    bool hasAnyRead = false;
                    while (searchFrom < msg.Content.Length)
                    {
                        int tagStart = msg.Content.IndexOf("[READ:", searchFrom, StringComparison.Ordinal);
                        if (tagStart < 0) break;
                        int tagEnd = msg.Content.IndexOf(']', tagStart);
                        if (tagEnd < 0) break;
                        string fname = msg.Content.Substring(tagStart + 6, tagEnd - tagStart - 6).Trim();
                        hasAnyRead = true;
                        if (fname.Length > 0 && latestReadByFile.TryGetValue(fname, out int latestIdx) && latestIdx > i)
                        {
                            // This read is superseded
                        }
                        else
                        {
                            allReadsSuperseded = false;
                        }
                        searchFrom = tagEnd + 1;
                    }
                    // Only mark stale if ALL reads in this message are superseded
                    if (hasAnyRead && allReadsSuperseded)
                        staleIndices.Add(i);
                }

                // Tool results older than StaleToolAgeTurns
                if (msg.Role == "tool" && _currentTurn - msg.Turn >= StaleToolAgeTurns)
                {
                    staleIndices.Add(i);
                }
            }

            return staleIndices;
        }

        /// <summary>
        /// Rebuilds a multimodal ContentParts array around new (trimmed/compacted) text:
        /// the text part is replaced with <paramref name="newText"/>; every non-text part
        /// (image_url, etc.) is deep-cloned and preserved. Returns null when
        /// <paramref name="parts"/> is null (text-only message — nothing to rebuild).
        /// Used by the micro-compact rewrite sites so trimming a message's text never
        /// silently drops its image. DeepClone avoids Json.NET re-parenting surprises
        /// when the original array is still referenced by a previous request object.
        /// </summary>
        internal static JArray RebuildContentParts(JArray parts, string newText)
        {
            if (parts == null) return null;
            var rebuilt = new JArray
            {
                new JObject { ["type"] = "text", ["text"] = newText }
            };
            foreach (var part in parts)
            {
                if ((string)part["type"] != "text")
                    rebuilt.Add(part.DeepClone());
            }
            return rebuilt;
        }

        /// <summary>
        /// Computes the current working-budget percentage (quick estimate without full Assess).
        /// Uses server-reported n_past when available for more accurate measurement.
        /// </summary>
        private int ComputeWorkingPct()
        {
            // Use real server token counts when available — n_past / n_ctx gives
            // the actual context fill percentage, not a bucket-relative estimate.
            if (LastContextUsed > 0 && ServerContextSize > 0)
            {
                // Add estimates for messages added since last server response
                int newMsgEst = 0;
                for (int i = _lastServerCountIndex; i < _conversationHistory.Count; i++)
                    newMsgEst += EstimateMessageTokens(_conversationHistory[i]);
                return (int)((LastContextUsed + newMsgEst) * 100.0 / ServerContextSize);
            }

            // Fallback: estimate from working bucket
            int workingLimit = _budget?.WorkingHistoryLimit ?? 1;
            if (workingLimit <= 0) workingLimit = 1;
            int count = _conversationHistory.Count;
            int workingUsedEstimate = 0;
            int protStart = count - 5;
            for (int i = 1; i < count && i < protStart; i++)
                workingUsedEstimate += EstimateMessageTokens(_conversationHistory[i]);
            return (int)(workingUsedEstimate * 100.0 / workingLimit);
        }

        /// <summary>
        /// Detect thrashing: multiple compactions in a short span with minimal reclamation.
        /// Returns true when 2+ compactions occurred in the last 3 turns and n_past is still above 60%.
        /// </summary>
        private bool IsThrashing()
        {
            if (ServerContextSize <= 0)
                return false;

            // Hybrid backends re-prefill the whole prompt after ANY history edit, so a second
            // incremental compaction costs nearly as much as a brainwash while reclaiming far
            // less. Escalate a full compaction cycle earlier than on transformer backends.
            if (EffectiveContextStrategy == ContextStrategy.Hybrid)
                return _recentCompactionCount >= 1 && LastContextUsed > ServerContextSize * 0.50;

            return _recentCompactionCount >= 2 && LastContextUsed > ServerContextSize * 0.60;
        }

        /// <summary>
        /// Replaces the entire conversation history with a synthetic minimal conversation
        /// containing the system prompt, original task, and cumulative summary.
        /// Drops n_past from 80-100K to ~5K, giving maximum clean runway.
        /// </summary>
        private async Task<string> BrainwashContextAsync(bool showDebug)
        {
            int preCount = _conversationHistory.Count;

            // Step 1: Generate summary of current state (reuse existing summarizer)
            // Build a list of non-system messages to summarize
            var toSummarize = new List<ChatMessage>();
            for (int i = 1; i < _conversationHistory.Count; i++)
                toSummarize.Add(_conversationHistory[i]);

            string summary = await GenerateSummaryAsync(toSummarize).ConfigureAwait(false);
            if (!string.IsNullOrEmpty(summary))
                AddCompactionSummary(summary);

            // Step 2: Build the cumulative context block
            var contextBlock = new StringBuilder();

            if (_compactionSummaries.Count > 0)
            {
                contextBlock.AppendLine("## Context from previous work");
                foreach (var prevSummary in _compactionSummaries)
                    contextBlock.AppendLine(prevSummary);
                contextBlock.AppendLine();
            }

            if (NearlineCache != null && NearlineCache.Count > 0)
            {
                // List handle → key pairs, not bare keys: the breadcrumbs that carried the
                // handles are gone after the rebuild, and recall_cache needs a handle or key.
                // Capped to the newest entries so a long session can't bloat the synthetic
                // prompt — older content stays recallable by its key.
                const int maxListedHandles = 40;
                var handles = NearlineCache.Handles;
                contextBlock.AppendLine("## Cached content (retrieve with recall_cache(\"nl-N\") or recall_cache(\"key\")): ");
                int skip = Math.Max(0, handles.Count - maxListedHandles);
                for (int hi = skip; hi < handles.Count; hi++)
                    contextBlock.AppendLine($"- {handles[hi].Key} → {handles[hi].Value}");
                if (skip > 0)
                    contextBlock.AppendLine($"- (+{skip} older entries, recallable by key)");
                contextBlock.AppendLine("- Call list_cache() to see the full manifest of recallable content.");
                contextBlock.AppendLine();
            }

            // Step 3: Preserve the system message (index 0)
            var systemMessage = _conversationHistory[0];

            // Step 4: Build synthetic user message
            string taskPrompt = _originalTaskPrompt ?? "Continue with the current task.";
            var syntheticBuilder = new StringBuilder();
            syntheticBuilder.AppendLine(taskPrompt);
            syntheticBuilder.AppendLine();

            // Explicit completed files list
            if (_completedFiles.Count > 0)
            {
                syntheticBuilder.AppendLine("## Work already completed — DO NOT REPEAT");
                syntheticBuilder.AppendLine("The following files have been reviewed and findings written to CodeReview.md:");
                foreach (var file in _completedFiles)
                    syntheticBuilder.AppendLine($"- {file}");
                syntheticBuilder.AppendLine();
            }

            // Cumulative summaries
            syntheticBuilder.Append(contextBlock);

            // Explicit instruction
            syntheticBuilder.AppendLine("Continue from where you left off.");
            syntheticBuilder.AppendLine("Do NOT re-read or re-analyze files listed above as completed.");
            syntheticBuilder.AppendLine("Continue finding numbering from where the last summary left off.");
            syntheticBuilder.AppendLine("Some earlier detail was compacted away. If information you need is missing (research findings, file contents, tool output), retrieve it with recall_cache using the handles/keys listed above BEFORE guessing or re-deriving it — and before writing any final output.");

            string syntheticPrompt = syntheticBuilder.ToString();

            // Step 5: Replace conversation history
            _conversationHistory.Clear();
            _conversationHistory.Add(systemMessage);
            _conversationHistory.Add(new ChatMessage("user", syntheticPrompt));

            // Step 6: Reset server tracking state
            LastContextUsed = 0;
            LastCachedPromptTokens = 0;
            _lastServerCountIndex = 0;
            _previousContextUsed = 0;
            _contextDeltas.Clear();
            _recentCompactionCount = 0;
            _lastCompactionTurn = 0;
            _microCompactWatermark = 0;
            _historyMutatedThisSend = true;
            // The rolling [DROPPED] marker is wiped by the _conversationHistory.Clear() above; reset
            // its counters so the cumulative count restarts with the fresh synthetic history.
            _droppedMessageCount = 0;
            _recentDropSnippets.Clear();
            // Do NOT clear _compactionSummaries — they persist across brainwashes (capped, see AddCompactionSummary)
            // Do NOT clear NearlineCache — cached file content is still valid
            // Do NOT clear _originalTaskPrompt — it anchors the synthetic conversation

            // Step 7: Log
            int estimatedTokens = EstimateTokens(systemMessage.Content) + EstimateTokens(syntheticPrompt);
            var log = new StringBuilder();
            log.AppendLine($"\n[CONTEXT] Brainwash: replaced {preCount} messages with synthetic 2-message conversation");
            log.AppendLine($"[CONTEXT] Estimated post-brainwash size: ~{estimatedTokens:N0} tokens");
            if (showDebug && summary != null)
            {
                log.AppendLine($"[CONTEXT] Brainwash summary content:");
                log.AppendLine(summary);
            }

            return log.ToString();
        }

        /// <summary>
        /// Trims stale tool result content in-place using a watermark-based strategy.
        /// Stale messages (superseded builds, re-read files, old tool results) are trimmed first.
        /// Keep-recent count slides down as turn count increases.
        /// After passes 2-3, a Pass 4 trims oldest non-pinned messages until the watermark target is met.
        /// Called before <see cref="EvictStaleContext"/> on every send.
        /// </summary>
        public Task<string> MicroCompactToolResultsAsync()
            => MicroCompactToolResultsAsync(force: false, neededTokens: 0);

        /// <summary>
        /// As <see cref="MicroCompactToolResultsAsync()"/>, but able to run against a
        /// MEASURED overflow instead of a predicted one.
        /// <para>
        /// <paramref name="force"/> skips the pressure gate only. That gate answers "is this
        /// urgent yet?" from estimates; a server that has just refused the request has
        /// answered it with a tokenizer, so the gate is not merely early, it is wrong. It does
        /// NOT skip the disabled check: <c>MicroCompactThreshold == 0</c> is an operator
        /// saying never compact this history, which is a different statement and not one a
        /// failed send overrides. With compaction off the recovery reclaims nothing and the
        /// caller fails honestly, which is the correct outcome rather than a silent override.
        /// </para>
        /// <para>
        /// <paramref name="neededTokens"/> is how far over the ceiling the server measured the
        /// prompt to be. The watermark alone is a percentage target chosen for steady-state
        /// pressure and can easily sit above what this rejection requires, so it is lowered by
        /// the share of the window those tokens represent. A retry that does not shrink the
        /// prompt past the ceiling is a second rejection.
        /// </para>
        /// </summary>
        internal async Task<string> MicroCompactToolResultsAsync(bool force, int neededTokens)
        {
            bool showDebug = _options.ShowDebugOutput;

            // ── Threshold gate: only compact when context pressure is high ────
            int threshold = _options.MicroCompactThreshold;
            if (threshold == 0)
                return null; // disabled

            if (!force && !ContextPressureWarrantsCompaction(showDebug))
                return null; // not under enough pressure to be worth the cache rebuild

            // ── Determine watermark target ────────────────────────────────────
            // Hybrid strategy compacts deeper: every compaction costs a full re-prefill
            // there, so buying more headroom per rebuild means fewer rebuilds per session.
            int defaultWatermark = EffectiveContextStrategy == ContextStrategy.Hybrid ? 25 : 40;
            int watermarkTarget = _microCompactWatermark > 0 ? _microCompactWatermark : defaultWatermark;

            // Sizing against the server's measurement rather than the steady-state target:
            // the watermark was chosen for "keep pressure comfortable", not for "this exact
            // request was N tokens too big". Only ever lowered, and floored so an enormous
            // overflow cannot drive the target to zero — the pinned task prompt and the last
            // two messages are protected by Pass 4 regardless.
            if (force && neededTokens > 0)
            {
                int neededPct = (int)Math.Ceiling(neededTokens * 100.0 / EffectiveContextWindow);
                watermarkTarget = Math.Max(MinForcedWatermarkPct, watermarkTarget - neededPct);
                if (showDebug)
                    System.Diagnostics.Debug.WriteLine($"[DevMind TRACE] MicroCompact: forced, needed={neededTokens} (~{neededPct}%), watermarkTarget={watermarkTarget}%");
            }

            // ── Pin the original task prompt ──────────────────────────────────
            int firstUserIndex = -1;
            for (int i = 1; i < _conversationHistory.Count; i++)
            {
                if (_conversationHistory[i].Role == "user")
                {
                    firstUserIndex = i;
                    break;
                }
            }

            int trimmed = 0;
            int savedChars = 0;
            int keepRecent = GetSlidingKeepRecent();

            // ── Collect originals for context summarization ───────────────────
            var trimmedOriginals = new List<ChatMessage>();
            int minTrimTurn = int.MaxValue;
            int maxTrimTurn = 0;

            // ── Pre-tag stale messages ────────────────────────────────────────
            var staleIndices = PreTagStaleMessages(firstUserIndex);

            // ── Pass 1: identify the N most recent tool result indices ────────
            var protectedToolIndices = new System.Collections.Generic.HashSet<int>();
            int toolCount = 0;
            for (int i = _conversationHistory.Count - 1; i >= 1 && toolCount < keepRecent; i--)
            {
                if (_conversationHistory[i].Role == "tool")
                {
                    protectedToolIndices.Add(i);
                    toolCount++;
                }
            }

            // ── Pass 2: trim stale tool results first, then unprotected ──────
            for (int i = 1; i < _conversationHistory.Count; i++)
            {
                var msg = _conversationHistory[i];

                if (msg.Role != "tool") continue;
                if (msg.Content == null || msg.Content.Length <= MicroCompactMinLength) continue;

                // Stale-tagged messages skip protection checks — trim them first
                bool isStale = staleIndices.Contains(i);

                if (!isStale)
                {
                    if (protectedToolIndices.Contains(i)) continue;

                    // Preserve tool results that carry important state (unless stale)
                    string c2 = msg.Content;
                    if (c2.IndexOf("[PATCH", StringComparison.OrdinalIgnoreCase) >= 0
                        || c2.IndexOf("error", StringComparison.OrdinalIgnoreCase) >= 0
                        || c2.IndexOf("failed", StringComparison.OrdinalIgnoreCase) >= 0)
                        continue;
                }

                string c = msg.Content;
                int origLen = c.Length;
                // An ingest-capped excerpt already has its FULL content cached — reuse that
                // handle; re-storing would overwrite the full content with the excerpt.
                string handle = ExtractIngestHandle(c);
                if (handle == null)
                {
                    string cacheKey = $"tool:{msg.ToolCallId ?? i.ToString()}";
                    handle = NearlineCache.Store(cacheKey, c, BuildToolResultBreadcrumb(c, origLen, null));
                }
                string breadcrumb = BuildToolResultBreadcrumb(c, origLen, handle);
                trimmedOriginals.Add(msg);
                if (msg.Turn < minTrimTurn) minTrimTurn = msg.Turn;
                if (msg.Turn > maxTrimTurn) maxTrimTurn = msg.Turn;
                _conversationHistory[i] = msg.WithText(breadcrumb);
                savedChars += origLen;
                trimmed++;
            }

            // ── Pass 3: trim [READ: blocks from older user messages ───────────
            var protectedUserReadIndices = new System.Collections.Generic.HashSet<int>();
            int userReadCount = 0;
            for (int i = _conversationHistory.Count - 1; i >= 1 && userReadCount < keepRecent; i--)
            {
                var msg = _conversationHistory[i];
                if (msg.Role == "user" && msg.Content != null
                    && msg.Content.IndexOf("[READ:", StringComparison.Ordinal) >= 0)
                {
                    protectedUserReadIndices.Add(i);
                    userReadCount++;
                }
            }

            for (int i = 1; i < _conversationHistory.Count; i++)
            {
                var msg = _conversationHistory[i];

                if (msg.Role != "user") continue;
                if (i == firstUserIndex) continue;                        // always protect pinned task prompt
                if (msg.Content == null) continue;
                if (msg.Content.IndexOf("[READ:", StringComparison.Ordinal) < 0) continue;

                // Stale-tagged user messages skip keep-recent protection
                bool isStale = staleIndices.Contains(i);
                if (!isStale && protectedUserReadIndices.Contains(i)) continue;

                int origLen = msg.Content.Length;
                CacheReadBlocks(msg.Content);
                string compacted = CompactReadBlocks(msg.Content);
                if (compacted.Length >= origLen) continue;                 // nothing trimmed

                trimmedOriginals.Add(msg);
                if (msg.Turn < minTrimTurn) minTrimTurn = msg.Turn;
                if (msg.Turn > maxTrimTurn) maxTrimTurn = msg.Turn;
                _conversationHistory[i] = msg.WithText(compacted);
                savedChars += origLen - compacted.Length;
                trimmed++;
            }

            // ── Pass 4: trim-to-watermark — further trim if still above target ─
            int currentPct = ComputeWorkingPct();
            if (currentPct > watermarkTarget)
            {
                // Protect the last 2 messages unconditionally (beyond keep-recent tool protection)
                int absoluteProtectStart = _conversationHistory.Count - 2;

                for (int i = 1; i < _conversationHistory.Count && currentPct > watermarkTarget; i++)
                {
                    if (i == firstUserIndex) continue;                     // pinned task prompt
                    if (i >= absoluteProtectStart) continue;               // last 2 messages

                    var msg = _conversationHistory[i];
                    if (msg.Content == null || msg.Content.Length <= MicroCompactMinLength) continue;

                    // Already a breadcrumb — skip
                    if (msg.Content.StartsWith("[cached", StringComparison.OrdinalIgnoreCase)) continue;
                    if (msg.Content.StartsWith("[DROPPED", StringComparison.OrdinalIgnoreCase)) continue;

                    int origLen = msg.Content.Length;
                    string replacement;

                    if (msg.Role == "tool")
                    {
                        // Reuse an ingest-capped excerpt's handle — see Pass 2.
                        string handle = ExtractIngestHandle(msg.Content);
                        if (handle == null)
                        {
                            string cacheKey = $"tool:{msg.ToolCallId ?? i.ToString()}";
                            handle = NearlineCache.Store(cacheKey, msg.Content, BuildToolResultBreadcrumb(msg.Content, origLen, null));
                        }
                        replacement = BuildToolResultBreadcrumb(msg.Content, origLen, handle);
                    }
                    else if (msg.Role == "user" && msg.Content.IndexOf("[READ:", StringComparison.Ordinal) >= 0)
                    {
                        CacheReadBlocks(msg.Content);
                        replacement = CompactReadBlocks(msg.Content);
                        if (replacement.Length >= origLen) continue;
                    }
                    else if (msg.Role == "assistant" && msg.Content.Length > MicroCompactMinLength)
                    {
                        // Trim long assistant messages to first 200 chars + breadcrumb
                        int keepLen = 200;
                        if (msg.Content.Length <= keepLen) continue;
                        string aHandle = NearlineCache.Store($"assistant:turn-{msg.Turn}-{i}", msg.Content,
                            $"[cached — assistant message, {origLen} chars]");
                        replacement = msg.Content.Substring(0, keepLen)
                            + $"\n[... trimmed {origLen - keepLen} chars — full text cached as {aHandle}; call recall_cache(\"{aHandle}\") to retrieve ...]";
                    }
                    else
                    {
                        continue;
                    }

                    trimmedOriginals.Add(msg);
                    if (msg.Turn < minTrimTurn) minTrimTurn = msg.Turn;
                    if (msg.Turn > maxTrimTurn) maxTrimTurn = msg.Turn;
                    _conversationHistory[i] = msg.WithText(replacement);
                    savedChars += origLen - replacement.Length;
                    trimmed++;
                    currentPct = ComputeWorkingPct();
                }
            }

            if (trimmed == 0)
                return null;

            // ── Context summarization — replace dumb breadcrumbs with semantic summary ──
            string summaryLogExtra = "";
            if (_options.MicroCompactSummarize && trimmedOriginals.Count > 0)
            {
                var sw = Stopwatch.StartNew();
                string summary = await GenerateSummaryAsync(trimmedOriginals).ConfigureAwait(false);
                sw.Stop();

                if (summary != null)
                {
                    int insertIdx = (firstUserIndex >= 0) ? firstUserIndex + 1 : 1;
                    string turnRange = (minTrimTurn == maxTrimTurn)
                        ? minTrimTurn.ToString()
                        : $"{minTrimTurn}-{maxTrimTurn}";
                    string summaryContent = $"[CONTEXT SUMMARY — Turns {turnRange}]\n{summary}\n[END SUMMARY — trimmed originals are recallable via recall_cache; breadcrumbs like [cached:nl-N — ...] mark what was removed]";
                    _conversationHistory.Insert(insertIdx, new ChatMessage("user", summaryContent, 0));
                    AddCompactionSummary(summary);
                    summaryLogExtra = $"[CONTEXT] Summary generated ({summary.Length / 4} tokens, {sw.Elapsed.TotalSeconds:F1}s)\n";
                    if (showDebug)
                    {
                        summaryLogExtra += $"[CONTEXT] Summary content:\n{summary}\n";
                    }
                }
                else
                {
                    summaryLogExtra = $"[CONTEXT] Summary failed — {_lastSummaryError ?? "unknown error"}\n";
                }
            }

            // Set watermark after first successful compaction
            int finalPct = ComputeWorkingPct();
            if (_microCompactWatermark == 0)
                _microCompactWatermark = finalPct;

            string logMsg = $"\n[CONTEXT] Compacting — one-time cache rebuild expected.\n[CONTEXT] MicroCompact: trimmed {trimmed} message(s), reclaimed ~{savedChars / 4} tokens. Working budget: {finalPct}% (watermark: {_microCompactWatermark}%, strategy: {EffectiveContextStrategy.ToString().ToLowerInvariant()}).\n" + summaryLogExtra;
            if (showDebug)
            {
                System.Diagnostics.Debug.WriteLine($"[DevMind TRACE] MicroCompact: {trimmed} trimmed, {savedChars} chars saved, finalPct={finalPct}%, threshold={threshold}%, watermark={_microCompactWatermark}%");
                var ncs = NearlineCache.CacheStats;
                logMsg += $"[DIAG] MicroCompact: trimmed {trimmed} messages, cache mem={ncs.MemoryEntries} disk={ncs.DiskEntries} ({ncs.DiskBytes / (1024 * 1024)}MB), hits mem={ncs.MemoryHits}/disk={ncs.DiskHits}, spilled={ncs.EvictionsToDisk}, diskEvict={ncs.DiskEvictions}, writeFail={ncs.DiskWriteFailures}, stale-tagged {staleIndices.Count}\n";
            }

            // Reset stale server data — history changed, n_past is no longer valid
            LastContextUsed = 0;
            LastCachedPromptTokens = 0;
            _lastServerCountIndex = 0;
            _previousContextUsed = 0;
            _historyMutatedThisSend = true;
            // Do NOT clear _contextDeltas — the growth pattern is still valid for future predictions

            // Track compaction frequency for thrashing detection
            _recentCompactionCount++;
            _lastCompactionTurn = _currentTurn;

            return logMsg;
        }


        /// <summary>
        /// The pressure gate MicroCompact used to open with, now its own method so a forced
        /// pass can skip exactly this and nothing else. True when context pressure is high
        /// enough to justify a compaction, using the best signal available: observed growth
        /// rate, else the server's n_past against n_ctx, else DevMind's own estimate.
        /// </summary>
        private bool ContextPressureWarrantsCompaction(bool showDebug)
        {
            // Predictive threshold: use observed growth rate to determine safe ceiling
            if (LastContextUsed > 0 && ServerContextSize > 0 && _contextDeltas.Count > 0)
            {
                int avgDelta = 0;
                foreach (var d in _contextDeltas) avgDelta += d;
                avgDelta /= _contextDeltas.Count;
                int headroom = avgDelta * 3;
                int maxSafe = ServerContextSize - headroom;
                if (LastContextUsed < maxSafe)
                {
                    if (showDebug)
                        System.Diagnostics.Debug.WriteLine($"[DevMind TRACE] MicroCompact: skipped — n_past={LastContextUsed}, maxSafe={maxSafe} (avgDelta={avgDelta})");
                    return false;
                }
            }
            else if (LastContextUsed > 0 && ServerContextSize > 0)
            {
                // Server data available but no deltas yet — use fixed 75% threshold
                int pct = (int)(LastContextUsed * 100.0 / ServerContextSize);
                if (pct < 75)
                {
                    if (showDebug)
                        System.Diagnostics.Debug.WriteLine($"[DevMind TRACE] MicroCompact: skipped — n_past/n_ctx={pct}% < 75%");
                    return false;
                }
            }
            else
            {
                // No server data — fall back to estimated working percentage
                int workingPct = ComputeWorkingPct();
                if (workingPct < 75)
                {
                    if (showDebug)
                        System.Diagnostics.Debug.WriteLine($"[DevMind TRACE] MicroCompact: skipped — working {workingPct}% < 75%");
                    return false;
                }
            }

            return true;
        }

        /// <summary>
        /// Sends a non-streaming summarization request to the same LLM endpoint to generate
        /// a semantic summary of trimmed conversation messages. Uses the same model/server
        /// since MicroCompact runs between turns when the server slot is idle.
        /// Returns the summary text, or null if the call fails or times out.
        /// </summary>
        private async Task<string> GenerateSummaryAsync(List<ChatMessage> trimmedMessages)
        {
            if (trimmedMessages == null || trimmedMessages.Count == 0)
                return null;

            try
            {
                // Extract content from trimmed messages
                var sb = new StringBuilder();
                foreach (var msg in trimmedMessages)
                {
                    if (msg.Content == null) continue;

                    // Skip short continuation prompts
                    string trimContent = msg.Content.Trim();
                    if (trimContent.Length < 30
                        && (trimContent.StartsWith("Continue", StringComparison.OrdinalIgnoreCase)
                            || trimContent.Equals("ok", StringComparison.OrdinalIgnoreCase)
                            || trimContent.Equals("yes", StringComparison.OrdinalIgnoreCase)
                            || trimContent.StartsWith("Continue with the task", StringComparison.OrdinalIgnoreCase)))
                        continue;

                    if (msg.Role == "assistant")
                        sb.AppendLine($"[Assistant]: {msg.Content}");
                    else if (msg.Role == "tool")
                        sb.AppendLine($"[Tool Result]: {msg.Content}");
                    else if (msg.Role == "user")
                        sb.AppendLine($"[User]: {msg.Content}");
                }

                string extractedContent = sb.ToString();
                if (string.IsNullOrWhiteSpace(extractedContent))
                    return null;

                // Cap input to avoid sending an enormous payload to the summarizer.
                // Keep head AND tail (recent turns matter most).
                const int summarizerInputCap = 24_000;
                if (extractedContent.Length > summarizerInputCap)
                {
                    int headLen = summarizerInputCap * 2 / 3;
                    int tailLen = summarizerInputCap - headLen;
                    extractedContent = extractedContent.Substring(0, headLen)
                        + $"\n[... {extractedContent.Length - summarizerInputCap:N0} chars of mid-session detail omitted ...]\n"
                        + extractedContent.Substring(extractedContent.Length - tailLen);
                }

                // Include previous compaction summaries so the new summary builds cumulatively
                string previousContext = "";
                if (_compactionSummaries.Count > 0)
                {
                    var prevSb = new StringBuilder();
                    prevSb.AppendLine("Previous context summaries (incorporate these facts, do not repeat verbatim):");
                    foreach (var prev in _compactionSummaries)
                        prevSb.AppendLine(prev);
                    prevSb.AppendLine();
                    previousContext = prevSb.ToString();
                }

                // Include file names from NearlineCache so the summary knows what was worked on
                string cacheContext = "";
                if (NearlineCache != null && NearlineCache.Count > 0)
                {
                    var keys = new StringBuilder();
                    keys.Append("Files in cache (previously read): ");
                    bool first = true;
                    foreach (var key in NearlineCache.Keys)
                    {
                        if (!first) keys.Append(", ");
                        keys.Append(key);
                        first = false;
                    }
                    keys.AppendLine();
                    cacheContext = keys.ToString();
                }

                // Include completed files so the summarizer has ground truth
                string completedContext = "";
                if (_completedFiles.Count > 0)
                {
                    completedContext = "Files with findings already written to output: "
                        + string.Join(", ", _completedFiles) + "\n";
                }

                // Build the summarization request — fresh messages array, not the main history
                var messages = new JArray
                {
                    new JObject
                    {
                        ["role"] = "system",
                        ["content"] = "You are a context summarizer. Output ONLY the summary in the exact format requested. Be extremely concise."
                    },
                    new JObject
                    {
                        ["role"] = "user",
                        ["content"] = previousContext
                            + cacheContext
                            + completedContext
                            + "Summarize these NEW conversation turns into this exact format. Omit any section with nothing to report; never invent content to fill a section:\n\n"
                            + "TASK KIND: [one line — e.g. code review, research, file authoring, refactor, debugging]\n"
                            + "KEY FACTS LEARNED: [facts, values, identifiers, URLs, API signatures discovered this session — VERBATIM, these cannot be re-derived once trimmed]\n"
                            + "DECISIONS & CONSTRAINTS: [choices made, approaches rejected, requirements and constraints stated by the user]\n"
                            + "FILES COMPLETED (output written): [files whose findings/content were already written out]\n"
                            + "FILES READ BUT NOT YET PROCESSED: [loaded into context but output not yet produced]\n"
                            + "FILES/ITEMS REMAINING: [work items not yet started]\n"
                            + "COUNTERS: [last finding/sequence IDs used (e.g. SEC-12, BUG-8) so numbering can continue, if any]\n"
                            + "CURRENT ITEM: [what is being worked on right now, with progress if chunked]\n"
                            + "NEXT ACTION: [the specific next thing to do — not a vague description]\n\n"
                            + "Conversation:\n" + extractedContent
                    }
                };

                var request = new JObject
                {
                    ["messages"] = messages,
                    ["stream"] = false,
                    ["max_tokens"] = 800,
                    ["temperature"] = 0.3,
                    ["chat_template_kwargs"] = BuildTemplateKwargs(thinking: false)
                };

                string modelName = _options.ModelName;
                if (!string.IsNullOrWhiteSpace(modelName))
                    request["model"] = modelName;

                ApplyIdSlot(request);

                string summaryJson = request.ToString(Formatting.None);

                // One request built per attempt: the retry must re-send the payload, and an
                // HttpContent instance cannot be sent twice (HttpClient rejects a reused one) —
                // which is why this path used PostAsync(content) and now builds the message.
                // Building it here is also where the job-id header gets stamped, on the retry
                // exactly as on the first attempt.
                HttpRequestMessage NewSummaryRequest()
                {
                    var summaryRequest = new HttpRequestMessage(HttpMethod.Post, _baseUrl + "/chat/completions")
                    {
                        Content = new StringContent(summaryJson, Encoding.UTF8, "application/json")
                    };
                    ApplyJobIdHeader(summaryRequest);
                    return summaryRequest;
                }

                using (var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30)))
                {
                    bool retried = false;
                    var response = await _httpClient.SendAsync(
                        NewSummaryRequest(), HttpCompletionOption.ResponseHeadersRead, cts.Token).ConfigureAwait(false);
                    try
                    {
                        if (!response.IsSuccessStatusCode)
                        {
                            // Single retry with delay — server may need a moment after releasing the slot
                            if (!retried)
                            {
                                retried = true;
                                await Task.Delay(250, cts.Token).ConfigureAwait(false);
                                response.Dispose(); // release the failed first response before reassigning
                                response = await _httpClient.SendAsync(
                                    NewSummaryRequest(), HttpCompletionOption.ResponseHeadersRead, cts.Token).ConfigureAwait(false);
                                if (!response.IsSuccessStatusCode)
                                {
                                    _lastSummaryError = $"HTTP {(int)response.StatusCode} {response.ReasonPhrase} (after retry)";
                                    return null;
                                }
                            }
                            else
                            {
                                _lastSummaryError = $"HTTP {(int)response.StatusCode} {response.ReasonPhrase}";
                                return null;
                            }
                        }

                        string responseBody = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                        var json = JObject.Parse(responseBody);
                        string summary = json["choices"]?[0]?["message"]?["content"]?.ToString();
                        return string.IsNullOrWhiteSpace(summary) ? null : summary;
                    }
                    finally
                    {
                        response.Dispose(); // dispose the final response on every exit path
                    }
                }
            }
            catch (Exception ex)
            {
                DevMindLog.Write($"[DevMind] GenerateSummaryAsync failed: {ex.Message}");
                _lastSummaryError = ex.Message;
                return null;
            }
        }

        /// <summary>
        /// Builds a semantic breadcrumb for a trimmed tool result based on content type.
        /// </summary>
        private static string BuildToolResultBreadcrumb(string content, int origLen, string handle)
        {
            // When a handle is supplied, embed it so the model can recall this entry via recall_cache.
            string tag = string.IsNullOrEmpty(handle) ? "[cached" : $"[cached:{handle}";

            // read_file results — look for filename and line count
            if (content.IndexOf("[READ:", StringComparison.Ordinal) >= 0)
            {
                int tagStart = content.IndexOf("[READ:", StringComparison.Ordinal);
                int tagEnd = content.IndexOf(']', tagStart);
                string filename = tagEnd > tagStart
                    ? content.Substring(tagStart + 6, tagEnd - tagStart - 6).Trim()
                    : "unknown";
                int lineCount = 0;
                for (int j = 0; j < content.Length; j++)
                    if (content[j] == '\n') lineCount++;
                return $"{tag} — {filename}, {lineCount} lines]";
            }

            // Build results
            if (content.IndexOf("Build succeeded", StringComparison.OrdinalIgnoreCase) >= 0
                || content.IndexOf("0 Error(s)", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                int warnings = 0;
                int wIdx = content.IndexOf("Warning(s)", StringComparison.OrdinalIgnoreCase);
                if (wIdx > 0)
                {
                    int numStart = wIdx - 1;
                    while (numStart > 0 && char.IsDigit(content[numStart - 1])) numStart--;
                    if (numStart < wIdx && int.TryParse(content.Substring(numStart, wIdx - numStart).Trim(), out int w))
                        warnings = w;
                }
                return $"{tag} — build succeeded, {warnings} warnings]";
            }

            // Shell results — look for exit code
            if (content.IndexOf("exit code", StringComparison.OrdinalIgnoreCase) >= 0
                || content.IndexOf("[SHELL", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return $"{tag} — shell output, {origLen} chars{FirstContentHint(content)}]";
            }

            // Grep/find results — look for match pattern
            if (content.IndexOf("matches", StringComparison.OrdinalIgnoreCase) >= 0
                || content.IndexOf("GREP:", StringComparison.OrdinalIgnoreCase) >= 0
                || content.IndexOf("FIND:", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return $"{tag} — search results, {origLen} chars{FirstContentHint(content)}]";
            }

            // Test results
            if (content.IndexOf("TEST RESULTS", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                bool passed = content.IndexOf("failed", StringComparison.OrdinalIgnoreCase) < 0;
                return $"{tag} — tests {(passed ? "passed" : "failed")}]";
            }

            // Fallback
            return $"{tag} — {origLen} chars{FirstContentHint(content)}]";
        }

        /// <summary>
        /// First non-empty, non-bracket line of the content, whitespace-collapsed and capped,
        /// used to give trimmed-result breadcrumbs a semantic hint of what was cached.
        /// </summary>
        private static string FirstContentHint(string content, int max = 80)
        {
            if (string.IsNullOrEmpty(content)) return "";
            foreach (var rawLine in content.Split('\n'))
            {
                string line = rawLine.Trim();
                if (line.Length == 0) continue;
                if (line.StartsWith("[", StringComparison.Ordinal)) continue; // skip [READ:/[SHELL/[GREP markers
                if (line.StartsWith("```", StringComparison.Ordinal)) continue;
                line = System.Text.RegularExpressions.Regex.Replace(line, @"\s+", " ");
                if (line.Length > max) line = line.Substring(0, max) + "…";
                return " — \"" + line.Replace('\n', ' ').Replace('\r', ' ') + "\"";
            }
            return "";
        }

        /// <summary>
        /// Extracts [READ:filename] blocks from user message content and stores each
        /// file's content in the NearlineCache before the content is compacted away.
        /// </summary>
        private void CacheReadBlocks(string content)
        {
            int pos = 0;
            while (pos < content.Length)
            {
                int tagStart = content.IndexOf("[READ:", pos, StringComparison.Ordinal);
                if (tagStart < 0) break;

                int tagEnd = content.IndexOf(']', tagStart);
                if (tagEnd < 0) break;

                string filename = content.Substring(tagStart + 6, tagEnd - tagStart - 6).Trim();
                int nextTag = content.IndexOf("[READ:", tagEnd + 1, StringComparison.Ordinal);
                int blockEnd = nextTag >= 0 ? nextTag : content.Length;
                string blockContent = content.Substring(tagEnd + 1, blockEnd - tagEnd - 1);

                if (!string.IsNullOrWhiteSpace(filename) && blockContent.Length > 0)
                {
                    string cacheKey = $"read:{filename}";
                    // Case A excluded: [READ:] file blocks keep a handle-less breadcrumb (re-read via read_file).
                    _ = NearlineCache.Store(cacheKey, blockContent, $"[cached — {filename}]");
                }

                pos = blockEnd;
            }
        }

        /// <summary>
        /// Replaces file content inside [READ:filename] blocks with a placeholder while
        /// preserving the [READ:filename] header so the model knows the file was read.
        /// </summary>
        private static string CompactReadBlocks(string content)
        {
            var sb = new StringBuilder(content.Length);
            int pos = 0;

            while (pos < content.Length)
            {
                int tagStart = content.IndexOf("[READ:", pos, StringComparison.Ordinal);
                if (tagStart < 0)
                {
                    sb.Append(content, pos, content.Length - pos);
                    break;
                }

                // Copy everything before the tag
                sb.Append(content, pos, tagStart - pos);

                int tagEnd = content.IndexOf(']', tagStart);
                if (tagEnd < 0)
                {
                    sb.Append(content, tagStart, content.Length - tagStart);
                    break;
                }

                // Copy the [READ:filename] header
                string header = content.Substring(tagStart, tagEnd - tagStart + 1);
                sb.Append(header);

                // Find the end of this READ block — next [READ: or end of string
                int nextTag = content.IndexOf("[READ:", tagEnd + 1, StringComparison.Ordinal);
                int blockEnd = nextTag >= 0 ? nextTag : content.Length;

                // Replace file content with placeholder
                sb.Append("\n[file content trimmed]\n");
                pos = blockEnd;
            }

            return sb.ToString();
        }

        /// <summary>
        /// Classifies a [SHELL-RESULT:] block and returns a compact summary string.
        /// Used for pre-append compression — classify shell output before adding to history.
        /// Classification priority: build success > build failure > non-build error > success.
        /// </summary>
        private string BuildShellSummary(string command, string blockContent)
        {
            bool isBuildSuccess =
                blockContent.IndexOf("Build succeeded", StringComparison.OrdinalIgnoreCase) >= 0 ||
                blockContent.IndexOf("0 Error(s)", StringComparison.OrdinalIgnoreCase) >= 0;

            if (isBuildSuccess)
            {
                var warnMatch = _reWarnings.Match(blockContent);
                int warnings = warnMatch.Success ? int.Parse(warnMatch.Groups[1].Value) : 0;
                return $"[SQUEEZED][SHELL:OK] {command} — BUILD SUCCEEDED ({warnings} warnings)";
            }

            bool hasError =
                blockContent.IndexOf("error", StringComparison.OrdinalIgnoreCase) >= 0 ||
                blockContent.IndexOf("FAILED", StringComparison.OrdinalIgnoreCase) >= 0;

            // Build failure: MSBuild "Build FAILED" or any "N Error(s)" line.
            bool isBuildFailure = hasError && (
                blockContent.IndexOf("Build FAILED", StringComparison.OrdinalIgnoreCase) >= 0 ||
                blockContent.IndexOf("Error(s)", StringComparison.OrdinalIgnoreCase) >= 0);

            if (isBuildFailure)
            {
                var allErrorLines = new List<string>();
                foreach (var line in blockContent.Split('\n'))
                {
                    string trimmed = line.Trim();
                    if (trimmed.Length > 0 &&
                        trimmed.IndexOf("error", StringComparison.OrdinalIgnoreCase) >= 0)
                        allErrorLines.Add(trimmed);
                }

                var sb = new StringBuilder($"[SQUEEZED][SHELL:ERR] {command} — BUILD FAILED");
                int keep = allErrorLines.Count < 3 ? allErrorLines.Count : 3;
                for (int j = 0; j < keep; j++)
                {
                    string line = allErrorLines[j];
                    if (line.Length > 120) line = line.Substring(0, 120);
                    sb.Append("\n  ").Append(line);
                }
                int omitted = allErrorLines.Count - keep;
                if (omitted > 0)
                    sb.Append($"\n  ({omitted} more errors omitted)");
                return sb.ToString();
            }

            if (hasError)
            {
                // Non-build failure: keep the first 5 non-empty output lines.
                var kept = new List<string>();
                foreach (var line in blockContent.Split('\n'))
                {
                    string trimmed = line.TrimEnd('\r');
                    if (string.IsNullOrWhiteSpace(trimmed)) continue;
                    kept.Add(trimmed);
                    if (kept.Count >= 5) break;
                }
                return $"[SQUEEZED][SHELL:ERR] {command} — failed\n{string.Join("\n", kept)}";
            }

            // Non-build success: no error indicators.
            return $"[SQUEEZED][SHELL:OK] {command} — completed";
        }

        // Legacy regex fields — retained for compatibility; outline generation now uses GenerateCSharpOutline.
        private static readonly Regex _reClass  = new Regex(@"class\s+(\w+)",                                              RegexOptions.Compiled);
        private static readonly Regex _reMethod = new Regex(@"(?:private|public|protected|internal)\s+\S+\s+(\w+)\s*\(", RegexOptions.Compiled);

        // ── Outline helpers ────────────────────────────────────────────────────

        /// <summary>Strips XML tags from a string using a char-by-char scan (no regex).</summary>
        private static string StripXmlTags(string s)
        {
            var sb = new StringBuilder();
            bool inTag = false;
            foreach (char c in s)
            {
                if      (c == '<') inTag = true;
                else if (c == '>') inTag = false;
                else if (!inTag)   sb.Append(c);
            }
            return sb.ToString().Trim();
        }

        /// <summary>Returns true if the trimmed line starts with a C# access or member modifier.</summary>
        private static bool StartsWithAccessModifier(string t)
        {
            return t.StartsWith("public ", StringComparison.Ordinal)    || t.StartsWith("private ", StringComparison.Ordinal)   ||
                   t.StartsWith("protected ", StringComparison.Ordinal) || t.StartsWith("internal ", StringComparison.Ordinal)  ||
                   t.StartsWith("static ", StringComparison.Ordinal)    || t.StartsWith("abstract ", StringComparison.Ordinal)  ||
                   t.StartsWith("override ", StringComparison.Ordinal)  || t.StartsWith("virtual ", StringComparison.Ordinal)   ||
                   t.StartsWith("sealed ", StringComparison.Ordinal)    || t.StartsWith("extern ", StringComparison.Ordinal)    ||
                   t.StartsWith("new ", StringComparison.Ordinal)       || t.StartsWith("readonly ", StringComparison.Ordinal);
        }

        /// <summary>
        /// Returns true if <paramref name="keyword"/> appears as a whole word in <paramref name="t"/>
        /// (not part of a longer identifier).
        /// </summary>
        private static bool ContainsTypeKeyword(string t, string keyword)
        {
            int idx = 0;
            while ((idx = t.IndexOf(keyword, idx, StringComparison.Ordinal)) >= 0)
            {
                bool validBefore = idx == 0 || (!char.IsLetterOrDigit(t[idx - 1]) && t[idx - 1] != '_');
                int  afterIdx    = idx + keyword.Length;
                bool validAfter  = afterIdx >= t.Length || (!char.IsLetterOrDigit(t[afterIdx]) && t[afterIdx] != '_');
                if (validBefore && validAfter) return true;
                idx++;
            }
            return false;
        }

        /// <summary>
        /// Returns true if the trimmed line looks like a C# declaration worth including in the outline.
        /// Excludes field declarations, statements, blank lines, and using directives.
        /// </summary>
        private static bool IsCSharpDeclaration(string t)
        {
            // Namespace
            if (t.StartsWith("namespace ", StringComparison.Ordinal)) return true;

            // Type declarations (keyword may be preceded by access modifiers)
            if (ContainsTypeKeyword(t, "class")     || ContainsTypeKeyword(t, "struct") ||
                ContainsTypeKeyword(t, "interface") || ContainsTypeKeyword(t, "enum")   ||
                ContainsTypeKeyword(t, "record"))
                return true;

            // Must have an access/member modifier to be a typed member declaration
            if (!StartsWithAccessModifier(t)) return false;

            // Method, constructor, indexer: has an opening parenthesis
            if (t.IndexOf('(') >= 0) return true;

            // Property with inline accessor block or expression body
            if (t.IndexOf("{ get",  StringComparison.Ordinal) >= 0 ||
                t.IndexOf("{get",   StringComparison.Ordinal) >= 0 ||
                t.IndexOf("{ set",  StringComparison.Ordinal) >= 0 ||
                t.IndexOf("{set",   StringComparison.Ordinal) >= 0 ||
                t.IndexOf("=>",     StringComparison.Ordinal) >= 0)
                return true;

            // Anything else starting with an access modifier (plain field) → skip
            return false;
        }

        /// <summary>
        /// Generates a structural outline of a C# file using line-by-line parsing.
        /// Includes: namespace, type declarations, method/property signatures, first /// summary line.
        /// Excludes: using directives, field declarations, method bodies, blank lines.
        /// </summary>
        public static string GenerateCSharpOutline(string content)
        {
            var    sb            = new StringBuilder();
            int    braceDepth    = 0;
            string pendingDoc    = null;
            int    pendingDocLine = 0;
            int    lineNumber    = 0;

            using (var reader = new StringReader(content))
            {
                string line;
                while ((line = reader.ReadLine()) != null)
                {
                    lineNumber++;
                    string t = line.Trim();

                    if (t.Length == 0) { pendingDoc = null; continue; }

                    // XML doc comment: capture first non-empty content line of <summary>
                    if (t.StartsWith("///", StringComparison.Ordinal))
                    {
                        if (pendingDoc == null)
                        {
                            string text = StripXmlTags(t.Substring(3));
                            if (text.Length > 0)
                            {
                                pendingDoc     = text;
                                pendingDocLine = lineNumber;
                            }
                        }
                        continue;
                    }

                    // Other comments, preprocessor, using directives: skip and clear doc
                    if (t.StartsWith("//", StringComparison.Ordinal) || t.StartsWith("#", StringComparison.Ordinal) || t.StartsWith("using ", StringComparison.Ordinal) ||
                        t.StartsWith("[assembly", StringComparison.Ordinal))
                    {
                        pendingDoc = null;
                        continue;
                    }

                    // Attribute lines (e.g., [Obsolete], [SuppressMessage]): skip but
                    // preserve pendingDoc so it applies to the following declaration.
                    if (t.StartsWith("[", StringComparison.Ordinal) && !IsCSharpDeclaration(t))
                        continue;

                    // Count braces on this line once (used for both sig trimming and depth update).
                    int lineOpens = 0, lineCloses = 0;
                    foreach (char c in t)
                    {
                        if      (c == '{') lineOpens++;
                        else if (c == '}') lineCloses++;
                    }

                    // Emit declaration if we're at a shallow scope (not inside a method body).
                    // braceDepth 0 = namespace/file, 1 = outer type, 2 = member/nested type,
                    // 3 = member of nested type. Depth 4+ is deep inside method bodies — stop there.
                    // Valid C# cannot have access-modifier declarations inside method bodies, so
                    // IsCSharpDeclaration produces no false positives at depth 3.
                    if (braceDepth <= 3 && IsCSharpDeclaration(t))
                    {
                        string indent = braceDepth == 0 ? "" :
                                        braceDepth == 1 ? "  " :
                                        braceDepth == 2 ? "    " : "      ";

                        if (pendingDoc != null)
                        {
                            sb.AppendLine($"{pendingDocLine,6}: {indent}/// {pendingDoc}");
                            pendingDoc = null;
                        }

                        // Show full line when braces are balanced (e.g., auto-properties).
                        // Trim at the first '{' when the line opens a multi-line body.
                        string sig;
                        if (lineOpens > lineCloses)
                        {
                            int braceIdx = t.IndexOf('{');
                            sig = braceIdx > 0 ? t.Substring(0, braceIdx).TrimEnd() : t;
                        }
                        else
                        {
                            sig = t;
                        }

                        sb.AppendLine($"{lineNumber,6}: {indent}{sig}");
                    }
                    else
                    {
                        pendingDoc = null;
                    }

                    // Update brace depth (after emission so depth reflects outer scope at emit time).
                    braceDepth += lineOpens - lineCloses;
                    if (braceDepth < 0) braceDepth = 0;
                }
            }

            string result = sb.ToString().TrimEnd();
            return result.Length > 0 ? result : "(no declarations found)";
        }

        /// <summary>Extracts a XAML element name and key attributes for the outline.</summary>
        private static string ExtractXamlTag(string line)
        {
            int start   = line.IndexOf('<') + 1;
            int nameEnd = start;
            while (nameEnd < line.Length && line[nameEnd] != ' ' && line[nameEnd] != '>' && line[nameEnd] != '/')
                nameEnd++;
            string name = line.Substring(start, nameEnd - start);

            var attrs = new List<string>();
            foreach (string attr in new[] { "x:Name", "x:Class", "x:Key", "Name" })
            {
                int idx = line.IndexOf(attr + "=\"", StringComparison.Ordinal);
                if (idx < 0) continue;
                int valStart = idx + attr.Length + 2;
                int valEnd   = line.IndexOf('"', valStart);
                if (valEnd > valStart)
                    attrs.Add($"{attr}=\"{line.Substring(valStart, valEnd - valStart)}\"");
            }
            return attrs.Count > 0 ? $"<{name} {string.Join(" ", attrs)}>" : $"<{name}>";
        }

        /// <summary>Generates a XAML element tree outline to depth 2 with key attributes.</summary>
        private static string GenerateXamlOutline(string content)
        {
            var sb    = new StringBuilder();
            int depth = 0;

            using (var reader = new StringReader(content))
            {
                string line;
                while ((line = reader.ReadLine()) != null)
                {
                    string t = line.Trim();
                    if (!t.StartsWith("<", StringComparison.Ordinal) || t.StartsWith("<!--", StringComparison.Ordinal) || t.StartsWith("<?", StringComparison.Ordinal)) continue;

                    bool closing     = t.StartsWith("</", StringComparison.Ordinal);
                    bool selfClosing = t.EndsWith("/>", StringComparison.Ordinal) || (t.Contains("/>") && !closing);

                    if (closing) { depth--; continue; }
                    if (depth <= 2)
                        sb.AppendLine($"{new string(' ', depth * 2)}{ExtractXamlTag(t)}");
                    if (!selfClosing) depth++;
                }
            }

            string result = sb.ToString().TrimEnd();
            return result.Length > 0 ? result : "(empty)";
        }

        /// <summary>Generates a JSON outline showing top-level keys with value types.</summary>
        private static string GenerateJsonOutline(string content)
        {
            var sb    = new StringBuilder();
            int depth = 0;

            using (var reader = new StringReader(content))
            {
                string line;
                while ((line = reader.ReadLine()) != null)
                {
                    string t = line.Trim().TrimEnd(',');

                    // Update depth based on bracket characters
                    foreach (char c in t)
                    {
                        if (c == '{' || c == '[') depth++;
                        else if (c == '}' || c == ']') depth--;
                    }

                    if (depth != 1) continue;

                    // Match "key": value at top level (depth was 1 before this line's braces)
                    if (!t.StartsWith("\"", StringComparison.Ordinal)) continue;
                    int keyEnd = t.IndexOf("\":", 1, StringComparison.Ordinal);
                    if (keyEnd < 0) continue;

                    string key  = t.Substring(0, keyEnd + 1);
                    string rest = t.Substring(keyEnd + 2).Trim();
                    string valueType = rest.StartsWith("{", StringComparison.Ordinal)  ? "object" :
                                       rest.StartsWith("[", StringComparison.Ordinal)  ? "array"  :
                                       rest.StartsWith("\"", StringComparison.Ordinal) ? "string" :
                                       rest == "true" || rest == "false" ? "bool" :
                                       rest == "null" ? "null" : "number";
                    sb.AppendLine($"  {key}: {valueType}");
                }
            }

            string result = sb.ToString().TrimEnd();
            return result.Length > 0 ? result : "(empty)";
        }

        /// <summary>Generates an outline of MSBuild project files showing PropertyGroup/ItemGroup contents.</summary>
        private static string GenerateProjOutline(string content)
        {
            var    sb           = new StringBuilder();
            bool   inGroup      = false;

            using (var reader = new StringReader(content))
            {
                string line;
                while ((line = reader.ReadLine()) != null)
                {
                    string t = line.Trim();

                    if (t.StartsWith("<PropertyGroup", StringComparison.Ordinal) || t.StartsWith("<ItemGroup", StringComparison.Ordinal))
                    {
                        sb.AppendLine(t.Replace(">", "").Replace("/", "").Trim() + ">");
                        inGroup = true;
                        continue;
                    }
                    if (t.StartsWith("</PropertyGroup", StringComparison.Ordinal) || t.StartsWith("</ItemGroup", StringComparison.Ordinal))
                    {
                        inGroup = false;
                        continue;
                    }
                    if (!inGroup || !t.StartsWith("<", StringComparison.Ordinal) || t.StartsWith("<!--", StringComparison.Ordinal)) continue;

                    // Extract element name
                    int nameEnd = 1;
                    while (nameEnd < t.Length && t[nameEnd] != ' ' && t[nameEnd] != '>' && t[nameEnd] != '/')
                        nameEnd++;
                    string elem = t.Substring(1, nameEnd - 1);

                    // Extract inner text (for PropertyGroup values)
                    int innerStart = t.IndexOf('>') + 1;
                    int innerEnd   = t.LastIndexOf('<');
                    string value   = innerStart > 0 && innerEnd > innerStart
                        ? t.Substring(innerStart, innerEnd - innerStart).Trim()
                        : "";
                    if (value.Length > 60) value = value.Substring(0, 60) + "...";

                    sb.AppendLine(value.Length > 0 ? $"  <{elem}>{value}" : $"  <{elem}>");
                }
            }

            string result = sb.ToString().TrimEnd();
            return result.Length > 0 ? result : "(empty)";
        }

        /// <summary>Generates a head+tail outline for non-code file types.</summary>
        private static string GenerateGenericOutline(string content)
        {
            string[] lines = content.Split('\n');
            if (lines.Length <= 8) return content.TrimEnd();

            const int head = 5, tail = 3;
            var parts = new StringBuilder();
            for (int k = 0; k < head && k < lines.Length; k++)
                parts.AppendLine(lines[k].TrimEnd('\r'));
            parts.Append($"... ({lines.Length - head - tail} lines) ...");
            for (int k = lines.Length - tail; k < lines.Length; k++)
                parts.Append("\n" + lines[k].TrimEnd('\r'));
            return parts.ToString().TrimEnd();
        }

        /// <summary>Dispatches to the appropriate outline generator based on file extension.</summary>
        public static string GenerateOutline(string filename, string blockContent)
        {
            string ext = Path.GetExtension(filename ?? "").TrimStart('.').ToLowerInvariant();
            switch (ext)
            {
                case "cs":      return GenerateCSharpOutline(blockContent);
                case "xaml":    return GenerateXamlOutline(blockContent);
                case "json":
                case "jsonc":   return GenerateJsonOutline(blockContent);
                case "csproj":
                case "slnx":
                case "props":
                case "targets": return GenerateProjOutline(blockContent);
                default:        return GenerateGenericOutline(blockContent);
            }
        }

        private const int BudgetGuardKeepHead = 200;
        private const int BudgetGuardKeepTail = 50;

        /// <summary>
        /// Pre-append budget guard: truncates oversized [READ:] blocks in the userMessage string
        /// BEFORE it is added to _conversationHistory. Preserves append-only invariant.
        /// Returns the (possibly modified) userMessage and an optional log string.
        /// </summary>
        private string ApplyPreAppendBudgetGuard(string userMessage, out string logMsg)
        {
            logMsg = null;
            if (string.IsNullOrEmpty(userMessage)) return userMessage;
            if (!userMessage.Contains("[READ:")) return userMessage;

            // Estimate what total would be with this message added
            int currentTotal = EstimateHistoryTokens();
            int msgTokens = EstimateTokens(userMessage);
            if (currentTotal + msgTokens <= _budget.HistoryHardLimit) return userMessage;

            // Truncate oversized READ blocks to head+tail
            var truncatedFiles = new List<string>();
            int tagStart = userMessage.IndexOf("[READ:", StringComparison.Ordinal);
            while (tagStart >= 0)
            {
                bool isSqueezed = tagStart >= 10 &&
                    string.Equals(userMessage.Substring(tagStart - 10, 10), "[SQUEEZED]", StringComparison.Ordinal);

                int tagEnd = userMessage.IndexOf(']', tagStart);
                if (tagEnd < 0) break;

                string filename = userMessage.Substring(tagStart + 6, tagEnd - tagStart - 6);
                bool isSpecial = string.Equals(filename, "SUPERSEDED", StringComparison.OrdinalIgnoreCase)
                              || string.Equals(filename, "OUTLINE", StringComparison.OrdinalIgnoreCase);

                if (!isSqueezed && !isSpecial)
                {
                    int contentStart = tagEnd + 1;
                    if (contentStart < userMessage.Length && userMessage[contentStart] == '\n')
                        contentStart++;

                    int nextTag = userMessage.IndexOf("\n[", contentStart, StringComparison.Ordinal);
                    int blockEnd = nextTag >= 0 ? nextTag : userMessage.Length;

                    string blockContent = userMessage.Substring(contentStart, blockEnd - contentStart);
                    string[] lines = blockContent.Split('\n');
                    int lineCount = lines.Length;

                    if (lineCount > BudgetGuardKeepHead + BudgetGuardKeepTail)
                    {
                        int omitted = lineCount - BudgetGuardKeepHead - BudgetGuardKeepTail;
                        var head = new string[BudgetGuardKeepHead];
                        var tail = new string[BudgetGuardKeepTail];
                        Array.Copy(lines, 0, head, 0, BudgetGuardKeepHead);
                        Array.Copy(lines, lineCount - BudgetGuardKeepTail, tail, 0, BudgetGuardKeepTail);
                        string truncated = string.Join("\n", head)
                            + $"\n[... {omitted} lines omitted — use READ with line range to see specific sections ...]\n"
                            + string.Join("\n", tail);

                        userMessage = userMessage.Substring(0, contentStart) + truncated
                            + (nextTag >= 0 ? userMessage.Substring(nextTag) : "");

                        truncatedFiles.Add($"{Regex.Replace(filename, @":\d+(?:-\d+)?$", "")} ({lineCount}→{BudgetGuardKeepHead + BudgetGuardKeepTail} lines)");

                        // Re-check: if now within budget, stop truncating
                        if (currentTotal + EstimateTokens(userMessage) <= _budget.HistoryHardLimit)
                            break;

                        // Restart scan — string changed
                        tagStart = userMessage.IndexOf("[READ:", 0, StringComparison.Ordinal);
                        continue;
                    }
                }

                tagStart = userMessage.IndexOf("[READ:", tagEnd + 1, StringComparison.Ordinal);
            }

            if (truncatedFiles.Count > 0)
                logMsg = $"\n[CONTEXT] Budget guard: Truncated {string.Join(", ", truncatedFiles)} to fit budget.\n";

            return userMessage;
        }

        /// <summary>
        /// Removes the oldest user/assistant pairs from history, keeping at most <paramref name="maxTurns"/> pairs.
        /// Always preserves index 0 (system) and the last entry (pending user message).
        /// Returns the number of messages removed.
        /// </summary>
        private int TrimConversationHistory(int maxTurns)
        {
            // Layout: [0]=system, [1..Count-2]=prior turns (user/assistant pairs), [Count-1]=current user
            int priorMessages = _conversationHistory.Count - 2;
            if (priorMessages <= 0)
                return 0;

            int priorPairs = priorMessages / 2;
            if (priorPairs <= maxTurns)
                return 0;

            int pairsToRemove = priorPairs - maxTurns;
            int messagesToRemove = pairsToRemove * 2;

            // Build a drop summary before removing — preserves awareness of what happened
            var summaryParts = new List<string>();
            for (int i = 1; i <= messagesToRemove && i < _conversationHistory.Count; i++)
            {
                var msg = _conversationHistory[i];
                string snippet = BuildDropSnippet(msg);
                if (snippet != null) summaryParts.Add(snippet);
            }
            string dropSummary = summaryParts.Count > 0
                ? $"[DROPPED] Turns 1-{pairsToRemove}: {string.Join(", ", summaryParts)}"
                : $"[DROPPED] {pairsToRemove} turn(s) removed for budget";

            _conversationHistory.RemoveRange(1, messagesToRemove);

            // Insert summary as a system-role message so the model knows what happened
            _conversationHistory.Insert(1, new ChatMessage("system", dropSummary));

            return messagesToRemove;
        }

        /// <summary>
        /// Drops the oldest complete turn-groups from history.
        /// A turn-group is either:
        ///   - tool_use group: assistant (with tool_calls) + all following tool results + next user message
        ///   - regular group: assistant + user (existing pair behavior)
        /// Dropping complete groups prevents orphaned tool_call/tool_result messages.
        /// Always preserves index 0 (system) and the last entry (pending user message).
        /// When <paramref name="withSummaries"/> is true, inserts a drop summary; otherwise drops silently.
        /// Also skips any pinned content (DevMind.md, SCRATCHPAD) at the start of history.
        /// Returns the number of messages actually removed.
        /// </summary>
        private int TrimOldestTurns(int groupsToRemove, bool withSummaries)
        {
            // Layout: [0]=system, [1..Count-2]=prior turns, [Count-1]=current user
            // Find the first removable index (skip pinned system messages after index 0)
            int startIdx = 1;
            while (startIdx < _conversationHistory.Count - 1)
            {
                string c = _conversationHistory[startIdx].Content;
                if (c.Contains("[DevMind.md]") || c.Contains("[TASK STATE]") || c.Contains("[DROPPED]"))
                    startIdx++;
                else
                    break;
            }

            int lastRemovable = _conversationHistory.Count - 1; // exclude last (current user)

            // Build a list of complete turn-groups starting from startIdx
            var groups = new List<int[]>(); // each entry is [groupStart, groupEnd) indices
            int cursor = startIdx;
            while (cursor < lastRemovable && groups.Count < groupsToRemove)
            {
                int groupStart = cursor;
                var msg = _conversationHistory[cursor];

                if (msg.Role == "assistant" && msg.ToolCalls != null && msg.ToolCalls.Count > 0)
                {
                    // tool_use group: assistant (with tool_calls) + all following tool results + optional user
                    cursor++; // past assistant
                    while (cursor < lastRemovable && _conversationHistory[cursor].Role == "tool")
                        cursor++; // consume all tool results
                    if (cursor < lastRemovable && _conversationHistory[cursor].Role == "user")
                        cursor++; // consume the following user message
                }
                else
                {
                    // Regular group: current message + next message (classic pair)
                    cursor++;
                    if (cursor < lastRemovable)
                        cursor++;
                }

                groups.Add(new[] { groupStart, cursor });
            }

            if (groups.Count == 0)
                return 0;

            // Calculate total messages to remove
            int totalEnd = groups[groups.Count - 1][1];
            int messagesToRemove = totalEnd - startIdx;

            if (messagesToRemove <= 0)
                return 0;

            if (withSummaries)
            {
                var summaryParts = new List<string>();
                for (int i = startIdx; i < totalEnd && i < _conversationHistory.Count; i++)
                {
                    string snippet = BuildDropSnippet(_conversationHistory[i]);
                    if (snippet != null) summaryParts.Add(snippet);
                }
                string dropSummary = summaryParts.Count > 0
                    ? $"[DROPPED] {groups.Count} group(s): {string.Join(", ", summaryParts)}"
                    : $"[DROPPED] {groups.Count} group(s) removed for budget";

                _conversationHistory.RemoveRange(startIdx, messagesToRemove);
                _conversationHistory.Insert(startIdx, new ChatMessage("system", dropSummary));
            }
            else
            {
                _conversationHistory.RemoveRange(startIdx, messagesToRemove);
            }

            return messagesToRemove;
        }

        /// <summary>
        /// Builds a short snippet describing a message for drop summaries.
        /// </summary>
        private static string BuildDropSnippet(ChatMessage msg)
        {
            string c = msg.Content;
            if (c.Length == 0) return null;

            if (c.Contains("[READ:"))
            {
                var files = new List<string>();
                int sf = 0;
                while (true)
                {
                    int ts = c.IndexOf("[READ:", sf, StringComparison.Ordinal);
                    if (ts < 0) break;
                    int te = c.IndexOf(']', ts);
                    if (te < 0) break;
                    string fn = c.Substring(ts + 6, te - ts - 6);
                    if (!string.Equals(fn, "SUPERSEDED", StringComparison.OrdinalIgnoreCase) &&
                        !string.Equals(fn, "OUTLINE", StringComparison.OrdinalIgnoreCase))
                        files.Add(fn);
                    sf = te + 1;
                }
                if (files.Count > 0) return $"READ {string.Join(", ", files)}";
            }

            if (c.Contains("[PATCH-RESULT:")) return "PATCH applied";
            if (c.Contains("[SHELL-RESULT:"))
            {
                bool ok = c.IndexOf("Build succeeded", StringComparison.OrdinalIgnoreCase) >= 0;
                return ok ? "build succeeded" : "shell command";
            }

            if (msg.Role == "tool")
            {
                string t = c.Trim();
                if (t.Length > 60) t = t.Substring(0, 60) + "...";
                return $"tool result: {t}";
            }

            if (msg.Role == "assistant")
            {
                if (msg.ToolCalls != null && msg.ToolCalls.Count > 0)
                    return $"tool call ({msg.ToolCalls.Count} call(s))";
                string t = c.Trim();
                if (t.Length > 40) t = t.Substring(0, 40) + "...";
                return $"response: {t}";
            }

            return null;
        }

        /// <summary>
        /// One request's chat_template_kwargs: enable_thinking, plus reasoning_effort when there is
        /// a word to send. Thinking on: the explicit effort, if any. Thinking off: only the model
        /// row's ThinkingOffEffort, for a template that ignores enable_thinking:false (Muse Glimmer
        /// would run at xhigh). In memory only - no config read per request.
        /// </summary>
        private JObject BuildTemplateKwargs(bool thinking)
        {
            string effort = thinking
                ? _options.ReasoningEffort
                : _options.ThinkingOffEffort
                    ?? ModelProfiles.Find(_serverModelId, _options.ModelProfileAliases)?.ThinkingOffEffort;
            var kwargs = new JObject { ["enable_thinking"] = thinking };
            if (!string.IsNullOrWhiteSpace(effort))
                kwargs["reasoning_effort"] = effort.Trim().ToLowerInvariant();
            return kwargs;
        }

       private string BuildRequestJson(string modelName, bool forceToolChoiceRequired = false, int maxTokens = 0)
        {
            // System-message normalization (single source of truth for the wire format).
            //
            // Some chat templates (e.g. Qwen) require EXACTLY ONE system message and it
            // MUST be the first element: "System message must be at the beginning."
            // Several code paths legitimately insert system-role messages mid-history —
            // [DROPPED] eviction/trim summaries from EvictStaleContext / TrimOldestTurns /
            // TrimConversationHistory all Insert at index 1. That places a SECOND system
            // message after position 0 and the server rejects the request with a 500.
            //
            // Rather than police every insertion site, normalize here at the single point
            // where the payload is assembled: collect ALL system content, emit it as one
            // leading system message, and serialize every other message in original order.
            // This guarantees a valid array no matter which path added system content.
            var messages = new JArray();

            var systemParts = new System.Collections.Generic.List<string>();
            var nonSystem   = new System.Collections.Generic.List<ChatMessage>();
            foreach (var m in _conversationHistory)
            {
                if (m.Role == "system")
                {
                    if (!string.IsNullOrEmpty(m.Content))
                        systemParts.Add(m.Content);
                }
                else
                {
                    nonSystem.Add(m);
                }
            }

            // Exactly one system message, at index 0. Merge any later system content
            // (drop summaries, etc.) into the single leading message so nothing is lost.
            messages.Add(new JObject
            {
                ["role"]    = "system",
                ["content"] = systemParts.Count > 0
                    ? string.Join("\n\n", systemParts)
                    : GetSystemPrompt()
            });

            foreach (var msg in nonSystem)
            {
                var msgObj = new JObject
                {
                    ["role"]    = msg.Role,
                    ["content"] = msg.ContentParts != null ? (JToken)msg.ContentParts : msg.Content
                };

                // Assistant messages with tool_calls must include the tool_calls array.
                // Sanitize the arguments to valid compact JSON strings first: vLLM 0.22.1
                // re-parses each arguments value with json.loads() and returns a 400
                // (JSONDecodeError) on a truncated/duplicated/empty/object value, which then
                // poisons every subsequent turn in the conversation. See SanitizeToolCallArguments.
                if (msg.Role == "assistant" && msg.ToolCalls != null)
                {
                    msgObj["tool_calls"] = SanitizeToolCallArguments(msg.ToolCalls);
                }

                // Tool result messages must include tool_call_id
                if (msg.Role == "tool" && msg.ToolCallId != null)
                {
                    msgObj["tool_call_id"] = msg.ToolCallId;
                }

                messages.Add(msgObj);
            }

            var request = new JObject
            {
                ["messages"] = messages,
                ["stream"] = true
            };

            // Per-request output ceiling (0 = omit → the server's -n default applies).
            // Used by bounded workloads like /digest, where an uncapped stochastic
            // repetition loop can otherwise run to the server's full -n budget (observed:
            // a 5-page chunk that normally stops at ~1K output tokens looped to ~28K).
            if (maxTokens > 0)
            {
                request["max_tokens"] = maxTokens;
            }

            ApplyIdSlot(request);

            // vLLM omits the streaming usage object unless explicitly requested. Without this,
            // ParseLiveUsage/ParseVllmUsage/FinalizeVllmTimings receive no usage and the tok/s +
            // in/out token counts never populate on the vLLM path. include_usage alone only emits
            // usage on the terminal chunk (OpenAI semantics); continuous_usage_stats (a vLLM
            // extension) attaches usage to EVERY chunk so the live counter advances during
            // generation instead of falling back to the SSE delta count.
            if (ServerType == LlmServerType.Vllm)
            {
                request["stream_options"] = new JObject
                {
                    ["include_usage"] = true,
                    ["continuous_usage_stats"] = true
                };
            }
            else if (ServerType.SpeaksLlamaServerProtocol())
            {
                // llama-server emits a per-chunk `timings` block (predicted_n / predicted_per_second)
                // only when the request asks for it. This is the authoritative live tok/s source:
                // predicted_n is the true running token count and predicted_per_second the cumulative
                // rate — both account for speculative decoding, which the client-side chunk count
                // undercounts 5-12x. llama-server protocol only (llama-server, Strata): vLLM
                // ignores this field (it uses stream_options.continuous_usage_stats above instead).
                request["timings_per_token"] = true;
            }

            if (ServerType == LlmServerType.Vllm || ServerType.SpeaksLlamaServerProtocol())
            {
                // vLLM and llama-server (--jinja) toggle Qwen-style reasoning via the chat
                // template, not the Anthropic-style {"thinking": {"type": "disabled"}} object
                // (both ignore it — llama-server field evidence: headless tasks ran unbounded
                // multi-minute think blocks with ShowLlmThinking=false because the old
                // else-branch sent the ignored Anthropic form). enable_thinking rides in
                // chat_template_kwargs; when thinking is on, vLLM additionally caps the budget.
                // llama-server's budget (verified on llama.cpp b10499 — NOT on/off only):
                //   * --reasoning-budget N is a real SERVER flag: -1 unrestricted, 0 immediate
                //     end, N>0 a token budget. This deployment launches with 1500.
                //   * reasoning_budget as a REQUEST BODY field is NOT honoured (tested: a request
                //     with budget 40 still produced ~1424 characters of reasoning). It is
                //     CLI/server-global only, so it CANNOT be a per-job parameter here.
                //   * --chat-template-kwargs at server launch MERGES with per-request
                //     chat_template_kwargs (not replaced): verified via /apply-template — a
                //     request carrying only enable_thinking still resolved reasoning_effort
                //     from the launch flag.
                //   * The server launches with reasoning_effort=medium, and in this model's chat
                //     template medium injects NO instruction text (only 'xhigh' and 'low' have
                //     branches; medium falls through empty) — an abstention, not a middle.
                //   * reasoning_effort CAN be set per request via chat_template_kwargs, unlike
                //     the budget. H-84: it is sent ONLY when an explicit effort was resolved for
                //     THIS model (ILlmOptions.ReasoningEffort - devmind_task_start normalizes it
                //     against the model's ModelProfiles row and refuses a word the model does not
                //     accept). Null/blank sends no reasoning_effort at all, so the model's or the
                //     server's own default applies. The old unconditional "medium" was a Qwen3.8
                //     Flash-Next rule applied to every backend: qwen4-35b-a3b-ultra raises on it.
                //     With thinking off the template never reads it, so the request stays exactly
                //     {enable_thinking:false} - except on a model whose template has no off
                //     switch (see BuildTemplateKwargs).
                request["chat_template_kwargs"] = BuildTemplateKwargs(_options.ShowLlmThinking);
                if (_options.ShowLlmThinking && ServerType == LlmServerType.Vllm)
                {
                    request["thinking_token_budget"] = 2048;
                }
            }
            else if (!_options.ShowLlmThinking)
            {
                request["thinking"] = new JObject { ["type"] = "disabled" };
            }

            if (!string.IsNullOrWhiteSpace(modelName))
            {
                request["model"] = modelName;
            }

           // External MCP tools (mcp__<server>__<tool>) ride after the static catalogue, for
           // servers McpClients has already started. GetExposedTools is a cached snapshot — no
           // I/O on the request path.
           request["tools"] = McpClients == null
               ? ToolRegistry.BuildToolsArray()
               : ToolRegistry.BuildToolsArray(McpClients.GetExposedTools());

           // Layer 1 (cold-start): force the model to make a tool call on the
            // opening turn. Without this, the model often writes prose like "let me check X,
            // now let me check Y" with no tool_calls and then stops — wasting a turn.
            //
            // Detection: count messages with Role == "tool" in the conversation history.
            // Zero tool-result messages → this is still the cold start → force "required".
            // >= 1 tool result → the rhythm is established → use "auto".
            //
            // Layer 2 (mid-session retry): when the LoopDriver detects a narration stall
            // (prose with no tool_calls but with a claim signal), it forces a single retry
            // with tool_choice="required" regardless of the cold-start count. This catches
            // stalls that happen after tool results already exist in context.
            //
            // Trade-off: a genuinely tool-free opening question (e.g. "what is 17×23") would
            // be forced into a spurious tool call. Rare in real coding use.
            const bool ForceToolChoiceOnColdStart = true;
            if (ForceToolChoiceOnColdStart)
            {
                // Layer 2 override: explicit force from the retry path always wins.
                if (forceToolChoiceRequired)
                {
                    request["tool_choice"] = "required";
                }
                else
                {
                    int toolResultCount = 0;
                    for (int ti = 0; ti < _conversationHistory.Count; ti++)
                    {
                        if (_conversationHistory[ti].Role == "tool")
                        {
                            toolResultCount++;
                        }
                    }
                    request["tool_choice"] = toolResultCount == 0 ? "required" : "auto";
                }
            }

            return request.ToString(Formatting.None);
        }

        /// <summary>
        /// Extracts server-reported timings from the last SSE data line.
        /// Updates LastPromptTokens, LastGeneratedTokens, etc. if the timings object is present.
        /// </summary>
        private void ParseTimings(string lastData)
        {
            if (string.IsNullOrEmpty(lastData)) return;
            try
            {
                var obj = JObject.Parse(lastData);
                var timings = obj?["timings"];
                if (timings == null)
                {
                    // Observability only (no behavior change): a terminal chunk with no
                    // timings means no n_past this round, so the hybrid leans harder on the
                    // estimate tail. Surface it so a backend that stops emitting timings
                    // shows up in traces instead of silently widening the estimate.
                    if (_options.ShowDebugOutput)
                        System.Diagnostics.Debug.WriteLine(
                            "[DevMind TRACE] ParseTimings: terminal chunk had no timings — n_past unavailable this round.");
                    return;
                }

                int promptN = timings["prompt_n"]?.Value<int>() ?? 0;
                int cacheN = timings["cache_n"]?.Value<int>() ?? 0;
                LastCachedPromptTokens = cacheN;   // the TUI meter's cached share; 0 when the backend reports none
                double promptMs = timings["prompt_ms"]?.Value<double>() ?? 0;
                int predictedN = timings["predicted_n"]?.Value<int>() ?? 0;
                double predictedMs = timings["predicted_ms"]?.Value<double>() ?? 0;
                int nCtx = timings["n_ctx"]?.Value<int>() ?? 0;
                int nPast = timings["n_past"]?.Value<int>() ?? 0;

                // Full prompt = freshly-evaluated (prompt_n) + KV-cache-reused (cache_n); this
                // equals usage.prompt_tokens. prompt_n alone undercounts on cache hits (agentic
                // resubmits), so use the sum for both the finalized and live "in" counts.
                int promptTotal = promptN + cacheN;
                CacheReuse.RecordTurn(promptN, cacheN, _historyMutatedThisSend);

                // Per-request usage record (headless job totals). prompt_n is the freshly
                // processed portion, cache_n the KV-cache-reused portion; timings arrive on
                // the terminal chunk of every llama.cpp stream, so this fires once per request.
                LastRequestUsage = new RequestUsage
                {
                    PromptTotal = promptTotal,
                    PromptNew = promptN,
                    Completion = predictedN,
                };

                if (promptTotal > 0) LastPromptTokens = promptTotal;
                if (promptTotal > LivePromptTokens) LivePromptTokens = promptTotal;
                if (promptMs > 0) LastPromptMs = promptMs;
                if (predictedN > 0) LastGeneratedTokens = predictedN;
                // Finalize the live counter to the authoritative server count, so the displayed
                // number lands exactly on predicted_n at end-of-turn regardless of usage cadence.
                if (predictedN > LiveGeneratedTokens) LiveGeneratedTokens = predictedN;
                if (predictedMs > 0) LastGeneratedMs = predictedMs;
                if (nCtx > 0) ServerContextSize = nCtx;

                // n_past is the authoritative in-context count and wins whenever the backend
                // reports it. llama-server b10499 does not: across 15,135 recorded turns it was
                // never > 0, so LastContextUsed stayed at 0 for every job and everything gated
                // on it — the context-window guard, the n_past-based compaction gate, the live
                // "[CONTEXT] used / n_ctx" meter — was inert while the server itself reported
                // prompts of 234k tokens against a 262k window.
                //
                // prompt_n + cache_n is the same quantity: the full prompt as evaluated plus as
                // served from cache, which the server's own usage.prompt_tokens equals and which
                // ParseVllmUsage already treats as "the analogue of n_past" on vLLM. It describes
                // THIS request's prompt, not the server's cache occupancy, so it tracks history
                // correctly across a compaction (the request shrinks; cache_n only ever counts
                // tokens of the current prompt). Like n_past, it excludes tokens generated in the
                // same turn — the guard has always measured the prompt side.
                //
                // Fallback only. The whole block below runs on whichever count was measured, so
                // the anchor (_lastServerCountIndex) and the growth deltas that feed the predictive
                // compaction threshold stay paired with LastContextUsed instead of going stale.
                int measured = nPast > 0 ? nPast : promptTotal;
                if (measured > 0)
                {
                    LastContextUsed = measured;
                    _lastServerCountIndex = _conversationHistory.Count;

                    // Track context growth deltas for predictive threshold
                    LastContextDelta = (_previousContextUsed > 0 && measured > _previousContextUsed) ? measured - _previousContextUsed : 0;
                    if (LastContextDelta > 0)
                    {
                        _contextDeltas.Add(LastContextDelta);
                        if (_contextDeltas.Count > 5) _contextDeltas.RemoveAt(0);
                    }
                    _previousContextUsed = measured;
                }
                else if (_options.ShowDebugOutput)
                {
                    // Observability only: timings present but neither n_past nor prompt_n/cache_n
                    // carried a count. The paired anchor (LastContextUsed / _lastServerCountIndex)
                    // stays frozen; flag the widening estimate tail for trace visibility.
                    System.Diagnostics.Debug.WriteLine(
                        "[DevMind TRACE] ParseTimings: timings present but no context count (n_past and prompt_n+cache_n both 0) — estimate tail widens (anchor frozen).");
                }
            }
            catch
            {
                // Timings missing or malformed — leave previous values unchanged
            }
        }

        /// <summary>
        /// vLLM context tracking: folds <c>usage.prompt_tokens</c> from a streamed chunk into
        /// <see cref="LastContextUsed"/> (vLLM's analogue of llama-server's n_past) and anchors
        /// the hybrid estimator to the current history length. No-op when the chunk carries no
        /// usage object — vLLM emits usage only on the terminal chunk by default.
        /// </summary>
        private void ParseVllmUsage(string json)
        {
            try
            {
                var usage = JObject.Parse(json)?["usage"];
                if (usage == null) return;
                int prompt = usage["prompt_tokens"]?.Value<int>() ?? 0;
                int completion = usage["completion_tokens"]?.Value<int>() ?? 0;
                int? cached = usage["prompt_tokens_details"]?["cached_tokens"]?.Value<int>();
                // Per-request usage record (headless job totals) from the OPENAI-COMPATIBLE
                // usage object — the generic path for any server that reports usage without
                // llama.cpp's timings block. The cached/new split comes from
                // prompt_tokens_details.cached_tokens (OpenAI convention) when present;
                // without it PromptNew stays null and the job's tokens_in_new is null too.
                // On llama.cpp this runs per chunk with cumulative counts; the terminal
                // chunk's values are the authoritative per-request ones, and ParseTimings
                // overwrites the record right after the stream ends (same source values).
                LastRequestUsage = new RequestUsage
                {
                    PromptTotal = prompt,
                    PromptNew = cached.HasValue ? Math.Max(0, prompt - cached.Value) : (int?)null,
                    Completion = completion,
                };
                if (prompt > 0)
                {
                    LastContextUsed = prompt;
                    _lastServerCountIndex = _conversationHistory.Count;

                    // Track context growth deltas for the predictive threshold, mirroring the
                    // n_past path in ParseTimings.
                    LastContextDelta = (_previousContextUsed > 0 && prompt > _previousContextUsed) ? prompt - _previousContextUsed : 0;
                    if (LastContextDelta > 0)
                    {
                        _contextDeltas.Add(LastContextDelta);
                        if (_contextDeltas.Count > 5) _contextDeltas.RemoveAt(0);
                    }
                    _previousContextUsed = prompt;
                }
            }
            catch
            {
                // Malformed/partial chunk — keep the last good context count.
            }
        }

        /// <summary>
        /// Finalizes vLLM generation timing from the terminal SSE chunk. vLLM reports no
        /// server-side timings, so tok/s is computed on the client:
        /// <c>usage.completion_tokens / elapsed_ms * 1000</c>, where elapsed is the wall-clock
        /// span from the first chunk (<see cref="_streamStartMs"/>). Stores the raw token count
        /// and elapsed milliseconds in <see cref="LastGeneratedTokens"/> / <see cref="LastGeneratedMs"/>
        /// (the status line derives tok/s from those, exactly as for ik_llama.cpp), and records
        /// final <c>usage.prompt_tokens</c> into <see cref="LastContextUsed"/>.
        /// </summary>
        private void FinalizeVllmTimings(string lastData)
        {
            if (string.IsNullOrEmpty(lastData)) return;
            try
            {
                var usage = JObject.Parse(lastData)?["usage"];
                if (usage == null) return;

                int completion = usage["completion_tokens"]?.Value<int>() ?? 0;
                int prompt = usage["prompt_tokens"]?.Value<int>() ?? 0;
                int? cached = usage["prompt_tokens_details"]?["cached_tokens"]?.Value<int>();

                // Per-request usage record (headless job totals) from the FINAL chunk's
                // usage object. Runs for vLLM (its only path) and as the generic fallback
                // for any OpenAI-compatible server. llama.cpp's ParseTimings overwrites
                // this record right after the stream ends (same source values —
                // prompt_n + cache_n == usage.prompt_tokens — plus the authoritative
                // predicted_n), so the timings path wins when present.
                LastRequestUsage = new RequestUsage
                {
                    PromptTotal = prompt,
                    PromptNew = cached.HasValue ? Math.Max(0, prompt - cached.Value) : (int?)null,
                    Completion = completion,
                };

                long elapsedMs = _streamStartMs > 0 ? Environment.TickCount64 - _streamStartMs : 0;

                if (completion > 0)
                {
                    LastGeneratedTokens = completion;
                    if (completion > LiveGeneratedTokens) LiveGeneratedTokens = completion;
                }
                if (elapsedMs > 0) LastGeneratedMs = elapsedMs;
                // vLLM omits n_ctx from usage; ensure the meter total is populated from the
                // detected window (ParseTimings sets ServerContextSize from timings.n_ctx).
                if (ServerContextSize <= 0 && _contextSize > 0) ServerContextSize = _contextSize;
                if (prompt > 0)
                {
                    LastContextUsed = prompt;
                    _lastServerCountIndex = _conversationHistory.Count;
                }
            }
            catch
            {
                // Timings missing or malformed — leave previous values unchanged.
            }
        }

        /// <summary>
        /// Records the per-request usage (headless job totals) from the terminal chunk's
        /// OpenAI-compatible <c>usage</c> object — the fallback path for servers that
        /// report usage without llama.cpp's <c>timings</c> block (and without being vLLM,
        /// which has <see cref="FinalizeVllmTimings"/>). No-op when the chunk carries no
        /// usage object. The cached/new split comes from
        /// <c>prompt_tokens_details.cached_tokens</c> (OpenAI convention) when present;
        /// without it PromptNew stays null and the job's tokens_in_new is null too.
        /// </summary>
        private void ParseFinalChunkUsage(string lastData)
        {
            if (string.IsNullOrEmpty(lastData)) return;
            try
            {
                var usage = JObject.Parse(lastData)?["usage"];
                if (usage == null) return;
                int prompt = usage["prompt_tokens"]?.Value<int>() ?? 0;
                int completion = usage["completion_tokens"]?.Value<int>() ?? 0;
                int? cached = usage["prompt_tokens_details"]?["cached_tokens"]?.Value<int>();
                LastRequestUsage = new RequestUsage
                {
                    PromptTotal = prompt,
                    PromptNew = cached.HasValue ? Math.Max(0, prompt - cached.Value) : (int?)null,
                    Completion = completion,
                };
            }
            catch
            {
                // Malformed/partial chunk — no usage record for this request.
            }
        }

        private static string ParseContentDelta(string json)
        {
            try
            {
                var obj = JObject.Parse(json);
                return obj?["choices"]?[0]?["delta"]?["content"]?.ToString();
            }
            catch
            {
                return null;
            }
        }

        /// <summary>
        /// Extracts the streamed reasoning delta (<c>choices[0].delta.reasoning_content</c>)
        /// that llama-server emits for reasoning models. Returns null when absent — the
        /// streaming loop re-wraps non-null reasoning in &lt;think&gt; tags for ThinkFilter.
        /// </summary>
        private static string ParseReasoningDelta(string json)
        {
            try
            {
                var obj = JObject.Parse(json);
                return obj?["choices"]?[0]?["delta"]?["reasoning_content"]?.ToString();
            }
            catch
            {
                return null;
            }
        }

        /// <summary>
        /// Reads the running <c>usage</c> object llama-server attaches to each streamed chunk
        /// and updates <see cref="LiveGeneratedTokens"/> / <see cref="LivePromptTokens"/>.
        /// Monotonic and channel-agnostic (content, reasoning, tool_calls), so it drives the
        /// live status-bar counter reliably. No-op when the server omits usage on a chunk.
        /// </summary>
        private void ParseLiveUsage(string json)
        {
            try
            {
                var obj = JObject.Parse(json);

                // Any server-reported timings or usage object (a JSON null — OpenAI-style
                // "usage": null on mid-stream chunks — does not count) puts the client-side
                // fallback to sleep for the rest of this stream: server values win.
                if (obj?["timings"]?.Type == JTokenType.Object || obj?["usage"]?.Type == JTokenType.Object)
                    _serverLiveDataSeen = true;

                // ── Per-chunk server-true timings (llama-server, timings_per_token=true) ──
                // When present, timings.predicted_n is the authoritative running token count and
                // timings.predicted_per_second the cumulative generation rate. Both reflect the
                // true (spec-decode-aware) speed, so prefer them over usage.completion_tokens and
                // the client wall-clock division. Absent on vLLM — that path keeps using usage.
                var timings = obj?["timings"];
                if (timings != null)
                {
                    int predictedN = timings["predicted_n"]?.Value<int>() ?? 0;
                    double predictedMs = timings["predicted_ms"]?.Value<double>() ?? 0;
                    double predictedPerSec = timings["predicted_per_second"]?.Value<double>() ?? 0;

                    // Server-true running count — monotonic by construction.
                    if (predictedN > LiveGeneratedTokens) LiveGeneratedTokens = predictedN;

                    // Divide-by-near-zero guard: on the first token predicted_n is 1 and
                    // predicted_ms is ~0, so the server reports a garbage rate (e.g. 1000000.0).
                    // Only trust predicted_per_second once there are >1 tokens over >=1ms.
                    if (predictedPerSec > 0 && predictedN > 1 && predictedMs >= 1.0)
                        LiveTokensPerSecond = predictedPerSec;

                    // Live prompt ("in") count. llama-server emits usage.prompt_tokens only in the
                    // terminal chunk, so the in-counter would otherwise sit at 0 for the whole
                    // stream; the timings block carries the prompt size on EVERY chunk. Use
                    // prompt_n + cache_n: prompt_n is only the freshly-evaluated tokens and cache_n
                    // the KV-cache-reused ones, and their sum equals usage.prompt_tokens (the full
                    // prompt). DevMind's agentic resubmits reuse the cache heavily, so prompt_n
                    // alone would badly undercount "in".
                    int promptN = timings["prompt_n"]?.Value<int>() ?? 0;
                    int cacheN = timings["cache_n"]?.Value<int>() ?? 0;
                    LastCachedPromptTokens = cacheN;   // keep the meter's cached share current mid-stream
                    int promptTotal = promptN + cacheN;
                    if (promptTotal > LivePromptTokens) LivePromptTokens = promptTotal;
                }

                var usage = obj?["usage"];
                if (usage == null) return;

                int completion = usage["completion_tokens"]?.Value<int>() ?? 0;
                int prompt = usage["prompt_tokens"]?.Value<int>() ?? 0;
                // Guard against a server emitting a 0/absent usage on the terminal chunk after
                // a real count — never let the live counter regress mid-stream.
                if (completion > LiveGeneratedTokens) LiveGeneratedTokens = completion;
                if (prompt > LivePromptTokens) LivePromptTokens = prompt;
            }
            catch
            {
                // Malformed/partial chunk — keep the last good live counts.
            }
        }

        /// <summary>
        /// Runs the repair ladder over one raw <c>function.arguments</c> payload and writes the
        /// resulting members into <paramref name="args"/>. When a rung above the fallback had to
        /// act, a one-line description is added to <paramref name="repairNotes"/> for the caller
        /// to surface — a repaired call must not be indistinguishable from a clean one.
        /// Returns the repaired arguments as a typed object (for <see cref="ToolCallResult.RawArguments"/>),
        /// or null when they were not a JSON object.
        /// </summary>
        private static JObject ApplyRepairedArguments(
            string rawArguments, string toolName, Dictionary<string, string> args, ICollection<string> repairNotes)
        {
            var repair = ToolArgumentRepair.Repair(rawArguments);

            if ((repair.Repaired || repair.Failed) && repairNotes != null)
            {
                string note = repair.Describe(toolName);
                if (note != null) repairNotes.Add(note);
            }

            try
            {
                if (JToken.Parse(repair.Json) is JObject obj)
                {
                    foreach (var prop in obj.Properties())
                        args[prop.Name] = prop.Value?.ToString() ?? "";
                    return obj;
                }
            }
            catch (JsonException)
            {
                // Repair guarantees valid JSON, so this is unreachable in practice — but a
                // parse here must never take down a response that already has tool calls.
            }
            return null;
        }

        /// <summary>
        /// Parses tool_calls from the last SSE data line. Checks both
        /// <c>choices[0].message.tool_calls</c> (non-streamed) and
        /// <c>choices[0].delta.tool_calls</c> (streamed delta).
        /// Returns null if no tool_calls found.
        /// </summary>
        private static List<ToolCallResult> ParseToolCalls(string json, ICollection<string> repairNotes = null)
        {
            try
            {
                var obj = JObject.Parse(json);
                var choice = obj?["choices"]?[0];
                if (choice == null) return null;

                // Check finish_reason — tool_calls indicates tool use
                var finishReason = choice["finish_reason"]?.ToString();

                // Look for tool_calls in message (non-streamed) or delta (streamed)
                var toolCallsToken = choice["message"]?["tool_calls"]
                    ?? choice["delta"]?["tool_calls"];

                if (toolCallsToken == null || toolCallsToken.Type != JTokenType.Array)
                    return null;

                var toolCallsArray = (JArray)toolCallsToken;
                if (toolCallsArray.Count == 0)
                    return null;

                // Extract reasoning_content / thinking text
                string thinking = choice["message"]?["reasoning_content"]?.ToString()
                    ?? choice["delta"]?["reasoning_content"]?.ToString();

                var results = new List<ToolCallResult>();
                foreach (var tc in toolCallsArray)
                {
                    var fn = tc["function"];
                    if (fn == null) continue;

                    string name = fn["name"]?.ToString();
                    if (string.IsNullOrEmpty(name)) continue;

                    // Parse arguments — may be a JSON string or a JSON object
                    var args = new Dictionary<string, string>();
                    JObject rawArgs = null;
                    var argsToken = fn["arguments"];
                    if (argsToken != null)
                    {
                        if (argsToken.Type == JTokenType.String)
                        {
                            // OpenAI format: arguments is a JSON string — the only shape a
                            // model can malform, so the only one the repair ladder sees.
                            rawArgs = ApplyRepairedArguments(argsToken.ToString(), name, args, repairNotes);
                        }
                        else if (argsToken.Type == JTokenType.Object)
                        {
                            // Ollama native format: arguments is already an object — the
                            // server parsed it, so there is nothing to repair.
                            rawArgs = (JObject)argsToken.DeepClone();
                            foreach (var prop in ((JObject)argsToken).Properties())
                                args[prop.Name] = prop.Value?.ToString() ?? "";
                        }
                    }

                    string tcId = tc["id"]?.ToString();
                    results.Add(new ToolCallResult
                    {
                        Id = string.IsNullOrWhiteSpace(tcId) ? $"call_{results.Count}" : tcId,
                        Name = name,
                        Arguments = args,
                        RawArguments = rawArgs,
                        ThinkingText = thinking
                    });
                }

                return results.Count > 0 ? results : null;
            }
            catch
            {
                return null;
            }
        }

        /// <summary>
        /// Extracts the raw tool_calls JArray from the SSE data line for history serialization.
        /// </summary>
        private static JArray ExtractRawToolCalls(string json)
        {
            try
            {
                var obj = JObject.Parse(json);
                var choice = obj?["choices"]?[0];
                var toolCallsToken = choice?["message"]?["tool_calls"]
                    ?? choice?["delta"]?["tool_calls"];
                return toolCallsToken as JArray;
            }
            catch
            {
                return null;
            }
        }

        /// <summary>
        /// Accumulates a single SSE delta chunk's tool_calls into the per-index builders.
        /// First chunk for an index captures id/name; all chunks append arguments.
        /// </summary>
        private static bool AccumulateToolCallDelta(string json,
            Dictionary<int, StringBuilder> argBuilders,
            Dictionary<int, JObject> meta)
        {
            try
            {
                var obj = JObject.Parse(json);
                var delta = obj?["choices"]?[0]?["delta"];
                var toolCalls = delta?["tool_calls"] as JArray;
                if (toolCalls == null || toolCalls.Count == 0) return false;

                foreach (var tc in toolCalls)
                {
                    int index = tc["index"]?.Value<int>() ?? 0;

                    // First time seeing this index — capture id, type, name
                    if (!meta.ContainsKey(index))
                    {
                        var entry = new JObject();
                        if (tc["id"] != null) entry["id"] = tc["id"].ToString();
                        if (tc["type"] != null) entry["type"] = tc["type"].ToString();
                        var fn = tc["function"];
                        if (fn?["name"] != null) entry["name"] = fn["name"].ToString();
                        meta[index] = entry;
                        argBuilders[index] = new StringBuilder();
                    }

                    // Append arguments fragment (may be empty string on first chunk)
                    var fnArgs = tc["function"]?["arguments"]?.ToString();
                    if (fnArgs != null)
                        argBuilders[index].Append(fnArgs);

                    // Update name if present (in case first chunk didn't have it)
                    if (tc["function"]?["name"] != null && meta[index]["name"] == null)
                        meta[index]["name"] = tc["function"]["name"].ToString();
                }
                return true;
            }
            catch
            {
                // Malformed chunk — skip silently
                return false;
            }
        }

        /// <summary>
        /// Client-side live fallback, called once per token-bearing SSE chunk (reasoning, content
        /// or tool_calls delta). No-op once the server has reported live timings/usage this
        /// stream (<see cref="_serverLiveDataSeen"/>, set by <see cref="ParseLiveUsage"/>), so
        /// llama.cpp (per-chunk timings) and vLLM (continuous_usage_stats) are unaffected.
        /// Otherwise advances <see cref="LiveGeneratedTokens"/> by chunk count and derives
        /// <see cref="LiveTokensPerSecond"/> from the monotonic time since the first token chunk.
        /// The rate is (chunks - 1) / elapsed — the first chunk starts the clock, so it is not
        /// one of the tokens generated during the measured interval — and is withheld until
        /// 100 ms have passed, the same divide-by-near-zero guard the server path applies.
        /// </summary>
        private void UpdateClientLiveFallback()
        {
            if (_serverLiveDataSeen) return;

            long now = Environment.TickCount64;
            if (_clientLiveChunks == 0) _clientFirstTokenMs = now;
            _clientLiveChunks++;

            if (_clientLiveChunks > LiveGeneratedTokens) LiveGeneratedTokens = _clientLiveChunks;

            long elapsedMs = now - _clientFirstTokenMs;
            if (_clientLiveChunks > 1 && elapsedMs >= 100)
                LiveTokensPerSecond = (_clientLiveChunks - 1) / (elapsedMs / 1000.0);
        }

        /// <summary>
        /// Builds a complete JArray of tool calls from accumulated delta fragments.
        /// Returns null if no tool calls were accumulated.
        /// </summary>
        private static JArray BuildAccumulatedToolCalls(
            Dictionary<int, StringBuilder> argBuilders,
            Dictionary<int, JObject> meta)
        {
            if (meta.Count == 0) return null;

            var result = new JArray();
            foreach (var kvp in meta)
            {
                int index = kvp.Key;
                var m = kvp.Value;

                string metaId = m["id"]?.ToString();
                var tc = new JObject
                {
                    ["id"] = string.IsNullOrWhiteSpace(metaId) ? $"call_{index}" : metaId,
                    ["type"] = m["type"]?.ToString() ?? "function",
                    ["function"] = new JObject
                    {
                        ["name"] = m["name"]?.ToString() ?? "",
                        ["arguments"] = argBuilders.ContainsKey(index)
                            ? argBuilders[index].ToString()
                            : ""
                    }
                };
                result.Add(tc);
            }
            return result.Count > 0 ? result : null;
        }

        /// <summary>
        /// Ensures every tool call's <c>function.arguments</c> is a valid, compact JSON
        /// <b>string</b> before it is stored in history or replayed to the server.
        /// </summary>
        /// <remarks>
        /// vLLM 0.22.1 (and the OpenAI spec) require <c>arguments</c> to be a JSON string that the
        /// server re-parses with <c>json.loads()</c>. A truncated or duplicated stream, an empty
        /// string, or an Ollama-native object value all trigger a 400 JSONDecodeError in vLLM's
        /// <c>_postprocess_messages</c> — and because the offending assistant message stays in
        /// history, it makes every following turn fail until the conversation is cleared. We coerce:
        /// valid string → kept (re-serialized compact); object/array → compact JSON string;
        /// empty/null/malformed → <c>"{}"</c>. The input is not mutated; a new array is returned.
        /// </remarks>
        private static JArray SanitizeToolCallArguments(JArray toolCalls)
        {
            if (toolCalls == null) return null;

            bool wantObject = UseObjectToolArguments;

            var clone = (JArray)toolCalls.DeepClone();
            foreach (var tc in clone)
            {
                if (tc["function"] is not JObject fn) continue;

                string normalized = "{}";
                var argsToken = fn["arguments"];
                if (argsToken != null)
                {
                    if (argsToken.Type == JTokenType.Object || argsToken.Type == JTokenType.Array)
                    {
                        // Ollama-native object/array — re-serialize as a compact JSON string.
                        normalized = argsToken.ToString(Formatting.None);
                    }
                    else
                    {
                        // Same ladder the execution-path parsers use, so what history
                        // replays and what the tool actually ran can never disagree.
                        // Silent here by design: this runs again on every history rebuild,
                        // and the parsers below announce the repair exactly once.
                        normalized = ToolArgumentRepair.Repair(argsToken.ToString()).Json;
                    }
                }

                if (wantObject)
                {
                    // Muse Glimmer's atem chat template raises if arguments is a JSON string;
                    // it requires a mapping. Emit the parsed object instead.
                    JToken asObject;
                    try { asObject = JToken.Parse(normalized); }
                    catch { asObject = new JObject(); }
                    if (asObject.Type != JTokenType.Object && asObject.Type != JTokenType.Array)
                        asObject = new JObject();
                    fn["arguments"] = asObject;
                }
                else
                {
                    fn["arguments"] = normalized;
                }
            }

            return clone;
        }

        /// <summary>
        /// When true, <see cref="SanitizeToolCallArguments"/> emits <c>function.arguments</c> as a
        /// JSON object rather than a JSON string. Required by chat templates that parse arguments
        /// as a mapping (Meta Muse Glimmer / "atem" template); vLLM and the OpenAI spec want the
        /// string form, which remains the default. Set DEVMIND_TOOL_ARGS_FORMAT=object to enable.
        /// </summary>
        private static bool UseObjectToolArguments =>
            string.Equals(
                Environment.GetEnvironmentVariable("DEVMIND_TOOL_ARGS_FORMAT"),
                "object",
                StringComparison.OrdinalIgnoreCase);

        /// <summary>
        /// Parses a pre-built tool_calls JArray into <see cref="ToolCallResult"/> list.
        /// Used for accumulated streamed tool calls (already assembled).
        /// </summary>
        private static List<ToolCallResult> ParseToolCallsFromArray(JArray toolCallsArray, ICollection<string> repairNotes = null)
        {
            if (toolCallsArray == null || toolCallsArray.Count == 0)
                return null;

            var results = new List<ToolCallResult>();
            foreach (var tc in toolCallsArray)
            {
                var fn = tc["function"];
                if (fn == null) continue;

                string name = fn["name"]?.ToString();
                if (string.IsNullOrEmpty(name)) continue;

                var args = new Dictionary<string, string>();
                JObject rawArgs = null;
                var argsToken = fn["arguments"];
                if (argsToken != null)
                    rawArgs = ApplyRepairedArguments(argsToken.ToString(), name, args, repairNotes);

                string tcIdArr = tc["id"]?.ToString();
                results.Add(new ToolCallResult
                {
                    Id = string.IsNullOrWhiteSpace(tcIdArr) ? $"call_{results.Count}" : tcIdArr,
                    Name = name,
                    Arguments = args,
                    RawArguments = rawArgs
                });
            }

            return results.Count > 0 ? results : null;
        }

        /// <summary>
        /// Maximum characters of a single tool result stored verbatim in conversation history.
        /// Oversized results (large file reads, SQL tables, web fetches) are truncated to bound
        /// per-turn history growth; the model can re-read via the nearline cache / a targeted tool.
        /// </summary>
        private const int MaxToolResultChars = 50_000;

        /// <summary>
        /// Default (and fallback) nearline ingest threshold in characters. The live value is read
        /// from <c>ILlmOptions.NearlineIngestThresholdChars</c>; this constant is only used when the
        /// configured value is non-positive, so the cap is never accidentally disabled.
        /// Tool results longer than the threshold are nearline-capped at ingest: the full content goes
        /// to the NearlineCache AND is spilled to the durable output dir, and only a head+tail excerpt
        /// (with the recall handle, the spill file path and its sha256) enters history. Keeping the
        /// context small at the source makes compactions rare, which keeps the prompt prefix stable —
        /// on hybrid/recurrent backends (Gated DeltaNet, Mamba) any prefix edit forces a full
        /// re-prefill, so avoiding the edit beats recovering from it.
        /// </summary>
        private const int DefaultNearlineIngestThresholdChars = 8_000;
        private const int IngestExcerptHeadChars = 4_000;
        private const int IngestExcerptTailChars = 2_000;

        /// <summary>
        /// Lower bound for the effective ingest threshold. The excerpt splice keeps a
        /// <see cref="IngestExcerptHeadChars"/> head and a <see cref="IngestExcerptTailChars"/> tail,
        /// so capping anything shorter than their sum cannot produce a shorter excerpt: below 4,000
        /// the head slice runs off the end of the string, and between 4,000 and 6,000 the two slices
        /// overlap and the omitted-char count goes negative. Configuring a smaller threshold is a
        /// request for MORE capping, so it is clamped up to the smallest value the splice can honour
        /// rather than rejected — the caller still gets capping, just at the floor.
        /// </summary>
        private const int MinNearlineIngestThresholdChars =
            IngestExcerptHeadChars + IngestExcerptTailChars;

        // Matches the exact marker AddToolResultMessage embeds in ingest-capped excerpts, so
        // the compaction passes can reuse the existing handle instead of re-storing the
        // excerpt over the full cached content under the same key. Anchored on the full
        // marker phrasing (not just "nl-N") so tool output that merely quotes a DevMind
        // transcript is unlikely to match; matched handles are additionally validated
        // against the live handle index before reuse.
        private static readonly Regex _reIngestHandle = new Regex(
            @"chars omitted — full output cached as (nl-\d+); call recall_cache", RegexOptions.Compiled);

        private string ExtractIngestHandle(string content)
        {
            if (string.IsNullOrEmpty(content)) return null;
            var m = _reIngestHandle.Match(content);
            if (!m.Success) return null;
            string handle = m.Groups[1].Value;
            // Stale or spoofed marker (e.g. the model read an old transcript): the handle
            // doesn't resolve, so the caller must store the content fresh instead.
            return NearlineCache.GetKeyForHandle(handle) != null ? handle : null;
        }

        /// <summary>
        /// Appends a tool result message to conversation history.
        /// Called by the onComplete handler after executing each tool call.
        /// Oversized results are nearline-capped: full content is cached immediately AND spilled to
        /// the durable output dir, and only an excerpt + recall handle + spill path + sha256 enters
        /// history (append-only context discipline). recall_cache, read_file and read_pdf results are
        /// exempt — recall_cache because the model explicitly asked for the full content (re-capping it
        /// would hand back another excerpt forever), read_file because it self-pages via
        /// outline/line-range, read_pdf because it self-pages by page range under its own cap
        /// (<see cref="ReadPdfTool.MaxOutputChars"/>, below <see cref="MaxToolResultChars"/>).
        /// </summary>
        public void AddToolResultMessage(string toolCallId, string content, string toolName = null)
        {
            string stored = content ?? "";
            bool exemptFromIngestCap =
                string.Equals(toolName, "recall_cache", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(toolName, "read_file", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(toolName, "read_pdf", StringComparison.OrdinalIgnoreCase);

            // Non-positive means "unset" — fall back to the default so the cap is never
            // accidentally disabled. Anything positive but below the splice floor is clamped
            // UP: see MinNearlineIngestThresholdChars for why the splice cannot honour less.
            int configuredThreshold = _options.NearlineIngestThresholdChars > 0
                ? _options.NearlineIngestThresholdChars
                : DefaultNearlineIngestThresholdChars;
            int ingestThreshold = Math.Max(configuredThreshold, MinNearlineIngestThresholdChars);

            if (!exemptFromIngestCap && stored.Length > ingestThreshold)
            {
                int originalLength = stored.Length;
                string cacheKey = $"tool:{toolCallId ?? $"ingest-{_currentTurn}-{_conversationHistory.Count}"}";
                string handle = NearlineCache.Store(cacheKey, stored,
                    BuildToolResultBreadcrumb(stored, originalLength, null));

                // Durability: the nearline disk tier is wiped on /new, /restart, and (orphaned) at
                // next startup, so the full text is ALSO spilled to the durable output dir with a
                // sha256 the model can verify against. This gives recovery via read_file that does
                // not depend on the in-memory handle index. A failed spill degrades gracefully —
                // the excerpt + recall handle remain the recovery path.
                string spillPath = SpillFullToolOutput(stored);
                string spillHash = ComputeSha256Hex(stored);

                int omitted = originalLength - IngestExcerptHeadChars - IngestExcerptTailChars;
                string spillSuffix = string.IsNullOrEmpty(spillPath)
                    ? ""
                    : $". Full text also written to: {spillPath} (sha256 {spillHash}); read_file it to recover the omitted middle";
                stored = stored.Substring(0, IngestExcerptHeadChars)
                    + $"\n[... {omitted:N0} chars omitted — full output cached as {handle}; call recall_cache(\"{handle}\") to retrieve{spillSuffix} ...]\n"
                    + stored.Substring(originalLength - IngestExcerptTailChars);
            }
            else if (stored.Length > MaxToolResultChars)
            {
                // Exempted results still respect the hard verbatim cap (recall_cache is
                // already host-capped at 50k, so this is a safety net, not the norm).
                int originalLength = stored.Length;
                stored = stored.Substring(0, MaxToolResultChars)
                    + $"\n[truncated — {originalLength} chars]";
            }

            _conversationHistory.Add(new ChatMessage("tool", stored,
                _currentTurn, toolCallId: toolCallId));
        }

        /// <summary>
        /// Writes the full text of an ingest-capped tool result to a durable file under
        /// <see cref="BufferedAgenticHost.OutputDirectory"/> (outside the working tree) and returns
        /// its absolute path, or null on failure. The file is named by the sha256 of the content so
        /// the filename is always filesystem-safe and re-emitting identical output is idempotent.
        /// The durable location is deliberate: the nearline disk tier is wiped on session reset and
        /// (orphaned) at next startup, so it cannot be the sole place the full text lives.
        /// </summary>
        private static string SpillFullToolOutput(string content)
        {
            try
            {
                Directory.CreateDirectory(BufferedAgenticHost.OutputDirectory);
                string fileName = "dm_toolout_" + ComputeSha256Hex(content) + ".txt";
                string path = Path.Combine(BufferedAgenticHost.OutputDirectory, fileName);
                File.WriteAllText(path, content, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
                return Path.GetFullPath(path);
            }
            catch (Exception ex)
            {
                DevMindLog.Write($"[DevMind] tool-output spill write failed: {ex.Message}");
                return null;
            }
        }

        /// <summary>Lowercase hex sha256 of <paramref name="text"/> — the value embedded in the
        /// ingest marker so the model can verify the spilled file matches the original.</summary>
        private static string ComputeSha256Hex(string text)
        {
            byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(text ?? ""));
            var sb = new StringBuilder(hash.Length * 2);
            foreach (byte b in hash)
                sb.Append(b.ToString("x2"));
            return sb.ToString();
        }

        /// <summary>Content of the most recent tool-result message in history, or null if the last
        /// message is not a tool result. Test-only (InternalsVisibleTo) — lets tests assert exactly
        /// what was stored rather than re-deriving it from the cache.</summary>
        internal string LastToolResultContent
        {
            get
            {
                if (_conversationHistory.Count == 0) return null;
                var last = _conversationHistory[^1];
                return last.Role == "tool" ? last.Content : null;
            }
        }
    }

    /// <summary>
    /// Represents a single message in the chat conversation history.
    /// Immutable by design — once added to _conversationHistory, content never changes.
    /// Context management uses DROP (removing entire messages) rather than rewriting.
    /// </summary>
    internal sealed class ChatMessage
    {
        /// <summary>The role of the message sender (system, user, or assistant).</summary>
        public string Role { get; }

        /// <summary>The text content of the message.</summary>
        public string Content { get; }

        /// <summary>The turn number this message belongs to. Used by context eviction.</summary>
        public int Turn { get; }

        /// <summary>
        /// For assistant messages: the raw tool_calls JArray from the response, preserved
        /// for serialization back to the API on subsequent turns.
        /// </summary>
        public JArray ToolCalls { get; }

        /// <summary>
        /// For tool role messages: the tool_call_id this result corresponds to.
        /// </summary>
        public string ToolCallId { get; }

        /// <summary>
        /// Multimodal content parts (OpenAI format). When non-null, BuildRequestJson
        /// serializes <c>content</c> as a JSON array of {type, text}/{type, image_url}
        /// objects instead of a flat string. Null for text-only messages (existing behavior).
        /// </summary>
        public JArray ContentParts { get; }

        /// <summary>
        /// Saved-copy paths of this message's images, aligned 1:1 and in order with the
        /// <c>image_url</c> parts of <see cref="ContentParts"/>. An entry is null when that
        /// image has no saved copy (save failed, or not a user attachment). Null for a message
        /// built without paths. Carried through every rebuild (<see cref="WithText"/>).
        /// </summary>
        public IReadOnlyList<string> ImagePaths { get; }

        /// <summary>
        /// Per-image transient flags, aligned 1:1 and in order with the <c>image_url</c> parts
        /// (like <see cref="ImagePaths"/>): true for an image the model asked to see with
        /// view_image, which <see cref="LlmClient.ReleaseTransientImages"/> replaces with its
        /// placeholder at the start of the next send. Null when no image is transient (every
        /// user-attached-only message). Per image rather than per message because one message
        /// CAN mix both: view_image images staged for a re-trigger that was then cancelled before
        /// it was sent ride the next user message beside that message's attachments (and the
        /// per-image form stays correct for any user attachment staged while a turn runs).
        /// Carried through <see cref="WithText"/>.
        /// </summary>
        public IReadOnlyList<bool> TransientImages { get; }

        /// <summary>
        /// Per-image PDF page numbers, aligned 1:1 and in order with the <c>image_url</c> parts
        /// (like <see cref="ImagePaths"/>): the 1-based page a PDF page image was rendered from.
        /// For a view_image PDF page its <see cref="ImagePaths"/> entry is the PDF itself, and its
        /// placeholder says how to re-render that page (<see cref="ReleasedImagePdfPageFormat"/>),
        /// since those rendered pages are never written to disk. For a user-attached PDF page the
        /// PDF is in <see cref="ImageSourcePdfs"/> and <see cref="ImagePaths"/> holds the saved PNG.
        /// Null entries (and a null list, when no image is a PDF page) mean an ordinary image
        /// file. Carried through <see cref="WithText"/>.
        /// </summary>
        public IReadOnlyList<int?> ImagePages { get; }

        /// <summary>
        /// Per-image source PDFs, aligned 1:1 and in order with the <c>image_url</c> parts (like
        /// <see cref="ImagePaths"/>): for a user-attached PDF page (typed path or /image), the
        /// absolute path of the PDF it was rendered from, its page in <see cref="ImagePages"/> and
        /// its saved PNG in <see cref="ImagePaths"/> — so the placeholder names both
        /// (<see cref="ReleasedImageSourcePdfFormat"/>). Null entries, and a null list when no image
        /// has one, otherwise (view_image PDF pages keep the PDF in <see cref="ImagePaths"/>).
        /// Carried through <see cref="WithText"/>.
        /// </summary>
        public IReadOnlyList<string> ImageSourcePdfs { get; }

        /// <summary>
        /// True for a harness-appended scratchpad copy (an update or a reminder). A structural
        /// marker rather than a text match: identifying it by scanning content would fail the
        /// moment the model's own text happened to contain the header. H-83: copies are
        /// append-only — each stays in history once sent, and the latest is the current one.
        /// </summary>
        public bool IsScratchpad { get; }

        /// <summary>The scratchpad text a scratchpad copy carries; null on every other message.</summary>
        public string ScratchpadContent { get; }

        /// <summary>
        /// Builds the scratchpad message.
        /// <para>
        /// The role is <c>user</c>, and it cannot be <c>system</c>: BuildRequestJson collects
        /// EVERY system-role message and emits them merged as the single leading message, so a
        /// system-role scratchpad would be folded straight back into the prefix it was moved
        /// out of. <c>assistant</c> would alternate more neatly but would attribute to the
        /// model a turn it did not produce. <c>user</c> is what the harness already uses for
        /// content it authors itself (see SyntheticPrompts), and it is the one role every
        /// backend renders in place.
        /// </para>
        /// </summary>
        internal static ChatMessage Scratchpad(string content, int turn, bool reminder = false)
            => new ChatMessage("user",
                reminder
                    ? $"--- CURRENT SCRATCHPAD (reminder: unchanged since your last update) ---\n{content}\n---"
                    : $"--- CURRENT SCRATCHPAD ---\n{content}\n---",
                turn, isScratchpad: true, scratchpadContent: content);

        /// <summary>
        /// True for the H-71 one-shot harness note. Like <see cref="IsScratchpad"/>, a structural
        /// marker: the note is in history only while its request is being serialized.
        /// </summary>
        public bool IsHarnessNote { get; }

        /// <summary>Builds the one-shot harness note — role <c>user</c>, for the reasons given at <see cref="Scratchpad"/>.</summary>
        internal static ChatMessage HarnessNote(string content, int turn)
            => new ChatMessage("user", content, turn, isScratchpad: false, isHarnessNote: true);

        private ChatMessage(string role, string content, int turn, bool isScratchpad, bool isHarnessNote = false,
            string scratchpadContent = null)
            : this(role, content, turn)
        {
            IsScratchpad = isScratchpad;
            IsHarnessNote = isHarnessNote;
            ScratchpadContent = scratchpadContent;
        }

        /// <summary>
        /// Initializes a new instance of the <see cref="ChatMessage"/> class.
        /// </summary>
        /// <param name="role">The role (system, user, assistant, or tool).</param>
        /// <param name="content">The message text.</param>
        /// <param name="turn">The turn number (0 for system prompt, incremented per user-initiated send).</param>
        /// <param name="toolCalls">For assistant messages with tool calls.</param>
        /// <param name="toolCallId">For tool result messages.</param>
        public ChatMessage(string role, string content, int turn = 0,
            JArray toolCalls = null, string toolCallId = null)
            : this(role, content, turn, toolCalls, toolCallId, null)
        {
        }

        /// <summary>
        /// Initializes a new instance of the <see cref="ChatMessage"/> class with multimodal content parts.
        /// </summary>
        /// <param name="role">The role (system, user, assistant, or tool).</param>
        /// <param name="content">The message text (also stored for backward compat).</param>
        /// <param name="turn">The turn number.</param>
        /// <param name="toolCalls">For assistant messages with tool calls.</param>
        /// <param name="toolCallId">For tool result messages.</param>
        /// <param name="contentParts">OpenAI-style content parts array for multimodal messages.</param>
        public ChatMessage(string role, string content, int turn,
            JArray toolCalls, string toolCallId, JArray contentParts)
            : this(role, content, turn, toolCalls, toolCallId, contentParts, null)
        {
        }

        /// <summary>
        /// Initializes a multimodal message that also records its images' saved-copy paths.
        /// </summary>
        /// <param name="imagePaths">Aligned 1:1 with the image_url parts of <paramref name="contentParts"/>; entries may be null.</param>
        public ChatMessage(string role, string content, int turn,
            JArray toolCalls, string toolCallId, JArray contentParts, IReadOnlyList<string> imagePaths)
            : this(role, content, turn, toolCalls, toolCallId, contentParts, imagePaths, null)
        {
        }

        /// <summary>
        /// Initializes a multimodal message with saved-copy paths and per-image transient flags.
        /// </summary>
        /// <param name="transientImages">Aligned 1:1 with the image_url parts; null when none is transient.</param>
        public ChatMessage(string role, string content, int turn,
            JArray toolCalls, string toolCallId, JArray contentParts, IReadOnlyList<string> imagePaths,
            IReadOnlyList<bool> transientImages)
            : this(role, content, turn, toolCalls, toolCallId, contentParts, imagePaths, transientImages, null)
        {
        }

        /// <summary>
        /// Initializes a multimodal message with saved-copy paths, per-image transient flags and
        /// per-image PDF page numbers.
        /// </summary>
        /// <param name="imagePages">Aligned 1:1 with the image_url parts; null when no image is a PDF page.</param>
        public ChatMessage(string role, string content, int turn,
            JArray toolCalls, string toolCallId, JArray contentParts, IReadOnlyList<string> imagePaths,
            IReadOnlyList<bool> transientImages, IReadOnlyList<int?> imagePages)
            : this(role, content, turn, toolCalls, toolCallId, contentParts, imagePaths, transientImages, imagePages, null)
        {
        }

        /// <summary>
        /// Initializes a multimodal message with saved-copy paths, per-image transient flags,
        /// per-image PDF page numbers and per-image source PDFs.
        /// </summary>
        /// <param name="imageSourcePdfs">Aligned 1:1 with the image_url parts; null when no image has a source PDF.</param>
        public ChatMessage(string role, string content, int turn,
            JArray toolCalls, string toolCallId, JArray contentParts, IReadOnlyList<string> imagePaths,
            IReadOnlyList<bool> transientImages, IReadOnlyList<int?> imagePages, IReadOnlyList<string> imageSourcePdfs)
        {
            Role = role;
            Content = content;
            Turn = turn;
            ToolCalls = toolCalls;
            ToolCallId = toolCallId;
            ContentParts = contentParts;
            ImagePaths = imagePaths;
            TransientImages = transientImages;
            ImagePages = imagePages;
            ImageSourcePdfs = imageSourcePdfs;
        }

        /// <summary>
        /// A copy of this message with its text replaced (micro-compact rewrites): role, turn,
        /// tool fields, ImagePaths, TransientImages, ImagePages and ImageSourcePdfs carried over; ContentParts
        /// rebuilt around the new text via <see cref="LlmClient.RebuildContentParts"/>, which keeps
        /// every image part in order — so the per-image lists stay aligned. The ONE place a message is rebuilt from an
        /// existing one; every rewrite site must go through here.
        /// </summary>
        internal ChatMessage WithText(string newText)
            => new ChatMessage(Role, newText, Turn, ToolCalls, ToolCallId,
                LlmClient.RebuildContentParts(ContentParts, newText), ImagePaths, TransientImages, ImagePages, ImageSourcePdfs);

        /// <summary>Placeholder line for a released image whose saved copy is at <c>{0}</c>.</summary>
        internal const string ReleasedImageSavedFormat = "[image removed from context — saved at {0}; call view_image to see it again]";

        /// <summary>Placeholder line for a released image that has no saved copy.</summary>
        internal const string ReleasedImageNotSaved = "[image removed from context — not saved]";

        /// <summary>Placeholder line for a released view_image PDF page: <c>{0}</c> is the PDF's
        /// absolute path, <c>{1}</c> the 1-based page number.</summary>
        internal const string ReleasedImagePdfPageFormat = "[image removed from context — page {1} of {0}; call view_image with pages=\"{1}\" to see it again]";

        /// <summary>Placeholder line for a released user-attached PDF page: <c>{0}</c> is its saved
        /// PNG, <c>{1}</c> the 1-based page number, <c>{2}</c> the source PDF's absolute path.</summary>
        internal const string ReleasedImageSourcePdfFormat = "[image removed from context — page {1} of {2}, saved at {0}; call view_image on the saved file, or read_pdf / view_image with pages=\"{1}\" on the PDF]";

        /// <summary>Placeholder for a released clip: clips are never copied to the
        /// session folder, so the original path is the recorded path.</summary>
        internal const string ReleasedVideoFormat = "[video removed from context - {0}; call view_image to see it again]";

        internal const string ReleasedVideoNotSaved = "[video removed from context - not saved; call view_image to see it again]";

        /// <summary>The placeholder line for one released media part: a video names its
        /// original path; an image follows the image rules (user-attached PDF page
        /// names its saved PNG and source PDF; else PDF page; else saved copy; else
        /// "not saved").</summary>
        private static string ReleasedMediaPlaceholder(string type, string path, int? page, string sourcePdf)
        {
            if (type == "video_url")
                return path != null ? string.Format(System.Globalization.CultureInfo.InvariantCulture, ReleasedVideoFormat, path) : ReleasedVideoNotSaved;
            return ReleasedImagePlaceholder(path, page, sourcePdf);
        }

        private static string ReleasedImagePlaceholder(string path, int? page, string sourcePdf)
        {
            if (sourcePdf != null && page.HasValue)
                return path != null
                    ? string.Format(System.Globalization.CultureInfo.InvariantCulture, ReleasedImageSourcePdfFormat, path, page.Value, sourcePdf)
                    // The PNG save failed: the page can still be rendered again from the PDF.
                    : string.Format(System.Globalization.CultureInfo.InvariantCulture, ReleasedImagePdfPageFormat, sourcePdf, page.Value);
            if (path == null)
                return ReleasedImageNotSaved;
            return page.HasValue
                ? string.Format(System.Globalization.CultureInfo.InvariantCulture, ReleasedImagePdfPageFormat, path, page.Value)
                : string.Format(System.Globalization.CultureInfo.InvariantCulture, ReleasedImageSavedFormat, path);
        }

        private int? PageAt(int imageIndex)
            => ImagePages != null && imageIndex < ImagePages.Count ? ImagePages[imageIndex] : null;

        private string SourcePdfAt(int imageIndex)
            => ImageSourcePdfs != null && imageIndex < ImageSourcePdfs.Count ? ImageSourcePdfs[imageIndex] : null;

        /// <summary>
        /// A text-only copy of this message with each image part replaced by a placeholder
        /// line, in order, appended to <see cref="Content"/>: the saved-copy path from
        /// <see cref="ImagePaths"/> when known, else "not saved". Role, turn and tool fields are
        /// carried over; ContentParts and ImagePaths become null (no images remain). The
        /// scratchpad/harness-note flags are NOT carried — those messages are text-only by
        /// construction, and <see cref="LlmClient.DropImagesFromHistory"/> skips them.
        /// Returns this same instance (count 0) when there are no image parts.
        /// </summary>
        internal ChatMessage WithImagesReleased(out int imageCount)
        {
            imageCount = 0;
            if (ContentParts == null)
                return this;

            var text = new System.Text.StringBuilder(Content ?? string.Empty);
            foreach (var part in ContentParts)
            {
                string partType = (string)part["type"];
                if (!LlmClient.IsMediaPart(partType))
                    continue;
                string path = ImagePaths != null && imageCount < ImagePaths.Count
                    ? ImagePaths[imageCount]
                    : null;
                if (text.Length > 0)
                    text.Append('\n');
                text.Append(ReleasedMediaPlaceholder(partType, path, PageAt(imageCount), SourcePdfAt(imageCount)));
                imageCount++;
            }
            if (imageCount == 0)
                return this;
            return new ChatMessage(Role, text.ToString(), Turn, ToolCalls, ToolCallId, null, null);
        }

        /// <summary>
        /// As <see cref="WithImagesReleased"/>, but only for the images flagged in
        /// <see cref="TransientImages"/>: each becomes a placeholder line (in image order) appended
        /// to <see cref="Content"/>, and every other image part stays, with its
        /// <see cref="ImagePaths"/> entry, in order. When no image remains the copy is text-only
        /// (ContentParts and ImagePaths null); TransientImages is null either way — nothing
        /// transient remains. Returns this same instance (count 0) when no image is transient.
        /// </summary>
        internal ChatMessage WithTransientImagesReleased(out int releasedCount)
        {
            releasedCount = 0;
            if (ContentParts == null || TransientImages == null)
                return this;

            var text = new System.Text.StringBuilder(Content ?? string.Empty);
            var keptParts = new List<JToken>();
            var keptPaths = new List<string>();
            var keptPages = new List<int?>();
            var keptSources = new List<string>();
            int imageIndex = 0;
            foreach (var part in ContentParts)
            {
                string type = (string)part["type"];
                if (type == "text")
                    continue;
                if (!LlmClient.IsMediaPart(type))
                {
                    keptParts.Add(part.DeepClone());
                    continue;
                }
                string path = ImagePaths != null && imageIndex < ImagePaths.Count ? ImagePaths[imageIndex] : null;
                bool transient = imageIndex < TransientImages.Count && TransientImages[imageIndex];
                int? page = PageAt(imageIndex);
                string sourcePdf = SourcePdfAt(imageIndex);
                imageIndex++;
                if (!transient)
                {
                    keptParts.Add(part.DeepClone());
                    keptPaths.Add(path);
                    keptPages.Add(page);
                    keptSources.Add(sourcePdf);
                    continue;
                }
                if (text.Length > 0)
                    text.Append('\n');
                text.Append(ReleasedMediaPlaceholder(type, path, page, sourcePdf));
                releasedCount++;
            }
            if (releasedCount == 0)
                return this;

            string newText = text.ToString();
            if (keptParts.Count == 0)
                return new ChatMessage(Role, newText, Turn, ToolCalls, ToolCallId, null, null);

            var parts = new JArray { new JObject { ["type"] = "text", ["text"] = newText } };
            foreach (var kept in keptParts)
                parts.Add(kept);
            return new ChatMessage(Role, newText, Turn, ToolCalls, ToolCallId, parts, keptPaths, null,
                keptPages.Exists(p => p.HasValue) ? keptPages : null,
                keptSources.Exists(s => s != null) ? keptSources : null);
        }
    }
}
