// File: ModelStateLineTests.cs  v1.0
// Copyright (c) iOnline Consulting LLC. All rights reserved.
//
// Pins every format row of the Strata model-state left segment, the colour
// policy, and the context-meter source (FULL prompt + generated — server.py
// sets prompt_tokens from len(prompt), verified). The client-side Compose
// contract keeps its own tests (TuiStatusBarComposeTests) and is untouched:
// these rows are what renders INSTEAD of it while a fresh Strata snapshot exists.

using Xunit;

namespace DevMind.TUI.Tests
{
    public class ModelStateLineTests
    {
        private static StrataLiveSnapshot Live(
            string state, string? phase = null, int? generated = null,
            int? promptTokens = null, int? promptRead = null, int? promptTotal = null,
            int? reused = null, double? tokPerSec = null, double? prefill = null)
            => new StrataLiveSnapshot
            {
                State            = state,
                Phase            = phase,
                Generated        = generated,
                PromptTokens     = promptTokens,
                PromptRead       = promptRead,
                PromptTotal      = promptTotal,
                Reused           = reused,
                TokPerSec        = tokPerSec,
                PrefillTokPerSec = prefill,
                SampledAtUtc     = DateTimeOffset.UtcNow,
            };

        // ── The format table, row by row ─────────────────────────────────────────

        [Fact]
        public void Reading_ShowsProgressAndThePrefillRate()
        {
            string line = ModelStateLine.Compose(
                Live("reading", promptTokens: 35600, promptRead: 12400, promptTotal: 35600, prefill: 1180.0),
                frame: "⠹", elapsed: "00:02.4", round: 1, maxRounds: 5, cancellable: true);

            // 12,400 / 35,600 = 34.8% — the meter's rounding rule (Math.Round), as in SetContextMeter.
            Assert.Equal(
                "⠹ Reading 12,400 / 35,600 (35%) · 1,180.0 tok/s (00:02.4, round 1/5 · Esc cancels)",
                line);
        }

        [Fact]
        public void Thinking_ShowsServerTrueTokensAndRate()
        {
            string line = ModelStateLine.Compose(
                Live("generating", phase: "thinking", generated: 534, promptTokens: 133192, tokPerSec: 325.3),
                frame: "⠹", elapsed: "00:02.3", round: 1, maxRounds: 5, cancellable: true);

            Assert.Equal(
                "⠹ Thinking 534 tok · 325.3 tok/s (00:02.3, round 1/5 · Esc cancels)",
                line);
        }

        [Fact]
        public void Answering_ShowsServerTrueTokensAndRate()
        {
            string line = ModelStateLine.Compose(
                Live("generating", phase: "answering", generated: 994, promptTokens: 133192, tokPerSec: 314.7),
                frame: "⠹", elapsed: "00:03.8", round: 2, maxRounds: 5, cancellable: true);

            Assert.Equal(
                "⠹ Answering 994 tok · 314.7 tok/s (00:03.8, round 2/5 · Esc cancels)",
                line);
        }

        [Fact]
        public void ServerIdleMidTurn_SaysRunningTools()
        {
            // Between rounds DevMind runs tools while the server waits — the server's
            // own idle state is the truth for "the model is not generating".
            string line = ModelStateLine.Compose(
                Live("idle"),
                frame: "⠹", elapsed: "00:05.1", round: 1, maxRounds: 5, cancellable: true);

            Assert.Equal("⠹ Running tools (00:05.1, round 1/5 · Esc cancels)", line);
        }

        // ── Nulls are omitted cleanly, never shown as zero ───────────────────────

        [Fact]
        public void Thinking_WithNoRateYet_OmitsTheRateCleanly()
        {
            string line = ModelStateLine.Compose(
                Live("generating", phase: "thinking", generated: 7),
                frame: "⠹", elapsed: "00:00.4", round: 1, maxRounds: 5, cancellable: true);

            Assert.Equal("⠹ Thinking 7 tok (00:00.4, round 1/5 · Esc cancels)", line);
            Assert.DoesNotContain("tok/s", line);
        }

        [Fact]
        public void Thinking_WithNoTokensYet_ShowsTheBarePhase()
        {
            string line = ModelStateLine.Compose(
                Live("generating", phase: "thinking", tokPerSec: 42.0),
                frame: "⠹", elapsed: "00:00.2", round: 1, maxRounds: 5, cancellable: true);

            Assert.Equal("⠹ Thinking · 42.0 tok/s (00:00.2, round 1/5 · Esc cancels)", line);
        }

        [Fact]
        public void Reading_WithoutProgressOrRate_ShowsTheBarePhase()
        {
            string line = ModelStateLine.Compose(
                Live("reading"),
                frame: "⠹", elapsed: "00:00.9", round: 1, maxRounds: 5, cancellable: true);

            Assert.Equal("⠹ Reading (00:00.9, round 1/5 · Esc cancels)", line);
        }

        [Fact]
        public void Reading_FallsBackToTokS_WhenNoPrefillRate()
        {
            string line = ModelStateLine.Compose(
                Live("reading", promptRead: 100, promptTotal: 200, tokPerSec: 55.5),
                frame: "⠹", elapsed: "00:01.0", round: 1, maxRounds: 1, cancellable: true);

            Assert.Equal("⠹ Reading 100 / 200 (50%) · 55.5 tok/s (00:01.0, round 1/1 · Esc cancels)", line);
        }

        // ── The DevMind detail parts survive exactly as Compose renders them ─────

        [Fact]
        public void WithNoDepthCap_TheRoundStandsAlone()
        {
            string line = ModelStateLine.Compose(
                Live("idle"),
                frame: "⠏", elapsed: "00:01.0", round: 2, maxRounds: 0, cancellable: true);

            // No cap: the round stands alone (no "/N") — with no token split after it,
            // the next detail is the Esc affordance, not a comma.
            Assert.Contains("round 2 ", line);
            Assert.DoesNotContain("round 2/", line);
        }

        [Fact]
        public void WhenNothingCanBeCancelled_TheAffordanceIsNotOffered()
        {
            string line = ModelStateLine.Compose(
                Live("idle"),
                frame: "⠹", elapsed: "00:02.4", round: 1, maxRounds: 5, cancellable: false);

            Assert.DoesNotContain("Esc", line);
            Assert.Equal("⠹ Running tools (00:02.4, round 1/5)", line);
        }

        [Fact]
        public void TheClientTokenSplitIsDropped_OnStrata()
        {
            // The "N in / M out" split belongs to the client-estimated rendering;
            // on Strata the server numbers replace it.
            string line = ModelStateLine.Compose(
                Live("generating", phase: "answering", generated: 10, promptTokens: 20, tokPerSec: 1.0),
                frame: "⠹", elapsed: "00:01.0", round: 1, maxRounds: 1, cancellable: true);

            Assert.DoesNotContain(" in / ", line);
            Assert.DoesNotContain(" out", line);
        }

        // ── Colour policy ─────────────────────────────────────────────────────────

        [Fact]
        public void ThinkingIsOrange_EverythingElseIsPaleYellow()
        {
            Assert.Equal(StatusState.Thinking, ModelStateLine.StateFor(
                Live("generating", phase: "thinking")));
            Assert.Equal(StatusState.Busy, ModelStateLine.StateFor(
                Live("generating", phase: "answering")));
            Assert.Equal(StatusState.Busy, ModelStateLine.StateFor(Live("reading")));
            Assert.Equal(StatusState.Busy, ModelStateLine.StateFor(Live("idle")));
        }

        [Fact]
        public void UnloadedIsNotRenderable_ItFallsBackToTodaysRendering()
        {
            Assert.False(ModelStateLine.IsRenderable(Live("unloaded")));
            Assert.False(ModelStateLine.IsRenderable(null));
            Assert.True(ModelStateLine.IsRenderable(Live("idle")));
            Assert.True(ModelStateLine.IsRenderable(Live("reading")));
            Assert.True(ModelStateLine.IsRenderable(Live("generating", phase: "thinking")));
        }

        // ── Context meter source on Strata ───────────────────────────────────────

        [Fact]
        public void TheMeterIsTheFullPromptPlusEverythingGenerated()
        {
            // server.py sets prompt_tokens from len(prompt) at request start — the
            // FULL prompt, not just the non-reused part (verified).
            var (used, total) = ModelStateLine.MeterUsage(
                Live("generating", phase: "answering", generated: 994, promptTokens: 133192, reused: 1024),
                serverContextSize: 262144)!.Value;

            Assert.Equal(134186, used);
            Assert.Equal(262144, total);
        }

        [Fact]
        public void TheMeterIsNull_WhenTheServerReportsNoPromptOrNoWindow()
        {
            Assert.Null(ModelStateLine.MeterUsage(Live("idle"), serverContextSize: 262144));
            Assert.Null(ModelStateLine.MeterUsage(
                Live("generating", phase: "thinking", generated: 5, promptTokens: 100),
                serverContextSize: 0));
        }
    }
}