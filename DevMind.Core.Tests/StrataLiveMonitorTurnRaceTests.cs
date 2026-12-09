// File: StrataLiveMonitorTurnRaceTests.cs  v1.0
// Copyright (c) iOnline Consulting LLC. All rights reserved.
//
// Two lifecycle rules added on top of StrataLiveMonitorTests:
//   - Stop → Start while a poll is in flight must NOT let the old turn's sample
//     publish into the new turn. The _running check alone cannot see this: running
//     is 1 again by the time the late response lands. A generation counter bumped
//     on every Start()/Stop() is what drops it.
//   - SeenBusyThisTurn: an idle snapshot must not make the bar renderable until a
//     busy (reading/generating) snapshot has been published during the current
//     Start cycle — at BeginTurn the server is still idle, and "Running tools"
//     would flash a phase that has not started. Start() resets the flag.

using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace DevMind.Core.Tests
{
    public class StrataLiveMonitorTurnRaceTests
    {
        private const string ThinkingJson =
            """
            {"live":{"state":"generating","phase":"thinking","generated":28,
             "prompt_tokens":133192,"reused":1024,"tok_s":112.0}}
            """;

        private const string IdleJson =
            """
            {"live":{"state":"idle","queued":0,"phase":null,"prompt_tokens":null,
             "generated":null,"reused":null,"tok_s":null}}
            """;

        [Fact]
        public async Task StopThenStartWithAPollInFlight_DropsTheOldTurnsSample()
        {
            var releaseFirst  = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseSecond = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            int fetches = 0;
            using var monitor = new StrataLiveMonitor(
                "http://server/metrics",
                fetch: _ => Interlocked.Increment(ref fetches) == 1 ? releaseFirst.Task : releaseSecond.Task,
                pollInterval: TimeSpan.FromMilliseconds(20));

            monitor.Start();                                    // turn 1
            await WaitUntilAsync(() => Volatile.Read(ref fetches) == 1);

            // Esc cancel, then a new turn — before the in-flight poll completes.
            monitor.Stop();
            monitor.Start();

            // The old turn's response lands late. The new turn's poll is already
            // queued behind the in-flight one (_pollInFlight), so no new fetch yet.
            releaseFirst.SetResult(ThinkingJson);
            await WaitUntilAsync(() => Volatile.Read(ref fetches) == 2);
            await Task.Delay(50);                               // publish window

            // The old sample must NOT have been published into the new turn.
            Assert.Null(monitor.Latest);

            // The new turn's own poll, once released, publishes normally.
            releaseSecond.SetResult(ThinkingJson);
            await WaitUntilAsync(() => monitor.Latest != null);
            monitor.Stop();
        }

        [Fact]
        public async Task BusySample_SetsSeenBusy_ThenStartResetsIt()
        {
            var gate = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            int fetches = 0;
            using var monitor = new StrataLiveMonitor(
                "http://server/metrics",
                fetch: _ => Interlocked.Increment(ref fetches) == 1 ? Task.FromResult(ThinkingJson) : gate.Task,
                pollInterval: TimeSpan.FromMilliseconds(20));

            monitor.Start();
            await WaitUntilAsync(() => monitor.Latest != null);
            Assert.True(monitor.SeenBusyThisTurn);              // a busy sample was published this cycle

            // New turn: Start() clears the flag; the next poll is gated, so nothing
            // can republish before the assertion runs.
            monitor.Stop();
            monitor.Start();
            Assert.False(monitor.SeenBusyThisTurn);

            gate.SetResult(ThinkingJson);
            await WaitUntilAsync(() => monitor.SeenBusyThisTurn);
            monitor.Stop();
        }

        [Fact]
        public async Task IdleOnlySample_DoesNotSetSeenBusy()
        {
            using var monitor = new StrataLiveMonitor(
                "http://server/metrics",
                fetch: _ => Task.FromResult(IdleJson),
                pollInterval: TimeSpan.FromMilliseconds(20));

            monitor.Start();
            await WaitUntilAsync(() => monitor.Latest != null);
            Assert.False(monitor.SeenBusyThisTurn);             // idle alone never renders "Running tools"
            monitor.Stop();
        }

        private static async Task WaitUntilAsync(Func<bool> condition, int timeoutMs = 3000)
        {
            var sw = Stopwatch.StartNew();
            while (!condition())
            {
                if (sw.ElapsedMilliseconds > timeoutMs)
                    Assert.Fail("timed out waiting for the condition");
                await Task.Delay(10);
            }
        }
    }
}
