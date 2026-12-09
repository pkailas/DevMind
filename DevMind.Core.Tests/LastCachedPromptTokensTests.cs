// File: LastCachedPromptTokensTests.cs  v1.0
// Copyright (c) iOnline Consulting LLC. All rights reserved.
//
// LlmClient.LastCachedPromptTokens — the cached share the TUI context meter
// appends — pinned end to end against a real LlmClient and FakeSseServer:
//   - a terminal chunk's timings.cache_n is recorded;
//   - a backend that reports no cache_n leaves it at 0 (meter text unchanged);
//   - a per-chunk timings block records it even when the terminal chunk carries
//     no timings at all;
//   - ClearHistory (/new) clears it with LastContextUsed, so no stale cached
//     figure survives a reset.

using System;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace DevMind.Core.Tests
{
    public sealed class LastCachedPromptTokensTests
    {
        private const int Window = 262_144;

        private sealed class PlainOptions : ILlmOptions
        {
            public string SystemPrompt => "You are a test assistant.";
            public string ModelName => "test-model";
            public int RequestTimeoutMinutes => 1;
            public int FirstTokenTimeoutMinutes => 1;
            public bool ShowDebugOutput => false;
            public bool ShowContextBudget => false;
            public bool ShowLlmThinking => false;
            public ContextEvictionMode ContextEviction => ContextEvictionMode.Off;
            public int ManualContextSize => Window;
            public LlmServerType ServerType => LlmServerType.LlamaServer;
            public string CustomContextEndpoint => null!;
            public int MicroCompactThreshold => 0;
            public int NearlineIngestThresholdChars => 8_000;
            public bool MicroCompactSummarize => false;
            public bool MicroCompactBrainwash => false;
            public bool AlwaysConfirmPatch => false;
            public ApprovalMode ApprovalMode => ApprovalMode.Auto;
            public int AgenticLoopMaxDepth => 25;
            public int AgenticContextLimitPercent => 78;
        }

        private static LlmClient NewClient(FakeSseServer server)
        {
            var client = new LlmClient(new PlainOptions());
            string? prior = Environment.GetEnvironmentVariable("DEVMIND_SERVER_TYPE");
            Environment.SetEnvironmentVariable("DEVMIND_SERVER_TYPE", "llama");
            try { client.Configure(server.BaseUrl, apiKey: null!); }
            finally { Environment.SetEnvironmentVariable("DEVMIND_SERVER_TYPE", prior); }
            return client;
        }

        private static async Task SendAsync(LlmClient client, string sse)
        {
            var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            client.IncrementTurn();
            await client.SendMessageAsync("hello", onToken: _ => { },
                onComplete: () => done.TrySetResult(true), onError: ex => done.TrySetException(ex));
            Assert.True(await Task.WhenAny(done.Task, Task.Delay(15000)) == done.Task, "send timed out");
            await done.Task;
        }

        /// <summary>A text response whose terminal chunk carries the given timings fields.</summary>
        private static string SseWithTimings(string? extraTimingFields)
        {
            var parts = new List<string>
            {
                "\"prompt_ms\":10.0", "\"predicted_n\":5", "\"predicted_ms\":50.0", "\"n_ctx\":" + Window,
            };
            if (extraTimingFields != null) parts.Insert(0, extraTimingFields);
            string timings = "{" + string.Join(",", parts) + "}";

            var sb = new StringBuilder();
            sb.Append("data: {\"choices\":[{\"delta\":{\"content\":\"ok\"}}]}\n\n");
            sb.Append("data: {\"choices\":[{\"delta\":{},\"finish_reason\":\"stop\"}],\"timings\":" + timings + "}\n\n");
            sb.Append("data: [DONE]\n\n");
            return sb.ToString();
        }

        [Fact]
        public async Task TerminalTimings_WithCacheN_RecordsTheCachedShare()
        {
            using var server = new FakeSseServer();
            server.SseQueue.Add(SseWithTimings("\"prompt_n\":200000,\"cache_n\":30000"));
            var client = NewClient(server);

            Assert.Equal(0, client.LastCachedPromptTokens);   // precondition

            await SendAsync(client, server.SseQueue[0]);

            Assert.Equal(30_000, client.LastCachedPromptTokens);
            Assert.Equal(230_000, client.LastContextUsed);    // the paired anchor moved too
        }

        [Fact]
        public async Task Timings_WithoutCacheN_StaysZero()
        {
            using var server = new FakeSseServer();
            server.SseQueue.Add(SseWithTimings("\"prompt_n\":230000"));
            var client = NewClient(server);

            await SendAsync(client, server.SseQueue[0]);

            Assert.Equal(0, client.LastCachedPromptTokens);   // meter text stays exactly today's
            Assert.Equal(230_000, client.LastContextUsed);
        }

        [Fact]
        public async Task PerChunkTimings_WithCacheN_RecordsIt_EvenWhenTheTerminalHasNoTimings()
        {
            using var server = new FakeSseServer();
            var sb = new StringBuilder();
            sb.Append("data: {\"choices\":[{\"index\":0,\"delta\":{\"content\":\"o\"},\"finish_reason\":null}]," +
                      "\"timings\":{\"prompt_n\":10,\"cache_n\":990,\"predicted_n\":1,\"predicted_ms\":10.0}}\n\n");
            sb.Append("data: {\"choices\":[{\"index\":0,\"delta\":{},\"finish_reason\":\"stop\"}]}\n\n");
            sb.Append("data: [DONE]\n\n");
            server.SseQueue.Add(sb.ToString());
            var client = NewClient(server);

            await SendAsync(client, server.SseQueue[0]);

            Assert.Equal(990, client.LastCachedPromptTokens);
        }

        [Fact]
        public async Task ClearHistory_ClearsTheCachedFigureWithTheContextAnchor()
        {
            using var server = new FakeSseServer();
            server.SseQueue.Add(SseWithTimings("\"prompt_n\":200000,\"cache_n\":30000"));
            var client = NewClient(server);

            await SendAsync(client, server.SseQueue[0]);
            Assert.Equal(30_000, client.LastCachedPromptTokens);

            client.ClearHistory();   // /new

            Assert.Equal(0, client.LastContextUsed);
            Assert.Equal(0, client.LastCachedPromptTokens);   // no stale cached figure
        }
    }
}
