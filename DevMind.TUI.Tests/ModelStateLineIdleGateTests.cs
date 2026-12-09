// File: ModelStateLineIdleGateTests.cs  v1.0
// Copyright (c) iOnline Consulting LLC. All rights reserved.
//
// The no-"Running tools"-flash rule, pinned on the renderability gate:
//   idle BEFORE any busy snapshot  → not renderable (the caller's fallback
//                                    rendering stands in — no flash)
//   idle AFTER a busy snapshot     → renderable, and renders "Running tools"
//   reading / generating           → renderable regardless of the flag

using System;
using Xunit;

namespace DevMind.TUI.Tests
{
    public class ModelStateLineIdleGateTests
    {
        private static StrataLiveSnapshot Live(string state, string? phase = null)
            => new StrataLiveSnapshot
            {
                State = state,
                Phase = phase,
                SampledAtUtc = DateTimeOffset.UtcNow,
            };

        [Fact]
        public void IdleBeforeBusy_IsNotRenderable()
        {
            // At BeginTurn the server is still idle until DevMind's first request
            // reaches it — rendering that as "Running tools" would flash a phase
            // that has not started.
            Assert.False(ModelStateLine.IsRenderable(Live("idle"), seenBusyThisTurn: false));

            // Busy states are renderable whether or not the flag is set.
            Assert.True(ModelStateLine.IsRenderable(Live("reading"), seenBusyThisTurn: false));
            Assert.True(ModelStateLine.IsRenderable(Live("generating", phase: "thinking"), seenBusyThisTurn: false));
        }

        [Fact]
        public void IdleAfterBusy_IsRenderable_AndRendersRunningTools()
        {
            Assert.True(ModelStateLine.IsRenderable(Live("idle"), seenBusyThisTurn: true));

            string line = ModelStateLine.Compose(
                Live("idle"), frame: "⠹", elapsed: "00:05.1", round: 1, maxRounds: 5, cancellable: true);
            Assert.Equal("⠹ Running tools (00:05.1, round 1/5 · Esc cancels)", line);
        }
    }
}
