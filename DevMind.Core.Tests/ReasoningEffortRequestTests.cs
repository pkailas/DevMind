// File: ReasoningEffortRequestTests.cs  v2.0
// Copyright (c) iOnline Consulting LLC. All rights reserved.
//
// chat_template_kwargs.reasoning_effort on the wire. The kwarg is read only when
// enable_thinking is true, and what an ABSENT value means belongs to the MODEL, not to
// DevMind: Qwen3.8 Flash-Next treats it as xhigh, Qwen4-35B-A3B defaults to high. So since
// H-84 DevMind sends one only when an explicit effort was resolved for THAT model - which
// words it accepts and which word each sends is ModelProfiles' business, enforced at
// devmind_task_start - and sends nothing at all otherwise:
//   * thinking off -> exactly { enable_thinking: false }, no reasoning_effort (unchanged)
//   * thinking on, no explicit effort -> { enable_thinking: true } and NOTHING else, so the
//     model's or server's own default applies
//   * an explicit word is sent as given, trimmed and lower-cased; LlmClient does not
//     second-guess the vocabulary (ModelProfilesTests covers the table, the job tests cover
//     the refusal and the wire mapping)
//   * devmind.json "reasoningEffort" is read by TuiConfig

using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using Xunit;

namespace DevMind.Core.Tests
{
    public class ReasoningEffortRequestTests
    {
        /// <summary>ILlmOptions that does NOT implement ReasoningEffort — exercises the
        /// interface's default member, which since H-84 is null: no explicit effort.</summary>
        private class ThinkingOptions : ILlmOptions
        {
            public string SystemPrompt => "You are a test assistant.";
            public string ModelName => "test-model";
            public int RequestTimeoutMinutes => 1;
            public int FirstTokenTimeoutMinutes => 1;
            public bool ShowDebugOutput => false;
            public bool ShowContextBudget => false;
            public bool ShowLlmThinking { get; set; }
            public ContextEvictionMode ContextEviction => ContextEvictionMode.Off;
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

        /// <summary>Re-implements ILlmOptions so ReasoningEffort is settable.</summary>
        private sealed class EffortOptions : ThinkingOptions, ILlmOptions
        {
            public string? ReasoningEffort { get; set; }
        }

        private static async Task<JObject> SendOneAndGetTemplateKwargs(ILlmOptions options)
        {
            using var server = new FakeSseServer();
            var client = new LlmClient(options);

            // DEVMIND_SERVER_TYPE=llama skips the /v1/models probe (the same branch an
            // auto-detected non-vLLM server such as Strata takes); ManualContextSize skips
            // the context probe, so the only request the server sees is the chat POST.
            string? prior = Environment.GetEnvironmentVariable("DEVMIND_SERVER_TYPE");
            Environment.SetEnvironmentVariable("DEVMIND_SERVER_TYPE", "llama");
            try { client.Configure(server.BaseUrl, apiKey: null); }
            finally { Environment.SetEnvironmentVariable("DEVMIND_SERVER_TYPE", prior); }

            var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            client.IncrementTurn();
            await client.SendMessageAsync(
                "hello",
                onToken: _ => { },
                onComplete: () => done.TrySetResult(true),
                onError: ex => done.TrySetException(ex));
            Assert.True(await Task.WhenAny(done.Task, Task.Delay(15000)) == done.Task,
                "SendMessageAsync did not complete within 15s");
            await done.Task;

            var body = JObject.Parse(server.RequestBodies.Single());
            return Assert.IsType<JObject>(body["chat_template_kwargs"]);
        }

        [Fact]
        public async Task ThinkingOff_SendsOnlyEnableThinkingFalse_NoReasoningEffort()
        {
            // Effort deliberately set: it must still not be sent while thinking is off.
            var ctk = await SendOneAndGetTemplateKwargs(
                new EffortOptions { ShowLlmThinking = false, ReasoningEffort = "xhigh" });

            Assert.False((bool)ctk["enable_thinking"]!);
            Assert.Null(ctk["reasoning_effort"]);
            Assert.Single(ctk.Properties());
        }

        [Fact]
        public async Task ThinkingOn_OptionNotImplemented_SendsNoReasoningEffort()
        {
            var ctk = await SendOneAndGetTemplateKwargs(new ThinkingOptions { ShowLlmThinking = true });

            Assert.True((bool)ctk["enable_thinking"]!);
            Assert.Null(ctk["reasoning_effort"]);
            // H-84: exactly one kwarg. The old build sent "medium" here - a Qwen3.8 Flash-Next
            // rule applied to every model, which qwen4-35b-a3b-ultra refuses.
            Assert.Single(ctk.Properties());
        }

        [Fact]
        public async Task ThinkingOn_HeadlessOptionsDefault_SendsNoReasoningEffort()
        {
            var opts = new HeadlessOptions { ShowLlmThinking = true, ManualContextSize = 32768 };
            Assert.Null(opts.ReasoningEffort);   // no built-in default word any more
            Assert.Equal(LlmServerType.LlamaServer, opts.ServerType); // the template-kwargs branch

            var ctk = await SendOneAndGetTemplateKwargs(opts);
            Assert.True((bool)ctk["enable_thinking"]!);
            Assert.Null(ctk["reasoning_effort"]);
        }

        [Theory]
        [InlineData("low", "low")]
        [InlineData("xhigh", "xhigh")]
        [InlineData("HIGH", "high")]
        [InlineData(" Medium ", "medium")]
        [InlineData("turbo", "turbo")] // the word is the caller's: LlmClient trims and lower-cases, it does not vet
        [InlineData("", null)]         // blank = no explicit effort -> the kwarg is absent
        [InlineData(null, null)]
        public async Task ThinkingOn_ExplicitEffort_SentAsGiven(string? configured, string? expected)
        {
            var ctk = await SendOneAndGetTemplateKwargs(
                new EffortOptions { ShowLlmThinking = true, ReasoningEffort = configured });

            Assert.True((bool)ctk["enable_thinking"]!);
            Assert.Equal(expected, (string?)ctk["reasoning_effort"]);
            Assert.Equal(expected == null ? 1 : 2, ctk.Properties().Count());
        }

        [Theory]
        [InlineData("low", true, "low")]
        [InlineData("XHIGH", true, "xhigh")]
        [InlineData("  high ", true, "high")]
        [InlineData("extreme", false, null)]
        [InlineData("", false, null)]
        [InlineData(null, false, null)]
        public void TryNormalize(string? input, bool ok, string? expected)
        {
            Assert.Equal(ok, ReasoningEffort.TryNormalize(input!, out string normalized));
            Assert.Equal(expected, normalized);
        }

        [Fact]
        public void TuiConfig_ReadsReasoningEffort_AndOmitsItWhenAbsent()
        {
            string dir = Path.Combine(Path.GetTempPath(), $"devmind_effort_cfg_{Guid.NewGuid():N}");
            Directory.CreateDirectory(dir);
            try
            {
                string withKey = Path.Combine(dir, "with.json");
                File.WriteAllText(withKey, "{ \"reasoningEffort\": \"low\" }");
                Assert.Equal("low", TuiConfig.LoadFrom(withKey).ReasoningEffort);

                string without = Path.Combine(dir, "without.json");
                File.WriteAllText(without, "{ \"depthCap\": 30 }");
                Assert.Null(TuiConfig.LoadFrom(without).ReasoningEffort);
            }
            finally
            {
                try { Directory.Delete(dir, recursive: true); } catch { /* best effort */ }
            }
        }
    }
}
