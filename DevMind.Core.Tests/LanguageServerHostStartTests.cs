// File: LanguageServerHostStartTests.cs  v1.0
// Copyright (c) iOnline Consulting LLC. All rights reserved.
//
// A server still starting when cancelled must not survive: the local
// LspClient in StartAndInitializeAsync is only assigned to _client after
// initialize + project load, so a cancel/throw in between leaked the child
// process. Also: a host Dispose arriving mid-start must kill the in-flight
// start's process too. All against the fake server published at test time
// (DEVMIND_LSP_SERVER=csharp-ls + DEVMIND_LSP_SERVER_PATH=<fake exe>).

using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace DevMind.Core.Tests
{
    public sealed class LanguageServerHostStartTests : IDisposable
    {
        private readonly string _dir;
        private readonly string? _priorServer;
        private readonly string? _priorServerPath;
        private readonly string? _priorLspEnabled;

        public LanguageServerHostStartTests()
        {
            _dir = Path.Combine(Path.GetTempPath(), $"devmind_lspstart_{Guid.NewGuid():N}");
            Directory.CreateDirectory(_dir);
            File.WriteAllText(Path.Combine(_dir, "Dummy.cs"), "class Dummy { }");
            _priorServer = Environment.GetEnvironmentVariable("DEVMIND_LSP_SERVER");
            _priorServerPath = Environment.GetEnvironmentVariable("DEVMIND_LSP_SERVER_PATH");
            _priorLspEnabled = Environment.GetEnvironmentVariable("DEVMIND_LSP_ENABLED");
            Environment.SetEnvironmentVariable("DEVMIND_LSP_SERVER", "csharp-ls");
            Environment.SetEnvironmentVariable("DEVMIND_LSP_ENABLED", "true");
        }

        public void Dispose()
        {
            Environment.SetEnvironmentVariable("DEVMIND_LSP_SERVER", _priorServer);
            Environment.SetEnvironmentVariable("DEVMIND_LSP_SERVER_PATH", _priorServerPath);
            Environment.SetEnvironmentVariable("DEVMIND_LSP_ENABLED", _priorLspEnabled);
            Environment.SetEnvironmentVariable("FAKE_LSP_MODE", null);
            Environment.SetEnvironmentVariable("FAKE_LSP_SHUTDOWN", null);
            Environment.SetEnvironmentVariable("FAKE_LSP_PID_FILE", null);
            Environment.SetEnvironmentVariable("FAKE_LSP_EXIT_FILE", null);
            Environment.SetEnvironmentVariable("FAKE_LSP_LOG_FILE", null);
            try { Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
        }

        private LanguageServerHost MakeHost(FakeLspServer.FakeLspExecutable fake)
        {
            Environment.SetEnvironmentVariable("DEVMIND_LSP_SERVER_PATH", fake.ExePath);
            return new LanguageServerHost(_dir, LanguageServerProfile.CSharpProfile);
        }

        private static bool WaitUntilDead(FakeLspServer.FakeLspExecutable fake, int pid, int timeoutMs = 5000)
        {
            var sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < timeoutMs && fake.ProcessAlive(pid))
                System.Threading.Tasks.Task.Delay(20).Wait();
            return !fake.ProcessAlive(pid);
        }

        // ── Cancel during initialize ───────────────────────────────────────
        // The fake server never answers initialize; cancelling must dispose
        // the local client — the process must not stay running.
        [Fact]
        public async Task CancelDuringInitialize_DisposesProcess()
        {
            using var fake = new FakeLspServer.FakeLspExecutable(mode: "hang");
            using var host = MakeHost(fake);
            using var cts = new CancellationTokenSource();

            Task<string> start = host.GetDiagnosticsAsync(Path.Combine(_dir, "Dummy.cs"), cts.Token);
            int pid = fake.Pid; // the child is up and waiting on initialize
            Assert.True(fake.ProcessAlive(pid), "the fake server should be running before cancel");

            cts.Cancel();
            try { await start; Assert.Fail("the start should have been cancelled"); }
            catch (OperationCanceledException) { /* expected */ }

            Assert.True(WaitUntilDead(fake, pid),
                "the cancelled start left its child process running (pid " + pid + ")");
        }

        // ── Host Dispose during start ──────────────────────────────────────
        [Fact]
        public async Task DisposeDuringStart_DisposesProcess()
        {
            using var fake = new FakeLspServer.FakeLspExecutable(mode: "hang");
            var host = MakeHost(fake);

            Task<string> start = host.GetDiagnosticsAsync(Path.Combine(_dir, "Dummy.cs"), CancellationToken.None);
            int pid = fake.Pid;
            Assert.True(fake.ProcessAlive(pid), "the fake server should be running before dispose");

            host.Dispose();
            try { await start; }
            catch { /* start may throw or complete; the process must be gone either way */ }

            Assert.True(WaitUntilDead(fake, pid),
                "host Dispose during start left its child process running (pid " + pid + ")");
            host.Dispose(); // idempotent
        }

        // ── KNOWN WEAKNESS pinned, H-88: push server that never publishes ──
        // A push-model server that stays silent on didOpen makes
        // GetDiagnosticsAsync wait out the full 8 s publishDiagnostics
        // timeout and then report "no issues reported" — a timeout dressed
        // as a clean file. The WaitForDiagnosticsAsync timeout is
        // indistinguishable from an empty publish at the host, so this pins
        // today's (wrong) behaviour; the fix belongs in production and is
        // tracked as H-88 in docs/harness-watchlist.md. Do not "fix" this
        // test by changing the expectation without fixing the host.
        [Fact]
        public async Task SilentPushServer_TimeoutIsPinnedAsNoIssuesReported_KnownWeaknessH88()
        {
            using var fake = new FakeLspServer.FakeLspExecutable(publishDiagnostics: false);
            using var host = MakeHost(fake);

            var sw = Stopwatch.StartNew();
            string result = await host.GetDiagnosticsAsync(Path.Combine(_dir, "Dummy.cs"), CancellationToken.None);
            sw.Stop();

            // The 8 s wait really happened (a publish would have returned at once),
            // yet the result claims a clean file.
            Assert.True(sw.Elapsed >= TimeSpan.FromSeconds(7),
                $"expected the 8 s publishDiagnostics timeout, got {sw.Elapsed}");
            Assert.Contains("no issues reported", result);
        }

        // ── Happy path: start then dispose stops the process ───────────────
        [Fact]
        public async Task SuccessfulStart_ThenDispose_StopsProcess()
        {
            using var fake = new FakeLspServer.FakeLspExecutable();
            using var host = MakeHost(fake);

            string result = await host.GetDiagnosticsAsync(Path.Combine(_dir, "Dummy.cs"), CancellationToken.None);
            Assert.Contains("get_diagnostics", result);
            int pid = fake.Pid;
            Assert.True(fake.ProcessAlive(pid), "the fake server should be running after a successful start");

            host.Dispose();
            Assert.True(WaitUntilDead(fake, pid),
                "dispose after a successful start left its child process running (pid " + pid + ")");
        }
    }
}
