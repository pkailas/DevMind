// File: ScratchpadMessageTests.cs  v2.0
// Copyright (c) iOnline Consulting LLC. All rights reserved.
//
// The scratchpad used to be appended into the combined system prompt, which lands in
// _conversationHistory[0]. UpdateSystemPrompt skips the write only when the prompt text is
// byte-identical, and the model is instructed to update its scratchpad at every major
// decision point — so the skip almost never held, history[0] was rewritten nearly every
// turn, and the whole stable prefix (tool catalogue, AGENTS.md, memory index, standing
// rules) was reprocessed. The one part designed to change was invalidating the part
// designed not to.
//
// v2.0 (H-83): moving it out of the system prompt was not enough. It was then removed and
// re-inserted second-to-last on every send, so after an update the copy an engine held sat
// at a position the next prompt no longer had. An engine that can only continue a prompt
// that EXTENDS what it holds (Strata's Qwen4 engine) re-read the whole 120K-210K prompt
// after every scratchpad update. The scratchpad is now append-only: a copy enters history
// once, among the new messages of the request that first carries it, and stays there. The
// deciding property is therefore no longer "the system message is unchanged" but "every
// request is the previous request plus new messages at the end".
//
// These assert on the REQUEST BODIES the server actually received, not on an internal flag
// or a private field: what reaches the wire is what the backend's cache sees, and that is
// the claim being made.

using Newtonsoft.Json.Linq;
using Xunit;

namespace DevMind.Core.Tests
{
    public sealed class ScratchpadMessageTests
    {
        private const string Prompt = "You are a test assistant. Tool catalogue and standing rules go here.";
        private const string UpdateHeader = "--- CURRENT SCRATCHPAD ---";
        private const string ReminderHeader = "--- CURRENT SCRATCHPAD (reminder";

        private static LlmClient NewClient(FakeSseServer server, ILlmOptions? options = null)
        {
            var client = new LlmClient(options ?? new FakeLlmOptions());

            // Both probes skipped, so the only requests the server sees are the sends.
            string? prior = Environment.GetEnvironmentVariable("DEVMIND_SERVER_TYPE");
            Environment.SetEnvironmentVariable("DEVMIND_SERVER_TYPE", "llama");
            try { client.Configure(server.BaseUrl, apiKey: null!); }
            finally { Environment.SetEnvironmentVariable("DEVMIND_SERVER_TYPE", prior); }

            return client;
        }

        private static async Task SendAsync(LlmClient client, string userMessage, string scratchpad)
        {
            var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            client.IncrementTurn();
            await client.SendMessageAsync(
                userMessage,
                onToken: _ => { },
                onComplete: () => done.TrySetResult(true),
                onError: ex => done.TrySetException(ex),
                combinedSystemPrompt: Prompt,
                taskScratchpad: scratchpad);

            Assert.True(await Task.WhenAny(done.Task, Task.Delay(15000)) == done.Task,
                "SendMessageAsync did not complete within 15s");
            await done.Task;
        }

        private static JArray MessagesOf(FakeSseServer server, int requestIndex)
            => (JArray)JObject.Parse(server.RequestBodies[requestIndex])["messages"]!;

        /// <summary>A message’s content as a non-null string; absent content reads as empty.</summary>
        private static string ContentOf(JToken message) => (string?)message["content"] ?? "";

        /// <summary>A message’s role as a non-null string.</summary>
        private static string RoleOf(JToken message) => (string?)message["role"] ?? "";

        /// <summary>The message at <paramref name="fromEnd"/> places from the end (0 = last).</summary>
        private static JToken FromEnd(JArray messages, int fromEnd) => messages[messages.Count - 1 - fromEnd];

        private static bool IsUpdateCopy(JToken m) => ContentOf(m).StartsWith(UpdateHeader, StringComparison.Ordinal);
        private static bool IsReminderCopy(JToken m) => ContentOf(m).StartsWith(ReminderHeader, StringComparison.Ordinal);
        private static bool IsAnyCopy(JToken m) => IsUpdateCopy(m) || IsReminderCopy(m);

        private static int Count(JArray messages, Func<JToken, bool> predicate)
        {
            int n = 0;
            foreach (JToken m in messages) if (predicate(m)) n++;
            return n;
        }

        /// <summary>The content of the latest scratchpad copy (update or reminder), or null.</summary>
        private static string? LatestCopy(JArray messages)
        {
            for (int i = messages.Count - 1; i >= 0; i--)
                if (IsAnyCopy(messages[i])) return ContentOf(messages[i]);
            return null;
        }

        /// <summary>
        /// The append-only claim: <paramref name="next"/> is <paramref name="previous"/>,
        /// message for message and byte for byte, plus new messages at the end. Returns the
        /// new tail so a test can say what was appended.
        /// </summary>
        private static List<JToken> AssertExtends(JArray previous, JArray next)
        {
            Assert.True(next.Count > previous.Count,
                $"the next request has {next.Count} messages, the previous {previous.Count} — it does not extend it");
            for (int i = 0; i < previous.Count; i++)
                Assert.True(previous[i].ToString(Newtonsoft.Json.Formatting.None) == next[i].ToString(Newtonsoft.Json.Formatting.None),
                    $"message {i} changed between requests — the prefix an engine holds is no longer a prefix of the next prompt.\n" +
                    $"before: {previous[i].ToString(Newtonsoft.Json.Formatting.None)}\nafter:  {next[i].ToString(Newtonsoft.Json.Formatting.None)}");
            var tail = new List<JToken>();
            for (int i = previous.Count; i < next.Count; i++) tail.Add(next[i]);
            return tail;
        }

        /// <summary>Options with a context large enough that no budget pass touches the reminder test's history.</summary>
        private sealed class LargeContextOptions : ILlmOptions
        {
            public string SystemPrompt => "You are a test assistant.";
            public string ModelName => "test-model";
            public int RequestTimeoutMinutes => 1;
            public int FirstTokenTimeoutMinutes => 1;
            public bool ShowDebugOutput => false;
            public bool ShowContextBudget => false;
            public bool ShowLlmThinking => false;
            public ContextEvictionMode ContextEviction => ContextEvictionMode.Off;
            public int ManualContextSize => 262_144;
            public LlmServerType ServerType => LlmServerType.LlamaServer;
            public string CustomContextEndpoint => null!;
            public int MicroCompactThreshold => 99;
            public int NearlineIngestThresholdChars => 8_000;
            public bool MicroCompactSummarize => false;
            public bool MicroCompactBrainwash => false;
            public bool AlwaysConfirmPatch => false;
            public ApprovalMode ApprovalMode => ApprovalMode.Auto;
            public int AgenticLoopMaxDepth => 25;
            public int AgenticContextLimitPercent => 0;
        }

        // ── The stable prefix ───────────────────────────────────────────────────

        [Fact]
        public async Task TwoSendsDifferingOnlyInScratchpad_LeaveTheSystemMessageByteIdentical()
        {
            using var server = new FakeSseServer();
            var client = NewClient(server);

            await SendAsync(client, "first", "step 1: read the config");
            await SendAsync(client, "second", "step 1: done\nstep 2: patch the parser");

            Assert.Equal(2, server.RequestBodies.Count);

            JToken first = MessagesOf(server, 0)[0];
            JToken second = MessagesOf(server, 1)[0];

            Assert.Equal("system", RoleOf(first));
            Assert.Equal(ContentOf(first), ContentOf(second));

            // Not vacuous: the scratchpad really did change between the two sends, and the
            // stable prefix really is present in the message that stayed identical.
            Assert.Contains("Tool catalogue and standing rules", ContentOf(first), StringComparison.Ordinal);
            Assert.NotEqual(LatestCopy(MessagesOf(server, 0)), LatestCopy(MessagesOf(server, 1)));
        }

        // ── H-83 (a): an update is a pure append, mid-job ───────────────────────

        // The shape of a real agentic job: the model calls the scratchpad tool, its tool
        // result goes into history, the next request carries the new content. Each request
        // must be the previous one plus new messages at the end, and the copy must be among
        // those new messages — exactly once per update.
        [Fact]
        public async Task AMidJobUpdate_TheNextRequestIsThePreviousOnePlusNewMessagesAtTheEnd()
        {
            using var server = new FakeSseServer();
            server.SseQueue.Add(FakeSseServer.BuildToolCallSse("scratchpad", "{\"content\":\"goal: fix parser\"}"));
            server.SseQueue.Add(FakeSseServer.BuildToolCallSse("scratchpad", "{\"content\":\"goal: fix parser\\nnext: run tests\"}"));
            server.SseQueue.Add(FakeSseServer.BuildToolCallSse("read_file", "{\"filename\":\"Parser.cs\"}"));
            var client = NewClient(server);

            await SendAsync(client, "fix the parser", "");                       // 0: no scratchpad yet
            client.AddToolResultMessage("call_1", "[Scratchpad updated]", "scratchpad");
            await SendAsync(client, "Continue.", "goal: fix parser");            // 1: first update
            client.AddToolResultMessage("call_1", "[Scratchpad updated]", "scratchpad");
            await SendAsync(client, "Continue.", "goal: fix parser\nnext: run tests"); // 2: second update
            client.AddToolResultMessage("call_1", "class Parser {}", "read_file");
            await SendAsync(client, "Continue.", "goal: fix parser\nnext: run tests"); // 3: unchanged

            Assert.Equal(4, server.RequestBodies.Count);
            Assert.Equal(0, Count(MessagesOf(server, 0), IsAnyCopy));

            // 1: assistant(tool call), tool result, the copy, the user message — all new.
            var tail1 = AssertExtends(MessagesOf(server, 0), MessagesOf(server, 1));
            Assert.Equal(new[] { "assistant", "tool", "user", "user" }, tail1.Select(RoleOf).ToArray());
            Assert.True(IsUpdateCopy(tail1[2]));
            Assert.Contains("goal: fix parser", ContentOf(tail1[2]), StringComparison.Ordinal);
            Assert.Equal("Continue.", ContentOf(tail1[3]));

            // 2: the first copy is still where it was; the new one is appended.
            var tail2 = AssertExtends(MessagesOf(server, 1), MessagesOf(server, 2));
            Assert.Equal(1, Count(new JArray(tail2), IsUpdateCopy));
            Assert.Contains("next: run tests", ContentOf(FromEnd(MessagesOf(server, 2), 1)), StringComparison.Ordinal);
            Assert.Equal(2, Count(MessagesOf(server, 2), IsUpdateCopy));

            // 3: unchanged scratchpad — nothing new about it.
            var tail3 = AssertExtends(MessagesOf(server, 2), MessagesOf(server, 3));
            Assert.Equal(0, Count(new JArray(tail3), IsAnyCopy));
        }

        // ── H-83 (a): an update right before task_done ──────────────────────────

        // The model's last act is often "update the scratchpad, then task_done" in one
        // response. The job ends there; a continuation (devmind_task_continue) is the next
        // request, and it must still extend the last one, with the final copy appended.
        [Fact]
        public async Task AnUpdateInTheSameResponseAsTaskDone_TheContinuationStillExtendsTheLastRequest()
        {
            using var server = new FakeSseServer();
            server.SseQueue.Add(FakeSseServer.BuildToolCallSse("read_file", "{\"filename\":\"Parser.cs\"}"));
            server.SseQueue.Add(FakeSseServer.BuildToolCallSse("task_done", "{\"summary\":\"fixed\"}"));
            var client = NewClient(server);

            await SendAsync(client, "fix the parser", "Status: PATCHING");
            client.AddToolResultMessage("call_1", "class Parser {}", "read_file");
            await SendAsync(client, "Continue.", "Status: PATCHING");
            // The response that went with this request held scratchpad + task_done.
            client.AddToolResultMessage("call_1", "[Task complete]", "task_done");
            await SendAsync(client, "follow-up question from the caller", "Status: DONE");

            var tail = AssertExtends(MessagesOf(server, 1), MessagesOf(server, 2));
            Assert.Equal(1, Count(new JArray(tail), IsUpdateCopy));
            Assert.Contains("Status: DONE", ContentOf(FromEnd(MessagesOf(server, 2), 1)), StringComparison.Ordinal);
            Assert.Equal("follow-up question from the caller", ContentOf(FromEnd(MessagesOf(server, 2), 0)));

            // ...and the earlier copy was not moved or removed to make room for it.
            Assert.Contains("Status: PATCHING", LatestCopy(MessagesOf(server, 1))!, StringComparison.Ordinal);
            Assert.Equal(2, Count(MessagesOf(server, 2), IsUpdateCopy));
        }

        // ── H-83 (b): unchanged adds nothing ────────────────────────────────────

        [Fact]
        public async Task AnUnchangedScratchpad_AddsNothing_AcrossManySends()
        {
            using var server = new FakeSseServer();
            var client = NewClient(server);

            await SendAsync(client, "a", "note one");
            await SendAsync(client, "b", "note one");
            await SendAsync(client, "c", "note one");

            for (int i = 0; i < 3; i++)
                Assert.Equal(1, Count(MessagesOf(server, i), IsAnyCopy));
            AssertExtends(MessagesOf(server, 0), MessagesOf(server, 1));
            AssertExtends(MessagesOf(server, 1), MessagesOf(server, 2));
        }

        // ── H-83 (c): the reminder ──────────────────────────────────────────────

        // An unchanged scratchpad is re-appended once enough history has been appended
        // after its latest copy — and the reminder is itself a pure append that stays.
        [Fact]
        public async Task AfterTheThreshold_AReminderIsAppended_AndIsStillThereOnTheNextRequest()
        {
            using var server = new FakeSseServer();
            var client = NewClient(server, new LargeContextOptions());

            // Three of these cross the threshold; two do not.
            string big = new string('x', LlmClient.ScratchpadReminderTokens * 4 / 3 + 400);

            await SendAsync(client, "start", "goal: keep me in view");         // 0: copy
            await SendAsync(client, "1 " + big, "goal: keep me in view");      // 1: ~1/3 — nothing
            await SendAsync(client, "2 " + big, "goal: keep me in view");      // 2: ~2/3 — nothing
            await SendAsync(client, "3 " + big, "goal: keep me in view");      // 3: over — reminder
            await SendAsync(client, "after", "goal: keep me in view");         // 4: recent — nothing

            Assert.Equal(0, Count(MessagesOf(server, 1), IsReminderCopy));
            Assert.Equal(0, Count(MessagesOf(server, 2), IsReminderCopy));

            var tail3 = AssertExtends(MessagesOf(server, 2), MessagesOf(server, 3));
            Assert.Equal(1, Count(new JArray(tail3), IsReminderCopy));
            JToken reminder = FromEnd(MessagesOf(server, 3), 1);
            Assert.True(IsReminderCopy(reminder), "the reminder is not immediately before the user message");
            Assert.Contains("goal: keep me in view", ContentOf(reminder), StringComparison.Ordinal);
            Assert.StartsWith("3 ", ContentOf(FromEnd(MessagesOf(server, 3), 0)), StringComparison.Ordinal);

            // Kept, not removed: the next request still extends this one, reminder included.
            var tail4 = AssertExtends(MessagesOf(server, 3), MessagesOf(server, 4));
            Assert.Equal(0, Count(new JArray(tail4), IsAnyCopy));
            Assert.Equal(1, Count(MessagesOf(server, 4), IsReminderCopy));
        }

        // ── Moving it must not lose it ──────────────────────────────────────────

        [Fact]
        public async Task TheScratchpadContentStillReachesTheRequest()
        {
            using var server = new FakeSseServer();
            var client = NewClient(server);

            await SendAsync(client, "go", "remember: the parser is in Foo.cs");

            string? text = LatestCopy(MessagesOf(server, 0));
            Assert.NotNull(text);
            Assert.Contains("remember: the parser is in Foo.cs", text!, StringComparison.Ordinal);

            // ...and it is no longer inside the system prompt, which is the point.
            JToken system = MessagesOf(server, 0)[0];
            Assert.DoesNotContain("CURRENT SCRATCHPAD", ContentOf(system), StringComparison.Ordinal);
        }

        // ── H-83 (e): empty adds nothing ────────────────────────────────────────

        // Clearing used to remove the message. Removing is a mutation of what was sent, so a
        // clear now adds nothing: the old copy stays where it was, and no new one follows.
        [Fact]
        public async Task ClearingTheScratchpad_AddsNoMessage_AndLeavesTheEarlierCopyInPlace()
        {
            using var server = new FakeSseServer();
            var client = NewClient(server);

            await SendAsync(client, "a", "something to remember");
            Assert.Equal(1, Count(MessagesOf(server, 0), IsAnyCopy));

            await SendAsync(client, "b", "");
            var tail = AssertExtends(MessagesOf(server, 0), MessagesOf(server, 1));
            Assert.Equal(0, Count(new JArray(tail), IsAnyCopy));
        }

        [Fact]
        public async Task NoScratchpadAtAll_AddsNoMessage()
        {
            using var server = new FakeSseServer();
            var client = NewClient(server);

            await SendAsync(client, "a", "");
            await SendAsync(client, "b", "   ");

            for (int r = 0; r < 2; r++)
            {
                JArray messages = MessagesOf(server, r);
                Assert.Equal(0, Count(messages, IsAnyCopy));
                Assert.Equal("system", RoleOf(messages[0]));
                Assert.Equal("user", RoleOf(FromEnd(messages, 0)));
            }
        }

        // ── Position ────────────────────────────────────────────────────────────

        // Mid-conversation, an update sits immediately before this request's own user
        // message: among the new messages, while the real user message keeps final position.
        [Fact]
        public async Task AnUpdateSitsImmediatelyBeforeTheUserMessage()
        {
            using var server = new FakeSseServer();
            var client = NewClient(server);

            await SendAsync(client, "first", "");
            await SendAsync(client, "the actual question", "some state");

            JArray messages = MessagesOf(server, 1);

            JToken last = FromEnd(messages, 0);
            Assert.Equal("user", RoleOf(last));
            Assert.Equal("the actual question", ContentOf(last));

            JToken penultimate = FromEnd(messages, 1);
            Assert.True(IsUpdateCopy(penultimate));
            Assert.Equal("user", RoleOf(penultimate));
        }

        // On a first send there is no earlier user message: the copy goes AFTER the task
        // prompt, so the task prompt stays the first user message — the one compaction pins.
        [Fact]
        public async Task OnAFirstSend_TheTaskPromptStaysTheFirstUserMessage()
        {
            using var server = new FakeSseServer();
            var client = NewClient(server);

            await SendAsync(client, "the task", "carried over from a reset");

            JArray messages = MessagesOf(server, 0);
            Assert.Equal("the task", ContentOf(messages[1]));
            Assert.True(IsUpdateCopy(messages[2]));
            Assert.Equal(3, messages.Count);
        }

        // A history reset that keeps the scratchpad (ClearHistory(preserveScratchpad: true))
        // leaves no copy in history; the next request must carry one again.
        [Fact]
        public async Task AfterAResetThatPreservesTheScratchpad_TheNextRequestCarriesItAgain()
        {
            using var server = new FakeSseServer();
            var client = NewClient(server);

            await SendAsync(client, "step one", "step state");
            client.ClearHistory(preserveScratchpad: true);
            await SendAsync(client, "step two", "step state");

            Assert.Equal(1, Count(MessagesOf(server, 1), IsAnyCopy));
            Assert.Contains("step state", LatestCopy(MessagesOf(server, 1))!, StringComparison.Ordinal);
        }

        // ── No skin may put it back in the prompt ───────────────────────────────

        // The tests above drive LlmClient with a system prompt they supply themselves, so
        // they cannot see a SKIN re-appending the scratchpad to the prompt it builds — which
        // is exactly the defect, and it lived in three separate skins. The marker now belongs
        // in one place: the factory that builds the dedicated message.
        [Fact]
        public void NoProductionSourceOutsideTheMessageFactoryMentionsTheScratchpadMarker()
        {
            string root = RepoRoot();
            string factory = Path.Combine(root, "DevMind.Core", "LlmClient.cs");

            var offenders = new List<string>();
            int scanned = 0;

            foreach (string file in Directory.EnumerateFiles(root, "*.cs", SearchOption.AllDirectories))
            {
                string rel = file.Substring(root.Length).Replace(Path.DirectorySeparatorChar, '/');
                bool skip = false;
                foreach (string bad in new[] { "/_archive/", "/bin/", "/obj/", "/dist/", "/publish/",
                                               "/tools/", "/.vs/", "/.devmind/", "/CodeReviewBenchmarkWithBugs/",
                                               ".Core.Tests/", ".Cli.Tests/", ".McpServer.Tests/", ".TUI.Tests/" })
                    if (rel.Contains(bad, StringComparison.OrdinalIgnoreCase)) { skip = true; break; }
                if (skip) continue;
                if (string.Equals(file, factory, StringComparison.OrdinalIgnoreCase)) continue;

                scanned++;
                if (File.ReadAllText(file).Contains("CURRENT SCRATCHPAD", StringComparison.Ordinal))
                    offenders.Add(rel);
            }

            Assert.True(scanned > 0, "Scanned zero source files — RepoRoot() resolved wrong; the guard is vacuous.");
            Assert.True(offenders.Count == 0,
                "The scratchpad marker is back outside the message factory — a skin is building it into the " +
                "system prompt again, which rewrites history[0] on every scratchpad edit and reprocesses the " +
                "whole stable prefix. Offenders: " + string.Join(", ", offenders));
        }

        private static string RepoRoot()
        {
            // DevMind.Core.Tests/bin/<cfg>/<tfm>/ → up 3 = DevMind.Core.Tests → up 1 = repo root.
            string dir = AppContext.BaseDirectory;
            for (int up = 0; up < 4; up++)
            {
                var d = new DirectoryInfo(dir);
                if (d.Parent == null) break;
                dir = d.Parent.FullName;
            }
            return dir;
        }
    }
}
