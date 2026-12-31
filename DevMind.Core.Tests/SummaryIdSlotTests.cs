// File: SummaryIdSlotTests.cs  v1.0
// Copyright (c) iOnline Consulting LLC. All rights reserved.
//
// The compaction summariser (GenerateSummaryAsync) is a chat/completions
// request on the same backend as the main turn, so it must carry id_slot
// when the client holds a multi-slot backend slot — otherwise it lands on
// any server slot and can evict another job's prompt cache. Null IdSlot
// leaves the summary JSON unchanged.

using System;
using Xunit;

namespace DevMind.Core.Tests
{
    public sealed class SummaryIdSlotTests
    {
        private const string SummariserMarker = "You are a context summarizer";

        private static LlmClient NewClient(FakeSseServer server, int? idSlot)
        {
            var client = new LlmClient(new SummarizingOptions());
            client.IdSlot = idSlot;
            string? prior = Environment.GetEnvironmentVariable("DEVMIND_SERVER_TYPE");
            Environment.SetEnvironmentVariable("DEVMIND_SERVER_TYPE", "llama");
            try { client.Configure(server.BaseUrl, apiKey: null!); }
            finally { Environment.SetEnvironmentVariable("DEVMIND_SERVER_TYPE", prior); }
            return client;
        }

        private static void SeedCompactableHistory(LlmClient client, int count = 8)
        {
            for (int i = 0; i < count; i++)
                client.AddToolResultMessage($"call_{i}", $"tool result {i} " + new string((char)('a' + i), 20_000));
        }

        private static string SummaryBody(FakeSseServer server)
        {
            int idx = server.RequestBodies.FindIndex(
                b => b.Contains(SummariserMarker, StringComparison.Ordinal));
            Assert.True(idx >= 0, "no summariser POST was recorded");
            return server.RequestBodies[idx];
        }

        [Fact]
        public async Task SummaryRequest_CarriesIdSlot_WhenSet()
        {
            using var server = new FakeSseServer();
            var client = NewClient(server, idSlot: 2);
            SeedCompactableHistory(client);

            string log = await client.MicroCompactToolResultsAsync(force: true, neededTokens: 0);
            Assert.NotNull(log); // a compaction ran, so the summariser ran

            Assert.Contains("\"id_slot\":2", SummaryBody(server));
        }

        [Fact]
        public async Task SummaryRequest_OmitsIdSlot_WhenNull()
        {
            using var server = new FakeSseServer();
            var client = NewClient(server, idSlot: null);
            SeedCompactableHistory(client);

            string log = await client.MicroCompactToolResultsAsync(force: true, neededTokens: 0);
            Assert.NotNull(log);

            Assert.DoesNotContain("id_slot", SummaryBody(server));
        }

        private sealed class SummarizingOptions : ILlmOptions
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
            public string CustomContextEndpoint => null!;
            public int MicroCompactThreshold => 99;
            public int NearlineIngestThresholdChars => 8_000;
            public bool MicroCompactSummarize => true;
            public bool MicroCompactBrainwash => false;
            public bool AlwaysConfirmPatch => false;
            public ApprovalMode ApprovalMode => ApprovalMode.Auto;
            public int AgenticLoopMaxDepth => 25;
            public int AgenticContextLimitPercent => 0;
        }
    }
}
