// File: StatusBarTurnEndTests.cs  v1.0
//
// The stuck live line, reproduced in a real Terminal.Gui app: a ticker write queued from a
// timer thread just before EndTurn, and EndTurn itself running ON the UI thread (as
// Program.cs's EndBusyAsync does) where SetReady applies inline. The queued write runs
// after Ready. With TurnGate.Guard checked at apply time it paints nothing; the control
// test shows the same write DOES land after Ready while the turn is still open — the
// ordering the bug came from.
//
// Same harness shape as TurnTeardownMarshalTests.cs: the main loop runs on a background
// thread (the ANSI driver degrades to buffer-only I/O under VSTest).

using System;
using System.Threading;
using System.Threading.Tasks;
using Terminal.Gui.App;
using Terminal.Gui.Drivers;
using Terminal.Gui.Views;
using Xunit;

namespace DevMind.TUI.Tests
{
    public class StatusBarTurnEndTests
    {
        private const string Live  = "⠸ Answering 1,451 tok";
        private const string Ready = "○ Ready ";

        sealed class TestApp : IDisposable
        {
            public IApplication App { get; }
            public TuiStatusBar Bar { get; private set; } = null!;
            public Exception? RunException { get; private set; }
            private readonly CancellationTokenSource _cts = new();
            private Task _runTask = Task.CompletedTask;
            private TestApp(IApplication app) { App = app; }

            public static TestApp Start()
            {
                Application.MaximumIterationsPerSecond = ushort.MaxValue;
                var app = Application.Create();
                var ta = new TestApp(app);
                var ready = new ManualResetEventSlim(false);
                ta._runTask = Task.Run(async () =>
                {
                    try
                    {
                        app.Init(DriverRegistry.Names.ANSI);
                        var window = new Window { Title = "DevMind status bar test" };
                        ta.Bar = new TuiStatusBar(0, lspEnabled: false, lspLanguages: "");
                        window.Add(ta.Bar.Root);
                        app.Invoke(ready.Set);
                        await app.RunAsync(window, ta._cts.Token);
                    }
                    catch (Exception ex) { ta.RunException = ex; }
                    finally { ready.Set(); }
                });
                if (!ready.Wait(TimeSpan.FromSeconds(10)))
                    throw new TimeoutException(
                        "main loop did not start" + (ta.RunException is { } re ? $" (inner: {re})" : ""));
                return ta;
            }

            public void Dispose()
            {
                try { _cts.Cancel(); } catch { }
                try { _runTask.Wait(TimeSpan.FromSeconds(5)); } catch { }
                try { App.Dispose(); } catch { }
            }
        }

        static async Task<T> OnUiAsync<T>(TestApp ta, Func<T> f)
        {
            var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
            ta.App.Invoke(() =>
            {
                try { tcs.TrySetResult(f()); }
                catch (Exception ex) { tcs.TrySetException(ex); }
            });
            return await tcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }

        // The production order, driven from this (non-UI) thread: the pool thread queues the
        // teardown (EndBusyAsync → EndTurn), then a tick queues its write behind it. The tick's
        // Guard is taken while the turn is still open, as a real Tick's is. Both are queued,
        // so the tick write is applied after the teardown — whether or not the main loop has
        // started on the teardown yet (an Invoke from another thread waits for a running drain
        // to finish, then queues).
        static (Task<string> teardown, Action queueTick) QueueTeardownThenTick(
            TestApp ta, TurnGate gate, bool closeTurn)
        {
            Action guarded = gate.Guard(() => ta.Bar.SetState(Live, StatusState.Busy));
            Task<string> teardown = OnUiAsync(ta, () =>
            {
                if (closeTurn) gate.End();
                ta.Bar.SetReady();             // on the UI thread: applies inline
                return ta.Bar.StateText;
            });
            return (teardown, () => ta.Bar.RunOnUi(guarded));
        }

        [Fact]
        public async Task TickQueuedBeforeEndTurn_DoesNotRepaintOverReady()
        {
            using var ta = TestApp.Start();
            var gate = new TurnGate();
            gate.Begin();

            var (teardown, queueTick) = QueueTeardownThenTick(ta, gate, closeTurn: true);
            queueTick();

            Assert.Equal(Ready, await teardown);   // SetReady applied inline
            // The queued tick has been applied by now (FIFO, ahead of this read).
            Assert.Equal(Ready, await OnUiAsync(ta, () => ta.Bar.StateText));
        }

        /// <summary>
        /// Control: the same sequence without closing the turn. The queued write lands after
        /// the inline Ready — the ordering that made an enqueue-time check useless.
        /// </summary>
        [Fact]
        public async Task TickQueuedBeforeInlineReady_LandsAfterIt_WhileTurnOpen()
        {
            using var ta = TestApp.Start();
            var gate = new TurnGate();
            gate.Begin();

            var (teardown, queueTick) = QueueTeardownThenTick(ta, gate, closeTurn: false);
            queueTick();

            Assert.Equal(Ready, await teardown);
            Assert.Equal(Live + " ", await OnUiAsync(ta, () => ta.Bar.StateText));
        }
    }
}
