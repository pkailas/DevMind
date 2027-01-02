// File: TestInfra.cs  v1.1
// Copyright (c) iOnline Consulting LLC. All rights reserved.
//
// Shared test infrastructure for LlmClient-facing tests:
//   * FakeSseServer — raw-TcpListener HTTP server that records chat POST bodies and
//     replies with a minimal SSE stream (no Windows URL-ACL needed).
//   * FakeLlmOptions — ILlmOptions with manual context size (no probes) and all
//     compaction machinery idle.
//   * PdfTestFiles — runtime-generated minimal PDFs with correct xref tables.

using System.Net;
using System.Net.Sockets;
using System.Text;

namespace DevMind.Core.Tests
{
    /// <summary>
    /// Minimal single-threaded HTTP server over TcpListener: accepts sequential
    /// requests, records each chat POST body, and replies with a fixed SSE stream
    /// (one content delta + [DONE]). GET probes get an empty JSON list and are not
    /// recorded. TcpListener binds an ephemeral loopback port, so no admin rights
    /// or URL ACLs are needed.
    /// </summary>
    internal sealed class FakeSseServer : IDisposable
    {
        private readonly TcpListener _listener;
        private readonly CancellationTokenSource _cts = new();
        private readonly Task _acceptLoop;

        public List<string> RequestBodies { get; } = new();

        /// <summary>
        /// Raw header lines of every recorded POST, parallel to <see cref="RequestBodies"/>
        /// (chat bodies and embedding bodies, in request order; GET probes are not recorded).
        /// Line 0 is the request line, the rest are "Name: value". Read it through
        /// <see cref="HeaderValue"/>.
        /// </summary>
        public List<string[]> RequestHeaders { get; } = new();

        /// <summary>
        /// The value of one header on a recorded POST, or null when the request did not carry
        /// it — the shape job-id-header assertions need.
        /// </summary>
        public string? HeaderValue(int requestIndex, string name)
        {
            string[] lines;
            lock (RequestHeaders)
            {
                if (requestIndex < 0 || requestIndex >= RequestHeaders.Count) return null;
                lines = RequestHeaders[requestIndex];
            }
            foreach (string line in lines)
            {
                int colon = line.IndexOf(':');
                if (colon <= 0) continue;
                if (string.Equals(line.Substring(0, colon).Trim(), name, StringComparison.OrdinalIgnoreCase))
                    return line.Substring(colon + 1).Trim();
            }
            return null;
        }

        /// <summary>Bodies of POSTs to /embeddings (kept separate from chat bodies).</summary>
        public List<string> EmbeddingRequestBodies { get; } = new();

        public string BaseUrl { get; }

        /// <summary>Text streamed back for every chat POST (default "ok").</summary>
        public string ResponseText { get; set; } = "ok";

        /// <summary>
        /// Scripted per-request SSE payloads for multi-iteration agentic tests: each chat
        /// POST consumes the next entry (build with <see cref="BuildTextSse"/> /
        /// <see cref="BuildToolCallSse"/>). When exhausted, falls back to
        /// <see cref="ResponseText"/> — or repeats the last entry when
        /// <see cref="RepeatLastWhenExhausted"/> is set (for depth-cap loops).
        /// </summary>
        public List<string> SseQueue { get; } = new();

        /// <summary>
        /// Scripted replies to GET probes, keyed by exact request path ("/props", "/v1/models").
        /// Set before the client is configured. Unscripted GETs get <c>{"data":[]}</c>.
        /// </summary>
        public Dictionary<string, (int Status, string Body)> GetResponses { get; } = new();

        /// <summary>Paths of every GET received, in order (lock it to read while the server runs).</summary>
        public List<string> GetPaths { get; } = new();
        public bool RepeatLastWhenExhausted { get; set; }
        private int _sseIndex;

        /// <summary>
        /// Scripted HTTP failures for chat POSTs, consumed in order and independently of
        /// <see cref="SseQueue"/>: an entry with a non-200 status is answered with that status
        /// and body and does NOT consume an SSE entry, so a test scripts "400 then 200" as one
        /// StatusQueue entry plus the normal SSE reply. An entry of 200 (or an exhausted
        /// queue) falls through to the existing behaviour untouched.
        /// </summary>
        public List<(int Status, string Body)> StatusQueue { get; } = new();
        private int _statusIndex;

        /// <summary>
        /// Maximum chat POSTs to answer normally; 0 means unlimited. Past the cap every chat
        /// POST is answered with a 500 carrying <see cref="CapExceededBody"/>. A retry loop
        /// that has lost its bound then dies on the next request instead of hanging the test
        /// run, and the assertion that fails is the one about POST counts.
        /// </summary>
        public int MaxChatPosts { get; set; }

        /// <summary>Body returned once <see cref="MaxChatPosts"/> is exceeded.</summary>
        public const string CapExceededBody =
            "{\"error\":{\"type\":\"fake_server_cap\",\"message\":\"FakeSseServer: chat POST cap exceeded\"}}";

        /// <summary>Number of chat POSTs received, including ones answered with a failure.</summary>
        public int ChatPostCount { get { lock (RequestBodies) return RequestBodies.Count; } }

        /// <summary>
        /// Test hook (H-85): when set, it is awaited after a chat POST's body is read and
        /// before the SSE payload is written, so a test can cancel or steer the job while
        /// its reply is still "streaming". Null = answer immediately, as before.
        /// </summary>
        public Func<Task>? BeforeChatResponse { get; set; }

        /// <summary>
        /// Test hook (H-85): when set, it is awaited after a GET probe's path is recorded
        /// and before the probe is answered, so a test can steer the job while its send
        /// is still in a context-detection probe. Null = answer immediately.
        /// </summary>
        public Func<Task>? BeforeGetResponse { get; set; }

        /// <summary>
        /// H-87: answer every request as HTTP/1.0 with no Connection header and
        /// close the socket (Basalt's shape). SocketsHttpHandler must not reuse
        /// such a connection; the K1 test asserts no request ever goes out on a
        /// second use of one.
        /// </summary>
        public bool Http10CloseWithoutHeader { get; set; }

        /// <summary>
        /// H-87: number of accepted TCP connections (one accept per request in
        /// this server, which closes after each answer). Read under lock.
        /// </summary>
        public int AcceptCount { get { lock (RequestBodies) return _acceptCount; } }
        private int _acceptCount;

        /// <summary>
        /// H-87 (K1): answer HTTP/1.1 with a Content-Length and NO
        /// <c>Connection: close</c>, and keep serving requests on the SAME
        /// TcpClient. A client that reuses connections (a pooled
        /// SocketsHttpHandler) therefore sends its second request on the
        /// first connection — the shape under which a stale-pool bug is
        /// observable. With <see cref="KeepAlive"/> off (the default) each
        /// answer closes the socket, as before.
        /// </summary>
        public bool KeepAlive { get; set; }

        /// <summary>
        /// H-87: when set, the next chat POST holds its response headers for
        /// this long (then answers normally). Used to trip the client's own
        /// HttpClient header timeout, with no real wait beyond the delay
        /// the test chooses (sub-second). One-shot.
        /// </summary>
        public TimeSpan? DelayNextChatHeaders { get; set; }

        /// <summary>
        /// H-87: when set, the next chat POST writes only its first SSE chunk
        /// (or, for a failure status, nothing) and then closes the socket
        /// without the rest of the body — the client sees the stream die
        /// mid-reply (Content-Length larger than what arrived). One-shot.
        /// </summary>
        public bool DropNextChatResponse { get; set; }

        /// <summary>
        /// H-87: when set, the next chat POST is accepted and read, then the
        /// socket is closed with NO response at all — the client sees a
        /// transport failure before any headers. One-shot.
        /// </summary>
        public bool DropNextChatConnection { get; set; }

        /// <summary>
        /// Test hook (H-85): when set, it is awaited after the first SSE chunk of a chat
        /// reply has been written and before the rest, so a test can steer or cancel the
        /// job mid-stream, after some chunks have arrived. Null = write the whole payload
        /// at once, as before.
        /// </summary>
        public Func<Task>? AfterFirstChunk { get; set; }

        /// <summary>
        /// The first non-client-gone exception thrown inside the accept loop, or null.
        /// Client-gone failures (IOException, SocketException, ObjectDisposedException)
        /// are expected when a reply is cut and are swallowed; anything else — a hook
        /// assertion, a real server error — is recorded here and rethrown from
        /// <see cref="Dispose"/> so the test fails instead of hanging or passing silently.
        /// </summary>
        public Exception? AcceptLoopError { get; private set; }

        /// <summary>
        /// The overflow rejection llama.cpp b10499 returns, with the counts a test chooses.
        /// Field order and wording copied from a live capture.
        /// </summary>
        public static string BuildOverflowBody(int promptTokens, int contextSize) =>
            "{\"error\":{\"code\":400," +
            "\"message\":\"request (" + promptTokens + " tokens) exceeds the available context size (" +
            contextSize + " tokens), try increasing it\"," +
            "\"type\":\"exceed_context_size_error\"," +
            "\"n_prompt_tokens\":" + promptTokens + "," +
            "\"n_ctx\":" + contextSize + "}}";

        /// <summary>Reason phrase for the statuses these tests script.</summary>
        private static string ReasonPhrase(int status) => status switch
        {
            200 => "OK",
            400 => "Bad Request",
            404 => "Not Found",
            413 => "Payload Too Large",
            429 => "Too Many Requests",
            500 => "Internal Server Error",
            502 => "Bad Gateway",
            503 => "Service Unavailable",
            504 => "Gateway Timeout",
            _   => "Error",
        };

        /// <summary>
        /// The scripted failure for this chat POST, or null to answer normally.
        /// </summary>
        private (int Status, string Body)? NextChatFailure()
        {
            lock (StatusQueue)
            {
                if (_statusIndex < StatusQueue.Count)
                {
                    var entry = StatusQueue[_statusIndex++];
                    if (entry.Status != 200) return entry;
                }
            }
            return null;
        }

        /// <summary>
        /// SSE payload for a llama.cpp-style streamed response whose TERMINAL chunk carries
        /// the server timings block: prompt_n = freshly evaluated prompt tokens, cache_n =
        /// KV-cache-reused prompt tokens (their sum equals usage.prompt_tokens), predicted_n
        /// = generated tokens. This is what a real llama-server emits on the final chunk, and
        /// what LlmClient.ParseTimings folds into the per-request usage record.
        /// </summary>
        public static string BuildTimedToolCallSse(string toolName, string argumentsJson,
            int promptN, int cacheN, int predictedN)
        {
            string escapedArgs = argumentsJson.Replace("\\", "\\\\").Replace("\"", "\\\"");
            return "data: {\"choices\":[{\"delta\":{\"tool_calls\":[{\"index\":0,\"id\":\"call_1\"," +
                   "\"type\":\"function\",\"function\":{\"name\":\"" + toolName + "\"," +
                   "\"arguments\":\"" + escapedArgs + "\"}}]}}]}\n\n" +
                   "data: {\"choices\":[{\"delta\":{},\"finish_reason\":\"tool_calls\"}]," +
                   "\"timings\":{\"prompt_n\":" + promptN +
                   ",\"cache_n\":" + cacheN +
                   ",\"predicted_n\":" + predictedN +
                   ",\"n_ctx\":32768}}\n\n" +
                   "data: [DONE]\n\n";
        }

        /// <summary>SSE payload for a plain streamed text response.</summary>
        public static string BuildTextSse(string text)
        {
            string escaped = text.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\n", "\\n");
            return "data: {\"choices\":[{\"delta\":{\"content\":\"" + escaped + "\"}}]}\n\n" +
                   "data: [DONE]\n\n";
        }

        /// <summary>SSE payload for a single native tool call (whole call in one delta,
        /// which LlmClient's incremental accumulator also accepts).</summary>
        public static string BuildToolCallSse(string toolName, string argumentsJson)
        {
            string escapedArgs = argumentsJson.Replace("\\", "\\\\").Replace("\"", "\\\"");
            return "data: {\"choices\":[{\"delta\":{\"tool_calls\":[{\"index\":0,\"id\":\"call_1\"," +
                   "\"type\":\"function\",\"function\":{\"name\":\"" + toolName + "\"," +
                   "\"arguments\":\"" + escapedArgs + "\"}}]}}]}\n\n" +
                   "data: {\"choices\":[{\"delta\":{},\"finish_reason\":\"tool_calls\"}]}\n\n" +
                   "data: [DONE]\n\n";
        }

        private string NextChatSse()
        {
            lock (SseQueue)
            {
                if (_sseIndex < SseQueue.Count)
                    return SseQueue[_sseIndex++];
                if (RepeatLastWhenExhausted && SseQueue.Count > 0)
                    return SseQueue[SseQueue.Count - 1];
            }
            return BuildTextSse(ResponseText);
        }

        public FakeSseServer()
        {
            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start();
            int port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            BaseUrl = $"http://127.0.0.1:{port}/v1";
            _acceptLoop = Task.Run(AcceptLoopAsync);
        }

        private async Task AcceptLoopAsync()
        {
            while (!_cts.IsCancellationRequested)
            {
                TcpClient tcp;
                try
                {
                    tcp = await _listener.AcceptTcpClientAsync(_cts.Token);
                    lock (RequestBodies) _acceptCount++;
                }
                catch (OperationCanceledException) { return; }
                catch (SocketException) { return; }

                try
                {
                using (tcp)
                using (var stream = tcp.GetStream())
                {
                // H-87 (K1): with KeepAlive, serve requests in a loop on this
                // one connection; otherwise one request then close, as before.
                while (true)
                {
                    var request = await ReadRequestAsync(stream);
                    if (request == null) break;
                    var (method, path, body, requestHeaders) = request.Value;

                    bool isEmbedding = method == "POST" && path.Contains("/embeddings");
                    // Record only the chat POSTs under test — the client also sends
                    // health/models GET probes, which must not pollute assertions.
                    bool isChatPost = method == "POST" && !isEmbedding && body.Length > 0;
                    if (isChatPost)
                    {
                        lock (RequestBodies) RequestBodies.Add(body);
                        lock (RequestHeaders) RequestHeaders.Add(requestHeaders);
                    }
                    if (isEmbedding)
                    {
                        lock (EmbeddingRequestBodies) EmbeddingRequestBodies.Add(body);
                        lock (RequestHeaders) RequestHeaders.Add(requestHeaders);
                    }

                    if (isChatPost && BeforeChatResponse != null)
                        await BeforeChatResponse().ConfigureAwait(false);

                    // H-87: accept-and-close with no response at all.
                    if (isChatPost && DropNextChatConnection)
                    {
                        DropNextChatConnection = false;
                        break; // breaks the keep-alive loop — using(tcp) disposes
                    }

                    byte[] payload;
                    string contentType;
                    int status = 200;
                    string reason = "OK";
                    if (isEmbedding)
                    {
                        payload = Encoding.UTF8.GetBytes(BuildEmbeddingResponse(body));
                        contentType = "application/json";
                    }
                    else if (isChatPost)
                    {
                        // Cap first: once a test's bound is blown, nothing scripted is
                        // meaningful any more and the point is to stop, not to keep playing.
                        // A scripted failure does NOT consume an SseQueue entry, so a test
                        // scripts "400 then 200" as one StatusQueue entry plus the normal reply.
                        var failure = (MaxChatPosts > 0 && ChatPostCount > MaxChatPosts)
                            ? (Status: 500, Body: CapExceededBody)
                            : NextChatFailure();

                        status = failure?.Status ?? 200;
                        reason = ReasonPhrase(status);
                        payload = Encoding.UTF8.GetBytes(failure != null ? failure.Value.Body ?? string.Empty : NextChatSse());
                        contentType = failure != null ? "application/json" : "text/event-stream";
                    }
                    else
                    {
                        if (method == "GET")
                        {
                            lock (GetPaths) GetPaths.Add(path);
                            if (BeforeGetResponse != null)
                                await BeforeGetResponse().ConfigureAwait(false);
                        }
                        string json = "{\"data\":[]}";
                        if (method == "GET" && GetResponses.TryGetValue(path, out var scripted))
                        {
                            status = scripted.Status;
                            reason = ReasonPhrase(status);
                            json = scripted.Body;
                        }
                        payload = Encoding.UTF8.GetBytes(json);
                        contentType = "application/json";
                    }
                    string headers = Http10CloseWithoutHeader
                        ? $"HTTP/1.0 {status} {reason}\r\n" +
                          $"Content-Type: {contentType}\r\n" +
                          $"Content-Length: {payload.Length}\r\n\r\n"
                        : KeepAlive
                            // H-87 (K1): HTTP/1.1, Content-Length, no Connection
                            // header at all — the socket stays open for the
                            // next request on this connection.
                            ? $"HTTP/1.1 {status} {reason}\r\n" +
                              $"Content-Type: {contentType}\r\n" +
                              $"Content-Length: {payload.Length}\r\n\r\n"
                            : $"HTTP/1.1 {status} {reason}\r\n" +
                              $"Content-Type: {contentType}\r\n" +
                              $"Content-Length: {payload.Length}\r\n" +
                              "Connection: close\r\n\r\n";
                    bool heldHeaders = false;
                    if (isChatPost && DelayNextChatHeaders.HasValue)
                    {
                        TimeSpan delay = DelayNextChatHeaders.Value;
                        DelayNextChatHeaders = null;
                        heldHeaders = true;
                        await Task.Delay(delay).ConfigureAwait(false);
                    }
                    await stream.WriteAsync(Encoding.ASCII.GetBytes(headers));
                    // H-87: die mid-reply — write only the first chunk line, then
                    // dispose with the rest of the body unsent (Content-Length
                    // still promises the whole payload).
                    if (isChatPost && DropNextChatResponse)
                    {
                        DropNextChatResponse = false;
                        int firstNewline = Array.IndexOf(payload, (byte)'\n');
                        if (firstNewline > 0)
                        {
                            await stream.WriteAsync(payload.AsMemory(0, firstNewline + 1));
                            await stream.FlushAsync();
                        }
                        // The socket dies with the body unsent — never a
                        // keep-alive connection, whatever KeepAlive says.
                        break;
                    }

                    if (isChatPost && AfterFirstChunk != null)
                    {
                        // Split the SSE payload at its first chunk boundary and hold the
                        // rest: the client sees some chunks, the test steers or cancels,
                        // then the remainder is written (to a client that may be gone).
                        int split = Array.IndexOf(payload, (byte)'\n');
                        if (split >= 0 && payload.Length > split + 1)
                            split = Array.IndexOf(payload, (byte)'\n', split + 1);
                        if (split > 0)
                        {
                            await stream.WriteAsync(payload.AsMemory(0, split + 1));
                            await stream.FlushAsync();
                            await AfterFirstChunk().ConfigureAwait(false);
                            await stream.WriteAsync(payload.AsMemory(split + 1));
                            await stream.FlushAsync();
                        }
                        else
                        {
                            await stream.WriteAsync(payload);
                            await stream.FlushAsync();
                        }
                    }
                    else
                    {
                        await stream.WriteAsync(payload);
                        await stream.FlushAsync();
                    }
                    // A socket whose headers were held was abandoned by the
                    // client (its own timeout) — never reuse it for the retry.
                    if (!KeepAlive || heldHeaders) break;
                }
                }
                }
                catch (IOException) { /* client gone (H-85 cut) — keep accepting */ }
                catch (SocketException) { /* client gone — keep accepting */ }
                catch (ObjectDisposedException) { /* connection torn down — keep accepting */ }
                catch (Exception ex)
                {
                    // Not a dead connection: a hook assertion or a real server error.
                    // Record it so the test fails; do not end the accept loop over one
                    // connection (the next request still needs an answer).
                    if (AcceptLoopError == null) AcceptLoopError = ex;
                }
            }
        }

        /// <summary>
        /// Deterministic text-dependent pseudo-embedding (4096 dims, from the SHA-256 of
        /// the request body): identical inputs embed identically (cosine distance 0),
        /// different inputs differ — enough for retrieval-ranking assertions without a
        /// real embedding model.
        /// </summary>
        private static string BuildEmbeddingResponse(string requestBody)
        {
            byte[] hash = System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(requestBody));
            var sb = new StringBuilder("{\"data\":[{\"embedding\":[");
            for (int i = 0; i < 4096; i++)
            {
                if (i > 0) sb.Append(',');
                // Map hash bytes cyclically into [-0.5, 0.5).
                sb.Append(((hash[i % hash.Length] + i) % 256 / 256.0 - 0.5)
                    .ToString("G6", System.Globalization.CultureInfo.InvariantCulture));
            }
            sb.Append("]}]}");
            return sb.ToString();
        }

        private static async Task<(string method, string path, string body, string[] headers)?> ReadRequestAsync(NetworkStream stream)
        {
            // Read until end of headers.
            var headerBuf = new MemoryStream();
            var one = new byte[1];
            while (true)
            {
                int n = await stream.ReadAsync(one.AsMemory(0, 1));
                if (n == 0) return null; // connection closed (e.g. probe)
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
            string[] requestLine = headerLines[0].Split(' '); // "POST /v1/chat/completions HTTP/1.1"
            string method = requestLine[0];
            string path = requestLine.Length > 1 ? requestLine[1] : "";
            int contentLength = 0;
            foreach (string line in headerLines)
            {
                if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
                    contentLength = int.Parse(line.Substring(15).Trim());
            }
            if (contentLength == 0) return (method, path, string.Empty, headerLines);

            var bodyBytes = new byte[contentLength];
            int read = 0;
            while (read < contentLength)
            {
                int n = await stream.ReadAsync(bodyBytes.AsMemory(read, contentLength - read));
                if (n == 0) break;
                read += n;
            }
            return (method, path, Encoding.UTF8.GetString(bodyBytes, 0, read), headerLines);
        }

        public void Dispose()
        {
            _cts.Cancel();
            _listener.Stop();
            try { _acceptLoop.Wait(2000); } catch { /* accept loop teardown races are fine */ }
            _cts.Dispose();
            if (AcceptLoopError != null)
                throw new InvalidOperationException("FakeSseServer accept loop failed", AcceptLoopError);
        }
    }

    /// <summary>Minimal ILlmOptions: manual context size (no probes), all compaction
    /// machinery effectively idle so history stays exactly what the test appends.</summary>
    internal sealed class FakeLlmOptions : ILlmOptions
    {
        public string SystemPrompt => "You are a test assistant.";
        public string ModelName => "test-model";
        public int RequestTimeoutMinutes => 1;
        public int FirstTokenTimeoutMinutes => 1;
        public bool ShowDebugOutput => false;
        public bool ShowContextBudget => false;
        public bool ShowLlmThinking => false;
        public ContextEvictionMode ContextEviction => ContextEvictionMode.Off;
        public int ManualContextSize => 32768;
        public LlmServerType ServerType => LlmServerType.LlamaServer;
        public string CustomContextEndpoint => null!; // Core is nullable-oblivious; null means "no custom endpoint"
        public int MicroCompactThreshold => 99;
        // Settable (the rest are fixed) so ingest tests can drive the threshold to the
        // out-of-range values a devmind.json can actually configure.
        public int NearlineIngestThresholdChars { get; set; } = 8_000;
        public bool MicroCompactSummarize => false;
        public bool MicroCompactBrainwash => false;
        public bool AlwaysConfirmPatch => false;
        // Settable so a loop-level test can reach the Manual approval dialog.
        public ApprovalMode ApprovalMode { get; set; } = ApprovalMode.Auto;
        public int AgenticLoopMaxDepth => 25;
        public int AgenticContextLimitPercent => 0;
    }

    /// <summary>Runtime-generated minimal PDFs (no binary fixtures).</summary>
    internal static class PdfTestFiles
    {
        /// <summary>
        /// Writes a minimal PDF (1..N identical pages) with a correct xref table. Object
        /// byte offsets are computed while assembling so the file is strictly valid.
        /// </summary>
        public static string WriteTempPdf(int widthPts, int heightPts, int pages = 1)
        {
            var kids = new StringBuilder();
            for (int i = 0; i < pages; i++)
                kids.Append($"{3 + i} 0 R ");

            var objects = new List<string>
            {
                "1 0 obj\n<</Type/Catalog/Pages 2 0 R>>\nendobj\n",
                $"2 0 obj\n<</Type/Pages/Kids[{kids.ToString().TrimEnd()}]/Count {pages}>>\nendobj\n",
            };
            for (int i = 0; i < pages; i++)
                objects.Add($"{3 + i} 0 obj\n<</Type/Page/Parent 2 0 R/MediaBox[0 0 {widthPts} {heightPts}]>>\nendobj\n");

            return WriteObjects(objects);
        }

        /// <summary>
        /// Writes a US Letter PDF whose pages carry real text: one page per entry, each line
        /// (split on <c>\n</c>) shown with Helvetica (a standard-14 font, so nothing is embedded).
        /// A null entry is a page with no content stream at all — no text layer, like a scan.
        /// ASCII text only; <c>( ) \</c> are escaped.
        /// </summary>
        public static string WriteTempTextPdf(params string?[] pageTexts)
        {
            int pages = pageTexts.Length;
            var kids = new StringBuilder();
            for (int i = 0; i < pages; i++)
                kids.Append($"{4 + 2 * i} 0 R ");

            var objects = new List<string>
            {
                "1 0 obj\n<</Type/Catalog/Pages 2 0 R>>\nendobj\n",
                $"2 0 obj\n<</Type/Pages/Kids[{kids.ToString().TrimEnd()}]/Count {pages}>>\nendobj\n",
                "3 0 obj\n<</Type/Font/Subtype/Type1/BaseFont/Helvetica>>\nendobj\n",
            };
            for (int i = 0; i < pages; i++)
            {
                int pageObj = 4 + 2 * i, contentObj = 5 + 2 * i;
                string? text = pageTexts[i];
                if (text == null)
                {
                    objects.Add($"{pageObj} 0 obj\n<</Type/Page/Parent 2 0 R/MediaBox[0 0 612 792]>>\nendobj\n");
                    // Keep object numbering dense: an unused dictionary in the content slot.
                    objects.Add($"{contentObj} 0 obj\n<<>>\nendobj\n");
                    continue;
                }
                // Lines shrink to fit the page height, so long test pages stay on the page.
                string[] lines = text.Split('\n');
                double leading = Math.Min(12.0, 720.0 / lines.Length);
                string fmt(double v) => v.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture);
                var stream = new StringBuilder($"BT /F1 {fmt(leading * 0.8)} Tf {fmt(leading)} TL 36 756 Td");
                foreach (string line in lines)
                    stream.Append(" (").Append(line.Replace("\\", "\\\\").Replace("(", "\\(").Replace(")", "\\)")).Append(") Tj T*");
                stream.Append(" ET");
                string s = stream.ToString();
                objects.Add($"{pageObj} 0 obj\n<</Type/Page/Parent 2 0 R/MediaBox[0 0 612 792]/Resources<</Font<</F1 3 0 R>>>>/Contents {contentObj} 0 R>>\nendobj\n");
                objects.Add($"{contentObj} 0 obj\n<</Length {Encoding.ASCII.GetByteCount(s)}>>\nstream\n{s}\nendstream\nendobj\n");
            }
            return WriteObjects(objects);
        }

        /// <summary>Assembles numbered objects (1..N, in order) into a PDF with a correct xref
        /// table and writes it to a temp file.</summary>
        private static string WriteObjects(List<string> objects)
        {
            var sb = new StringBuilder();
            sb.Append("%PDF-1.4\n");
            var offsets = new long[objects.Count];
            for (int i = 0; i < objects.Count; i++)
            {
                offsets[i] = Encoding.ASCII.GetByteCount(sb.ToString());
                sb.Append(objects[i]);
            }

            long xrefOffset = Encoding.ASCII.GetByteCount(sb.ToString());
            sb.Append($"xref\n0 {objects.Count + 1}\n0000000000 65535 f \n");
            foreach (long off in offsets)
                sb.Append($"{off:D10} 00000 n \n");
            sb.Append($"trailer\n<</Size {objects.Count + 1}/Root 1 0 R>>\nstartxref\n{xrefOffset}\n%%EOF");

            string path = Path.Combine(Path.GetTempPath(), $"devmind_test_{Guid.NewGuid():N}.pdf");
            File.WriteAllBytes(path, Encoding.ASCII.GetBytes(sb.ToString()));
            return path;
        }
    }
}
