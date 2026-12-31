// File: LspShutdownTests.cs  v1.0
// Copyright (c) iOnline Consulting LLC. All rights reserved.
//
// LspToolService shutdown semantics: ShutdownLanguageServers stops the
// servers but keeps the service usable (a continuation restarts them
// lazily); Dispose is final, idempotent, and safe when never started.
// The disabled-path tests assert state only; the enabled-path test below
// runs the SAME service against a fake language server published at test
// time, so shutdown is asserted on the real process it started.

using System;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;
using Xunit;

namespace DevMind.Core.Tests
{
    public sealed class LspShutdownTests : IDisposable
    {
        private readonly string? _priorLsp;
        private readonly string? _priorServer;
        private readonly string? _priorServerPath;

        public LspShutdownTests()
        {
            _priorLsp = Environment.GetEnvironmentVariable("DEVMIND_LSP_ENABLED");
            _priorServer = Environment.GetEnvironmentVariable("DEVMIND_LSP_SERVER");
            _priorServerPath = Environment.GetEnvironmentVariable("DEVMIND_LSP_SERVER_PATH");
            Environment.SetEnvironmentVariable("DEVMIND_LSP_ENABLED", "false");
        }

        public void Dispose()
        {
            Environment.SetEnvironmentVariable("DEVMIND_LSP_ENABLED", _priorLsp);
            Environment.SetEnvironmentVariable("DEVMIND_LSP_SERVER", _priorServer);
            Environment.SetEnvironmentVariable("DEVMIND_LSP_SERVER_PATH", _priorServerPath);
            Environment.SetEnvironmentVariable("FAKE_LSP_MODE", null);
            Environment.SetEnvironmentVariable("FAKE_LSP_SHUTDOWN", null);
            Environment.SetEnvironmentVariable("FAKE_LSP_PID_FILE", null);
            Environment.SetEnvironmentVariable("FAKE_LSP_EXIT_FILE", null);
            Environment.SetEnvironmentVariable("FAKE_LSP_LOG_FILE", null);
        }

        [Fact]
        public void Shutdown_WhenNeverStarted_IsSafe_AndServiceStaysUsable()
        {
            using var service = new LspToolService(Path.GetTempPath());
            service.ShutdownLanguageServers(); // never started: must not throw
            service.ShutdownLanguageServers(); // idempotent
            var status = service.GetStatus();
            Assert.False(status.enabled);
        }

        [Fact]
        public void Dispose_IsIdempotent_AndSafe_WhenNeverStarted()
        {
            var service = new LspToolService(Path.GetTempPath());
            service.Dispose();
            service.Dispose(); // second call: no throw, no hang
        }

        [Fact]
        public void BufferedAgenticHost_Dispose_IsSafe_WhenNeverUsed_AndIdempotent()
        {
            var host = new BufferedAgenticHost(Path.GetTempPath());
            host.ShutdownLanguageServers(); // never used: safe
            host.Dispose();
            host.Dispose(); // idempotent
        }

        // The REAL service, against a fake server: start it, shut it down,
        // assert the process it started is gone, then assert the SAME service
        // starts a fresh one on the next tool call. (The old version asserted
        // on a brand-new LspToolService, which proves nothing about the one
        // that was shut down.)
        [Fact]
        public async Task HostShutdown_LeavesServiceUsable_AfterShutdown()
        {
            string dir = Path.Combine(Path.GetTempPath(), $"devmind_lspshutdown_{Guid.NewGuid():N}");
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, "Dummy.cs"), "class Dummy { }");
            using var fake = new FakeLspServer.FakeLspExecutable();
            Environment.SetEnvironmentVariable("DEVMIND_LSP_SERVER", "csharp-ls");
            Environment.SetEnvironmentVariable("DEVMIND_LSP_SERVER_PATH", fake.ExePath);
            Environment.SetEnvironmentVariable("DEVMIND_LSP_ENABLED", "true");

            using var service = new LspToolService(dir);
            string first = await service.GetDiagnosticsAsync(Path.Combine(dir, "Dummy.cs"));
            Assert.Contains("get_diagnostics", first);
            int pid1 = fake.Pid;
            Assert.True(fake.ProcessAlive(pid1), "the fake server should be running after the first call");

            service.ShutdownLanguageServers();
            var sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < 5000 && fake.ProcessAlive(pid1))
                await Task.Delay(20);
            Assert.False(fake.ProcessAlive(pid1), "shutdown left the server it started running (pid " + pid1 + ")");
            Assert.True(service.GetStatus().enabled, "the service must still report enabled after shutdown");

            // Restart-on-demand: the SAME service starts a fresh server.
            string second = await service.GetDiagnosticsAsync(Path.Combine(dir, "Dummy.cs"));
            Assert.Contains("get_diagnostics", second);
            int pid2 = fake.Pid;
            Assert.True(fake.ProcessAlive(pid2), "the service should have restarted a server after shutdown");
            Assert.NotEqual(pid1, pid2);
        }
    }
}
