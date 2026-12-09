// File: TurnGateTests.cs  v1.0
//
// The turn-active gate that stops a ticker callback outliving its turn from
// painting the live status line over "○ Ready". System.Threading.Timer.Dispose()
// does not wait for a running callback, so EndTurn's SetReady can be overwritten
// by a Tick that snapshotted before the turn closed — unless every tick write is
// gated. These tests pin the gate contract: paints between Begin and End, none
// after End, paints again after a second Begin.
//
// The concurrency test reproduces the actual race shape: a paint thread loops on
// TryPaint while the main thread runs Begin/End cycles; every paint that runs must
// have been inside an open window (no paint observed after End until the next
// Begin).

using System;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace DevMind.TUI.Tests
{
    public class TurnGateTests
    {
        [Fact]
        public void TryPaint_BeforeBegin_DoesNotRun()
        {
            var gate = new TurnGate();
            int painted = 0;
            gate.TryPaint(() => painted++);
            Assert.Equal(0, painted);
        }

        [Fact]
        public void TryPaint_BetweenBeginAndEnd_Runs()
        {
            var gate = new TurnGate();
            gate.Begin();
            int painted = 0;
            gate.TryPaint(() => painted++);
            gate.End();
            Assert.Equal(1, painted);
        }

        [Fact]
        public void TryPaint_AfterEnd_DoesNotRun()
        {
            var gate = new TurnGate();
            gate.Begin();
            gate.End();
            int painted = 0;
            gate.TryPaint(() => painted++);
            Assert.Equal(0, painted);
        }

        [Fact]
        public void TryPaint_AfterEndThenBegin_PaintsAgain()
        {
            var gate = new TurnGate();
            gate.Begin();
            gate.End();
            gate.Begin();
            int painted = 0;
            gate.TryPaint(() => painted++);
            Assert.Equal(1, painted);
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
        public void TryPaint_NullAction_Throws()
        {
            var gate = new TurnGate();
            Assert.Throws<ArgumentNullException>(() => gate.TryPaint(null!));
        }

        /// <summary>
        /// The race the gate exists for: a paint loop (standing in for the ticker's Tick)
        /// runs continuously while turns open and close. A paint that executes must always
        /// fall inside an open window — with the guard removed, paints keep landing after
        /// End() until the next Begin(), which this test catches by counting paints per
        /// closed window.
        /// </summary>
        [Fact]
        public void TryPaint_ConcurrentBeginEnd_NeverPaintsOutsideOpenWindow()
        {
            var gate = new TurnGate();
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));

            int paintsInWindow = 0;      // paints counted inside the current open window
            int strayPaints = 0;         // paints observed while no window is open
            bool windowOpen = false;

            var painter = Task.Run(() =>
            {
                while (!cts.Token.IsCancellationRequested)
                {
                    // The gate's lock serialises TryPaint against Begin/End, so a paint
                    // that runs while the window flag is set is inside an open window and
                    // one that runs after End() (flag already cleared) is a stray.
                    gate.TryPaint(() =>
                    {
                        if (Volatile.Read(ref windowOpen)) Interlocked.Increment(ref paintsInWindow);
                        else Interlocked.Increment(ref strayPaints);
                    });
                    Thread.SpinWait(64);   // yield so the main thread can run Begin/End
                }
            });

            // Several open/close cycles; each cycle must see at least one paint while open
            // (the painter loops far faster than the 100 ms ticker would).
            for (int cycle = 0; cycle < 25; cycle++)
            {
                // The window flag must always be WIDER than the gate: raise it before
                // Begin() and lower it after End(). Otherwise a legitimate paint landing
                // between Begin() and the flag (or between the flag and End()) would be
                // miscounted as a stray and the test would flake.
                Volatile.Write(ref windowOpen, true);
                gate.Begin();
                // Wait until the painter has actually painted at least once in this
                // window (it loops continuously), then close it.
                var deadline = DateTime.UtcNow.AddSeconds(5);
                while (Volatile.Read(ref paintsInWindow) == 0 && DateTime.UtcNow < deadline)
                    Thread.SpinWait(64);
                gate.End();
                Volatile.Write(ref windowOpen, false);

                // Everything the painter enqueued under the lock before End returned is now
                // ordered; anything counted after this point with no window open is a stray.
                Assert.Equal(0, Volatile.Read(ref strayPaints));
                Assert.True(Volatile.Read(ref paintsInWindow) > 0, "painter never painted in an open window");
                Interlocked.Exchange(ref paintsInWindow, 0);
            }

            cts.Cancel();
            painter.Wait(TimeSpan.FromSeconds(5));

            // Final drain: after cancellation the painter has stopped; no strays remain.
            Assert.Equal(0, Volatile.Read(ref strayPaints));
        }
    }
}