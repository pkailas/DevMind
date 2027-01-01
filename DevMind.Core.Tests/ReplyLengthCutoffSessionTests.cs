// File: ReplyLengthCutoffSessionTests.cs  v1.0
// Copyright (c) iOnline Consulting LLC. All rights reserved.
//
// H-85 through the real headless loop against a local fake SSE server: a runaway
// reply (in streamed tool-call arguments, and in reasoning) is cut off by the
// maxReplyTokens limit, the cut reply is thrown away and the turn goes on with a
// harness note; three cuts in a row stop the turn as runaway_reply; a job cancel
// during a runaway still reports Cancelled; an override steer cuts a reply in
// flight, a suggest does not.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Xunit;

namespace DevMind.Core.Tests
{
    public sealed class ReplyLengthCutoffSessionTests : IDisposable
    {
        private const int Limit = 10;
        private readonly string _dir;
        private string NoPromptFile => Path.Combine(_dir, "no-system-prompt.md");
        private string TranscriptPath => Path.Combine(_dir, "transcript.log");

        public ReplyLengthCutoffSessionTests()
        {
            _dir = Path.Combine(Path.GetTempPath(), $"devmind_h85_{Guid.NewGuid():N}");
            Directory.CreateDirectory(_dir);
            File.WriteAllText(Path.Combine(_dir, "a.txt"), "a");
        }

        public void Dispose()
        {
            try { Directory.Delete(_dir, recursive: true); } catch { }
        }

        private static string Done => FakeSseServer.BuildToolCallSse("task_done", "{\"summary\":\"done\"}");
        private static string ListFiles => FakeSseServer.BuildToolCallSse("list_files", "{\"glob\":\"*.txt\"}");

        // N reasoning chunks of "x" — each advances LiveGeneratedTokens by one on the
        // client fallback (the fake sends no live usage), so N > Limit cuts the reply.
        // Without a trailing [DONE] the caller appends its own payload.
        private static string ReasoningChunks(int chunks)
        {
            var sb = new StringBuilder();
            for (int i = 0; i < chunks; i++)
                sb.Append("data: {\"choices\":[{\"delta\":{\"reasoning_content\":\"x\"}}]}\n\n");
            return sb.ToString();
        }

        private static string ReasoningRunaway(int chunks) =>
            ReasoningChunks(chunks) + "data: [DONE]\n\n";

        // A tool call whose arguments stream in many fragments — each fragment is a
        // token-bearing chunk for the client fallback, so the reply passes the limit
        // before the call ever completes.
        private static string ToolCallArgumentRunaway(int fragments)
        {
            var sb = new StringBuilder();
            sb.Append("data: {\"choices\":[{\"delta\":{\"tool_calls\":[{\"index\":0,\"id\":\"call_1\","
                + "\"type\":\"function\",\"function\":{\"name\":\"create_file\","
                + "\"arguments\":\"{\\\"filename\\\":\\\"runaway.txt\\\",\\\"content\\\":\\\"\"}}]}}]}\n\n");
            for (int i = 0; i < fragments; i++)
                sb.Append("data: {\"choices\":[{\"delta\":{\"tool_calls\":[{\"index\":0,"
                    + "\"function\":{\"arguments\":\"aaaa\"}}]}}]}\n\n");
            return sb.Append("data: {\"choices\":[{\"delta\":{},\"finish_reason\":\"tool_calls\"}]}\n\n")
                .Append("data: [DONE]\n\n").ToString();
        }

        private HeadlessSession NewSession(FakeSseServer server, int maxReplyTokens = Limit, bool showLlmThinking = false, bool showContextBudget = false)
        {
            string? prior = Environment.GetEnvironmentVariable("DEVMIND_SERVER_TYPE");
            Environment.SetEnvironmentVariable("DEVMIND_SERVER_TYPE", "llama");
            var session = new HeadlessSession(
                new HeadlessOptions
                {
                    RequestTimeoutMinutes = 1,
                    FirstTokenTimeoutMinutes = 1,
                    ManualContextSize = 32768,
                    AgenticLoopMaxDepth = 12,
                    MaxReplyTokens = maxReplyTokens,
                    ShowLlmThinking = showLlmThinking,
                    ShowContextBudget = showContextBudget,
                },
                server.BaseUrl, apiKey: null!, workingDirectory: _dir, buildCommand: "dotnet build",
                promptFilePath: NoPromptFile);
            Environment.SetEnvironmentVariable("DEVMIND_SERVER_TYPE", prior);
            return session;
        }

        private static List<string> Requests(FakeSseServer server)
        {
            lock (server.RequestBodies) return server.RequestBodies.ToList();
        }

        private string Transcript() => File.ReadAllText(TranscriptPath);

        // Decoded user-message contents of one recorded request body (JSON \u-escapes
        // in the raw body would hide plain-text assertions).
        private static List<string> UserMessages(string requestBody)
            => Newtonsoft.Json.Linq.JObject.Parse(requestBody)["messages"]!
                .OfType<Newtonsoft.Json.Linq.JObject>()
                .Where(m => (string?)m["role"] == "user")
                .Select(m => m["content"]!.ToString())
                .ToList();

        private static int CountOccurrences(string haystack, string needle)
        {
            int count = 0;
            for (int i = haystack.IndexOf(needle, StringComparison.Ordinal); i >= 0;
                 i = haystack.IndexOf(needle, i + needle.Length, StringComparison.Ordinal))
                count++;
            return count;
        }

        [Fact]
        public async Task RunawayToolCallArguments_AreCut_AndTheNextRequestCarriesTheNote()
        {
            using var server = new FakeSseServer();
            server.SseQueue.Add(ToolCallArgumentRunaway(20)); // request 1: runaway
            server.SseQueue.Add(Done);                        // request 2: after the cut

            using var session = NewSession(server);
            var result = await session.RunTurnAsync("Write a file.", transcriptPath: TranscriptPath);

            Assert.Null(result.Error);
            Assert.False(result.Cancelled);
            Assert.Equal(1, result.ReplyLengthCutoffs);
            Assert.False(result.RunawayReplyStopped);
            Assert.Equal(2, result.Iterations);

            var requests = Requests(server);
            Assert.Equal(2, requests.Count);
            Assert.DoesNotContain("cut off after about", requests[0], StringComparison.Ordinal);
            Assert.Contains("cut off after about", requests[1], StringComparison.Ordinal);
            Assert.Contains("nothing from it was used", requests[1], StringComparison.Ordinal);
            Assert.Contains("create_file", requests[1], StringComparison.Ordinal);
            Assert.Contains("append_file", requests[1], StringComparison.Ordinal);

            // The cut reply's tokens did not vanish from tokens_out.
            Assert.True(result.TokensOut >= Limit);

            // The cut iteration was journaled and shown; no file was written by the cut call.
            Assert.Single(result.Actions, a => a.Kind == "harness_note");
            Assert.Contains("[GUARD] reply cut off", Transcript(), StringComparison.Ordinal);
            Assert.False(File.Exists(Path.Combine(_dir, "runaway.txt")));

            // The cut reply stored no assistant message; the note is a stored user message.
            Assert.DoesNotContain(session.HistoryContentsForTest,
                c => c != null && c.Contains("aaaa", StringComparison.Ordinal));
        }

        [Fact]
        public async Task RunawayReasoning_IsCut_AndTheJobFinishes()
        {
            using var server = new FakeSseServer();
            server.SseQueue.Add(ReasoningRunaway(20));
            server.SseQueue.Add(Done);

            using var session = NewSession(server);
            var result = await session.RunTurnAsync("Think.", transcriptPath: TranscriptPath);

            Assert.Null(result.Error);
            Assert.Equal(1, result.ReplyLengthCutoffs);
            Assert.Equal(2, Requests(server).Count);
            Assert.Contains("cut off after about", Requests(server)[1], StringComparison.Ordinal);
        }

        [Fact]
        public async Task ThreeCutsInARow_StopTheTurnAsRunawayReply()
        {
            using var server = new FakeSseServer();
            server.SseQueue.Add(ReasoningRunaway(20));
            server.SseQueue.Add(ReasoningRunaway(20));
            server.SseQueue.Add(ReasoningRunaway(20));
            server.SseQueue.Add(Done); // must never be reached

            using var session = NewSession(server);
            var result = await session.RunTurnAsync("Think forever.", transcriptPath: TranscriptPath);

            Assert.Null(result.Error);
            Assert.False(result.Cancelled);
            Assert.Equal(3, result.ReplyLengthCutoffs);
            Assert.True(result.RunawayReplyStopped);
            Assert.Equal(3, result.Iterations);
            Assert.Equal(3, Requests(server).Count);
            Assert.Contains("runaway_reply", result.Answer, StringComparison.Ordinal);
            Assert.Contains("three replies in a row", result.Answer, StringComparison.Ordinal);
        }

        [Fact]
        public async Task ACompleteReplyBetweenCutsResetsTheConsecutiveCount()
        {
            using var server = new FakeSseServer();
            server.SseQueue.Add(ReasoningRunaway(20)); // cut 1
            server.SseQueue.Add(ListFiles);            // completes (tool runs)
            server.SseQueue.Add(ReasoningRunaway(20)); // cut 2 — not three in a row
            server.SseQueue.Add(Done);

            using var session = NewSession(server);
            var result = await session.RunTurnAsync("Work.", transcriptPath: TranscriptPath);

            Assert.Null(result.Error);
            Assert.False(result.RunawayReplyStopped);
            Assert.Equal(2, result.ReplyLengthCutoffs);
            Assert.Equal(4, Requests(server).Count);
        }

        [Fact]
        public async Task LimitZero_NeverCuts()
        {
            using var server = new FakeSseServer();
            server.SseQueue.Add(ReasoningChunks(50) + ListFiles);
            server.SseQueue.Add(Done);

            using var session = NewSession(server, maxReplyTokens: 0);
            var result = await session.RunTurnAsync("Think a lot.", transcriptPath: TranscriptPath);

            Assert.Null(result.Error);
            Assert.Equal(0, result.ReplyLengthCutoffs);
            Assert.Equal(2, Requests(server).Count);
            Assert.DoesNotContain("[GUARD] reply cut off", Transcript(), StringComparison.Ordinal);
        }

        [Fact]
        public async Task OverrideSteerDuringAReply_CancelsIt_AndFoldsIntoTheNextRequest()
        {
            using var server = new FakeSseServer();
            using var session = NewSession(server);
            int steered = 0;
            server.BeforeChatResponse = () =>
            {
                // One-shot: a second steer would cancel the follow-up reply too.
                // (No assertion here: a hook failure must surface via AcceptLoopError,
                // not be swallowed by the accept loop.)
                if (Interlocked.Exchange(ref steered, 1) == 0)
                    session.EnqueueSteer("stop, do the other thing instead", SteerMode.Override);
                return Task.CompletedTask;
            };
            // Fill the queue BEFORE starting the turn: the server serves the first
            // entry the moment the request lands, so a late Add could race it.
            server.SseQueue.Add(ReasoningRunaway(50)); // request 1: cancelled by the steer
            server.SseQueue.Add(Done);                 // request 2: the steer folded in

            var result = await session.RunTurnAsync("Do the long thing.", transcriptPath: TranscriptPath);

            Assert.Null(result.Error);
            Assert.False(result.Cancelled);
            Assert.Equal(0, result.ReplyLengthCutoffs);
            Assert.Contains("[STEER] override cancelled the in-flight model reply.", Transcript(), StringComparison.Ordinal);
            var requests = Requests(server);
            Assert.Equal(2, requests.Count);
            Assert.Contains("stop, do the other thing instead", requests[1], StringComparison.Ordinal);
            Assert.DoesNotContain("cut off after about", requests[1], StringComparison.Ordinal);
        }

        [Fact]
        public async Task SuggestSteerDuringAReply_DoesNotCancelIt()
        {
            using var server = new FakeSseServer();
            using var session = NewSession(server, maxReplyTokens: 0); // no length cut either
            int steered = 0;
            server.BeforeChatResponse = () =>
            {
                if (Interlocked.Exchange(ref steered, 1) == 0)
                    session.EnqueueSteer("also check the tests", SteerMode.Suggest);
                return Task.CompletedTask;
            };
            // Fill the queue BEFORE starting the turn (see the override test above).
            server.SseQueue.Add(ListFiles); // completes: the suggest folds in at the boundary
            server.SseQueue.Add(Done);

            var result = await session.RunTurnAsync("Do the thing.", transcriptPath: TranscriptPath);

            Assert.Null(result.Error);
            Assert.False(result.Cancelled);
            Assert.DoesNotContain("[STEER] override cancelled the in-flight model reply.", Transcript(), StringComparison.Ordinal);
            Assert.Contains("also check the tests", Requests(server)[1], StringComparison.Ordinal);
        }

        [Fact]
        public async Task ToolCallHeartbeat_FiresDuringSilentStreaming()
        {
            using var server = new FakeSseServer();
            using var session = NewSession(server, maxReplyTokens: 0);
            // A 0 s interval trips on the first chunk after the tool call starts,
            // without waiting for wall-clock silence.
            session.ReplyHeartbeatSeconds = 0;

            server.SseQueue.Add(ToolCallArgumentRunaway(5));
            server.SseQueue.Add(Done);

            var result = await session.RunTurnAsync("Write a file.", transcriptPath: TranscriptPath);

            Assert.Null(result.Error);
            Assert.Matches(@"\[LLM\] writing a tool call\.\.\. ~\d+ tokens, \d+s into this response",
                Transcript());
        }

        // The override lands during EnsureConnectionHealthAsync, before the chat
        // POST. The send's health probe rethrows the reply token's cancellation, and
        // only because the send is awaited inside the try does the job go on: the
        // steer folds into the next request exactly once.
        [Fact]
        public async Task OverrideDuringTheHealthProbe_JobGoesOn_SteerInNextRequestOnce()
        {
            using var server = new FakeSseServer();
            using var session = NewSession(server);
            int steered = 0;
            server.BeforeGetResponse = () =>
            {
                // One-shot: the follow-up request probes again, and a second steer
                // would cancel it too.
                if (Interlocked.Exchange(ref steered, 1) == 0)
                    session.EnqueueSteer("probe-time redirect", SteerMode.Override);
                return Task.CompletedTask;
            };
            server.SseQueue.Add(Done);

            var result = await session.RunTurnAsync("Probe-time work.", transcriptPath: TranscriptPath);

            Assert.Null(result.Error);
            Assert.False(result.Cancelled);
            Assert.Equal(0, result.ReplyLengthCutoffs);
            // The cut iteration counts, then the folded request: two iterations.
            Assert.Equal(2, result.Iterations);
            Assert.Contains("[STEER] override cancelled the in-flight model reply.", Transcript(), StringComparison.Ordinal);
            var requests = Requests(server);
            Assert.Single(requests);
            var users = UserMessages(requests[0]);
            Assert.Equal(1, CountOccurrences(users[^1], "probe-time redirect"));
            Assert.Contains("[CALLER STEER — override]", users[^1], StringComparison.Ordinal);
        }

        // An override after some chunks credits the chunks that arrived; an
        // override before the headers of the SECOND request credits 0 for it — the
        // previous reply's count must not be added again.
        [Fact]
        public async Task OverrideMidStreamThenBeforeHeaders_TokensOutCountsEachReplyOnce()
        {
            using var server = new FakeSseServer();
            using var session = NewSession(server, maxReplyTokens: 0); // no length cut
            int chunked = 0;
            server.AfterFirstChunk = async () =>
            {
                if (Interlocked.Exchange(ref chunked, 1) == 0)
                {
                    // Wait until the client has actually processed the first chunk
                    // (streamDataSeen), then steer: only that chunk is credited.
                    DateTime deadline = DateTime.UtcNow.AddSeconds(10);
                    while (DateTime.UtcNow < deadline && session.LiveGeneratedTokensForTest < 1)
                        await Task.Delay(5);
                    session.EnqueueSteer("first redirect", SteerMode.Override);
                }
            };
            int held = 0;
            server.BeforeChatResponse = () =>
            {
                // Second request only, exactly once: a steer on every request
                // would cut every request before headers and spin the loop.
                if (server.ChatPostCount >= 2 && Interlocked.Exchange(ref held, 1) == 0)
                    session.EnqueueSteer("second redirect", SteerMode.Override);
                return Task.CompletedTask;
            };
            // First request: one reasoning chunk, then held for the cut. The hook
            // steers before the rest of the payload is written, so only that chunk
            // is ever processed.
            server.SseQueue.Add(ReasoningChunks(1) + ListFiles);
            server.SseQueue.Add(Done);

            var result = await session.RunTurnAsync("Token accounting.", transcriptPath: TranscriptPath);

            Assert.Null(result.Error);
            Assert.False(result.Cancelled);
            Assert.Equal(0, result.ReplyLengthCutoffs);
            // Exactly the one chunk that arrived before the first cut. The second
            // request never streamed, so it adds 0 — not the previous reply's 1.
            Assert.Equal(1, result.TokensOut);
            var requests = Requests(server);
            // Request 1 cut mid-stream, request 2 cut before headers, request 3
            // completes: the second steer lands in request 3's prompt.
            Assert.Equal(3, requests.Count);
            Assert.Contains("first redirect", requests[1], StringComparison.Ordinal);
            Assert.DoesNotContain("second redirect", requests[1], StringComparison.Ordinal);
            Assert.Contains("second redirect", requests[2], StringComparison.Ordinal);
            Assert.Equal(3, result.Iterations); // two cuts, one completion
        }

        // An override the next boundary would refuse (last iteration) during a
        // reply does not cut it — the reply completes and the tool call runs.
        [Fact]
        public async Task OverrideRefusedAtNextBoundary_DoesNotCutTheReply()
        {
            using var server = new FakeSseServer();
            using var session = NewSession(server, maxReplyTokens: 0);
            session.SetMaxDepth(1);
            int steered = 0;
            server.BeforeChatResponse = () =>
            {
                if (Interlocked.Exchange(ref steered, 1) == 0)
                    session.EnqueueSteer("refused redirect", SteerMode.Override);
                return Task.CompletedTask;
            };
            server.SseQueue.Add(ListFiles); // completes: the override is refused at the next boundary
            server.SseQueue.Add(Done);

            var result = await session.RunTurnAsync("Refused override work.", transcriptPath: TranscriptPath);

            Assert.Null(result.Error);
            Assert.False(result.Cancelled);
            Assert.Equal(0, result.ReplyLengthCutoffs);
            Assert.DoesNotContain("[STEER] override cancelled the in-flight model reply.", Transcript(), StringComparison.Ordinal);
            // The reply was not cut: it completed and the next boundary rejected
            // the override as last-iteration instead of folding it.
            Assert.Contains(result.Actions, a => a.Kind == "steer_rejected" && a.Detail.Contains("refused redirect", StringComparison.Ordinal));
            Assert.DoesNotContain(result.Actions, a => a.Kind == "steer");
        }

        // A limit cut with a steer pending: one cut, the steer is not lost — the
        // next request carries both the harness note and the steer.
        [Fact]
        public async Task LimitCutWithSteerPending_OneCut_SteerNotLost()
        {
            using var server = new FakeSseServer();
            using var session = NewSession(server);
            int steered = 0;
            server.AfterFirstChunk = () =>
            {
                // A suggest does not cancel; the length limit still cuts the reply.
                if (Interlocked.Exchange(ref steered, 1) == 0)
                    session.EnqueueSteer("keep the steer with the cut", SteerMode.Suggest);
                return Task.CompletedTask;
            };
            server.SseQueue.Add(ReasoningRunaway(30));
            server.SseQueue.Add(Done);

            var result = await session.RunTurnAsync("Cut with steer pending.", transcriptPath: TranscriptPath);

            Assert.Null(result.Error);
            Assert.False(result.Cancelled);
            Assert.Equal(1, result.ReplyLengthCutoffs);
            var requests = Requests(server);
            Assert.Equal(2, requests.Count);
            Assert.Contains("cut off after about", requests[1], StringComparison.Ordinal);
            Assert.Contains("keep the steer with the cut", requests[1], StringComparison.Ordinal);
            Assert.Equal(1, CountOccurrences(requests[1], "keep the steer with the cut"));
        }

        // Job cancel together with a cut: the result is Cancelled and the cut is
        // never counted — the runCts check in the catch must win over the recorded
        // limit cut. The heartbeat line proves the cut was recorded first: it fires
        // only when the live token count has passed the limit, and cancelling the
        // job from there lands after the cut, on the same reply.
        [Fact]
        public async Task JobCancelTogetherWithALimitCut_IsCancelled_AndTheCutIsNotCounted()
        {
            using var server = new FakeSseServer();
            using var cts = new CancellationTokenSource();
            using var session = NewSession(server);
            session.ReplyHeartbeatSeconds = 0;
            int cancelled = 0;
            Action<string> progress = text =>
            {
                // The heartbeat only fires on a chunk once the live count has
                // passed the limit (the handler checks before counting, so by
                // the time a line goes out the cut is recorded) — cancelling
                // here lands after the cut, on the same reply.
                if (text.Contains("[LLM] writing a tool call... ~", StringComparison.Ordinal)
                    && session.LiveGeneratedTokensForTest > Limit
                    && Interlocked.Exchange(ref cancelled, 1) == 0)
                    cts.Cancel();
            };
            server.SseQueue.Add(ToolCallArgumentRunaway(60));

            var result = await session.RunTurnAsync("Cut and cancel.", transcriptPath: TranscriptPath,
                progress: progress, ct: cts.Token);

            Assert.True(result.Cancelled);
            Assert.Equal(0, result.ReplyLengthCutoffs);
            Assert.False(result.RunawayReplyStopped);
            Assert.DoesNotContain(result.Actions, a => a.Kind == "harness_note");
        }

        // A limit cut with an override landing at the same point: one cut only,
        // and the steer is not lost — it folds into the next request.
        [Fact]
        public async Task LimitCutWithOverrideAtTheSamePoint_OneCut_SteerNotLost()
        {
            using var server = new FakeSseServer();
            using var session = NewSession(server);
            session.ReplyHeartbeatSeconds = 0;
            int steered = 0;
            Action<string> progress = text =>
            {
                // Only steer once the live count has passed the limit, so the
                // limit cut records first and the steer lands on the cut reply.
                if (text.Contains("[LLM] writing a tool call... ~", StringComparison.Ordinal)
                    && session.LiveGeneratedTokensForTest > Limit
                    && Interlocked.Exchange(ref steered, 1) == 0)
                    session.EnqueueSteer("redirect after the cut", SteerMode.Override);
            };
            server.SseQueue.Add(ToolCallArgumentRunaway(60));
            server.SseQueue.Add(Done);

            var result = await session.RunTurnAsync("Cut with override pending.", transcriptPath: TranscriptPath,
                progress: progress);

            Assert.Null(result.Error);
            Assert.False(result.Cancelled);
            // The limit cut recorded first; the steer arriving at the same point
            // must not double-count it.
            Assert.Equal(1, result.ReplyLengthCutoffs);
            var requests = Requests(server);
            Assert.Equal(2, requests.Count);
            Assert.Contains("redirect after the cut", requests[1], StringComparison.Ordinal);
            Assert.Equal(1, CountOccurrences(requests[1], "redirect after the cut"));
        }

        // The cut request's prompt appears in the next request exactly once, no
        // request carries an empty user message, and an H-71 carry note taken by
        // the cut request is not resent after the cut.
        [Fact]
        public async Task CutRequestPromptOnce_NoEmptyUserMessage_H71NoteNotResent()
        {
            using var server = new FakeSseServer();
            // Thinking on: the first reply's reasoning ends with the H-71 marker, so
            // the second request carries a carry note. That request is cut by the
            // limit; the note was taken by it, so the third request must not repeat it.
            using var session = NewSession(server, showLlmThinking: true);
            server.SseQueue.Add(ReasoningChunks(3)
                + "data: {\"choices\":[{\"delta\":{\"reasoning_content\":\"I have thought about this long enough; decide.\"}}]}\n\n"
                + ListFiles);
            server.SseQueue.Add(ReasoningRunaway(30)); // cut: carries the H-71 note, cut request
            server.SseQueue.Add(Done);

            var result = await session.RunTurnAsync("Unique prompt marker ZQX-7.", transcriptPath: TranscriptPath);

            Assert.Null(result.Error);
            Assert.False(result.Cancelled);
            Assert.Equal(1, result.ReplyLengthCutoffs);
            var requests = Requests(server);
            Assert.Equal(3, requests.Count);
            foreach (string body in requests)
                Assert.All(UserMessages(body), m => Assert.False(string.IsNullOrWhiteSpace(m)));
            // The cut request's prompt (the initial task prompt) is in the next
            // request exactly once — its history copy, not a resend.
            Assert.Equal(1, CountOccurrences(string.Join("\n", UserMessages(requests[2])), "Unique prompt marker ZQX-7."));
            // The H-71 note reached the cut request and was not resent after it.
            Assert.Contains("Your previous reasoning was cut off by the thinking budget", requests[1], StringComparison.Ordinal);
            Assert.DoesNotContain("Your previous reasoning was cut off by the thinking budget", requests[2], StringComparison.Ordinal);
            // The cut request itself carries the cut note, once.
            Assert.Contains("cut off after about", requests[2], StringComparison.Ordinal);
        }

        // The override lands on the terminal status line, which SendMessageAsync
        // emits AFTER storing the assistant message and BEFORE calling onComplete.
        // The reply is already in history with its tool call; treating it as cut
        // would lose the tool call. The fake never sets a server context size, so
        // the "[LLM] … tok" line is the first "\n[LLM] " line of the send — the
        // "[CONTEXT]" budget lines are gated on a server-reported size.
        [Fact]
        public async Task OverrideOnTheTerminalStatusLine_ReplyAlreadyStored_ToolCallRuns()
        {
            using var server = new FakeSseServer();
            // ShowContextBudget gates the terminal "[LLM] … tok" status line.
            using var session = NewSession(server, maxReplyTokens: 0, showContextBudget: true);
            int steered = 0;
            Action<string> progress = text =>
            {
                if (text.StartsWith("\n[LLM] ", StringComparison.Ordinal)
                    && Interlocked.Exchange(ref steered, 1) == 0)
                    session.EnqueueSteer("status-line redirect", SteerMode.Override);
            };
            server.SseQueue.Add(FakeSseServer.BuildTimedToolCallSse("list_files",
                "{\"glob\":\"*.txt\"}", 100, 0, 5));
            server.SseQueue.Add(Done);

            var result = await session.RunTurnAsync("Status-line work.", transcriptPath: TranscriptPath,
                progress: progress);

            Assert.Null(result.Error);
            Assert.False(result.Cancelled);
            Assert.Equal(0, result.ReplyLengthCutoffs);
            // The override was accepted and the watch cancelled, but there is no
            // await between the status line and onComplete, so the reply still
            // completes: the tool call runs and the steer folds at the next
            // boundary instead of cutting the reply.
            var requests = Requests(server);
            Assert.Equal(2, requests.Count);
            Assert.Contains("\"role\":\"tool\"", requests[1], StringComparison.Ordinal);
            Assert.Contains("status-line redirect", requests[1], StringComparison.Ordinal);
        }

        // Mid-drain: an override enqueued while the drain folds a pending steer
        // into the prompt must not cancel the reply that is about to carry it —
        // the watch is not yet published when the fold line goes out.
        [Fact]
        public async Task OverrideMidDrain_DoesNotCancelTheReplyCarryingTheDrainedSteer()
        {
            using var server = new FakeSseServer();
            using var session = NewSession(server, maxReplyTokens: 0);
            // Seed a pending suggest during request 1's stream so iteration 2's
            // drain takes it; steering on the fold line lands before the watch is
            // published. The second reply is not cut, so its tool result lands in
            // request 3 and the override folds there instead.
            int seeded = 0, steered = 0;
            server.AfterFirstChunk = () =>
            {
                if (server.ChatPostCount == 1 && Interlocked.Exchange(ref seeded, 1) == 0)
                    session.EnqueueSteer("drained suggestion", SteerMode.Suggest);
                return Task.CompletedTask;
            };
            Action<string> progress = text =>
            {
                if (text.Contains("folded into the prompt at this iteration boundary.", StringComparison.Ordinal)
                    && Interlocked.Exchange(ref steered, 1) == 0)
                    session.EnqueueSteer("mid-drain redirect", SteerMode.Override);
            };
            server.SseQueue.Add(ListFiles);
            server.SseQueue.Add(ListFiles);
            server.SseQueue.Add(Done);

            var result = await session.RunTurnAsync("Mid-drain work.", transcriptPath: TranscriptPath,
                progress: progress);

            Assert.Null(result.Error);
            Assert.False(result.Cancelled);
            Assert.Equal(0, result.ReplyLengthCutoffs);
            Assert.DoesNotContain("[STEER] override cancelled the in-flight model reply.", Transcript(), StringComparison.Ordinal);
            var requests = Requests(server);
            Assert.Equal(3, requests.Count);
            Assert.Contains("\"role\":\"tool\"", requests[1], StringComparison.Ordinal);
            Assert.Contains("drained suggestion", requests[1], StringComparison.Ordinal);
            Assert.Contains("\"role\":\"tool\"", requests[2], StringComparison.Ordinal);
            Assert.Contains("mid-drain redirect", requests[2], StringComparison.Ordinal);
        }
    }
}
