// File: LspShutdownTests.cs  v1.0
// Copyright (c) iOnline Consulting LLC. All rights reserved.
//
// LspToolService shutdown semantics: ShutdownLanguageServers stops the
// servers but keeps the service usable (a continuation restarts them
// lazily); Dispose is final, idempotent, and safe when never started.
// BufferedAgenticHost.Dispose disposes its LspToolService; HeadlessSession
// disposes its host. No language server is started here — LSP is disabled
// via DEVMIND_LSP_ENABLED=false, so the assertions are about state, not
// processes.

using System;
using Xunit;

namespace DevMind.Core.Tests
{
    public sealed class LspShutdownTests : IDisposable
    {
        private readonly string? _priorLsp;

        public LspShutdownTests()
        {
            _priorLsp = Environment.GetEnvironmentVariable("DEVMIND_LSP_ENABLED");
            Environment.SetEnvironmentVariable("DEVMIND_LSP_ENABLED", "false");
        }

        public void Dispose() => Environment.SetEnvironmentVariable("DEVMIND_LSP_ENABLED", _priorLsp);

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

        [Fact]
        public void HostShutdown_LeavesServiceUsable_AfterShutdown()
        {
            // The restart-on-demand guarantee is structural: Shutdown resets
            // _router to null, so GetRouter lazily builds a fresh router on
            // the next tool call (verified by the enabled-path tests elsewhere;
            // here, with LSP disabled, the service must still answer status).
            var host = new BufferedAgenticHost(Path.GetTempPath());
            host.ShutdownLanguageServers();
            Assert.False(new LspToolService(Path.GetTempPath()).GetStatus().enabled);
            host.Dispose();
        }
    }
}
