// File: ScratchpadCompactionSafetyTests.cs  v3.0
// Copyright (c) iOnline Consulting LLC. All rights reserved.
//
// Several history passes can reach a message between sends, and each is a way for the
// scratchpad to go missing:
//
//   * MicroCompactToolResultsAsync rewrites old messages in place, and brainwash CLEARS
//     history outright and rebuilds it from the system message plus one synthetic user turn.
//   * TrimOldestTurns forms removal groups over everything except the final message.
//   * EvictStaleContext drops by turn age — an unchanged scratchpad's only copy ages out.
//
// v3.0 (H-83): the scratchpad is append-only. Until v2.0 it was removed before every pass
// and re-inserted second-to-last just before the request was serialized, so no pass ever
// saw one — but on an engine that can only extend what it holds, that move made every
// scratchpad update a full prompt re-read. Copies now stay in history once sent, and the
// passes DO see them. The safety property became: whatever the passes dropped, the request
// that follows them carries the current scratchpad, because AppendScratchpadCopyIfNeeded
// runs after the last pass and before every serialization, and appends a copy whenever the
// latest one in history is missing or stale. Nothing may remove a copy outside a pass that
// already rebuilds the prefix.
//
// That ordering is pinned structurally (a state machine over the call sites, which holds
// for any number of overflow-recovery attempts) and behaviourally where a test can drive it.

using Newtonsoft.Json.Linq;
using Xunit;

namespace DevMind.Core.Tests
{
    public sealed class ScratchpadCompactionSafetyTests
    {
        // ── Structural: the ordering that makes the hazard impossible ───────────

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

        private enum Site { Append, Pass, Serialize }

        /// <summary>
        /// Classifies a line of LlmClient.cs as one of the three events this ordering is made
        /// of, or null. Comments and method declarations are not call sites: the declarations
        /// are excluded by requiring the call's own punctuation rather than by matching
        /// signatures, and the expression-bodied overload forward is excluded explicitly —
        /// it is a signature adapter, not a compaction.
        /// </summary>
        private static Site? Classify(string line)
        {
            string t = line.TrimStart();
            if (t.StartsWith("//", StringComparison.Ordinal)) return null;

            if (line.Contains("=> MicroCompactToolResultsAsync(", StringComparison.Ordinal)) return null;

            if (line.Contains("AppendScratchpadCopyIfNeeded();", StringComparison.Ordinal)) return Site.Append;

            if (line.Contains("EvictStaleContext();", StringComparison.Ordinal)) return Site.Pass;
            if (line.Contains("TrimOldestTurns(", StringComparison.Ordinal)) return Site.Pass;
            if (line.Contains("await MicroCompactToolResultsAsync()", StringComparison.Ordinal)) return Site.Pass;
            if (line.Contains("MicroCompactToolResultsAsync(force:", StringComparison.Ordinal)) return Site.Pass;
            if (line.Contains("await BrainwashContextAsync(", StringComparison.Ordinal)) return Site.Pass;

            if (line.Contains("BuildRequestJson(modelName,", StringComparison.Ordinal)) return Site.Serialize;

            return null;
        }

        [Fact]
        public void EverySerializationFollowsTheLastPassAndAScratchpadAppend_AndNothingRemovesACopy()
        {
            string path = Path.Combine(RepoRoot(), "DevMind.Core", "LlmClient.cs");
            Assert.True(File.Exists(path), $"source not found: {path} — RepoRoot() resolved wrong, the guard is vacuous.");

            string[] lines = File.ReadAllLines(path);

            var sites = new List<(int Line, Site Kind)>();
            for (int i = 0; i < lines.Length; i++)
            {
                Site? kind = Classify(lines[i]);
                if (kind.HasValue) sites.Add((i + 1, kind.Value));
            }

            // If the needles stop matching, every assertion below passes vacuously.
            int passes = sites.Count(s => s.Kind == Site.Pass);
            Assert.True(passes >= 5, $"found only {passes} compaction call sites — the guard has lost track of them");
            Assert.Contains(sites, s => s.Kind == Site.Append);
            Assert.Contains(sites, s => s.Kind == Site.Serialize);

            // A pass may drop the latest copy; the request after it must carry one again.
            bool appendedSinceLastPass = false;
            foreach (var (line, kind) in sites)
            {
                switch (kind)
                {
                    case Site.Pass:
                        appendedSinceLastPass = false;
                        break;
                    case Site.Append:
                        appendedSinceLastPass = true;
                        break;
                    case Site.Serialize:
                        Assert.True(appendedSinceLastPass,
                            $"the request serialized at line {line} is not preceded by AppendScratchpadCopyIfNeeded " +
                            "after the last compaction pass — a pass that dropped the latest copy leaves the model " +
                            "without its scratchpad for this request.");
                        break;
                }
            }

            // Append-only: no code path deletes or relocates a scratchpad copy. (Compaction
            // passes drop messages generically; they are the rebuilds the invariant allows.)
            for (int i = 0; i < lines.Length; i++)
            {
                string l = lines[i];
                if (l.TrimStart().StartsWith("//", StringComparison.Ordinal)) continue;
                Assert.False(l.Contains("RemoveScratchpadMessage", StringComparison.Ordinal),
                    $"line {i + 1} brings back the per-send scratchpad removal — the move H-83 removed.");
                Assert.False(l.Contains("IsScratchpad", StringComparison.Ordinal) && l.Contains("Remove", StringComparison.Ordinal),
                    $"line {i + 1} removes scratchpad copies — anything sent once must stay where it was.");
            }
        }

        // ── Behavioural ─────────────────────────────────────────────────────────

        /// <summary>Aggressive eviction with a drop age of 5 turns, so messages really do age out.</summary>
        private sealed class EvictingOptions : ILlmOptions
        {
            public string SystemPrompt => "You are a test assistant.";
            public string ModelName => "test-model";
            public int RequestTimeoutMinutes => 1;
            public int FirstTokenTimeoutMinutes => 1;
            public bool ShowDebugOutput => false;
            public bool ShowContextBudget => false;
            public bool ShowLlmThinking => false;
            public ContextEvictionMode ContextEviction => ContextEvictionMode.Aggressive;
            public int ManualContextSize => 32768;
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

        private static LlmClient NewClient(FakeSseServer server, ILlmOptions options)
        {
            var client = new LlmClient(options);
            string? prior = Environment.GetEnvironmentVariable("DEVMIND_SERVER_TYPE");
            Environment.SetEnvironmentVariable("DEVMIND_SERVER_TYPE", "llama");
            try { client.Configure(server.BaseUrl, apiKey: null!); }
            finally { Environment.SetEnvironmentVariable("DEVMIND_SERVER_TYPE", prior); }
            return client;
        }

        private static async Task SendAsync(LlmClient client, string userMessage, string scratchpad, bool incrementTurn = true)
        {
            var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            if (incrementTurn) client.IncrementTurn();
            await client.SendMessageAsync(
                userMessage,
                onToken: _ => { },
                onComplete: () => done.TrySetResult(true),
                onError: ex => done.TrySetException(ex),
                combinedSystemPrompt: "You are a test assistant.",
                taskScratchpad: scratchpad);

            Assert.True(await Task.WhenAny(done.Task, Task.Delay(30000)) == done.Task, "send timed out");
            await done.Task;
        }

        private static JArray MessagesOf(FakeSseServer server, int i)
            => (JArray)JObject.Parse(server.RequestBodies[i])["messages"]!;

        private static List<string> CopiesIn(JArray messages)
        {
            var copies = new List<string>();
            foreach (var m in messages)
            {
                string content = (string?)m["content"] ?? "";
                if (content.StartsWith("--- CURRENT SCRATCHPAD", StringComparison.Ordinal))
                    copies.Add(content);
            }
            return copies;
        }

        // Every update changes the content, so each request appends a copy; eviction drops
        // the old ones. The latest copy in every request must be the current content.
        [Fact]
        public async Task AcrossEnoughTurnsToEvict_TheLatestCopyIsAlwaysPresentAndCurrent()
        {
            using var server = new FakeSseServer();
            var client = NewClient(server, new EvictingOptions());

            const int turns = 12; // well past the aggressive drop age of 5 turns
            for (int t = 0; t < turns; t++)
                await SendAsync(client, $"turn {t}", $"state after turn {t}");

            Assert.True(client.EvictedMessageCountForTest > 0, "nothing was evicted — the test is vacuous");

            for (int t = 0; t < turns; t++)
            {
                var copies = CopiesIn(MessagesOf(server, t));
                Assert.NotEmpty(copies);
                Assert.Contains($"state after turn {t}", copies[^1], StringComparison.Ordinal);
            }
            // Old copies were trimmed by eviction, not kept forever.
            Assert.DoesNotContain(CopiesIn(MessagesOf(server, turns - 1)),
                c => c.Contains("state after turn 0", StringComparison.Ordinal));
        }

        // H-83 (d): an UNCHANGED scratchpad has a single copy, which ages out like any other
        // message. When eviction drops it, the next request must carry it again.
        [Fact]
        public async Task WhenEvictionDropsTheOnlyCopy_ItIsAppendedAgain()
        {
            using var server = new FakeSseServer();
            var client = NewClient(server, new EvictingOptions());

            const int turns = 12;
            for (int t = 0; t < turns; t++)
                await SendAsync(client, $"turn {t}", "goal: survive eviction");

            Assert.True(client.EvictedMessageCountForTest > 0, "nothing was evicted — the test is vacuous");

            for (int t = 0; t < turns; t++)
            {
                var copies = CopiesIn(MessagesOf(server, t));
                Assert.True(copies.Count >= 1, $"request {t} reached the server without the scratchpad");
                Assert.Contains("goal: survive eviction", copies[^1], StringComparison.Ordinal);
            }

            // The first copy went out with the first request, right after "turn 0" and with
            // the same turn number, so it ages out together with it. The last request no
            // longer has "turn 0" — so the copy it carries is one appended again later.
            var first = MessagesOf(server, 0);
            Assert.Equal("turn 0", (string?)first[1]["content"]);
            Assert.Single(CopiesIn(first));
            var last = MessagesOf(server, turns - 1);
            Assert.DoesNotContain(last, m => (string?)m["content"] == "turn 0");
            Assert.Single(CopiesIn(last));
        }

        // H-83 (d): the overflow recovery compacts INSIDE a send and serializes twice. The
        // retry must carry the scratchpad exactly once — not lose it, not duplicate it.
        [Fact]
        public async Task TheOverflowRetry_CarriesTheScratchpadExactlyOnce()
        {
            using var server = new FakeSseServer { MaxChatPosts = 4 };
            server.StatusQueue.Add((400, FakeSseServer.BuildOverflowBody(450_011, 262_144)));
            var client = NewClient(server, new FakeLlmOptions());
            for (int i = 0; i < 6; i++)
                client.AddToolResultMessage($"call_{i}", $"tool result {i} " + new string((char)('a' + i), 20_000));

            await SendAsync(client, "the user turn", "goal: survive the retry");

            Assert.Equal(2, server.RequestBodies.Count);
            for (int r = 0; r < 2; r++)
            {
                var copies = CopiesIn(MessagesOf(server, r));
                Assert.Single(copies);
                Assert.Contains("goal: survive the retry", copies[0], StringComparison.Ordinal);
            }
        }
    }
}
