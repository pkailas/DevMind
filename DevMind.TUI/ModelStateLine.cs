// File: ModelStateLine.cs  v1.0
// Copyright (c) iOnline Consulting LLC. All rights reserved.
//
// Pure composition of the Strata "model state" left segment — the server-true
// replacement for the client-estimated Thinking/Generating figures. On a Strata
// backend the server's /metrics `live` block is the truth for what the model is
// doing right now (phase, generated tokens, tok/s, prompt-read progress), so the
// status bar renders THAT instead of the client's per-chunk estimates, which on
// Strata never worked (the backend sends no per-chunk usage, so the token count
// during thinking read nothing).
//
// The DevMind-side parts of the left segment — elapsed, round N/M, the Esc
// affordance — are kept exactly as TuiStatusBar.Compose renders them today; only
// the model figures they surround change. Pure statics, so every format row is
// pinned by a test (DevMind.TUI.Tests\ModelStateLineTests.cs) rather than by
// squinting at a running terminal.
//
// Formats (frame prefix included by the caller-supplied fields):
//   reading:   ⠹ Reading 12,400 / 35,600 (34%) · 1,180 tok/s   (prefill rate when present)
//   thinking:  ⠹ Thinking 534 tok · 325.3 tok/s
//   answering: ⠹ Answering 994 tok · 314.7 tok/s
//   idle:      ⠹ Running tools                                  (DevMind is running tools
//              between rounds while the server waits for the next request)
// Each is followed by the DevMind detail group: (elapsed, round N/M · Esc cancels).
//
// Colour policy (mirrored by StateFor): thinking = StatusState.Thinking (orange,
// FgThinking); reading, answering and running tools = StatusState.Busy (pale
// yellow, FgPending) — the server is working for the user in all three, only the
// kind of work differs.

using System;
using System.Text;

namespace DevMind
{
    /// <summary>
    /// Composes the Strata model-state left segment for one status-bar tick.
    /// </summary>
    public static class ModelStateLine
    {
        /// <summary>
        /// True when this snapshot describes a server state the bar can render as a
        /// model-state line. <c>unloaded</c> (model not loaded — the turn cannot be
        /// making progress) falls through to today's client-estimated rendering.
        /// An <c>idle</c> snapshot additionally requires <paramref name="seenBusyThisTurn"/>
        /// (the monitor's SeenBusyThisTurn): at BeginTurn the server is still idle until
        /// DevMind's first request reaches it, so idle-before-busy is not renderable and
        /// the caller's fallback rendering stands in — no "Running tools" flash.
        /// </summary>
        public static bool IsRenderable(StrataLiveSnapshot live, bool seenBusyThisTurn = true)
            => live != null && (live.State is "reading" or "generating"
                || (live.State == "idle" && seenBusyThisTurn));

        /// <summary>
        /// The status colour for this snapshot: thinking = Thinking (orange);
        /// reading / answering / running tools = Busy (pale yellow).
        /// </summary>
        public static StatusState StateFor(StrataLiveSnapshot live)
            => live.State == "generating" && live.Phase == "thinking"
                ? StatusState.Thinking
                : StatusState.Busy;

        /// <summary>
        /// The context-meter reading while this snapshot drives the bar: the FULL
        /// prompt (server.py sets prompt_tokens from len(prompt) at request start —
        /// verified, it is not just the non-reused part) plus everything generated
        /// so far, against the configured server context size. Null prompt tokens
        /// (server idle) yields null used — the caller keeps its normal meter.
        /// </summary>
        public static (int used, int total)? MeterUsage(StrataLiveSnapshot live, int serverContextSize)
        {
            if (live.PromptTokens == null || serverContextSize <= 0) return null;
            int generated = live.Generated ?? 0;
            return (live.PromptTokens.Value + generated, serverContextSize);
        }

        /// <summary>
        /// Render the left segment for one tick from a fresh snapshot: the server's
        /// model state, then DevMind's own detail parts (elapsed, round, Esc) exactly
        /// as <see cref="TuiStatusBar.Compose"/> renders them today. The client's
        /// "N in / M out" split is dropped on Strata — the server numbers replace it.
        /// </summary>
        public static string Compose(StrataLiveSnapshot live, string frame, string elapsed,
                                     int round, int maxRounds, bool cancellable)
        {
            var sb = new StringBuilder();
            if (!string.IsNullOrEmpty(frame)) sb.Append(frame).Append(' ');
            sb.Append(ModelStatePart(live));
            AppendDetail(sb, elapsed, round, maxRounds, cancellable);
            return sb.ToString();
        }

        /// <summary>The server-state phrase without the DevMind detail group.</summary>
        private static string ModelStatePart(StrataLiveSnapshot live)
        {
            switch (live.State)
            {
                case "reading":
                {
                    var sb = new StringBuilder("Reading");
                    if (live.PromptRead.HasValue && live.PromptTotal is > 0)
                    {
                        int pct = (int)Math.Round(live.PromptRead.Value * 100.0 / live.PromptTotal.Value);
                        sb.Append(' ').Append(live.PromptRead.Value.ToString("N0"))
                          .Append(" / ").Append(live.PromptTotal.Value.ToString("N0"))
                          .Append(" (").Append(pct).Append("%)");
                    }

                    // During reading the server reports tok_s only while generating,
                    // so the meaningful rate here is the prefill rate; fall back to
                    // tok_s if the server ever reports one. Omitted cleanly when null.
                    double? rate = live.PrefillTokPerSec is > 0 ? live.PrefillTokPerSec : live.TokPerSec;
                    if (rate is > 0)
                        sb.Append(" · ").Append(rate.Value.ToString("N1")).Append(" tok/s");
                    return sb.ToString();
                }

                case "generating":
                {
                    bool thinking = live.Phase == "thinking";
                    var sb = new StringBuilder(thinking ? "Thinking" : "Answering");
                    if (live.Generated is > 0)
                        sb.Append(' ').Append(live.Generated.Value.ToString("N0")).Append(" tok");
                    if (live.TokPerSec is > 0)
                        sb.Append(" · ").Append(live.TokPerSec.Value.ToString("N1")).Append(" tok/s");
                    return sb.ToString();
                }

                default: // "idle" — the server is waiting; DevMind is running tools.
                    return "Running tools";
            }
        }

        // The DevMind detail group, identical in shape to TuiStatusBar.Compose:
        // comma-separated measurements inside one paren group; the Esc affordance
        // set off with a middle dot because it is an instruction, not a measurement.
        private static void AppendDetail(StringBuilder sb, string elapsed, int round, int maxRounds, bool cancellable)
        {
            var parts = new System.Collections.Generic.List<string>(3);
            if (!string.IsNullOrEmpty(elapsed)) parts.Add(elapsed);
            if (round > 0)
                parts.Add(maxRounds > 0 ? $"round {round}/{maxRounds}" : $"round {round}");

            string detail = string.Join(", ", parts);
            if (cancellable)
                detail = detail.Length > 0 ? detail + " · Esc cancels" : "Esc cancels";

            if (detail.Length > 0) sb.Append(" (").Append(detail).Append(')');
        }
    }
}