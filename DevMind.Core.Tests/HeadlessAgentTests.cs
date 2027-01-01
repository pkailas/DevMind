// File: HeadlessAgentTests.cs  v1.0
// Copyright (c) iOnline Consulting LLC. All rights reserved.
//
// Tests for the headless delegation stack (BufferedAgenticHost + HeadlessAgent):
//   * scripted multi-iteration turn against FakeSseServer — a native create_file
//     tool call followed by a final text answer: the loop terminates, the file
//     lands on disk, the action journal records it, the transcript is written,
//     and NOTHING is printed to Console (stdout is JSON-RPC in the MCP process).
//   * depth cap — a model that tool-calls forever stops at AgenticLoopMaxDepth.
//   * unreachable endpoint — reported in result.Error, never thrown.

using System.Text;
using Xunit;

namespace DevMind.Core.Tests
{
    public class HeadlessAgentTests : IDisposable
    {
        private readonly string _dir;

        public HeadlessAgentTests()
        {
            _dir = Path.Combine(Path.GetTempPath(), $"devmind_headless_{Guid.NewGuid():N}");
            Directory.CreateDirectory(_dir);
        }

        public void Dispose() => Directory.Delete(_dir, recursive: true);

        /// <summary>
        /// Path handed to every HeadlessSession/HeadlessAgent call below as
        /// <c>promptFilePath</c>. It points inside this test's fresh temp dir and is never
        /// created, so <see cref="SystemPromptFile.LoadFrom"/> returns null and
        /// BuildSystemPrompt falls back to <c>options.SystemPrompt</c> — the hermetic
        /// default. Without it the seam defaults to <see cref="SystemPromptFile.Path"/> and
        /// these tests would assemble their prompt from the DEVELOPER'S real
        /// %APPDATA%\devmind\system-prompt.md, making the suite's result a property of the
        /// machine it runs on. See HeadlessPromptIsolationTests for the proof that this
        /// seam, not the real file, decides what reaches the request.
        /// </summary>
        private string NoPromptFile => Path.Combine(_dir, "no-system-prompt.md");

        // The chat request carries the whole conversation, so a re-trigger message stays
        // in the body of every LATER request too. "Contains" on raw bodies therefore
        // measures message INSTANCES in the conversation, not the number of requests in
        // which the text first appears (request i carries the messages of 1..i).
        private static int CountOccurrences(string haystack, string needle)
        {
            int count = 0, i = 0;
            while ((i = haystack.IndexOf(needle, i, StringComparison.Ordinal)) >= 0)
            {
                count++;
                i += needle.Length;
            }
            return count;
        }

        private static HeadlessOptions Options(int maxDepth = 5) => new HeadlessOptions
        {
            RequestTimeoutMinutes = 1,
            FirstTokenTimeoutMinutes = 1,
            ManualContextSize = 32768, // skip context probes (same as FakeLlmOptions)
            AgenticLoopMaxDepth = maxDepth,
        };

        private sealed class ConsoleGuard : IDisposable
        {
            private readonly TextWriter _prevOut;
            private readonly StringWriter _captured = new StringWriter();
            public ConsoleGuard() { _prevOut = Console.Out; Console.SetOut(_captured); }
            public string Captured => _captured.ToString();
            public void Dispose() => Console.SetOut(_prevOut);
        }

        [Fact]
        public async Task RunAsync_ToolCallThenAnswer_WritesFileJournalsAndTerminates()
        {
            using var server = new FakeSseServer();
            server.SseQueue.Add(FakeSseServer.BuildToolCallSse("create_file",
                "{\"filename\":\"hello.txt\",\"content\":\"hello from devmind\"}"));
            // A well-behaved model ends with task_done — the answer travels in its
            // summary argument (plain prose instead triggers LoopDriver's one-shot
            // "call task_done" re-prompt, costing an extra iteration).
            server.SseQueue.Add(FakeSseServer.BuildToolCallSse("task_done",
                "{\"summary\":\"Created hello.txt as requested.\"}"));

            string? prior = Environment.GetEnvironmentVariable("DEVMIND_SERVER_TYPE");
            Environment.SetEnvironmentVariable("DEVMIND_SERVER_TYPE", "llama");
            string transcriptPath = Path.Combine(_dir, "transcript.log");
            var progress = new StringBuilder();
            try
            {
                using var console = new ConsoleGuard();
                var result = await HeadlessAgent.RunAsync(
                    "Create hello.txt containing a greeting.",
                    Options(), server.BaseUrl, apiKey: null!,
                    workingDirectory: _dir,
                    buildCommand: "dotnet build",   // explicit: keep BuildCommandResolver off the disk
                    transcriptPath: transcriptPath,
                    progress: chunk => progress.Append(chunk),
                    ct: CancellationToken.None,
                    promptFilePath: NoPromptFile);

                Assert.Equal("", console.Captured);                    // NOTHING on stdout
                Assert.Null(result.Error);
                Assert.False(result.Cancelled);
                Assert.False(result.HitDepthCap);
                Assert.Equal(2, result.Iterations);                    // tool turn + task_done turn
                Assert.Equal("Created hello.txt as requested.", result.Answer); // from task_done summary

                // The tool actually executed inside the working directory.
                Assert.Equal("hello from devmind", File.ReadAllText(Path.Combine(_dir, "hello.txt")));

                // Journal records the save with the full path.
                var save = Assert.Single(result.Actions, a => a.Kind == "save");
                Assert.Contains("hello.txt", save.Detail);
                Assert.True(save.Success);

                // Transcript written and streamed via progress.
                Assert.Equal(transcriptPath, result.TranscriptPath);
                string transcript = File.ReadAllText(transcriptPath);
                Assert.Contains("[FILE] Saved hello.txt", transcript);
                Assert.Contains("[AGENTIC] Task complete.", transcript);
                Assert.Equal(transcript, progress.ToString());
            }
            finally
            {
                Environment.SetEnvironmentVariable("DEVMIND_SERVER_TYPE", prior);
            }
        }

        [Fact]
        public async Task Session_SecondTurn_CarriesFirstTurnConversation()
        {
            using var server = new FakeSseServer();
            // Turn 1: create a file, then task_done.
            server.SseQueue.Add(FakeSseServer.BuildToolCallSse("create_file",
                "{\"filename\":\"alpha.txt\",\"content\":\"alpha content\"}"));
            server.SseQueue.Add(FakeSseServer.BuildToolCallSse("task_done",
                "{\"summary\":\"Wrote alpha.txt.\"}"));
            // Turn 2 (continuation): immediately done.
            server.SseQueue.Add(FakeSseServer.BuildToolCallSse("task_done",
                "{\"summary\":\"Nothing left to do.\"}"));

            string? prior = Environment.GetEnvironmentVariable("DEVMIND_SERVER_TYPE");
            Environment.SetEnvironmentVariable("DEVMIND_SERVER_TYPE", "llama");
            try
            {
                using var console = new ConsoleGuard();
                using var session = new HeadlessSession(Options(), server.BaseUrl, apiKey: null!,
                    workingDirectory: _dir, buildCommand: "dotnet build",
                    promptFilePath: NoPromptFile);

                var first = await session.RunTurnAsync("Create alpha.txt with some content.");
                Assert.Null(first.Error);
                Assert.Equal("Wrote alpha.txt.", first.Answer);
                Assert.Single(first.Actions, a => a.Kind == "save");

                var second = await session.RunTurnAsync("continue");
                Assert.Null(second.Error);
                Assert.Equal("Nothing left to do.", second.Answer);
                Assert.Empty(second.Actions); // journal is per-turn

                // The continuation request must carry the FIRST turn's conversation:
                // its prompt, its tool activity, and the bare "continue" itself.
                Assert.Equal(3, server.RequestBodies.Count);
                string continuationRequest = server.RequestBodies[2];
                Assert.Contains("alpha.txt", continuationRequest);
                Assert.Contains("continue", continuationRequest);
                Assert.Equal("", console.Captured);
            }
            finally
            {
                Environment.SetEnvironmentVariable("DEVMIND_SERVER_TYPE", prior);
            }
        }

        [Fact]
        public async Task RunAsync_ModelToolCallsForever_StopsAtDepthCap()
        {
            using var server = new FakeSseServer { RepeatLastWhenExhausted = true };
            server.SseQueue.Add(FakeSseServer.BuildToolCallSse("run_shell",
                "{\"command\":\"echo looping\"}"));

            string? prior = Environment.GetEnvironmentVariable("DEVMIND_SERVER_TYPE");
            Environment.SetEnvironmentVariable("DEVMIND_SERVER_TYPE", "llama");
            try
            {
                using var console = new ConsoleGuard();
                var result = await HeadlessAgent.RunAsync(
                    "Loop forever.", Options(maxDepth: 2), server.BaseUrl, apiKey: null!,
                    workingDirectory: _dir, buildCommand: "dotnet build",
                    ct: CancellationToken.None,
                    promptFilePath: NoPromptFile);

                Assert.Equal("", console.Captured);
                Assert.Null(result.Error);
                Assert.True(result.HitDepthCap);
                Assert.True(result.Iterations >= 2 && result.Iterations <= 3,
                    $"iterations {result.Iterations}");
                Assert.Contains(result.Actions, a => a.Kind == "shell" && a.Detail.Contains("echo looping"));
            }
            finally
            {
                Environment.SetEnvironmentVariable("DEVMIND_SERVER_TYPE", prior);
            }
        }

        [Fact]
        public async Task RunAsync_LastIterationBeforeCap_SendsFinishUpDirective()
        {
            // Finish-up reserve (LoopDriver "Finish-up reserve" block): when the re-trigger
            // message starts the LAST iteration before AgenticLoopMaxDepth, it is replaced
            // with a "write your final summary now" directive instead of the neutral
            // continue nudge. With maxDepth=3 and an eternally tool-calling model, the
            // directive must appear in EXACTLY ONE request body — the one that starts
            // iteration 3/3 (sent right after AgenticDepth is incremented to 3) — and in
            // none before it.
            using var server = new FakeSseServer { RepeatLastWhenExhausted = true };
            server.SseQueue.Add(FakeSseServer.BuildToolCallSse("run_shell",
                "{\"command\":\"echo looping\"}"));

            string? prior = Environment.GetEnvironmentVariable("DEVMIND_SERVER_TYPE");
            Environment.SetEnvironmentVariable("DEVMIND_SERVER_TYPE", "llama");
            try
            {
                using var console = new ConsoleGuard();
                var result = await HeadlessAgent.RunAsync(
                    "Loop forever.", Options(maxDepth: 3), server.BaseUrl, apiKey: null!,
                    workingDirectory: _dir, buildCommand: "dotnet build",
                    ct: CancellationToken.None,
                    promptFilePath: NoPromptFile);

                Assert.Equal("", console.Captured);
                Assert.Null(result.Error);
                Assert.True(result.HitDepthCap);
                Assert.Contains(result.Actions, a => a.Kind == "shell" && a.Detail.Contains("echo looping"));

                const string directive = "LAST iteration before the 3-iteration cap";
                // The user message is JSON-encoded inside the chat request body, so a
                // raw substring check is safe. The directive must be sent exactly ONCE
                // (the re-trigger that starts iteration 3), so it must occur exactly
                // once in the whole conversation — i.e. only in the FINAL request body
                // (each earlier body is a conversation prefix and must not carry it).
                int total = server.RequestBodies.Sum(b => CountOccurrences(b, directive));
                int lastBody = server.RequestBodies.Count - 1;
                Assert.True(server.RequestBodies[lastBody].Contains(directive),
                    $"expected the final request body to contain {directive}, but none did; " +
                    "bodies' user-message contents: " +
                    string.Join(" | ", server.RequestBodies.Select(b => b.Length)));
                for (int i = 0; i < lastBody; i++)
                    Assert.DoesNotContain(directive, server.RequestBodies[i]);
                Assert.Equal(1, total);
            }
            finally
            {
                Environment.SetEnvironmentVariable("DEVMIND_SERVER_TYPE", prior);
            }
        }

        [Fact]
        public async Task RunAsync_FinishUpDirective_BoundaryAtSmallestCap()
        {
            // Boundary condition for the finish-up reserve at the smallest cap:
            // maxDepth=2, so AgenticDepth == maxDepth holds after the second increment —
            // the directive must ride in the request that STARTS iteration 2/2, exactly once.
            using var server = new FakeSseServer { RepeatLastWhenExhausted = true };
            server.SseQueue.Add(FakeSseServer.BuildToolCallSse("run_shell",
                "{\"command\":\"echo looping\"}"));

            string? prior = Environment.GetEnvironmentVariable("DEVMIND_SERVER_TYPE");
            Environment.SetEnvironmentVariable("DEVMIND_SERVER_TYPE", "llama");
            try
            {
                using var console = new ConsoleGuard();
                var result = await HeadlessAgent.RunAsync(
                    "Loop forever.", Options(maxDepth: 2), server.BaseUrl, apiKey: null!,
                    workingDirectory: _dir, buildCommand: "dotnet build",
                    ct: CancellationToken.None,
                    promptFilePath: NoPromptFile);

                Assert.Equal("", console.Captured);
                Assert.Null(result.Error);
                Assert.True(result.HitDepthCap);
                Assert.Contains(result.Actions, a => a.Kind == "shell" && a.Detail.Contains("echo looping"));

                const string directive = "LAST iteration before the 2-iteration cap";
                // Same conversation-prefix semantics as the maxDepth=3 test: the
                // directive must occur exactly once overall, only in the final body.
                int total = server.RequestBodies.Sum(b => CountOccurrences(b, directive));
                int lastBody = server.RequestBodies.Count - 1;
                Assert.True(server.RequestBodies[lastBody].Contains(directive),
                    $"expected the final request body to contain {directive}, but none did; " +
                    "bodies' user-message contents: " +
                    string.Join(" | ", server.RequestBodies.Select(b => b.Length)));
                for (int i = 0; i < lastBody; i++)
                    Assert.DoesNotContain(directive, server.RequestBodies[i]);
                Assert.Equal(1, total);
            }
            finally
            {
                Environment.SetEnvironmentVariable("DEVMIND_SERVER_TYPE", prior);
            }
        }

        [Fact]
        public async Task RunAsync_ProseQuestionsThenAskCaller_ReportsNeedsInput()
        {
            // The signalling gap, end-to-end: the agent does some work, then ends in PROSE
            // with open questions (no terminal tool call). LoopDriver's one-shot re-prompt
            // (task_done vs ask_caller) nudges the decision; here the model calls ask_caller,
            // so the caller-visible state is needs_input — NOT done with questions buried in
            // the answer. This is the outcome the MCP job runner surfaces as needs_input.
            using var server = new FakeSseServer();
            // Iteration 1: do some real work (file tool → loop is inside an agentic cycle).
            server.SseQueue.Add(FakeSseServer.BuildToolCallSse("create_file",
                "{\"filename\":\"notes.txt\",\"content\":\"draft\"}"));
            // Iteration 2: prose ending with questions, NO terminal tool (the 2-of-4 bug).
            // Avoids the Layer-2 narration-claim signals so it hits the prose-finish gate.
            server.SseQueue.Add(FakeSseServer.BuildTextSse(
                "Before I proceed, I need to clarify two things: " +
                "1. Should the endpoint use SQL or an ORM? " +
                "2. What authentication is expected for this service?"));
            // Iteration 3: nudged by the re-prompt, the model pauses for the caller.
            server.SseQueue.Add(FakeSseServer.BuildToolCallSse("ask_caller",
                "{\"questions\":\"1. Should the endpoint use SQL or an ORM? 2. What authentication is expected?\",\"tried\":\"Read the brief and the existing endpoint code.\"}"));

            string? prior = Environment.GetEnvironmentVariable("DEVMIND_SERVER_TYPE");
            Environment.SetEnvironmentVariable("DEVMIND_SERVER_TYPE", "llama");
            try
            {
                using var console = new ConsoleGuard();
                var result = await HeadlessAgent.RunAsync(
                    "Scaffold an endpoint and note any open questions.",
                    Options(maxDepth: 8), server.BaseUrl, apiKey: null!,
                    workingDirectory: _dir, buildCommand: "dotnet build",
                    ct: CancellationToken.None,
                    promptFilePath: NoPromptFile);

                Assert.Equal("", console.Captured);
                Assert.Null(result.Error);
                Assert.False(result.Cancelled);
                Assert.False(result.HitDepthCap);
                // 3 LLM calls: file work → prose questions → ask_caller.
                Assert.Equal(3, result.Iterations);
                // The caller-visible contract: the run PAUSES for input, it is not "done".
                Assert.True(result.NeedsInput);
                Assert.Contains("Should the endpoint use SQL or an ORM?", result.Answer);
            }
            finally
            {
                Environment.SetEnvironmentVariable("DEVMIND_SERVER_TYPE", prior);
            }
        }

        [Fact]
        public async Task RunAsync_NarrationStall_FollowUpRequestSendsForcedToolChoiceThenClears()
        {
            // The flag round-trip, end-to-end. A headless model that does some real work
            // and then STALLS in a narration claim ("let me check the build") with no tool
            // call trips LoopDriver's Layer 2 narration retry, which re-issues the turn
            // with forceToolChoiceRequired=true. RunTurnAsync must forward that onto the
            // FOLLOW-UP request as tool_choice="required" — the only way it can be forced
            // here, since tool results already exist and cold-start (Layer 1) is off.
            // The next normal iteration (task_done) must send tool_choice="auto" again:
            // the flag is ASSIGNED per re-trigger, so it must not latch.
            using var server = new FakeSseServer();
            // 1. Real work: a file tool → agentic cycle starts, tool results enter context.
            server.SseQueue.Add(FakeSseServer.BuildToolCallSse("create_file",
                "{\"filename\":\"notes.txt\",\"content\":\"draft\"}"));
            // 2. Narration stall: matches the announced_action claim pattern ("let me check").
            server.SseQueue.Add(FakeSseServer.BuildTextSse(
                "The change is in place, so let me check the build to confirm nothing broke."));
            // 3. The forced retry: this body must carry tool_choice=\"required\" (the fix).
            server.SseQueue.Add(FakeSseServer.BuildToolCallSse("run_shell",
                "{\"command\":\"echo build\"}"));
            // 4. Normal iteration: tool results exist and no retry is pending — the flag
            //    must be CLEARED, so this body must carry tool_choice=\"auto\".
            server.SseQueue.Add(FakeSseServer.BuildToolCallSse("task_done",
                "{\"summary\":\"Done.\"}"));

            string? prior = Environment.GetEnvironmentVariable("DEVMIND_SERVER_TYPE");
            Environment.SetEnvironmentVariable("DEVMIND_SERVER_TYPE", "llama");
            try
            {
                using var console = new ConsoleGuard();
                var result = await HeadlessAgent.RunAsync(
                    "Create notes.txt and check the build.",
                    Options(maxDepth: 8), server.BaseUrl, apiKey: null!,
                    workingDirectory: _dir, buildCommand: "dotnet build",
                    ct: CancellationToken.None,
                    promptFilePath: NoPromptFile);

                Assert.Equal("", console.Captured);
                Assert.Null(result.Error);
                Assert.False(result.Cancelled);
                Assert.Equal(4, result.Iterations);
                Assert.Equal(4, server.RequestBodies.Count);

                // LlmClient always emits tool_choice: cold-start (zero tool results) sends
                // \"required\", established rhythm sends \"auto\" — so a mid-session
                // \"required\" below can ONLY come from the forwarded narration-retry flag.
                Assert.Contains("\"tool_choice\":\"required\"", server.RequestBodies[0]); // cold start
                Assert.Contains("\"tool_choice\":\"auto\"",     server.RequestBodies[1]); // post-tool, no retry
                Assert.Contains("\"tool_choice\":\"required\"", server.RequestBodies[2]); // narration retry — THE FIX
                Assert.Contains("\"tool_choice\":\"auto\"",     server.RequestBodies[3]); // flag cleared — no latch
            }
            finally
            {
                Environment.SetEnvironmentVariable("DEVMIND_SERVER_TYPE", prior);
            }
        }

        [Fact]
        public async Task RunAsync_NarrationClaimAfterForcedRetry_SendsNoSecondForcedRequest()
        {
            // Reset semantics on the retry's own follow-up: if the model still answers the
            // forced retry in a narration claim (one retry per turn is the guard's cap), the
            // turn terminates and NO further request issues a forced tool choice — a
            // latching flag would instead force it again on the next re-trigger.
            using var server = new FakeSseServer();
            server.SseQueue.Add(FakeSseServer.BuildToolCallSse("create_file",
                "{\"filename\":\"notes.txt\",\"content\":\"draft\"}"));
            server.SseQueue.Add(FakeSseServer.BuildTextSse(
                "The change is in place, so let me check the build to confirm nothing broke."));
            // The forced retry STILL returns a claim ("0 errors") with no tool call.
            // NarrationRetryUsed is already spent, so the driver falls through to the
            // one-shot ProseFinish re-prompt (not a second forced retry — the flag reset
            // is exactly what we are asserting). The model then ends the turn.
            server.SseQueue.Add(FakeSseServer.BuildTextSse(
                "build: 0 errors, everything looks good, nothing else to do."));
            server.SseQueue.Add(FakeSseServer.BuildToolCallSse("task_done",
                "{\"summary\":\"Done.\"}"));

            string? prior = Environment.GetEnvironmentVariable("DEVMIND_SERVER_TYPE");
            Environment.SetEnvironmentVariable("DEVMIND_SERVER_TYPE", "llama");
            try
            {
                using var console = new ConsoleGuard();
                var result = await HeadlessAgent.RunAsync(
                    "Create notes.txt and check the build.",
                    Options(maxDepth: 8), server.BaseUrl, apiKey: null!,
                    workingDirectory: _dir, buildCommand: "dotnet build",
                    ct: CancellationToken.None,
                    promptFilePath: NoPromptFile);

                Assert.Equal("", console.Captured);
                Assert.Null(result.Error);
                Assert.Equal(4, result.Iterations);
                Assert.Equal(4, server.RequestBodies.Count);

                // Exactly TWO forced requests: cold start + the single narration retry.
                // The retry's follow-ups (ProseFinish re-prompt, task_done) must send
                // \"auto\" — a latching flag would force them too.
                Assert.Contains("\"tool_choice\":\"required\"", server.RequestBodies[0]); // cold start
                Assert.Contains("\"tool_choice\":\"auto\"",     server.RequestBodies[1]); // post-tool, pre-retry
                Assert.Contains("\"tool_choice\":\"required\"", server.RequestBodies[2]); // the one narration retry
                Assert.Contains("\"tool_choice\":\"auto\"",     server.RequestBodies[3]); // flag cleared — no latch
                Assert.Equal(2, server.RequestBodies.Count(
                    b => b.Contains("\"tool_choice\":\"required\"")));
            }
            finally
            {
                Environment.SetEnvironmentVariable("DEVMIND_SERVER_TYPE", prior);
            }
        }

        [Fact]
        public async Task RestrictedHost_BlocksWritesOutsideWorkingDirectory()
        {
            // Regression: a live headless run hallucinated /home/user/greeting.txt —
            // rooted, so it bypassed working-dir resolution and landed in C:\home\user.
            var host = new BufferedAgenticHost(_dir) { RestrictWritesToWorkingDirectory = true };
            IAgenticHost agenticHost = host;

            string outside = Path.Combine(Path.GetTempPath(), $"devmind_escape_{Guid.NewGuid():N}.txt");
            string saved = await agenticHost.SaveFileAsync("/home/user/escape.txt", "nope", fromToolCall: true);
            string savedOutside = await agenticHost.SaveFileAsync(outside, "nope", fromToolCall: true);

            Assert.Null(saved);
            Assert.Null(savedOutside);
            Assert.False(File.Exists(outside));
            Assert.False(File.Exists(@"C:\home\user\escape.txt"));
            Assert.Equal(2, host.GetActions().Count(a => a.Kind == "blocked"));

            // Inside the working directory (relative AND absolute) still works.
            Assert.NotNull(await agenticHost.SaveFileAsync("inside.txt", "yes", fromToolCall: true));
            Assert.NotNull(await agenticHost.SaveFileAsync(Path.Combine(_dir, "inside2.txt"), "yes", fromToolCall: true));
            Assert.True(File.Exists(Path.Combine(_dir, "inside.txt")));
            Assert.True(File.Exists(Path.Combine(_dir, "inside2.txt")));
        }

        [Fact]
        public async Task RunAsync_EndpointUnreachable_ReportsErrorInResult()
        {
            string? prior = Environment.GetEnvironmentVariable("DEVMIND_SERVER_TYPE");
            Environment.SetEnvironmentVariable("DEVMIND_SERVER_TYPE", "llama");
            try
            {
                using var console = new ConsoleGuard();
                // Accept-and-reset endpoint: the first request dies in the
                // socket layer at once, instead of paying the ~2 s Windows
                // refused-connection retry on a closed port. The error path
                // under test is the same (a transport failure on the first
                // request); VisionNoteClientTests keeps the really-closed-
                // port keeper for the reachability probe.
                using var dead = new ResettingEndpoint();
                var result = await HeadlessAgent.RunAsync(
                    "Anything.", Options(), dead.BaseUrl + "/v1", apiKey: null!,
                    workingDirectory: _dir, buildCommand: "dotnet build",
                    ct: CancellationToken.None,
                    promptFilePath: NoPromptFile);

                Assert.Equal("", console.Captured);
                Assert.NotNull(result.Error);
                Assert.False(result.HitDepthCap);
            }
            finally
            {
                Environment.SetEnvironmentVariable("DEVMIND_SERVER_TYPE", prior);
            }
        }
    }
}
