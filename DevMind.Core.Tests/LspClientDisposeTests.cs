// File: LspClientDisposeTests.cs  v1.0
// Copyright (c) iOnline Consulting LLC. All rights reserved.
//
// LspClient.Dispose ordering: the shutdown reply must be read before the
// reader quits, "exit" must be sent even when shutdown times out, new
// requests are refused once disposal starts, pending requests fail promptly,
// and Dispose is idempotent and never throws. All against a fake language
// server built at test time — no Roslyn/csharp-ls install needed.

using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using Xunit;

namespace DevMind.Core.Tests
{
    public sealed class LspClientDisposeTests : IDisposable
    {
        private FakeLspServer? _fake;

        public void Dispose()
        {
            try { _fake?.Dispose(); } catch { /* best effort */ }
        }

        private LspClient StartClient(out FakeLspServer fake, string? mode = null, string? shutdown = null, int shutdownDelayMs = 0)
        {
            fake = new FakeLspServer(mode, shutdown, shutdownDelayMs);
            _fake = fake;
            return new LspClient(fake.Process);
        }

        private static async Task WaitForFile(string path, int timeoutMs = 5000)
        {
            var sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < timeoutMs && !System.IO.File.Exists(path))
                await Task.Delay(20);
            Assert.True(System.IO.File.Exists(path), $"expected file {path} to appear");
        }

        private static async Task AssertExitedGracefully(FakeLspServer fake)
        {
            Assert.False(fake.IsAlive(), "the fake server should have exited");
            await WaitForFile(fake.ExitFile);
            Assert.Equal("exit", System.IO.File.ReadAllText(fake.ExitFile).Trim());
        }

        // ── The normal-stop timing ──────────────────────────────────────────
        // A server that answers shutdown promptly must be stopped promptly:
        // the old order (reader quit first) made the shutdown request time
        // out (2 s) and then WaitForExit run out (3 s) — ~5.5 s total.
        [Fact]
        public async Task Dispose_CompletesQuickly_WhenShutdownReplyArrives()
        {
            using var client = StartClient(out var fake);
            await client.RequestAsync("initialize", new JObject(), CancellationToken.None, 5000);

            var sw = Stopwatch.StartNew();
            client.Dispose();
            sw.Stop();

            Assert.True(sw.ElapsedMilliseconds < 1500,
                $"Dispose took {sw.ElapsedMilliseconds} ms (expected < 1500 ms; old order took ~5.5 s)");
            await AssertExitedGracefully(fake);
            Assert.Contains("shutdown", fake.Log());
            Assert.Contains("exit", fake.Log());
        }

        // ── Reader busy dispatching when Dispose runs ──────────────────────
        // The fake server floods 200 notifications right after initialize, so
        // the reader is dispatching — not blocked in ReadMessageAsync — when
        // Dispose runs. The old reader guard (while !_disposed) quit in that
        // window, losing the shutdown reply: 2 s timeout + 3 s wait.
        [Fact]
        public async Task Dispose_CompletesQuickly_WhenServerBurstsBeforeReply()
        {
            using var client = StartClient(out var fake, mode: "flood");
            await client.RequestAsync("initialize", new JObject(), CancellationToken.None, 5000);

            var sw = Stopwatch.StartNew();
            client.Dispose();
            sw.Stop();

            Assert.True(sw.ElapsedMilliseconds < 1500,
                $"Dispose took {sw.ElapsedMilliseconds} ms (expected < 1500 ms; old reader guard took ~5.5 s)");
            await AssertExitedGracefully(fake);
            Assert.Contains("shutdown", fake.Log());
        }

        // ── Shutdown times out, exit still sent ─────────────────────────────
        // A server that never answers shutdown still gets "exit" (the old
        // code skipped it on the timeout), so it exits gracefully instead of
        // needing taskkill after WaitForExit(3000).
        [Fact]
        public async Task Dispose_StillSendsExit_WhenShutdownTimesOut()
        {
            using var client = StartClient(out var fake, shutdown: "ignore");
            await client.RequestAsync("initialize", new JObject(), CancellationToken.None, 5000);

            var sw = Stopwatch.StartNew();
            client.Dispose();
            sw.Stop();

            // 2 s shutdown timeout + graceful exit on "exit"; the old code
            // added a 3 s WaitForExit and then taskkill — ~5.5 s.
            Assert.True(sw.ElapsedMilliseconds < 4000,
                $"Dispose took {sw.ElapsedMilliseconds} ms (expected < 4000 ms)");
            await AssertExitedGracefully(fake);
            Assert.Contains("exit", fake.Log());
        }

        // ── Pending requests fail promptly; new ones refused ──────────────
        [Fact]
        public async Task Dispose_FailsPendingPromptly_AndRefusesNewRequests()
        {
            using var client = StartClient(out var fake, mode: "hang"); // initialize never answered
            Task<JToken> pending = client.RequestAsync("initialize", new JObject(), CancellationToken.None, 30_000);

            var sw = Stopwatch.StartNew();
            client.Dispose();
            sw.Stop();

            Assert.True(sw.ElapsedMilliseconds < 4000,
                $"Dispose took {sw.ElapsedMilliseconds} ms");
            Assert.False(fake.IsAlive(), "the fake server should have exited");

            // The pending request must have failed promptly, not hung on the
            // 30 s timeout.
            Assert.True(pending.IsCompleted, "the pending request should have completed promptly");
            try
            {
                await pending;
                Assert.Fail("the pending request should have failed, not succeeded");
            }
            catch { /* expected: disposal failure */ }

            // New requests after disposal starts are refused.
            await Assert.ThrowsAsync<InvalidOperationException>(
                () => client.RequestAsync("initialize", new JObject(), CancellationToken.None, 1000));
        }

        // ── Idempotent ──────────────────────────────────────────────────────
        [Fact]
        public async Task Dispose_IsIdempotent_AndNeverThrows()
        {
            using var client = StartClient(out var fake);
            await client.RequestAsync("initialize", new JObject(), CancellationToken.None, 5000);
            client.Dispose();
            client.Dispose(); // second call: no throw, no hang
            Assert.False(fake.IsAlive());
        }
    }
}
