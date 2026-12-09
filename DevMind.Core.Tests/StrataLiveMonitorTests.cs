// File: StrataLiveMonitorTests.cs  v1.0
// Copyright (c) iOnline Consulting LLC. All rights reserved.
//
// Pins the StrataLiveMonitor contract:
//   - ParseLive reads the /metrics `live` block from JSON strings alone (no HTTP),
//     and nulls stay null — the server sends null for every busy-only field while
//     idle, and substituting 0 would paint a fake "0 tok" into the status bar.
//   - A sample older than the staleness threshold is not published (clock injected,
//     no sleeps on the assertion path).
//   - Start/Stop clear the snapshot and a poll that completes after Stop is dropped,
//     so a cancelled turn or /new can never carry a stale sample forward.
//   - One poll in flight at a time: a slow response skips the next tick.
//   - A failing fetch never throws out of the monitor — Latest just stays null and
//     the caller falls back to its normal rendering.

using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace DevMind.Core.Tests
{
    public class StrataLiveMonitorTests
    {
        // Sampled from the live server 2026-12-09 during a streamed thinking request.
        private const string ThinkingJson =
            """
            {"live":{"state":"generating","phase":"thinking","generated":28,
             "prompt_tokens":133192,"prompt_read":null,"prompt_total":null,"reused":1024,
             "tok_s":112.0,"tok_s_mean":112.0,"tok_s_window_s":5,"prefill_tok_s_mean":null,
             "elapsed_s":0.8,"max_tokens":4096,"queued":0}}
            """;

        private const string AnsweringJson =
            """
            {"live":{"state":"generating","phase":"answering","generated":994,
             "prompt_tokens":133192,"prompt_read":null,"prompt_total":null,"reused":1024,
             "tok_s":314.7,"tok_s_mean":301.2,"tok_s_window_s":5,"prefill_tok_s_mean":1180.0,
             "elapsed_s":3.8,"max_tokens":4096,"queued":0}}
            """;

        private const string IdleJson =
            """
            {"live":{"state":"idle","queued":0,"phase":null,"prompt_tokens":null,
             "prompt_read":null,"prompt_total":null,"generated":null,"max_tokens":null,
             "elapsed_s":null,"tok_s":null,"tok_s_mean":null,"prefill_tok_s_mean":null,
             "reused":null,"tok_s_window_s":null}}
            """;

        private const string ReadingJson =
            """
            {"live":{"state":"reading","queued":0,"phase":null,"prompt_tokens":35600,
             "prompt_read":12400,"prompt_total":35600,"generated":0,"max_tokens":4096,
             "elapsed_s":2.1,"tok_s":null,"tok_s_mean":null,"prefill_tok_s_mean":1180.0,
             "reused":8192,"tok_s_window_s":null}}
            """;

        // ── ParseLive ─────────────────────────────────────────────────────────────

        [Fact]
        public void ParseLive_ThinkingSample_ReadsEveryBusyField()
        {
            var s = StrataLiveMonitor.ParseLive(ThinkingJson);

            Assert.NotNull(s);
            Assert.Equal("generating", s.State);
            Assert.Equal("thinking", s.Phase);
            Assert.Equal(28, s.Generated);
            Assert.Equal(133192, s.PromptTokens);
            Assert.Equal(1024, s.Reused);
            Assert.Equal(112.0, s.TokPerSec);
            Assert.Null(s.PromptRead);
            Assert.Null(s.PromptTotal);
            Assert.Null(s.PrefillTokPerSec);
        }

        [Fact]
        public void ParseLive_AnsweringSample_ReadsEveryBusyField()
        {
            var s = StrataLiveMonitor.ParseLive(AnsweringJson);

            Assert.NotNull(s);
            Assert.Equal("generating", s.State);
            Assert.Equal("answering", s.Phase);
            Assert.Equal(994, s.Generated);
            Assert.Equal(314.7, s.TokPerSec);
            Assert.Equal(1180.0, s.PrefillTokPerSec);
        }

        [Fact]
        public void ParseLive_IdleSample_KeepsEveryNullFieldNull_NeverZero()
        {
            var s = StrataLiveMonitor.ParseLive(IdleJson);

            Assert.NotNull(s);
            Assert.Equal("idle", s.State);
            Assert.Null(s.Phase);
            Assert.Null(s.Generated);
            Assert.Null(s.PromptTokens);
            Assert.Null(s.PromptRead);
            Assert.Null(s.PromptTotal);
            Assert.Null(s.Reused);
            Assert.Null(s.TokPerSec);
            Assert.Null(s.PrefillTokPerSec);
        }

        [Fact]
        public void ParseLive_ReadingSample_CarriesPromptReadProgress()
        {
            var s = StrataLiveMonitor.ParseLive(ReadingJson);

            Assert.NotNull(s);
            Assert.Equal("reading", s.State);
            Assert.Equal(12400, s.PromptRead);
            Assert.Equal(35600, s.PromptTotal);
            Assert.Equal(35600, s.PromptTokens);
            Assert.Equal(1180.0, s.PrefillTokPerSec);
            Assert.Null(s.TokPerSec);   // the server reports tok_s only while generating
        }

        [Fact]
        public void ParseLive_MalformedJson_ReturnsNull()
        {
            Assert.Null(StrataLiveMonitor.ParseLive("{not json at all"));
            Assert.Null(StrataLiveMonitor.ParseLive(""));
            Assert.Null(StrataLiveMonitor.ParseLive("   "));
        }

        [Fact]
        public void ParseLive_MissingOrShapelessLiveBlock_ReturnsNull()
        {
            // No `live` key at all (an older server, or a proxy error page's JSON).
            Assert.Null(StrataLiveMonitor.ParseLive("""{"engine":{"model":"x"}}"""));
            // `live` present but not an object.
            Assert.Null(StrataLiveMonitor.ParseLive("""{"live":"busy"}"""));
            // `live` object without a state — unusable for rendering.
            Assert.Null(StrataLiveMonitor.ParseLive("""{"live":{"generated":5}}"""));
        }

        // ── Staleness (injected clock, no sleeps) ─────────────────────────────────

        [Fact]
        public async Task ASampleOlderThanTheThreshold_IsNotPublished()
        {
            var time = new ManualTimeProvider();
            using var monitor = new StrataLiveMonitor(
                "http://server/metrics",
                fetch: _ => Task.FromResult(ThinkingJson),
                timeProvider: time,
                pollInterval: TimeSpan.FromMilliseconds(20));

            monitor.Start();
            await WaitUntilAsync(() => monitor.Latest != null);
            Assert.NotNull(monitor.Latest);

            time.Advance(StrataLiveMonitor.DefaultStaleAfter + TimeSpan.FromMilliseconds(500));
            Assert.Null(monitor.Latest);   // the sample went stale — fallback rendering

            monitor.Stop();
        }

        [Fact]
        public async Task ASampleJustInsideTheThreshold_IsStillPublished()
        {
            var time = new ManualTimeProvider();
            using var monitor = new StrataLiveMonitor(
                "http://server/metrics",
                fetch: _ => Task.FromResult(ThinkingJson),
                timeProvider: time,
                pollInterval: TimeSpan.FromMilliseconds(20));

            monitor.Start();
            await WaitUntilAsync(() => monitor.Latest != null);

            time.Advance(StrataLiveMonitor.DefaultStaleAfter - TimeSpan.FromMilliseconds(500));
            Assert.NotNull(monitor.Latest);

            monitor.Stop();
        }

        // ── Start / Stop lifecycle ────────────────────────────────────────────────

        [Fact]
        public async Task Stop_ClearsTheSnapshotSoALateRepaintCannotReachTheBar()
        {
            var release = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            int fetches = 0;
            using var monitor = new StrataLiveMonitor(
                "http://server/metrics",
                fetch: _ => { Interlocked.Increment(ref fetches); return release.Task; },
                pollInterval: TimeSpan.FromMilliseconds(20));

            monitor.Start();
            await WaitUntilAsync(() => Volatile.Read(ref fetches) == 1);

            // The turn ends while the poll is still in flight.
            monitor.Stop();
            Assert.Null(monitor.Latest);

            // The late response lands after Stop — it must be dropped, not published.
            release.SetResult(ThinkingJson);
            await WaitUntilAsync(() => Volatile.Read(ref fetches) == 1);   // let the poll finish
            await Task.Delay(50);                                          // publish window
            Assert.Null(monitor.Latest);
        }

        [Fact]
        public async Task Stop_AfterAPublishedSample_ClearsTheSnapshotImmediately()
        {
            // Stop() must clear a PUBLISHED snapshot synchronously: a repaint that
            // reads Latest right after Stop must see nothing, even though the
            // in-flight/timer machinery could otherwise leave the last sample behind.
            using var monitor = new StrataLiveMonitor(
                "http://server/metrics",
                fetch: _ => Task.FromResult(ThinkingJson),
                pollInterval: TimeSpan.FromMilliseconds(20));

            monitor.Start();
            await WaitUntilAsync(() => monitor.Latest != null);
            Assert.NotNull(monitor.Latest);      // precondition: a sample is published

            monitor.Stop();
            Assert.Null(monitor.Latest);         // cleared the instant Stop() returns
        }

        [Fact]
        public async Task Start_ClearsASnapshotFromAPreviousTurn()
        {
            // The restart cycle's first fetch is gated: the restart timer fires at
            // once, so without the gate a fresh poll could publish before the
            // assertion below runs and race it. No sleeps on the assertion path.
            var restartGate = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            int fetches = 0;
            using var monitor = new StrataLiveMonitor(
                "http://server/metrics",
                fetch: _ => Interlocked.Increment(ref fetches) == 1
                    ? Task.FromResult(ThinkingJson)
                    : restartGate.Task,
                pollInterval: TimeSpan.FromMilliseconds(20));

            monitor.Start();
            await WaitUntilAsync(() => monitor.Latest != null);
            Assert.NotNull(monitor.Latest);

            monitor.Stop();
            monitor.Start();   // a /new, or the next turn: no stale sample carried in
            Assert.Null(monitor.Latest);         // gated fetch: nothing can publish yet

            restartGate.SetResult(ThinkingJson); // release the gated restart poll
            monitor.Stop();
        }

        [Fact]
        public async Task ASlowResponse_SkipsTheNextTick_InsteadOfStackingRequests()
        {
            var release = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            int fetches = 0;
            using var monitor = new StrataLiveMonitor(
                "http://server/metrics",
                fetch: _ => { Interlocked.Increment(ref fetches); return release.Task; },
                pollInterval: TimeSpan.FromMilliseconds(20));

            monitor.Start();
            await WaitUntilAsync(() => Volatile.Read(ref fetches) == 1);

            // Several poll periods pass while the first response is still in flight.
            await Task.Delay(120);
            Assert.Equal(1, Volatile.Read(ref fetches));   // ticks were skipped, not stacked

            release.SetResult(ThinkingJson);
            await WaitUntilAsync(() => monitor.Latest != null);

            monitor.Stop();
        }

        [Fact]
        public async Task AFailingFetch_NeverThrows_OutOfTheMonitor()
        {
            using var monitor = new StrataLiveMonitor(
                "http://server/metrics",
                fetch: _ => throw new HttpRequestException("connection refused"),
                pollInterval: TimeSpan.FromMilliseconds(20));

            monitor.Start();
            await Task.Delay(100);                          // several failed ticks

            Assert.Null(monitor.Latest);                    // fallback rendering, no bar error
            Assert.True(monitor.IsRunning);                 // the turn keeps running

            monitor.Stop();
        }

        // ── Helpers ───────────────────────────────────────────────────────────────

        /// <summary>Spin-waits until a condition holds, with a hard deadline so a
        /// regression fails the test instead of hanging it.</summary>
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

        private sealed class ManualTimeProvider : TimeProvider
        {
            private DateTimeOffset _now = new DateTimeOffset(2026, 12, 9, 12, 0, 0, TimeSpan.Zero);
            public override DateTimeOffset GetUtcNow() => _now;
            public void Advance(TimeSpan delta) => _now += delta;
        }
    }
}