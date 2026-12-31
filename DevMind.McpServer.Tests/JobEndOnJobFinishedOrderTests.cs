// File: JobEndOnJobFinishedOrderTests.cs  v1.0
// Copyright (c) iOnline Consulting LLC. All rights reserved.
//
// The inner finally of RunJobAsync must run _onJobFinished (the MCP file
// cache invalidation) BEFORE ShutdownLanguageServers: stopping a language
// server can take seconds, and the cache invalidation must not be late by
// that time. The test runs a real job whose stub LLM calls get_diagnostics
// (starting a fake language server), and records — inside onJobFinished —
// whether that server process was still alive. Alive at that moment proves
// the shutdown had not run yet.

using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Xunit;

namespace DevMind.McpServer.Tests
{
    public sealed class JobEndOnJobFinishedOrderTests : IDisposable
    {
        private readonly string _dir;
        private readonly string? _priorEndpoint;
        private readonly string? _priorServerType;
        private readonly string? _priorLspEnabled;
        private readonly string? _priorLspServer;
        private readonly string? _priorLspServerPath;

        public JobEndOnJobFinishedOrderTests()
        {
            _dir = Path.Combine(Path.GetTempPath(), $"devmind_joborder_{Guid.NewGuid():N}");
            Directory.CreateDirectory(_dir);
            File.WriteAllText(Path.Combine(_dir, "Dummy.cs"), "class Dummy { }");
            _priorEndpoint = Environment.GetEnvironmentVariable("DEVMIND_ENDPOINT");
            _priorServerType = Environment.GetEnvironmentVariable("DEVMIND_SERVER_TYPE");
            _priorLspEnabled = Environment.GetEnvironmentVariable("DEVMIND_LSP_ENABLED");
            _priorLspServer = Environment.GetEnvironmentVariable("DEVMIND_LSP_SERVER");
            _priorLspServerPath = Environment.GetEnvironmentVariable("DEVMIND_LSP_SERVER_PATH");
            Environment.SetEnvironmentVariable("DEVMIND_SERVER_TYPE", "llama");
            Environment.SetEnvironmentVariable("DEVMIND_LSP_ENABLED", "true");
            Environment.SetEnvironmentVariable("DEVMIND_LSP_SERVER", "csharp-ls");
        }

        public void Dispose()
        {
            Restore("DEVMIND_ENDPOINT", _priorEndpoint);
            Restore("DEVMIND_SERVER_TYPE", _priorServerType);
            Restore("DEVMIND_LSP_ENABLED", _priorLspEnabled);
            Restore("DEVMIND_LSP_SERVER", _priorLspServer);
            Restore("DEVMIND_LSP_SERVER_PATH", _priorLspServerPath);
            Environment.SetEnvironmentVariable("FAKE_LSP_MODE", null);
            Environment.SetEnvironmentVariable("FAKE_LSP_SHUTDOWN", null);
            Environment.SetEnvironmentVariable("FAKE_LSP_PID_FILE", null);
            Environment.SetEnvironmentVariable("FAKE_LSP_EXIT_FILE", null);
            Environment.SetEnvironmentVariable("FAKE_LSP_LOG_FILE", null);
            try { Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
        }

        private static void Restore(string key, string? value)
        {
            if (value == null) Environment.SetEnvironmentVariable(key, null);
            else Environment.SetEnvironmentVariable(key, value);
        }

        private static async Task WaitForTerminal(AgentJob job, int timeoutMs = 60000)
        {
            var sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < timeoutMs
                   && job.State is AgentJobState.Queued or AgentJobState.Running)
                await Task.Delay(20);
            Assert.False(job.State is AgentJobState.Queued or AgentJobState.Running,
                $"job {job.Id} never reached a terminal state within {timeoutMs}ms");
        }

        [Fact]
        public async Task OnJobFinished_Runs_BeforeLanguageServerShutdown()
        {
            using var fake = new DevMind.Core.Tests.FakeLspServer.FakeLspExecutable();
            Environment.SetEnvironmentVariable("DEVMIND_LSP_SERVER_PATH", fake.ExePath);

            bool? aliveAtOnJobFinished = null;
            using var server = new GetDiagnosticsThenDoneLlmServer(Path.Combine(_dir, "Dummy.cs"));
            Environment.SetEnvironmentVariable("DEVMIND_ENDPOINT", server.BaseUrl);

            using var mgr = new AgentJobManager(onJobFinished: () =>
            {
                // Read the pid the fake server wrote; if the shutdown had
                // already run, this process is gone.
                int pid = fake.Pid;
                aliveAtOnJobFinished = pid > 0 && fake.ProcessAlive(pid);
            });

            var job = mgr.Start("p", _dir, 5, 30,
                allowCommit: false, verifyBuild: false, verifyTests: false, runTestBaseline: false);
            await WaitForTerminal(job);
            Assert.Equal(AgentJobState.Done, job.State);

            // The job really started the server (get_diagnostics ran) — otherwise
            // the assertion below would pass vacuously.
            Assert.Contains("initialize", fake.Log());

            Assert.True(aliveAtOnJobFinished == true,
                "_onJobFinished ran after the language-server shutdown (server already dead at that moment)");
        }
    }

    /// <summary>Stub LLM server: POST #1 answers with a get_diagnostics tool
    /// call (starts the fake language server), every later POST answers with
    /// task_done. Same SSE/Content-Length mechanics as the other stub servers
    /// in this assembly.</summary>
    internal sealed class GetDiagnosticsThenDoneLlmServer : IDisposable
    {
        private readonly TcpListener _listener;
        private readonly CancellationTokenSource _cts = new();
        private readonly string _filePath;
        private int _postCount;

        public string BaseUrl { get; }

        public GetDiagnosticsThenDoneLlmServer(string filePath)
        {
            _filePath = filePath;
            var port = GetFreePort();
            BaseUrl = $"http://127.0.0.1:{port}/v1";
            _listener = new TcpListener(IPAddress.Loopback, port);
            _listener.Start();
            _ = Task.Run(LoopAsync);
        }

        private static int GetFreePort()
        {
            var l = new TcpListener(IPAddress.Loopback, 0);
            l.Start();
            int port = ((IPEndPoint)l.LocalEndpoint).Port;
            l.Stop();
            return port;
        }

        private static string ToolCallSse(string name, string argsJson, string id)
        {
            string delta = JsonSerializer.Serialize(new
            {
                choices = new[]
                {
                    new
                    {
                        delta = new
                        {
                            tool_calls = new[]
                            {
                                new { index = 0, id, type = "function", function = new { name, arguments = argsJson } }
                            }
                        }
                    }
                }
            });
            return $"data: {delta}\n\ndata: [DONE]\n\n";
        }

        private async Task LoopAsync()
        {
            while (!_cts.IsCancellationRequested)
            {
                TcpClient tcp;
                try { tcp = await _listener.AcceptTcpClientAsync(_cts.Token); }
                catch (OperationCanceledException) { return; }
                catch (SocketException) { return; }

                using (tcp)
                using (var stream = tcp.GetStream())
                {
                    var request = await ReadRequestAsync(stream);
                    if (request == null) continue;
                    var (method, _, body) = request.Value;

                    byte[] payload;
                    string contentType;
                    if (method == "POST" && !string.IsNullOrEmpty(body))
                    {
                        int post = Interlocked.Increment(ref _postCount);
                        string sse = post == 1
                            ? ToolCallSse("get_diagnostics",
                                JsonSerializer.Serialize(new { filename = _filePath }),
                                "call_1")
                            : ToolCallSse("task_done",
                                JsonSerializer.Serialize(new { summary = "done" }),
                                $"call_{post}");
                        payload = Encoding.UTF8.GetBytes(sse);
                        contentType = "text/event-stream";
                    }
                    else
                    {
                        payload = Encoding.UTF8.GetBytes("{}");
                        contentType = "application/json";
                    }

                    string headers =
                        "HTTP/1.1 200 OK\r\n" +
                        $"Content-Type: {contentType}\r\n" +
                        $"Content-Length: {payload.Length}\r\n" +
                        "Connection: close\r\n\r\n";
                    await stream.WriteAsync(Encoding.ASCII.GetBytes(headers));
                    await stream.WriteAsync(payload);
                    await stream.FlushAsync();
                }
            }
        }

        private static async Task<(string method, string path, string body)?> ReadRequestAsync(Stream stream)
        {
            var headerBuf = new MemoryStream();
            var one = new byte[1];
            while (true)
            {
                int n = await stream.ReadAsync(one.AsMemory(0, 1));
                if (n == 0) return null;
                headerBuf.WriteByte(one[0]);
                if (headerBuf.Length >= 4)
                {
                    var b = headerBuf.GetBuffer();
                    long len = headerBuf.Length;
                    if (b[len - 4] == '\r' && b[len - 3] == '\n' && b[len - 2] == '\r' && b[len - 1] == '\n')
                        break;
                }
            }

            string headerText = Encoding.ASCII.GetString(headerBuf.ToArray());
            string[] headerLines = headerText.Split("\r\n");
            string[] requestLine = headerLines[0].Split(' ');
            string method = requestLine[0];
            string path = requestLine.Length > 1 ? requestLine[1] : "";
            int contentLength = 0;
            foreach (string line in headerLines)
            {
                if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
                    contentLength = int.Parse(line.Substring(15).Trim());
            }

            string body = string.Empty;
            if (contentLength > 0)
            {
                var bodyBuf = new byte[contentLength];
                int offset = 0;
                while (offset < contentLength)
                {
                    int read = await stream.ReadAsync(bodyBuf.AsMemory(offset, contentLength - offset));
                    if (read == 0) break;
                    offset += read;
                }
                body = Encoding.UTF8.GetString(bodyBuf, 0, offset);
            }

            return (method, path, body);
        }

        public void Dispose()
        {
            _cts.Cancel();
            try { _listener.Stop(); } catch { /* best effort */ }
        }
    }
}
