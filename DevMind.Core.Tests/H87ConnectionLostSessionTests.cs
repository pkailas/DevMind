// File: H87ConnectionLostSessionTests.cs  v1.0
// Copyright (c) iOnline Consulting LLC. All rights reserved.
//
// H-87, headless side: a reply lost mid-stream (K5) is thrown away and the
// job carries on with a harness note (K6); pre-output retries surface as
// request_retries (K8); a job cancel or an override steer during a retry
// wait ends the wait at once (K4). Real HeadlessSession against a scripted
// local server; retry waits are injected, so no test sleeps.

using System.Threading;
using Xunit;

namespace DevMind.Core.Tests
{
    public sealed class H87ConnectionLostSessionTests : IDisposable
    {
        private readonly string _dir;
        private string NoPromptFile => Path.Combine(_dir, "no-system-prompt.md");
        private string TranscriptPath => Path.Combine(_dir, "transcript.log");

        public H87ConnectionLostSessionTests()
        {
            _dir = Path.Combine(Path.GetTempPath(), $"devmind_h87_{Guid.NewGuid():N}");
            Directory.CreateDirectory(_dir);
            File.WriteAllText(Path.Combine(_dir, "a.txt"), "a");
        }

        public void Dispose()
        {
            try { Directory.Delete(_dir, recursive: true); } catch { }
        }

        private static string Done => FakeSseServer.BuildToolCallSse("task_done", "{\"summary\":\"done\"}");

        // Text chunks only, then EOF: no [DONE], no finish_reason (silent end).
        private static string SilentEndText(string text) =>
            "data: {\"choices\":[{\"delta\":{\"content\":\"" + text + "\"}}]}\n\n";

        // A tool call whose arguments stream, then EOF with no terminal marker.
        private static string SilentEndToolCall =>
            "data: {\"choices\":[{\"delta\":{\"tool_calls\":[{\"index\":0,\"id\":\"call_1\",\"type\":\"function\",\"function\":{\"name\":\"create_file\",\"arguments\":\"{\\\"filename\\\":\\\"lost.txt\\\",\\\"content\\\":\\\"partial\"}}]}}]}\n\n";

        private HeadlessSession NewSession(FakeSseServer server, int maxReplyTokens = 0,
            int maxDepth = 12, bool showLlmThinking = false)
        {
            string? prior = Environment.GetEnvironmentVariable("DEVMIND_SERVER_TYPE");
            Environment.SetEnvironmentVariable("DEVMIND_SERVER_TYPE", "llama");
            var session = new HeadlessSession(
                new HeadlessOptions
                {
                    RequestTimeoutMinutes = 1,
                    FirstTokenTimeoutMinutes = 1,
                    ManualContextSize = 32768,
                    AgenticLoopMaxDepth = maxDepth,
                    MaxReplyTokens = maxReplyTokens,
                    ShowLlmThinking = showLlmThinking,
                },
                server.BaseUrl, apiKey: null!, workingDirectory: _dir, buildCommand: "dotnet build",
                promptFilePath: NoPromptFile);
            Environment.SetEnvironmentVariable("DEVMIND_SERVER_TYPE", prior);
            // No test sleeps on a retry wait.
            session.RetryWaitForTest = (delay, token) => Task.CompletedTask;
            return session;
        }

        private static List<string> Requests(FakeSseServer server)
        {
            lock (server.RequestBodies) return server.RequestBodies.ToList();
        }

        // The client's own header timeout is not retried: a server that
        // never sends headers ends the job at once with "model request
        // timed out" — exactly one request, no retry, no second wait.
        [Fact]
        public async Task HeaderTimeout_EndsTheJob_ModelRequestTimedOut()
        {
            using var server = new FakeSseServer();
            server.DelayNextChatHeaders = TimeSpan.FromSeconds(2);
            using var session = NewSession(server);
            session.HttpClientTimeoutOverrideForTest = TimeSpan.FromMilliseconds(250);

            var result = await session.RunTurnAsync("Say something.", transcriptPath: TranscriptPath);

            Assert.Equal("model request timed out", result.Error);
            Assert.Single(Requests(server));
            Assert.Equal(0, result.RequestRetries);
            Assert.Contains("model request timed out", Transcript(), StringComparison.Ordinal);
        }

        private string Transcript() => File.ReadAllText(TranscriptPath);

        [Fact]
        public async Task LostMidText_NextRequestCarriesTheNote_AndJobCompletes()
        {
            using var server = new FakeSseServer();
            server.SseQueue.Add(SilentEndText("partial answer"));
            server.SseQueue.Add(Done);

            using var session = NewSession(server);
            var result = await session.RunTurnAsync("Write something.", transcriptPath: TranscriptPath);

            Assert.Null(result.Error);
            Assert.False(result.Cancelled);
            Assert.Equal(1, result.RepliesLost);
            Assert.Equal(2, result.Iterations);

            var requests = Requests(server);
            Assert.Equal(2, requests.Count);
            Assert.Contains("the connection was lost during your previous reply", requests[1], StringComparison.Ordinal);
            Assert.Contains("nothing from it was used and no tool call from it ran", requests[1], StringComparison.Ordinal);
            Assert.DoesNotContain("partial answer", string.Join("\n", session.HistoryContentsForTest), StringComparison.Ordinal);

            // Visible + journaled with the cause (K8).
            Assert.Contains("[LLM] connection lost during the reply", Transcript(), StringComparison.Ordinal);
            Assert.Contains(result.Actions, a => a.Kind == "harness_note"
                && a.Detail.Contains("reply lost mid-stream", StringComparison.Ordinal));
        }

        [Fact]
        public async Task LostMidToolCall_ToolNeverRuns_JobCarriesOn()
        {
            using var server = new FakeSseServer();
            server.SseQueue.Add(SilentEndToolCall);
            server.SseQueue.Add(Done);

            using var session = NewSession(server);
            var result = await session.RunTurnAsync("Write a file.", transcriptPath: TranscriptPath);

            Assert.Null(result.Error);
            Assert.Equal(1, result.RepliesLost);
            Assert.False(File.Exists(Path.Combine(_dir, "lost.txt")));
            Assert.Contains("the connection was lost during your previous reply", Requests(server)[1], StringComparison.Ordinal);
        }

        [Fact]
        public async Task ThreeLostInARow_EndTheTurnWithTheError()
        {
            using var server = new FakeSseServer();
            server.SseQueue.Add(SilentEndText("one"));
            server.SseQueue.Add(SilentEndText("two"));
            server.SseQueue.Add(SilentEndText("three"));
            server.SseQueue.Add(Done); // must never be reached

            using var session = NewSession(server);
            var result = await session.RunTurnAsync("Keep losing.", transcriptPath: TranscriptPath);

            Assert.NotNull(result.Error);
            Assert.Contains("Connection lost during the reply", result.Error, StringComparison.Ordinal);
            Assert.Equal(3, result.RepliesLost);
            Assert.Equal(3, Requests(server).Count);
            Assert.Equal(3, result.Iterations);
            // Not an H-85 runaway: the H-85 counter is untouched.
            Assert.Equal(0, result.ReplyLengthCutoffs);
            Assert.False(result.RunawayReplyStopped);
        }

        [Fact]
        public async Task ACompleteReplyBetweenLossesResetsTheCount()
        {
            using var server = new FakeSseServer();
            server.SseQueue.Add(SilentEndText("lost one"));
            server.SseQueue.Add(FakeSseServer.BuildToolCallSse("list_files", "{\"glob\":\"*.txt\"}"));
            server.SseQueue.Add(SilentEndText("lost two"));
            server.SseQueue.Add(Done);

            using var session = NewSession(server);
            var result = await session.RunTurnAsync("Work.", transcriptPath: TranscriptPath);

            Assert.Null(result.Error);
            Assert.Equal(2, result.RepliesLost);
            Assert.Equal(4, Requests(server).Count);
        }

        [Fact]
        public async Task LostOnTheLastIteration_TheJobStillFinishes()
        {
            // The depth limit belongs to the driver: with max_depth 2 a tool
            // call, then a lost reply, then task_done must finish — the
            // lost-reply catch must not end the turn on Iterations >= maxDepth.
            using var server = new FakeSseServer();
            server.SseQueue.Add(FakeSseServer.BuildToolCallSse("list_files", "{\"glob\":\"*.txt\"}"));
            server.SseQueue.Add(SilentEndText("lost"));
            server.SseQueue.Add(Done);

            using var session = NewSession(server, maxDepth: 2);
            var result = await session.RunTurnAsync("Two shots.", transcriptPath: TranscriptPath);

            Assert.Null(result.Error);
            Assert.False(result.Cancelled);
            Assert.Equal(1, result.RepliesLost);
            Assert.Equal(3, Requests(server).Count);
        }

        [Fact]
        public async Task RetryThenSuccess_ReportsRequestRetries()
        {
            using var server = new FakeSseServer();
            server.StatusQueue.Add((503, "{\"error\":{\"message\":\"busy\"}}"));
            server.SseQueue.Add(Done);

            using var session = NewSession(server);
            var result = await session.RunTurnAsync("Retry me.", transcriptPath: TranscriptPath);

            Assert.Null(result.Error);
            Assert.Equal(1, result.RequestRetries);
            Assert.Equal(2, Requests(server).Count);
            Assert.Contains("[LLM] request retry 1 of 2", Transcript(), StringComparison.Ordinal);
            Assert.Contains(result.Actions, a => a.Kind == "harness_note"
                && a.Detail.Contains("request retry 1 of 2", StringComparison.Ordinal));
        }

        // The 5-minute waits below are the rule under test: if the wait
        // ignores the token, the turn hangs. Race each turn against a
        // short limit so a broken rule FAILS instead of hanging the run.
        private async Task<HeadlessAgentResult> RunTurnBounded(
            HeadlessSession session, string prompt, CancellationToken ct = default)
        {
            var task = session.RunTurnAsync(prompt, transcriptPath: TranscriptPath, ct: ct);
            Assert.True(await Task.WhenAny(task, Task.Delay(30_000)) == task,
                "turn hung: the retry wait did not end on cancellation");
            return await task;
        }

        [Fact]
        public async Task JobCancelDuringRetryWait_IsCancelledAtOnce()
        {
            using var server = new FakeSseServer();
            server.StatusQueue.Add((503, "{\"error\":{\"message\":\"busy\"}}"));
            server.SseQueue.Add(Done);
            using var session = NewSession(server);
            using var cts = new CancellationTokenSource();
            session.RetryWaitForTest = async (delay, token) =>
            {
                cts.Cancel();
                await Task.Delay(TimeSpan.FromMinutes(5), token);
            };

            var result = await RunTurnBounded(session, "Cancel me.", ct: cts.Token);

            Assert.True(result.Cancelled);
            Assert.Equal(1, result.RequestRetries);
            Assert.Single(Requests(server));
        }

        [Fact]
        public async Task OverrideSteerDuringRetryWait_FoldsIntoTheNextRequest()
        {
            using var server = new FakeSseServer();
            server.StatusQueue.Add((503, "{\"error\":{\"message\":\"busy\"}}"));
            server.SseQueue.Add(Done);
            using var session = NewSession(server);
            int steered = 0;
            session.RetryWaitForTest = async (delay, token) =>
            {
                if (Interlocked.Exchange(ref steered, 1) == 0)
                    session.EnqueueSteer("redirect during the retry wait", SteerMode.Override);
                // The override cancels the reply token the wait uses.
                await Task.Delay(TimeSpan.FromMinutes(5), token);
            };

            var result = await RunTurnBounded(session, "Steer me.");

            Assert.Null(result.Error);
            Assert.False(result.Cancelled);
            Assert.Equal(1, result.RequestRetries);
            var requests = Requests(server);
            Assert.Equal(2, requests.Count);
            Assert.Contains("redirect during the retry wait", requests[1], StringComparison.Ordinal);
            Assert.Equal(1, CountOccurrences(requests[1], "redirect during the retry wait"));
        }

        [Fact]
        public async Task SteerPendingAtBoundaryAfterLostReply_BothArrive()
        {
            using var server = new FakeSseServer();
            using var session = NewSession(server);
            int seeded = 0;
            server.BeforeChatResponse = () =>
            {
                // Enqueue before the headers: the steer is pending at the
                // boundary after the lost reply, not folded into it.
                if (Interlocked.Exchange(ref seeded, 1) == 0)
                    session.EnqueueSteer("also do this", SteerMode.Suggest);
                return Task.CompletedTask;
            };
            server.SseQueue.Add(SilentEndText("partial"));
            server.SseQueue.Add(Done);

            var result = await session.RunTurnAsync("Work.", transcriptPath: TranscriptPath);

            Assert.Null(result.Error);
            Assert.Equal(1, result.RepliesLost);
            var requests = Requests(server);
            Assert.Equal(2, requests.Count);
            Assert.Contains("the connection was lost during your previous reply", requests[1], StringComparison.Ordinal);
            Assert.Contains("also do this", requests[1], StringComparison.Ordinal);
        }

        [Fact]
        public async Task LengthCutAndLostReplyInOneTurn_BothCounted()
        {
            using var server = new FakeSseServer();
            var reasoning = new System.Text.StringBuilder();
            for (int i = 0; i < 20; i++)
                reasoning.Append("data: {\"choices\":[{\"delta\":{\"reasoning_content\":\"x\"}}]}\n\n");
            reasoning.Append("data: [DONE]\n\n");
            server.SseQueue.Add(reasoning.ToString()); // cut by the limit (10)
            server.SseQueue.Add(SilentEndText("lost"));
            server.SseQueue.Add(Done);

            using var session = NewSession(server, maxReplyTokens: 10);
            var result = await session.RunTurnAsync("Work.", transcriptPath: TranscriptPath);

            Assert.Null(result.Error);
            Assert.Equal(1, result.ReplyLengthCutoffs);
            Assert.Equal(1, result.RepliesLost);
            Assert.Equal(3, Requests(server).Count);
        }

        [Fact]
        public async Task ThinkingOn_LostReplyStillCarriesTheNote()
        {
            using var server = new FakeSseServer();
            server.SseQueue.Add(
                "data: {\"choices\":[{\"delta\":{\"reasoning_content\":\"thinking\"}}]}\n\n"
                + SilentEndText("partial"));
            server.SseQueue.Add(Done);

            using var session = NewSession(server, showLlmThinking: true);
            var result = await session.RunTurnAsync("Think.", transcriptPath: TranscriptPath);

            Assert.Null(result.Error);
            Assert.Equal(1, result.RepliesLost);
            Assert.Contains("the connection was lost during your previous reply", Requests(server)[1], StringComparison.Ordinal);
        }

        private static int CountOccurrences(string haystack, string needle)
        {
            int count = 0;
            for (int i = haystack.IndexOf(needle, StringComparison.Ordinal); i >= 0;
                 i = haystack.IndexOf(needle, i + needle.Length, StringComparison.Ordinal))
                count++;
            return count;
        }

        // ── H-87 review: error event, counters, single reporting ──────────

        private static string ErrorEventToolCall(string message) =>
            "data: {\"choices\":[{\"delta\":{\"tool_calls\":[{\"index\":0,\"id\":\"call_1\",\"type\":\"function\",\"function\":{\"name\":\"create_file\",\"arguments\":\"{\\\"filename\\\":\\\"lost.txt\\\",\\\"content\\\":\\\"half\"}}]}}]}\n\n"
            + "data: {\"error\":{\"message\":\"" + message + "\"}}\n\n"
            + "data: [DONE]\n\n";

        private static string ErrorEventText(string text, string message) =>
            "data: {\"choices\":[{\"delta\":{\"content\":\"" + text + "\"}}]}\n\n"
            + "data: {\"error\":{\"message\":\"" + message + "\"}}\n\n"
            + "data: [DONE]\n\n";

        private static string CutByLimit(int chunks)
        {
            var sb = new System.Text.StringBuilder();
            for (int i = 0; i < chunks; i++)
                sb.Append("data: {\"choices\":[{\"delta\":{\"reasoning_content\":\"x\"}}]}\n\n");
            sb.Append("data: [DONE]\n\n");
            return sb.ToString();
        }

        [Fact]
        public async Task ErrorEventMidToolCall_NoFileWritten_JobCarriesOn_MessageVisible()
        {
            using var server = new FakeSseServer();
            server.SseQueue.Add(ErrorEventToolCall("CUDA out of memory"));
            server.SseQueue.Add(Done);

            using var session = NewSession(server);
            var result = await session.RunTurnAsync("Write a file.", transcriptPath: TranscriptPath);

            Assert.Null(result.Error);
            Assert.Equal(1, result.RepliesLost);
            Assert.False(File.Exists(Path.Combine(_dir, "lost.txt")));
            Assert.Equal(2, Requests(server).Count);
            Assert.Contains("the connection was lost during your previous reply",
                Requests(server)[1], StringComparison.Ordinal);
            // The server's message is visible in the transcript and the journal.
            Assert.Contains("CUDA out of memory", Transcript(), StringComparison.Ordinal);
            Assert.Equal(1, CountOccurrences(Transcript(),
                "[LLM] connection lost during the reply"));
            Assert.Equal(1, result.Actions.Count(a => a.Kind == "harness_note"
                && a.Detail.Contains("server error: CUDA out of memory", StringComparison.Ordinal)));
        }

        [Fact]
        public async Task ErrorEventMidText_JobCarriesOn()
        {
            using var server = new FakeSseServer();
            server.SseQueue.Add(ErrorEventText("half an answer", "backend died"));
            server.SseQueue.Add(Done);

            using var session = NewSession(server);
            var result = await session.RunTurnAsync("Say something.", transcriptPath: TranscriptPath);

            Assert.Null(result.Error);
            Assert.Equal(1, result.RepliesLost);
            Assert.DoesNotContain("half an answer",
                string.Join("\n", session.HistoryContentsForTest), StringComparison.Ordinal);
            Assert.Contains("backend died", Transcript(), StringComparison.Ordinal);
        }

        [Fact]
        public async Task ErrorEventWithoutDone_JobCarriesOn()
        {
            using var server = new FakeSseServer();
            server.SseQueue.Add(
                "data: {\"error\":{\"message\":\"no done after this\"}}\n\n");
            server.SseQueue.Add(Done);

            using var session = NewSession(server);
            var result = await session.RunTurnAsync("Say something.", transcriptPath: TranscriptPath);

            Assert.Null(result.Error);
            Assert.Equal(1, result.RepliesLost);
            Assert.Contains("no done after this", Transcript(), StringComparison.Ordinal);
        }

        [Fact]
        public async Task ErrorAsPlainString_JobCarriesOn()
        {
            using var server = new FakeSseServer();
            server.SseQueue.Add(
                "data: {\"error\":\"plain string failure\"}\n\n"
                + "data: [DONE]\n\n");
            server.SseQueue.Add(Done);

            using var session = NewSession(server);
            var result = await session.RunTurnAsync("Say something.", transcriptPath: TranscriptPath);

            Assert.Null(result.Error);
            Assert.Equal(1, result.RepliesLost);
            Assert.Contains("plain string failure", Transcript(), StringComparison.Ordinal);
        }

        // lost, lost, complete, lost, done: the complete reply resets the
        // consecutive count, so the third loss (after the reset) must NOT
        // end the turn — three losses total, but never three in a row.
        [Fact]
        public async Task ACompletedReplyBetweenLossesResetsTheLostCount()
        {
            using var server = new FakeSseServer();
            server.SseQueue.Add(SilentEndText("lost one"));
            server.SseQueue.Add(SilentEndText("lost two"));
            server.SseQueue.Add(FakeSseServer.BuildToolCallSse("list_files", "{\"glob\":\"*.txt\"}"));
            server.SseQueue.Add(SilentEndText("lost three"));
            server.SseQueue.Add(Done);

            using var session = NewSession(server);
            var result = await session.RunTurnAsync("Work.", transcriptPath: TranscriptPath);

            Assert.Null(result.Error);
            Assert.Equal(3, result.RepliesLost);
            Assert.Equal(5, Requests(server).Count);
        }

        // cut, cut, lost, cut: a lost reply must NOT reset the H-85
        // consecutive-cut count — the third cut in a row (with a loss
        // between) still stops the turn as a runaway.
        [Fact]
        public async Task A_LostReplyDoesNotResetTheCutoffCount()
        {
            using var server = new FakeSseServer();
            server.SseQueue.Add(CutByLimit(20)); // cut 1
            server.SseQueue.Add(CutByLimit(20)); // cut 2
            server.SseQueue.Add(SilentEndText("lost"));
            server.SseQueue.Add(CutByLimit(20)); // cut 3 — runaway
            server.SseQueue.Add(Done); // must never be reached

            using var session = NewSession(server, maxReplyTokens: 10);
            var result = await session.RunTurnAsync("Work.", transcriptPath: TranscriptPath);

            Assert.Equal(3, result.ReplyLengthCutoffs);
            Assert.Equal(1, result.RepliesLost);
            Assert.True(result.RunawayReplyStopped);
            Assert.Equal(4, Requests(server).Count);
        }

        // A lost reply is reported exactly once: one transcript line and
        // one harness_note journal entry, not two (client notice + catch).
        [Fact]
        public async Task A_LostReply_IsJournalledAndPrintedExactlyOnce()
        {
            using var server = new FakeSseServer();
            server.SseQueue.Add(SilentEndText("partial answer"));
            server.SseQueue.Add(Done);

            using var session = NewSession(server);
            var result = await session.RunTurnAsync("Write something.", transcriptPath: TranscriptPath);

            Assert.Null(result.Error);
            Assert.Equal(1, result.RepliesLost);
            Assert.Equal(1, CountOccurrences(Transcript(),
                "[LLM] connection lost during the reply"));
            Assert.Equal(1, result.Actions.Count(a => a.Kind == "harness_note"
                && a.Detail.Contains("reply lost mid-stream", StringComparison.Ordinal)));
        }
    }
}
