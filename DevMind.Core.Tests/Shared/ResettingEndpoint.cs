// File: ResettingEndpoint.cs  v1.0
// Copyright (c) iOnline Consulting LLC. All rights reserved.
//
// A loopback endpoint that accepts a connection and closes it at once, so
// the client sees a transport failure in milliseconds instead of paying
// Windows' ~2 s retry on a refused connection to a closed port.
//
// The client still observes the same failure SHAPE it would from a refused
// connection — an HttpRequestException out of SendAsync — so tests that
// only assert "unreachable / transport / no throw" keep their meaning.
// What changes is only the timing: the OS no longer retries a connect to
// a dead port.
//
// Keep one test per product area on a really closed port where the
// difference between "refused" and "reset" matters to the code under test
// (e.g. a probe that must SUSPEND until the server answers). Everywhere
// else this helper is the faster equivalent.

using System;
using System.Net;
using System.Net.Sockets;
using System.Threading.Tasks;

namespace DevMind.Core.Tests
{
    internal sealed class ResettingEndpoint : IDisposable
    {
        private readonly TcpListener _listener;
        private readonly Task _acceptLoop;

        public string BaseUrl { get; }

        public ResettingEndpoint()
        {
            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start();
            int port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            BaseUrl = $"http://127.0.0.1:{port}";
            _acceptLoop = Task.Run(AcceptLoopAsync);
        }

        private async Task AcceptLoopAsync()
        {
            while (true)
            {
                TcpClient client;
                try { client = await _listener.AcceptTcpClientAsync(); }
                catch { return; } // listener stopped
                // Closing without reading or writing resets the connection:
                // the client's pending request fails immediately.
                client.Dispose();
            }
        }

        public void Dispose()
        {
            try { _listener.Stop(); } catch { /* best effort */ }
            try { _acceptLoop.Wait(TimeSpan.FromSeconds(2)); } catch { /* best effort */ }
        }
    }
}
