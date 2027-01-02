// File: H87RequestRetryTests.cs  v1.0
// Copyright (c) iOnline Consulting LLC. All rights reserved.
//
// H-87, client side: the proven pooled-connection cause (K1) and the
// pre-output retry safety net (K2-K4, K7), plus the mid-reply loss
// detection (K5). Real LlmClient over a real HttpClient against scripted
// local servers; retry waits are injected, so no test sleeps.

using System.Threading;
using Newtonsoft.Json.Linq;
using Xunit;

namespace DevMind.Core.Tests
{
    public sealed class H87RequestRetryTests
    {
        private static LlmClient NewClient(FakeSseServer server)
        {
            var client = new LlmClient(new FakeLlmOptions());
            string? prior = Environment.GetEnvironmentVariable("DEVMIND_SERVER_TYPE");
            Environment.SetEnvironmentVariable("DEVMIND_SERVER_TYPE", "llama");
            try { client.Configure(server.BaseUrl, apiKey: null!); }
            finally { Environment.SetEnvironmentVariable("DEVMIND_SERVER_TYPE", prior); }
            client.RetryWaitAsync = (delay, token) => Task.CompletedTask;
            return client;
        }

        private sealed class Capture
        {
            public readonly List<string> Tokens = new();
            public readonly List<string> RetryNotices = new();
            public Exception? Error;
            public bool Completed;
            public string Text => string.Concat(Tokens);
        }

        private static async Task<Capture> SendAsync(LlmClient client, string userMessage,
            string? imageBase64 = null)
        {
            var cap = new Capture();
            var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            client.RetryNotice = detail => cap.RetryNotices.Add(detail);

            await client.SendMessageAsync(
                userMessage,
                onToken: t => { lock (cap.Tokens) cap.Tokens.Add(t); },
                onComplete: () => { cap.Completed = true; done.TrySetResult(true); },
                onError: ex => { cap.Error = ex; done.TrySetResult(true); },
                combinedSystemPrompt: "You are a test assistant.",
                imageBase64: imageBase64);

            Assert.True(await Task.WhenAny(done.Task, Task.Delay(30_000)) == done.Task,
                "send timed out");
            return cap;
        }

        // ── K1: never reuse a connection ──────────────────────────────────────

        [Fact]
        public async Task Http10CloseWithoutHeader_NeverReusesAConnection()
        {
            using var server = new FakeSseServer { Http10CloseWithoutHeader = true };
            var client = NewClient(server);

            var first = await SendAsync(client, "first");
            Assert.Null(first.Error);
            Assert.True(first.Completed);

            var second = await SendAsync(client, "second");
            Assert.Null(second.Error);
            Assert.True(second.Completed);

            // Two sends, two fresh connections, no retry needed: the second
            // send must not have gone out on the first (closed) socket.
            Assert.Equal(2, server.RequestBodies.Count);
            Assert.Equal(2, server.AcceptCount);
            Assert.Empty(first.RetryNotices);
            Assert.Empty(second.RetryNotices);
        }

        // ── K2: pre-output retry ──────────────────────────────────────────────

        [Fact]
        public async Task GatewayStatus503_ThenSuccess_RetriesOnce()
        {
            using var server = new FakeSseServer { MaxChatPosts = 4 };
            server.StatusQueue.Add((503, "{\"error\":{\"message\":\"busy\"}}"));
            var client = NewClient(server);
            var waits = new List<TimeSpan>();
            client.RetryWaitAsync = (delay, token) => { waits.Add(delay); return Task.CompletedTask; };

            var cap = await SendAsync(client, "the user turn");

            Assert.Null(cap.Error);
            Assert.True(cap.Completed);
            Assert.Equal(2, server.RequestBodies.Count);
            Assert.Single(cap.RetryNotices);
            Assert.Contains("503", cap.RetryNotices[0], StringComparison.Ordinal);
            Assert.Single(waits);
            Assert.Equal(TimeSpan.FromSeconds(1), waits[0]);
        }

        [Fact]
        public async Task NoResponseAtAll_ThenSuccess_RetriesOnce()
        {
            using var server = new FakeSseServer { MaxChatPosts = 4 };
            server.DropNextChatConnection = true;
            var client = NewClient(server);

            var cap = await SendAsync(client, "the user turn");

            Assert.Null(cap.Error);
            Assert.True(cap.Completed);
            Assert.Equal(2, server.RequestBodies.Count);
            Assert.Single(cap.RetryNotices);
        }

        [Fact]
        public async Task RetriesUsedUp_FailWithTheServerStatus()
        {
            using var server = new FakeSseServer { MaxChatPosts = 6 };
            server.StatusQueue.Add((503, "{\"error\":{\"message\":\"busy\"}}"));
            server.StatusQueue.Add((503, "{\"error\":{\"message\":\"busy\"}}"));
            server.StatusQueue.Add((503, "{\"error\":{\"message\":\"busy\"}}"));
            var client = NewClient(server);
            var waits = new List<TimeSpan>();
            client.RetryWaitAsync = (delay, token) => { waits.Add(delay); return Task.CompletedTask; };

            var cap = await SendAsync(client, "the user turn");

            Assert.NotNull(cap.Error);
            Assert.False(cap.Completed);
            Assert.Equal(3, server.RequestBodies.Count);
            Assert.Equal(2, cap.RetryNotices.Count);
            Assert.Equal(2, waits.Count);
            Assert.Equal(TimeSpan.FromSeconds(1), waits[0]);
            Assert.Equal(TimeSpan.FromSeconds(3), waits[1]);
            Assert.Contains("503", cap.Error!.Message, StringComparison.Ordinal);
        }

        [Fact]
        public async Task RetriesUsedUpOnTransportFailure_IncludeTheInnermostError()
        {
            using var server = new FakeSseServer { MaxChatPosts = 6 };
            // DropNextChatConnection is one-shot and consumed on the next accept;
            // a hook re-arms it for every chat POST so all three attempts die.
            server.BeforeChatResponse = () => { server.DropNextChatConnection = true; return Task.CompletedTask; };
            var client = NewClient(server);

            var cap = await SendAsync(client, "the user turn");

            Assert.NotNull(cap.Error);
            Assert.Equal(3, server.RequestBodies.Count);
            Assert.Equal(2, cap.RetryNotices.Count);
            // K7: "An error occurred while sending the request" alone is useless —
            // the innermost socket error must be in the message.
            Assert.NotEqual("An error occurred while sending the request", cap.Error!.Message);
            Assert.Contains("attempts", cap.Error.Message, StringComparison.Ordinal);
            Assert.True(cap.Error.InnerException != null, "the wrapped transport error must be preserved");
            // The final error names the innermost failure, not just the wrapper.
            Exception root = cap.Error;
            while (root.InnerException != null) root = root.InnerException;
            Assert.Contains(root.Message, cap.Error.Message, StringComparison.Ordinal);
        }

        // ── K3: not retried ───────────────────────────────────────────────────

        [Fact]
        public async Task Status500_IsNotRetried()
        {
            using var server = new FakeSseServer { MaxChatPosts = 4 };
            server.StatusQueue.Add((500, "{\"error\":{\"message\":\"boom\"}}"));
            var client = NewClient(server);

            var cap = await SendAsync(client, "the user turn");

            Assert.NotNull(cap.Error);
            Assert.Single(server.RequestBodies);
            Assert.Empty(cap.RetryNotices);
            Assert.Contains("500", cap.Error!.Message, StringComparison.Ordinal);
        }

        [Fact]
        public async Task Status400NonOverflow_IsNotRetried()
        {
            using var server = new FakeSseServer { MaxChatPosts = 4 };
            server.StatusQueue.Add((400, "{\"error\":{\"message\":\"bad\"}}"));
            var client = NewClient(server);

            var cap = await SendAsync(client, "the user turn");

            Assert.NotNull(cap.Error);
            Assert.Single(server.RequestBodies);
            Assert.Empty(cap.RetryNotices);
        }

        // ── K2 + overflow in one send ─────────────────────────────────────────

        [Fact]
        public async Task GatewayThenOverflow_RecoversWithTheRetryCountSeparate()
        {
            using var server = new FakeSseServer { MaxChatPosts = 6 };
            server.StatusQueue.Add((503, "{\"error\":{\"message\":\"busy\"}}"));
            server.StatusQueue.Add((400, FakeSseServer.BuildOverflowBody(450_011, 262_144)));
            var client = NewClient(server);
            for (int i = 0; i < 6; i++)
                client.AddToolResultMessage($"call_{i}", $"tool result {i} " + new string((char)('a' + i), 20_000));

            var cap = await SendAsync(client, "the user turn");

            Assert.Null(cap.Error);
            Assert.True(cap.Completed);
            // 503 retry (post 2), overflow rejection (post 2), compacted retry (post 3).
            Assert.Equal(3, server.RequestBodies.Count);
            Assert.Single(cap.RetryNotices);
            Assert.True(server.RequestBodies[2].Length < server.RequestBodies[1].Length,
                "the overflow recovery must shrink the request");
        }

        // ── K5: lost mid-reply ────────────────────────────────────────────────

        [Fact]
        public async Task StreamEndingWithoutDoneOrFinishReason_IsLost()
        {
            using var server = new FakeSseServer();
            // All chunks delivered, then EOF — but no [DONE] and no finish_reason.
            server.SseQueue.Add(
                "data: {\"choices\":[{\"delta\":{\"content\":\"partial\"}}]}\n\n");
            var client = NewClient(server);

            var cap = await SendAsync(client, "the user turn");

            Assert.False(cap.Completed);
            Assert.IsType<ReplyLostException>(cap.Error);
            Assert.Contains("without [DONE] or a finish_reason", cap.Error!.Message, StringComparison.Ordinal);
            // Nothing stored: no assistant message from the partial reply.
            Assert.DoesNotContain(client.HistoryContentsForTest,
                c => c != null && c.Contains("partial", StringComparison.Ordinal));
            Assert.Null(client.LastToolCalls);
        }

        [Fact]
        public async Task SocketDyingMidText_IsLost()
        {
            using var server = new FakeSseServer();
            server.SseQueue.Add(FakeSseServer.BuildTextSse("hello there"));
            server.DropNextChatResponse = true;
            var client = NewClient(server);

            var cap = await SendAsync(client, "the user turn");

            Assert.False(cap.Completed);
            Assert.IsType<ReplyLostException>(cap.Error);
            Assert.DoesNotContain(client.HistoryContentsForTest,
                c => c != null && c.Contains("hello there", StringComparison.Ordinal));
        }

        [Fact]
        public async Task SocketDyingMidToolCallArguments_IsLost()
        {
            using var server = new FakeSseServer();
            server.SseQueue.Add(
                "data: {\"choices\":[{\"delta\":{\"tool_calls\":[{\"index\":0,\"id\":\"call_1\",\"type\":\"function\",\"function\":{\"name\":\"create_file\",\"arguments\":\"{\\\"filename\\\":\\\"x.txt\\\",\\\"content\\\":\\\"\"}}]}}]}\n\n"
                + "data: {\"choices\":[{\"delta\":{\"tool_calls\":[{\"index\":0,\"function\":{\"arguments\":\"aaaa\"}}]}}]}\n\n"
                + "data: {\"choices\":[{\"delta\":{},\"finish_reason\":\"tool_calls\"}]}\n\n"
                + "data: [DONE]\n\n");
            server.DropNextChatResponse = true;
            var client = NewClient(server);

            var cap = await SendAsync(client, "the user turn");

            Assert.False(cap.Completed);
            Assert.IsType<ReplyLostException>(cap.Error);
            Assert.Null(client.LastToolCalls);
            Assert.DoesNotContain(client.HistoryContentsForTest,
                c => c != null && c.Contains("x.txt", StringComparison.Ordinal));
        }

        // ── K5 gray choices, pinned ───────────────────────────────────────────

        [Fact]
        public async Task FinishReasonWithoutDone_IsComplete()
        {
            using var server = new FakeSseServer();
            // A server that closes after a finish_reason and never sends [DONE]
            // is legitimate: the terminal marker arrived.
            server.SseQueue.Add(
                "data: {\"choices\":[{\"delta\":{\"content\":\"done\"},\"finish_reason\":\"stop\"}]}\n\n");
            var client = NewClient(server);

            var cap = await SendAsync(client, "the user turn");

            Assert.Null(cap.Error);
            Assert.True(cap.Completed);
        }

        [Fact]
        public async Task DoneWithoutFinishReason_IsComplete()
        {
            using var server = new FakeSseServer();
            server.SseQueue.Add(FakeSseServer.BuildTextSse("ok"));
            var client = NewClient(server);

            var cap = await SendAsync(client, "the user turn");

            Assert.Null(cap.Error);
            Assert.True(cap.Completed);
        }

        // ── Images staged for the message whose reply is lost ─────────────────

        [Fact]
        public async Task LostReplyWithImage_keepsTheUserMessageOnce()
        {
            using var server = new FakeSseServer();
            server.SseQueue.Add(
                "data: {\"choices\":[{\"delta\":{\"content\":\"partial\"}}]}\n\n");
            server.SseQueue.Add(FakeSseServer.BuildTextSse("ok"));
            var client = NewClient(server);
            const string image = "data:image/png;base64,AAAA";

            var lost = await SendAsync(client, "look at this", imageBase64: image);
            Assert.IsType<ReplyLostException>(lost.Error);

            var ok = await SendAsync(client, "second");
            Assert.Null(ok.Error);
            Assert.True(ok.Completed);

            // The image travelled on the first request exactly once, and the
            // second request still carries the (stored) first user message once.
            Assert.Equal(1, CountOccurrences(server.RequestBodies[0], image));
            Assert.Equal(1, CountOccurrences(server.RequestBodies[1], image));
            Assert.Equal(1, CountOccurrences(server.RequestBodies[1], "look at this"));
        }

        private static int CountOccurrences(string haystack, string needle)
        {
            int count = 0;
            for (int i = haystack.IndexOf(needle, StringComparison.Ordinal); i >= 0;
                 i = haystack.IndexOf(needle, i + needle.Length, StringComparison.Ordinal))
                count++;
            return count;
        }
    }

    // ── H-87 review: strengthened variants ────────────────────────────────

    public sealed class H87ReviewTests
    {
        private static LlmClient NewClient(FakeSseServer server, TimeSpan? httpTimeoutOverride = null)
        {
            var client = new LlmClient(new FakeLlmOptions());
            client.HttpClientTimeoutOverrideForTest = httpTimeoutOverride;
            string? prior = Environment.GetEnvironmentVariable("DEVMIND_SERVER_TYPE");
            Environment.SetEnvironmentVariable("DEVMIND_SERVER_TYPE", "llama");
            try { client.Configure(server.BaseUrl, apiKey: null!); }
            finally { Environment.SetEnvironmentVariable("DEVMIND_SERVER_TYPE", prior); }
            client.RetryWaitAsync = (delay, token) => Task.CompletedTask;
            return client;
        }

        private sealed class Capture
        {
            public readonly List<string> Tokens = new();
            public readonly List<string> RetryNotices = new();
            public Exception? Error;
            public bool Completed;
            public string Text => string.Concat(Tokens);
        }

        private static async Task<Capture> SendAsync(LlmClient client, string userMessage)
        {
            var cap = new Capture();
            var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            client.RetryNotice = detail => cap.RetryNotices.Add(detail);
            await client.SendMessageAsync(
                userMessage,
                onToken: t => { lock (cap.Tokens) cap.Tokens.Add(t); },
                onComplete: () => { cap.Completed = true; done.TrySetResult(true); },
                onError: ex => { cap.Error = ex; done.TrySetResult(true); },
                combinedSystemPrompt: "You are a test assistant.");
            Assert.True(await Task.WhenAny(done.Task, Task.Delay(30_000)) == done.Task,
                "send timed out");
            return cap;
        }

        private static int CountOccurrences(string haystack, string needle)
        {
            int count = 0;
            for (int i = haystack.IndexOf(needle, StringComparison.Ordinal); i >= 0;
                 i = haystack.IndexOf(needle, i + needle.Length, StringComparison.Ordinal))
                count++;
            return count;
        }

        // K1, properly: the server KEEPS the socket open (HTTP/1.1,
        // Content-Length, no Connection header) and loops on the same
        // connection. A pooled client would reuse it — with
        // PooledConnectionLifetime back at 10 minutes this test still
        // passes only because the server closes every socket; here it
        // fails: 2 bodies on ONE accept.
        [Fact]
        public async Task KeepAliveServer_SecondSendOpensASecondConnection()
        {
            using var server = new FakeSseServer { KeepAlive = true };
            var client = NewClient(server);

            var first = await SendAsync(client, "first");
            Assert.Null(first.Error);
            Assert.True(first.Completed);

            var second = await SendAsync(client, "second");
            Assert.Null(second.Error);
            Assert.True(second.Completed);

            Assert.Equal(2, server.RequestBodies.Count);
            Assert.Equal(2, server.AcceptCount);
            Assert.Empty(first.RetryNotices);
            Assert.Empty(second.RetryNotices);
        }

        [Theory]
        [InlineData(502)]
        [InlineData(504)]
        public async Task GatewayStatus_IsRetried(int status)
        {
            using var server = new FakeSseServer { MaxChatPosts = 4 };
            server.StatusQueue.Add((status, "{\"error\":{\"message\":\"busy\"}}"));
            var client = NewClient(server);

            var cap = await SendAsync(client, "the user turn");

            Assert.Null(cap.Error);
            Assert.True(cap.Completed);
            Assert.Equal(2, server.RequestBodies.Count);
            Assert.Single(cap.RetryNotices);
            Assert.Contains(status.ToString(System.Globalization.CultureInfo.InvariantCulture),
                cap.RetryNotices[0], StringComparison.Ordinal);
        }

        [Fact]
        public async Task Status429_IsNotRetried()
        {
            using var server = new FakeSseServer { MaxChatPosts = 4 };
            server.StatusQueue.Add((429, "{\"error\":{\"message\":\"slow down\"}}"));
            var client = NewClient(server);

            var cap = await SendAsync(client, "the user turn");

            Assert.NotNull(cap.Error);
            Assert.Single(server.RequestBodies);
            Assert.Empty(cap.RetryNotices);
            Assert.Contains("429", cap.Error!.Message, StringComparison.Ordinal);
        }

        // The client's own HttpClient timeout (headers never arrive) is a
        // TaskCanceledException with the send's token un-cancelled — not a
        // transport failure, and NOT retried: a server that never sends
        // headers ends the job ("model request timed out", see the headless
        // test) instead of hiding a stuck server behind three 10-minute
        // waits. Exactly one request, no retry notice, no completion.
        [Fact]
        public async Task HeaderTimeout_IsNotRetried()
        {
            using var server = new FakeSseServer();
            server.DelayNextChatHeaders = TimeSpan.FromSeconds(2);
            var client = NewClient(server, httpTimeoutOverride: TimeSpan.FromMilliseconds(250));
            var cap = new Capture();
            client.RetryNotice = detail => cap.RetryNotices.Add(detail);
            bool completed = false;
            // SendMessageAsync swallows the client timeout as a cancellation:
            // it returns normally with neither onComplete nor onError called.
            // The headless loop turns that into "model request timed out".
            await client.SendMessageAsync(
                "the user turn",
                onToken: t => { lock (cap.Tokens) cap.Tokens.Add(t); },
                onComplete: () => completed = true,
                onError: ex => cap.Error = ex,
                combinedSystemPrompt: "You are a test assistant.");

            Assert.False(completed);
            Assert.Null(cap.Error);
            Assert.Single(server.RequestBodies);
            Assert.Empty(cap.RetryNotices);
        }

        // 503 / 503 / 200: the harness note is on the wire exactly once in
        // EACH of the three requests, and absent from history afterwards.
        [Fact]
        public async Task HarnessNote_OnTheWireOncePerAttempt_ThenAbsent()
        {
            using var server = new FakeSseServer { MaxChatPosts = 6 };
            server.StatusQueue.Add((503, "{\"error\":{\"message\":\"busy\"}}"));
            server.StatusQueue.Add((503, "{\"error\":{\"message\":\"busy\"}}"));
            var client = NewClient(server);
            const string note = "a note that must travel once per attempt";
            client.SetNextRequestNote(note);

            var cap = await SendAsync(client, "the user turn");

            Assert.Null(cap.Error);
            Assert.True(cap.Completed);
            Assert.Equal(3, server.RequestBodies.Count);
            Assert.Equal(2, cap.RetryNotices.Count);
            for (int i = 0; i < 3; i++)
                Assert.True(CountOccurrences(server.RequestBodies[i], note) == 1,
                    $"note must appear exactly once in request {i}");
            Assert.DoesNotContain(client.HistoryContentsForTest,
                c => c != null && c.Contains(note, StringComparison.Ordinal));
        }

        // ── Item 9: the server error event ────────────────────────────────

        [Fact]
        public async Task ErrorEventThenDone_MidToolCall_IsLost_AndNothingRuns()
        {
            using var server = new FakeSseServer();
            server.SseQueue.Add(
                "data: {\"choices\":[{\"delta\":{\"tool_calls\":[{\"index\":0,\"id\":\"call_1\",\"type\":\"function\",\"function\":{\"name\":\"create_file\",\"arguments\":\"{\\\"filename\\\":\\\"lost.txt\\\",\\\"content\\\":\\\"half\"}}]}}]}\n\n"
                + "data: {\"error\":{\"message\":\"CUDA out of memory\"}}\n\n"
                + "data: [DONE]\n\n");
            var client = NewClient(server);

            var cap = await SendAsync(client, "the user turn");

            Assert.False(cap.Completed);
            var lost = Assert.IsType<ReplyLostException>(cap.Error);
            Assert.Contains("CUDA out of memory", lost.Message, StringComparison.Ordinal);
            Assert.Contains("CUDA out of memory", lost.Cause, StringComparison.Ordinal);
            Assert.Null(client.LastToolCalls);
            Assert.DoesNotContain(client.HistoryContentsForTest,
                c => c != null && c.Contains("lost.txt", StringComparison.Ordinal));
        }

        [Fact]
        public async Task ErrorEventThenDone_MidText_IsLost()
        {
            using var server = new FakeSseServer();
            server.SseQueue.Add(
                "data: {\"choices\":[{\"delta\":{\"content\":\"half an answer\"}}]}\n\n"
                + "data: {\"error\":{\"message\":\"backend died\"}}\n\n"
                + "data: [DONE]\n\n");
            var client = NewClient(server);

            var cap = await SendAsync(client, "the user turn");

            Assert.False(cap.Completed);
            var lost = Assert.IsType<ReplyLostException>(cap.Error);
            Assert.Contains("backend died", lost.Message, StringComparison.Ordinal);
            Assert.DoesNotContain(client.HistoryContentsForTest,
                c => c != null && c.Contains("half an answer", StringComparison.Ordinal));
        }

        [Fact]
        public async Task ErrorEventWithoutDone_IsLost()
        {
            using var server = new FakeSseServer();
            server.SseQueue.Add(
                "data: {\"error\":{\"message\":\"no done after this\"}}\n\n");
            var client = NewClient(server);

            var cap = await SendAsync(client, "the user turn");

            Assert.False(cap.Completed);
            var lost = Assert.IsType<ReplyLostException>(cap.Error);
            Assert.Contains("no done after this", lost.Message, StringComparison.Ordinal);
        }

        [Fact]
        public async Task ErrorAsPlainString_IsLost()
        {
            using var server = new FakeSseServer();
            server.SseQueue.Add(
                "data: {\"error\":\"plain string failure\"}\n\n"
                + "data: [DONE]\n\n");
            var client = NewClient(server);

            var cap = await SendAsync(client, "the user turn");

            Assert.False(cap.Completed);
            var lost = Assert.IsType<ReplyLostException>(cap.Error);
            Assert.Contains("plain string failure", lost.Message, StringComparison.Ordinal);
        }

        [Theory]
        [InlineData("{\"type\":\"server_error\",\"code\":500}")]
        [InlineData("{\"message\":\"\",\"code\":500}")]
        [InlineData("{\"message\":{\"code\":500}}")]
        public async Task ErrorWithoutReadableMessage_IsLost(string error)
        {
            using var server = new FakeSseServer();
            server.SseQueue.Add("data: {\"error\":" + error + "}\n\ndata: [DONE]\n\n");
            var client = NewClient(server);

            var cap = await SendAsync(client, "the user turn");

            Assert.False(cap.Completed);
            var lost = Assert.IsType<ReplyLostException>(cap.Error);
            Assert.Contains("500", lost.Message, StringComparison.Ordinal);
        }

        [Fact]
        public async Task NullError_IsNotALoss()
        {
            using var server = new FakeSseServer();
            server.SseQueue.Add(
                "data: {\"error\":null,\"choices\":[{\"delta\":{\"content\":\"fine\"}}]}\n\n"
                + "data: [DONE]\n\n");
            var client = NewClient(server);

            var cap = await SendAsync(client, "the user turn");

            Assert.Null(cap.Error);
            Assert.True(cap.Completed);
        }

        // ── Item 4: innermost message, once ───────────────────────────────

        [Fact]
        public void InnermostDescription_NamesTheSocketFailure_Once()
        {
            var ex = new System.Net.Http.HttpRequestException(
                "An error occurred while sending the request.",
                new System.IO.IOException("The response ended prematurely (ResponseEnded)"));
            string text = LlmClient.InnermostDescription(ex);
            Assert.Contains("An error occurred while sending the request.", text, StringComparison.Ordinal);
            Assert.Contains("IOException", text, StringComparison.Ordinal);
            Assert.Contains("The response ended prematurely", text, StringComparison.Ordinal);
            Assert.Equal(1, CountOccurrences(text, "The response ended prematurely"));
        }

        [Fact]
        public void InnermostDescription_DoesNotPrintTheSameMessageTwice()
        {
            var ex = new System.Net.Http.HttpRequestException(
                "same message", new System.IO.IOException("same message"));
            string text = LlmClient.InnermostDescription(ex);
            Assert.Equal(1, CountOccurrences(text, "same message"));
        }

        [Fact]
        public void InnermostDescription_NoInnerException_IsJustTheOuter()
        {
            var ex = new System.Net.Http.HttpRequestException("only message");
            Assert.Equal("HttpRequestException: only message", LlmClient.InnermostDescription(ex));
        }

        // ── Item 3: scratchpad once per overflow attempt, not per retry ──

        // A scratchpad set on the first send, then a very large new message
        // on the second send (over the reminder threshold), and a 503 on
        // that send. The reminder copy must appear exactly once in BOTH
        // requests on the wire: if AppendScratchpadCopyIfNeeded ran inside
        // the retry loop, the retry would append a second reminder to
        // history and the second request would carry two.
        [Fact]
        public async Task ScratchpadCopy_IsNotPiledUpByRetries()
        {
            using var server = new FakeSseServer { MaxChatPosts = 6 };
            var client = NewClient(server);
            const string scratchpad = "goal: keep me in view";
            var first = await SendAsyncWithScratchpad(client, "start", scratchpad);
            Assert.Null(first.Error);

            server.StatusQueue.Add((503, "{\"error\":{\"message\":\"busy\"}}"));
            // EstimateTokens is chars/4, so 4× the threshold in chars is
            // ~threshold tokens: the big message alone pushes `since` over
            // ScratchpadReminderTokens on EVERY append attempt, including
            // a retry's second call.
            string big = new string('x', LlmClient.ScratchpadReminderTokens * 4 + 400);
            var second = await SendAsyncWithScratchpad(client, "2 " + big, scratchpad);
            Assert.Null(second.Error);
            Assert.True(second.Completed);

            Assert.Equal(3, server.RequestBodies.Count); // first send + 503 + retry
            // Each request carries the update copy from send 1 plus, on
            // send 2, exactly ONE reminder. If the append ran inside the
            // retry loop, the retry would add a second reminder (3 copies).
            for (int i = 0; i < 3; i++)
            {
                var messages = (JArray)JObject.Parse(server.RequestBodies[i])["messages"]!;
                int copies = 0;
                foreach (var m in messages)
                    if (((string?)m["content"] ?? "").StartsWith("--- CURRENT SCRATCHPAD",
                            StringComparison.Ordinal))
                        copies++;
                Assert.True(copies == (i == 0 ? 1 : 2),
                    $"request {i} carries {copies} scratchpad copies — retries must not pile them up");
            }
        }

        private static async Task<Capture> SendAsyncWithScratchpad(
            LlmClient client, string userMessage, string scratchpad)
        {
            var cap = new Capture();
            var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            client.RetryNotice = detail => cap.RetryNotices.Add(detail);
            client.IncrementTurn();
            await client.SendMessageAsync(
                userMessage,
                onToken: t => { lock (cap.Tokens) cap.Tokens.Add(t); },
                onComplete: () => { cap.Completed = true; done.TrySetResult(true); },
                onError: ex => { cap.Error = ex; done.TrySetResult(true); },
                combinedSystemPrompt: "You are a test assistant.",
                taskScratchpad: scratchpad);
            Assert.True(await Task.WhenAny(done.Task, Task.Delay(30_000)) == done.Task,
                "send timed out");
            return cap;
        }
    }
}
