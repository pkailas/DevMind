// File: TurnGateTests.cs  v2.0
//
// The turn gate that stops a ticker write outliving its turn from painting the live
// status line over "○ Ready". The ticker's writes are QUEUED to the UI thread, while
// EndTurn runs ON it and its SetReady applies inline — so a write queued just before
// EndTurn runs after Ready. The gate must therefore be checked when the write is applied,
// not when it is queued. These tests stand a plain list in for the main-loop queue:
// Guard is called at "tick time", the returned action is run at "apply time".

using System;
using System.Collections.Generic;
using Xunit;

namespace DevMind.TUI.Tests
{
    public class TurnGateTests
    {
        [Fact]
        public void Guard_AppliedWhileTurnOpen_Paints()
        {
            var gate = new TurnGate();
            gate.Begin();
            int painted = 0;
            gate.Guard(() => painted++)();
            Assert.Equal(1, painted);
        }

        [Fact]
        public void Guard_BeforeAnyBegin_DoesNotPaint()
        {
            var gate = new TurnGate();
            int painted = 0;
            gate.Guard(() => painted++)();
            Assert.Equal(0, painted);
        }

        /// <summary>
        /// The bug: a tick queued its write while the turn was open, EndTurn closed the turn
        /// and showed Ready, and then the queued write ran. Checked at apply time, it paints
        /// nothing.
        /// </summary>
        [Fact]
        public void Guard_QueuedBeforeEnd_AppliedAfterEnd_DoesNotPaint()
        {
            var gate = new TurnGate();
            var queue = new List<Action>();
            string bar = "";

            gate.Begin();
            queue.Add(gate.Guard(() => bar = "Answering"));   // tick, timer thread: queued
            gate.End();
            bar = "Ready";                                     // EndTurn's SetReady, inline
            foreach (var a in queue) a();                      // main loop drains the queue

            Assert.Equal("Ready", bar);
        }

        /// <summary>
        /// A write from turn N that is applied after turn N+1 began must not paint either:
        /// the gate is open again, but for a different turn.
        /// </summary>
        [Fact]
        public void Guard_FromPreviousTurn_AppliedInNextTurn_DoesNotPaint()
        {
            var gate = new TurnGate();
            gate.Begin();
            Action stale = gate.Guard(() => throw new InvalidOperationException("stale write painted"));
            gate.End();
            gate.Begin();

            stale();   // throws if it painted

            int painted = 0;
            gate.Guard(() => painted++)();
            Assert.Equal(1, painted);   // the new turn's own writes still paint
        }

        [Fact]
        public void Guard_CapturedAfterEnd_DoesNotPaintEvenIfApplied()
        {
            var gate = new TurnGate();
            gate.Begin();
            gate.End();
            int painted = 0;
            gate.Guard(() => painted++)();   // a Tick whose Timer.Dispose did not stop it
            Assert.Equal(0, painted);
        }

        [Fact]
        public void IsActive_ReflectsBeginEnd()
        {
            var gate = new TurnGate();
            Assert.False(gate.IsActive);
            gate.Begin();
            Assert.True(gate.IsActive);
            gate.End();
            Assert.False(gate.IsActive);
        }

        [Fact]
        public void Guard_NullAction_Throws()
        {
            var gate = new TurnGate();
            Assert.Throws<ArgumentNullException>(() => gate.Guard(null!));
        }
    }
}
