// File: TuiLoopCallbacks.cs  v3.2
// Copyright (c) iOnline Consulting LLC. All rights reserved.
//
// Terminal.Gui v2 implementation of ILoopCallbacks.
// Routes status/context/input to the TUI status bar and input field.
//
// v3.0 (Phase 3): unified per-turn ticker. One 100 ms Timer runs for the whole
// agentic turn (BeginTurn → EndTurn) and renders both phases:
//   thinking   — "⠹ Thinking... 00:02.4 (depth 1/10)"          (orange)
//   generating — "⠹ Generating... 00:05.1 (312 tok · 41.2 tok/s)" (pale yellow)
// plus a LIVE context meter: the per-iteration server anchor (n_past from the
// previous response) + tokens streamed this iteration, pushed at ~3 Hz. The
// ticker only ever sets status-bar Label text — it never touches the output
// Editor (TuiStatusBar marshals via IApplication.Invoke; strict-FIFO with the
// token appends, so it cannot reorder or disturb the transcript draw).
//
// ILoopCallbacks (StartThinkingTimer/StopThinkingTimer) keeps its meaning at
// the Core boundary: Start = an LLM iteration began (reset per-iteration
// counters, show thinking); Stop = tokens are flowing (switch to generating).
// BeginTurn/EndTurn/OnStreamToken are TUI-side extensions called by Program.cs.

// Suppress obsolete warnings for Terminal.Gui v2 legacy APIs.
#pragma warning disable CS0618

using System;
using System.Diagnostics;
using System.Threading;
using Terminal.Gui.ViewBase;

namespace DevMind
{
    /// <summary>
    /// Terminal.Gui v2 implementation of ILoopCallbacks for the DevMind TUI.
    /// </summary>
    public sealed class TuiLoopCallbacks : ILoopCallbacks
    {
        private static readonly string[] BrailleFrames =
            { "⠋", "⠙", "⠹", "⠸", "⠼", "⠴", "⠦", "⠧", "⠇", "⠏" };

        private readonly ILlmClient _llmClient;
        private readonly TuiStatusBar _statusBar;
        private readonly TuiAgenticHost _host;
        private readonly View _inputView;

        private string _pendingInput = string.Empty;

        // ── Turn ticker state ────────────────────────────────────────────────────
        private readonly object _tickerLock = new object();
        private Timer _turnTicker;                       // 100 ms; whole turn
        private readonly Stopwatch _turnClock = new Stopwatch();
        private int  _tickCount;
        private bool _generating;                        // false = thinking phase
        private int  _streamedTokens;                    // this ITERATION (reset per iteration)

        private long _firstTokenMs = -1;                 // turn-clock ms at first token of this iteration
        private int  _thinkingDepth;
        private int  _thinkingMaxDepth;

        // Strata only: polls the server's /metrics `live` block once per second for the
        // whole turn (BeginTurn → EndTurn) and feeds the model-state left segment. Null
        // on every other backend — behaviour there is byte-identical to before.
        private StrataLiveMonitor _liveMonitor;

        // Turn-active gate: Timer.Dispose does not wait for a running callback, so a Tick
        // that snapshotted before EndTurn's Stop could otherwise paint the live line AFTER
        // SetReady and stick there. Every tick status-bar write goes through this gate.
        private readonly TurnGate _turnGate = new TurnGate();

        public TuiLoopCallbacks(ILlmClient llmClient, TuiStatusBar statusBar, TuiAgenticHost host, View inputView)
        {
            _llmClient = llmClient;
            _statusBar = statusBar;
            _host      = host;
            _inputView = inputView;

            // Detection resolves mid-send (before any response); refresh the meter then so the
            // total appears without waiting for the first turn to complete.
            if (llmClient is LlmClient concrete)
                concrete.ContextSizeDetected += RefreshContextMeter;
        }

        // ── ILoopCallbacks ────────────────────────────────────────────────────────

        public void AppendNewLine()
        {
            // Through the host — TuiAgenticHost tracks the logical append position for
            // color stamping; a direct outputView.InsertText would desync it.
            _host.AppendOutputLocal("\n", OutputColor.Normal);
        }

        public void SetStatus(string text)
        {
            // Generic status text from the loop boundary — render in the busy color.
            _statusBar.SetBusy(text ?? string.Empty);
        }

        public void SetContextIndicator(string text) => SetStatus(text);

        public void SetInputText(string text) => _pendingInput = text ?? string.Empty;

        public string GetInputText()
        {
            string value = _pendingInput;
            _pendingInput = string.Empty;
            return value;
        }

        public void FocusInput()
        {
            _inputView.App.Invoke(() =>
            {
                _inputView.SetFocus();
            });
        }

        public void SetInputEnabled(bool enabled)
        {
            _inputView.App.Invoke(() =>
            {
                _inputView.CanFocus = enabled;
                if (enabled)
                    _inputView.SetFocus();
            });
        }

        /// <summary>An LLM iteration is starting: reset per-iteration counters and
        /// show the thinking phase. The turn ticker itself is started by BeginTurn.</summary>
        public void StartThinkingTimer(int depth, int maxDepth)
        {
            _thinkingDepth    = depth;
            _thinkingMaxDepth = maxDepth;
            Interlocked.Exchange(ref _streamedTokens, 0);
            Interlocked.Exchange(ref _firstTokenMs, -1);
            lock (_tickerLock)
            {
                _generating = false;
                // Defensive: if a caller starts an iteration without BeginTurn
                // (e.g. a future path), make sure the ticker is alive.
                if (_turnTicker == null) StartTickerLocked();
            }

            // Push iteration to the status bar chip (1-based display).
            _statusBar.SetIteration(depth + 1, maxDepth);
        }

        /// <summary>Tokens are flowing for the current iteration — switch the
        /// ticker to the generating phase. Does not stop the ticker.</summary>
        public void StopThinkingTimer()
        {
            lock (_tickerLock)
            {
                _generating = true;
            }
        }

        public (int used, int total) GetContextMetrics()
        {
            int used  = _llmClient.LastContextUsed > 0
                ? _llmClient.LastContextUsed
                : _llmClient.EstimateHistoryTokens();
            int total = _llmClient.ServerContextSize;
            return (used, total);
        }

        // ── TUI-side turn lifecycle (called by Program.cs) ───────────────────────

        /// <summary>A user turn is starting: reset the turn clock and start the ticker.</summary>
        public void BeginTurn()
        {
            lock (_tickerLock)
            {
                _generating = false;
                Interlocked.Exchange(ref _streamedTokens, 0);
                Interlocked.Exchange(ref _firstTokenMs, -1);
                _tickCount = 0;
                _turnClock.Restart();
                _turnGate.Begin();
                StartTickerLocked();
                EnsureLiveMonitorLocked();
                // Start clears any previous snapshot, so a /new or a cancelled turn never
                // carries a stale sample into this one.
                _liveMonitor?.Start();
            }
        }

        /// <summary>
        /// Create the /metrics monitor — but only for a Strata backend, and only once the
        /// effective ServerType is known (startup auto-detection may resolve it mid-run).
        /// Checked at every BeginTurn: a backend that is not Strata never gets a monitor.
        /// </summary>
        private void EnsureLiveMonitorLocked()
        {
            if (_liveMonitor != null) return;
            if (_llmClient is LlmClient concrete && concrete.ServerType == LlmServerType.Strata)
                _liveMonitor = new StrataLiveMonitor(concrete.ServerRoot + "/metrics");
        }

        /// <summary>The turn is over (done, cancelled, or errored): stop the ticker,
        /// sync the meter to server truth, publish the turn's tok/s, show Ready.</summary>
        public void EndTurn()
        {
            lock (_tickerLock)
            {
                // Close the gate BEFORE any end-of-turn status write: a Tick already past
                // its snapshot check enqueued its Invoke work under the lock (FIFO-ordered
                // ahead of SetReady); one that arrives after this sees the closed gate.
                _turnGate.End();
                _turnTicker?.Dispose();
                _turnTicker = null;
                _turnClock.Stop();
                // Stop polling and clear the snapshot: an idle TUI makes no /metrics
                // requests, and a poll that outlives the turn is dropped, not rendered.
                _liveMonitor?.Stop();
            }

            RefreshContextMeter();

            // Server-true generation rate from the last response's timings.
            int gen = _llmClient.LastGeneratedTokens;
            double ms = _llmClient.LastGeneratedMs;
            if (gen > 0 && ms > 0)
                _statusBar.SetTokRate(gen * 1000.0 / ms);

            _statusBar.SetReady();
            _statusBar.ClearIteration();
        }

        /// <summary>One streamed token arrived (called from the SSE onToken path —
        /// must stay cheap; an Interlocked increment and a one-time timestamp).</summary>
        public void OnStreamToken()
        {
            if (Interlocked.Increment(ref _streamedTokens) == 1)
                Interlocked.Exchange(ref _firstTokenMs, _turnClock.ElapsedMilliseconds);
        }

        /// <summary>Push current context metrics to the status bar's meter.</summary>
        /// <summary>
        /// Show or clear the status-bar chip for a steer queued against the running turn.
        /// Null clears it. Marshalled to the UI thread by the status bar itself, like every
        /// other chip here, because the enqueue happens on whichever thread typed it.
        /// </summary>
        public void ShowSteerQueued(SteerMode? mode) => _statusBar.SetSteerQueued(mode);

        /// <summary>
        /// An engine status line was kept out of the transcript: push what it was carrying to
        /// the status bar now, from the client's own counters rather than by re-parsing the
        /// text. The line's numbers ARE those counters — prompt tokens, window size, generation
        /// rate — so reading them at the source keeps one truth instead of two, and a change to
        /// the line's wording cannot quietly stop the meter updating.
        /// </summary>
        public void PublishSuppressedStatus()
        {
            RefreshContextMeter();

            double rate = _llmClient.LiveTokensPerSecond;
            if (rate <= 0)
            {
                int gen = _llmClient.LastGeneratedTokens;
                double ms = _llmClient.LastGeneratedMs;
                if (gen > 0 && ms > 0) rate = gen * 1000.0 / ms;
            }
            if (rate > 0) _statusBar.SetTokRate(rate);
        }

        public void RefreshContextMeter()
        {
            var (used, total) = GetContextMetrics();
            _statusBar.SetContextMeter(used, total, _llmClient.LastCachedPromptTokens);
        }

        // ── Ticker ───────────────────────────────────────────────────────────────

        private void StartTickerLocked()
        {
            _turnTicker?.Dispose();
            _turnTicker = new Timer(_ => Tick(), null,
                TimeSpan.FromMilliseconds(100), TimeSpan.FromMilliseconds(100));
        }

        private void Tick()
        {
            int tick = Interlocked.Increment(ref _tickCount);
            string frame = BrailleFrames[tick % BrailleFrames.Length];
            string elapsed = FormatElapsed(_turnClock.ElapsedMilliseconds);

            bool generating;
            lock (_tickerLock) { generating = _generating; }

            // Round counter (DevMindShell parity): the agentic loop is 1-based
            // (round 1..depthCap), so display _thinkingDepth + 1 against the configured
            // cap (_thinkingMaxDepth = options.AgenticLoopMaxDepth, the persistent /depth-cap).
            int round = _thinkingDepth + 1;

            // ── Strata: server-true model state ─────────────────────────────────────
            // When a fresh /metrics snapshot exists, the server's own phase and numbers
            // drive the left segment (and the context meter); the client-estimated
            // figures below are the fallback for every other case — non-Strata backend,
            // endpoint 404/unreachable, stale sample, parse failure — which then renders
            // exactly what it renders today. A failed poll never surfaces in the bar;
            // StrataLiveMonitor logs it once per turn instead.
            // Idle is only renderable once a busy snapshot has been seen this turn: at
            // BeginTurn the server is still idle until DevMind's first request reaches it,
            // and rendering that as "Running tools" would flash a phase that has not
            // started. Before the first busy sample the fallback rendering below stands in.
            StrataLiveSnapshot live = _liveMonitor?.Latest;
            if (ModelStateLine.IsRenderable(live, _liveMonitor?.SeenBusyThisTurn ?? false))
            {
                StatusState strataState = ModelStateLine.StateFor(live!);
                string strataText = ModelStateLine.Compose(
                    live!, frame, elapsed, round, _thinkingMaxDepth, cancellable: true);

                (int used, int total)? usage = null;
                if (tick % 3 == 0)
                    usage = ModelStateLine.MeterUsage(live!, _llmClient.ServerContextSize);

                // Gate the writes: a turn that ended while this Tick was computing must not
                // paint over the Ready line. The writes only enqueue App.Invoke work, so the
                // lock is held briefly and FIFO marshalling then orders any earlier write
                // ahead of EndTurn's SetReady.
                _turnGate.TryPaint(() =>
                {
                    _statusBar.SetState(strataText, strataState);

                    // tok/s now lives on the left — do not show it twice on the rate chip.
                    _statusBar.SetTokRate(0);

                    // Context meter at ~3 Hz from the server's own numbers: the FULL prompt
                    // (server.py sets prompt_tokens from len(prompt) — verified) plus
                    // everything generated so far, against the configured window. Same
                    // colour thresholds as SetContextMeter applies today.
                    if (usage.HasValue)
                        _statusBar.SetContextMeter(usage.Value.used, usage.Value.total, live!.Reused ?? 0);
                });
                return;
            }

            // Server-true live token counts populate during BOTH the thinking and generating
            // phases — llama-server's per-chunk timings (and vLLM usage) advance on reasoning
            // and tool_call chunks, not just visible content. Compute them here and render them
            // regardless of the Thinking/Generating label, so reasoning-heavy turns (hidden
            // <think>) and tool-call-only turns still show tok/s instead of a blank rate.
            // Prefer the server's running usage count; fall back to the content-delta count for
            // endpoints that don't report per-chunk usage.
            int serverLive = _llmClient.LiveGeneratedTokens;
            int outTok = serverLive > 0 ? serverLive : Volatile.Read(ref _streamedTokens);
            int inTok  = _llmClient.LivePromptTokens; // prompt tokens for this round (server usage)
            long firstMs = Interlocked.Read(ref _firstTokenMs);
            double genSecs = firstMs >= 0
                ? Math.Max(0.1, (_turnClock.ElapsedMilliseconds - firstMs) / 1000.0)
                : 0;
            // Keep the Thinking/Generating label distinction; only the numeric readout is
            // ungated (the token split now shows in both states). Composition — including the
            // input/output split and the Esc affordance — lives in TuiStatusBar.Compose, so
            // the one live line has one format and one test.
            StatusState state = generating ? StatusState.Busy : StatusState.Thinking;
            string liveText = TuiStatusBar.Compose(new StatusFields(
                frame, state, elapsed, round, _thinkingMaxDepth, inTok, outTok,
                cancellable: true));

            // Live tok/s on the far-right rate chip — updates every tick and persists after
            // EndTurn (which finalizes it to the server-true rate), so there's always a tok/s
            // readout to glance at. Prefer llama-server's per-chunk timings.predicted_per_second
            // (spec-decode aware — the client wall-clock division undercounts 5-12x with spec
            // decode); fall back to outTok/genSecs only when the server reports no per-chunk
            // rate. Rendered in both phases so the rate shows during hidden reasoning and
            // tool-call-only turns, not just visible output.
            double serverRate = _llmClient.LiveTokensPerSecond;
            if (serverRate <= 0 && outTok > 0 && genSecs > 0)
                serverRate = outTok / genSecs;

            // Live context meter at ~3 Hz: per-iteration server anchor + tokens
            // streamed this iteration. Resyncs to pure server truth at each
            // iteration boundary (RefreshContextMeter in RunTurnAsync) and at EndTurn.
            (int anchor, int total)? meter = null;
            if (tick % 3 == 0)
                meter = GetContextMetrics();

            // Gate the writes against a turn that ended while this Tick was computing
            // (see TurnGate). Values are computed above; only the check + enqueues run
            // under the lock.
            _turnGate.TryPaint(() =>
            {
                _statusBar.SetState(liveText, state);

                if (serverRate > 0)
                    _statusBar.SetTokRate(serverRate);

                // outTok already resolves to server-true LiveGeneratedTokens, or the
                // streamed-delta fallback when the server reports no per-chunk usage.
                // The cached share is the last response's cache_n (0 when the backend
                // reports none or the count was reset — the meter then renders exactly
                // as before).
                if (meter.HasValue)
                    _statusBar.SetContextMeter(meter.Value.anchor + outTok, meter.Value.total, _llmClient.LastCachedPromptTokens);
            });
        }

        // mm:ss.t (DevMindShell formatElapsedMs parity).
        private static string FormatElapsed(long elapsedMs)
        {
            long totalTenths = elapsedMs / 100;
            long mins   = totalTenths / 600;
            long secs   = (totalTenths / 10) % 60;
            long tenths = totalTenths % 10;
            return $"{mins:00}:{secs:00}.{tenths}";
        }
    }
}
