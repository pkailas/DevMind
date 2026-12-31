// File: ThinkingOffEffortTests.cs  v1.0
// Copyright (c) iOnline Consulting LLC. All rights reserved.
//
// Muse Glimmer 1.5 ignores enable_thinking: a request that only says enable_thinking:false
// runs at its default, xhigh. Its ModelProfiles row therefore carries a ThinkingOffEffort
// ("low"), and every request that turns thinking off must send it - the chat request and the
// compaction summary - whether the caller resolved the row (ILlmOptions.ThinkingOffEffort, a
// delegated job) or LlmClient found it from the model id its detection read (TUI, CLI,
// digest, library_add). Every other model's kwargs must stay exactly {enable_thinking:false}.
//
// Aliases are always passed in; nothing here reads devmind.json or a live server.

using Newtonsoft.Json.Linq;
using Xunit;

namespace DevMind.Core.Tests
{
    public sealed class ThinkingOffEffortTests
    {
        private const string Off = "{\"enable_thinking\":false}";
        private const string OffLow = "{\"enable_thinking\":false,\"reasoning_effort\":\"low\"}";
        private const string On = "{\"enable_thinking\":true}";

        private static readonly Dictionary<string, string> Aliases =
            new(StringComparer.OrdinalIgnoreCase) { ["007"] = "muse-glimmer-1.5" };

        private static HeadlessOptions Options(string? offEffort = null, bool think = false) => new()
        {
            RequestTimeoutMinutes = 1,
            FirstTokenTimeoutMinutes = 1,
            ShowLlmThinking = think,
            ThinkingOffEffort = offEffort,
            ModelProfileAliases = Aliases,
            MicroCompactSummarize = true,
        };

        private static string Models(string id) => "{\"data\":[{\"id\":\"" + id + "\",\"owned_by\":\"llamacpp\"}]}";

        private static string Props(string alias) =>
            "{\"model_alias\":\"" + alias + "\",\"default_generation_settings\":{\"n_ctx\":32768}}";

        /// <param name="serverType">DEVMIND_SERVER_TYPE while configuring; null = auto-detect.</param>
        private static void Configure(LlmClient client, FakeSseServer server, string? serverType)
        {
            string? prior = Environment.GetEnvironmentVariable("DEVMIND_SERVER_TYPE");
            Environment.SetEnvironmentVariable("DEVMIND_SERVER_TYPE", serverType);
            try { client.Configure(server.BaseUrl, apiKey: null!); }
            finally { Environment.SetEnvironmentVariable("DEVMIND_SERVER_TYPE", prior); }
        }

        /// <summary>Sends one message, then forces a compaction; returns the template kwargs of
        /// the chat request and of the summary request.</summary>
        private static async Task<(string Chat, string Summary)> ChatAndSummary(LlmClient client, FakeSseServer server)
        {
            var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            await client.SendMessageAsync("hello", onToken: _ => { },
                onComplete: () => done.TrySetResult(true), onError: ex => done.TrySetException(ex),
                combinedSystemPrompt: "You are a test assistant.");
            await done.Task.WaitAsync(TimeSpan.FromSeconds(30));

            for (int i = 0; i < 8; i++)
                client.AddToolResultMessage($"call_{i}", $"tool result {i} " + new string((char)('a' + i), 20_000));
            await client.MicroCompactToolResultsAsync(force: true, neededTokens: 0);

            var bodies = server.RequestBodies.Select(JObject.Parse).ToList();
            string Kwargs(bool summary) => bodies
                .First(b => b.ToString().Contains("You are a context summarizer") == summary)
                ["chat_template_kwargs"]!.ToString(Newtonsoft.Json.Formatting.None);
            return (Kwargs(summary: false), Kwargs(summary: true));
        }

        // ── the row ──────────────────────────────────────────────────────────

        [Fact]
        public void Glimmer_AcceptsAllFourWordsAsTheyAre_AndIsTheOnlyRowWithAnOffEffort()
        {
            ModelProfile p = ModelProfiles.FindById("muse-glimmer-1.5");

            Assert.Equal("Muse-Glimmer-1.5", p.Name);
            Assert.Equal(new[] { "low", "medium", "high", "xhigh" }, p.Accepted);
            Assert.All(p.Accepted, word => Assert.Equal(word, p.WireWord(word)));
            Assert.Equal("xhigh", p.ModelDefault);
            Assert.Equal("low", p.ThinkingOffEffort);
            Assert.Same(p, Assert.Single(ModelProfiles.All, row => row.ThinkingOffEffort != null));
        }

        [Fact]
        public void AnOffEffortTheRowDoesNotAccept_IsRejected()
            => Assert.Throws<ArgumentException>(() => new ModelProfile(
                "x", "X", new[] { "low" }, new[] { "low" }, "low", "n", "n", thinkingOffEffort: "off"));

        [Fact]
        public void TranscriptLine_ThinkingOff_SaysItCannotBeTurnedOff()
            => Assert.Equal(
                "[MODEL] 007 -> profile Muse-Glimmer-1.5; thinking cannot be turned off on this model, effort low sent",
                ModelProfiles.TranscriptLine("007", ModelProfiles.MuseGlimmer15, null, thinking: false));

        // ── on the wire ──────────────────────────────────────────────────────

        [Theory]
        [InlineData(false, OffLow)]
        [InlineData(true, On)]     // a thinking job: only its summary turns thinking off
        public async Task OffEffortFromTheCaller_IsOnEveryThinkingOffRequest(bool think, string expectedChat)
        {
            using var server = new FakeSseServer();
            var options = Options("low", think);
            options.ManualContextSize = 32768;   // with a forced type: no probe, so no id to look up
            using var client = new LlmClient(options);
            Configure(client, server, "llama");

            Assert.Equal((expectedChat, OffLow), await ChatAndSummary(client, server));
        }

        [Theory]
        [InlineData("007", OffLow)]                 // through the alias
        [InlineData("muse-glimmer-1.5", OffLow)]    // the row's own id
        [InlineData("swift-1.5-iq3_xxs", Off)]
        [InlineData("qwen4-35b-a3b-ultra", Off)]
        [InlineData("mystery-model", Off)]
        public async Task OffEffortFromTheDetectedModelId(string id, string expected)
        {
            using var server = new FakeSseServer();
            server.GetResponses["/v1/models"] = (200, Models(id));
            server.GetResponses["/props"] = (200, Props("some-other-name"));   // the /v1/models id wins
            using var client = new LlmClient(Options());
            Configure(client, server, serverType: null);

            Assert.Equal((expected, expected), await ChatAndSummary(client, server));
        }

        [Fact]
        public async Task ForcedServerType_TakesTheIdFromPropsModelAlias()
        {
            using var server = new FakeSseServer();
            server.GetResponses["/props"] = (200, Props("007"));
            using var client = new LlmClient(Options());
            Configure(client, server, "llama");

            Assert.Equal((OffLow, OffLow), await ChatAndSummary(client, server));
        }

        [Fact]
        public async Task ReconfiguringToAnotherServer_ForgetsTheOldModel()
        {
            using var glimmer = new FakeSseServer();
            glimmer.GetResponses["/v1/models"] = (200, Models("007"));
            using var other = new FakeSseServer();
            other.GetResponses["/v1/models"] = (500, "{}");
            other.GetResponses["/props"] = (500, "{}");
            using var client = new LlmClient(Options());

            Configure(client, glimmer, serverType: null);
            Assert.Equal(OffLow, (await ChatAndSummary(client, glimmer)).Chat);

            Configure(client, other, serverType: null);
            Assert.Equal(Off, (await ChatAndSummary(client, other)).Chat);
        }

        // ── the hosts that hand LlmClient the aliases ────────────────────────

        [Theory]
        [InlineData("DevMind.TUI/Program.cs", "options.ModelProfileAliases = _config.ModelProfileAliases;")]
        [InlineData("DevMind.Cli/Program.cs", "options.ModelProfileAliases = ModelProfiles.ConfiguredAliases();")]
        [InlineData("DevMind.McpServer/DevMindTools.cs", "new HeadlessOptions { ModelProfileAliases = config.ModelProfileAliases }")]
        public void HostsPassTheConfiguredAliases(string file, string wiring)
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir != null && !File.Exists(Path.Combine(dir.FullName, "DevMind.slnx"))) dir = dir.Parent;
            Assert.NotNull(dir);
            Assert.Contains(wiring, File.ReadAllText(Path.Combine(dir!.FullName, file)));
        }
    }
}
