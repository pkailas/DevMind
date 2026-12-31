// File: ModelProfileJobStartTests.cs  v1.0
// Copyright (c) iOnline Consulting LLC. All rights reserved.
//
// H-84: devmind_task_start resolves the reasoning profile for the model the server
// reports, and the job that starts sends exactly that word - or none.
//
// Every test runs a REAL AgentJobManager + AgentTaskTools against ThinkTokenLlmServer,
// whose /v1/models reply names the model (that id is the table's key, and the health
// probe that reads it already ran per job before this change - no second probe):
//   * qwen4-35b-a3b-ultra + "medium" (the word DevMind used to send to every model)
//     is REFUSED, naming the id and the words it accepts; no job is queued and no
//     request reaches the model;
//   * qwen4-35b-a3b-ultra + no effort -> the request carries enable_thinking and
//     NOTHING else, so the model's own default applies;
//   * swift-1.5-iq3_xxs + "high" -> "xhigh" on the wire (that template maps it), while
//     the response still echoes the word the caller asked for;
//   * an unlisted id + think -> refused; the same id + think:false -> allowed, with a
//     one-line warning in the transcript;
//   * devmind.json "modelProfileAliases" maps an unlisted id onto a row, and the row's
//     rules (not the id's) then decide;
//   * the transcript opens with one "[MODEL] <id> -> profile <name>; effort ..." line;
//   * a job that names NO effort takes devmind.json "reasoningEffortByModel" for its model, else
//     the global "reasoningEffort", else nothing - an explicit reasoning_effort beats both, a
//     per-model entry beats the global one, and a word the file supplied is refused NAMING THE
//     KEY it came from ("omit reasoning_effort" cannot help when the file keeps sending it).
//
// The table itself (rows, aliases, wire mapping, message wording) is unit-tested in
// DevMind.Core.Tests/ModelProfilesTests.cs. DEVMIND_GLOBAL_DIR is repointed at a
// private temp dir so the operator's real devmind.json can never decide an outcome.

using System.Text.Json;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using Xunit;

namespace DevMind.McpServer.Tests
{
    [Collection(ProcessEnvironmentCollection.Name)]
    public sealed class ModelProfileJobStartTests : IDisposable
    {
        private const string Qwen4Id = "qwen4-35b-a3b-ultra";
        private const string SwiftId = "swift-1.5-iq3_xxs";

        private readonly string _dir;
        private readonly string _globalDir;
        private readonly string? _priorEndpoint;
        private readonly string? _priorServerType;
        private readonly string? _priorGlobalDir;

        public ModelProfileJobStartTests()
        {
            _dir = Path.Combine(Path.GetTempPath(), $"devmind_profiles_job_{Guid.NewGuid():N}");
            _globalDir = Path.Combine(_dir, "global");
            Directory.CreateDirectory(_globalDir);
            _priorEndpoint = Environment.GetEnvironmentVariable("DEVMIND_ENDPOINT");
            _priorServerType = Environment.GetEnvironmentVariable("DEVMIND_SERVER_TYPE");
            _priorGlobalDir = Environment.GetEnvironmentVariable("DEVMIND_GLOBAL_DIR");
            Environment.SetEnvironmentVariable("DEVMIND_SERVER_TYPE", "llama");
            Environment.SetEnvironmentVariable("DEVMIND_GLOBAL_DIR", _globalDir);
        }

        public void Dispose()
        {
            Environment.SetEnvironmentVariable("DEVMIND_ENDPOINT", _priorEndpoint);
            Environment.SetEnvironmentVariable("DEVMIND_SERVER_TYPE", _priorServerType);
            Environment.SetEnvironmentVariable("DEVMIND_GLOBAL_DIR", _priorGlobalDir);
            try { Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
        }

        private void WriteGlobalConfig(string json)
            => File.WriteAllText(Path.Combine(_globalDir, "devmind.json"), json);

        private static async Task<AgentJob> WaitForDone(AgentJob job, int timeoutMs = 20000)
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < timeoutMs
                   && job.State is AgentJobState.Queued or AgentJobState.Running)
                await Task.Delay(50);
            Assert.Equal(AgentJobState.Done, job.State);
            return job;
        }

        /// <summary>chat_template_kwargs of every chat request the stub received.</summary>
        private static List<JObject> TemplateKwargs(ThinkTokenLlmServer server)
        {
            lock (server.ChatBodies)
                return server.ChatBodies
                    .Select(b => JObject.Parse(b))
                    .Where(b => b["messages"] != null)
                    .Select(b => (JObject)b["chat_template_kwargs"]!)
                    .ToList();
        }

        private static JsonElement Parse(string json) => JsonDocument.Parse(json).RootElement;

        private static string ErrorOf(string json) => Parse(json).GetProperty("error").GetString()!;

        /// <summary>The one "[MODEL]" line of a job's transcript, trimmed - asserted whole so a
        /// line that names a devmind.json key cannot pass by naming a different one.</summary>
        private static string ModelLine(AgentJob job)
            => job.GetTail().Split('\n').Select(l => l.Trim()).First(l => l.StartsWith("[MODEL]"));

        private ThinkTokenLlmServer PointAt(string? modelId)
        {
            var server = new ThinkTokenLlmServer(modelId);
            Environment.SetEnvironmentVariable("DEVMIND_ENDPOINT", server.BaseUrl);
            return server;
        }

        // ── the refusal: an effort the model's row does not accept ───────────

        [Fact]
        public async Task Qwen4_Medium_IsRefused_NamingTheIdAndTheWordsItAccepts()
        {
            using var server = PointAt(Qwen4Id);
            using var mgr = new AgentJobManager();
            var tools = new AgentTaskTools(mgr);

            // "medium" is the word DevMind sent to EVERY model before H-84. Qwen4's template
            // raises on it (and Strata would have silently mapped it to high).
            string json = await tools.TaskStart("p", _dir, think: true, reasoning_effort: "medium");

            Assert.Equal(
                "qwen4-35b-a3b-ultra accepts low, high, xhigh; got 'medium'. Nothing is remapped - " +
                "pass one of the accepted words, or omit reasoning_effort to use this model's own " +
                "default (high).",
                ErrorOf(json));
            Assert.Empty(mgr.List());                       // nothing queued
            Assert.Empty(TemplateKwargs(server));           // and nothing reached the model
        }

        [Theory]
        [InlineData("low", "low")]
        [InlineData("high", "high")]
        [InlineData("xhigh", "xhigh")]
        [InlineData(" HIGH ", "high")]                      // case and padding are the caller's typo, not a refusal
        public async Task Qwen4_AcceptedEffort_ReachesTheWireAsTheSameWord(string requested, string expected)
        {
            using var server = PointAt(Qwen4Id);
            using var mgr = new AgentJobManager();
            var tools = new AgentTaskTools(mgr);

            string json = await tools.TaskStart("p", _dir, reasoning_effort: requested);
            Assert.Equal(expected, Parse(json).GetProperty("reasoning_effort").GetString());

            var job = await WaitForDone(mgr.List().Single());
            Assert.Equal(expected, job.ReasoningEffort);
            Assert.Equal(expected, job.ReasoningEffortSent);
            Assert.Equal(expected, (string?)TemplateKwargs(server).First()["reasoning_effort"]!);
            Assert.Contains(
                $"[MODEL] {Qwen4Id} -> profile Qwen4-35B-A3B; effort {expected}",
                job.GetTail());
        }

        [Fact]
        public async Task Qwen4_NoEffort_SendsEnableThinkingAndNothingElse()
        {
            using var server = PointAt(Qwen4Id);
            using var mgr = new AgentJobManager();
            var tools = new AgentTaskTools(mgr);

            string json = await tools.TaskStart("p", _dir, think: true);
            Assert.Equal(JsonValueKind.Null, Parse(json).GetProperty("reasoning_effort").ValueKind);

            var job = await WaitForDone(mgr.List().Single());
            Assert.True(job.Think);
            Assert.Null(job.ReasoningEffort);
            Assert.Null(job.ReasoningEffortSent);
            Assert.Equal(Qwen4Id, job.ServerModelId);

            JObject ctk = TemplateKwargs(server).First();
            Assert.True((bool)ctk["enable_thinking"]!);
            Assert.Null(ctk["reasoning_effort"]);           // the model's own default (high) applies
            Assert.Single(ctk.Properties());

            // ... and the transcript says so, in the job's tail AND in its transcript file.
            const string line = "[MODEL] qwen4-35b-a3b-ultra -> profile Qwen4-35B-A3B; effort server default";
            Assert.Contains(line, job.GetTail());
            Assert.Contains(line, File.ReadAllText(job.TranscriptPath!));
        }

        [Fact]
        public async Task ThinkingOff_OnAProfiledModel_SaysThinkingOffRatherThanNamingAWord()
        {
            using var server = PointAt(Qwen4Id);
            using var mgr = new AgentJobManager();
            var tools = new AgentTaskTools(mgr);

            string json = await tools.TaskStart("p", _dir);   // think omitted -> off
            Assert.Contains("job_id", json);

            var job = await WaitForDone(mgr.List().Single());
            Assert.False(job.Think);
            JObject ctk = TemplateKwargs(server).First();
            Assert.False((bool)ctk["enable_thinking"]!);
            Assert.Single(ctk.Properties());
            Assert.Contains(
                $"[MODEL] {Qwen4Id} -> profile Qwen4-35B-A3B; thinking off, no effort sent",
                job.GetTail());
        }

        // ── Muse Glimmer: no off switch, reached through an alias ────────────

        private const string GlimmerAlias = "{ \"modelProfileAliases\": { \"007\": \"muse-glimmer-1.5\" } }";

        [Fact]
        public async Task Glimmer_ThinkingOff_SendsEffortLow_AndTheModelLineSaysSo()
        {
            WriteGlobalConfig(GlimmerAlias);
            using var server = PointAt("007");
            using var mgr = new AgentJobManager();

            string json = await new AgentTaskTools(mgr).TaskStart("p", _dir);
            Assert.Equal(JsonValueKind.Null, Parse(json).GetProperty("reasoning_effort").ValueKind);

            var job = await WaitForDone(mgr.List().Single());
            Assert.False(job.Think);
            Assert.All(TemplateKwargs(server), ctk => Assert.Equal(
                "{\"enable_thinking\":false,\"reasoning_effort\":\"low\"}",
                ctk.ToString(Newtonsoft.Json.Formatting.None)));
            Assert.Equal(
                "[MODEL] 007 -> profile Muse-Glimmer-1.5; thinking cannot be turned off on this model, effort low sent",
                ModelLine(job));

            // A continuation runs on the same model, so it inherits the word.
            int before = TemplateKwargs(server).Count;
            AgentJob? next = mgr.Continue(job.Id, "more", maxDepth: 5, timeoutMinutes: 5, verifyBuild: false, out _);
            await WaitForDone(next!);
            Assert.Equal("low", next!.ThinkingOffEffort);
            Assert.All(TemplateKwargs(server).Skip(before), ctk => Assert.Equal("low", (string?)ctk["reasoning_effort"]));
        }

        [Theory]
        [InlineData(null, "{\"enable_thinking\":true}")]     // the model's own default (xhigh)
        [InlineData("high", "{\"enable_thinking\":true,\"reasoning_effort\":\"high\"}")]
        public async Task Glimmer_ThinkingOn_NeverSendsTheOffEffort_ButTheJobKeepsItForItsSummaries(
            string? effort, string expected)
        {
            WriteGlobalConfig(GlimmerAlias);
            using var server = PointAt("007");
            using var mgr = new AgentJobManager();

            await new AgentTaskTools(mgr).TaskStart("p", _dir, think: true, reasoning_effort: effort);

            var job = await WaitForDone(mgr.List().Single());
            Assert.All(TemplateKwargs(server), ctk => Assert.Equal(
                expected, ctk.ToString(Newtonsoft.Json.Formatting.None)));
            Assert.Equal("low", job.ThinkingOffEffort);
        }

        // ── the wire mapping: Swift's template is not the identity ───────────

        [Fact]
        public async Task Swift_High_IsSentAsXhigh_WhileTheResponseEchoesWhatWasAsked()
        {
            using var server = PointAt(SwiftId);
            using var mgr = new AgentJobManager();
            var tools = new AgentTaskTools(mgr);

            string json = await tools.TaskStart("p", _dir, think: true, reasoning_effort: "high");
            Assert.Equal("high", Parse(json).GetProperty("reasoning_effort").GetString());

            var job = await WaitForDone(mgr.List().Single());
            Assert.Equal("high", job.ReasoningEffort);          // the DevMind word
            Assert.Equal("xhigh", job.ReasoningEffortSent);     // the word on the wire
            Assert.Equal("xhigh", (string?)TemplateKwargs(server).First()["reasoning_effort"]!);
            Assert.Contains(
                $"[MODEL] {SwiftId} -> profile Qwen3.8-Flash-Next; effort xhigh",
                job.GetTail());
        }

        [Theory]
        [InlineData("medium", "medium")]   // accepted here, refused by Qwen4
        [InlineData("xhigh", "xhigh")]
        [InlineData("low", "low")]
        public async Task Swift_AcceptsTheWordQwen4Refuses(string requested, string expected)
        {
            using var server = PointAt(SwiftId);
            using var mgr = new AgentJobManager();
            var tools = new AgentTaskTools(mgr);

            string json = await tools.TaskStart("p", _dir, reasoning_effort: requested);
            Assert.DoesNotContain("error", json);
            var job = await WaitForDone(mgr.List().Single());
            Assert.Equal(expected, job.ReasoningEffortSent);
            Assert.Equal(expected, (string?)TemplateKwargs(server).First()["reasoning_effort"]!);
        }

        // ── an id with no row ────────────────────────────────────────────────

        [Fact]
        public async Task UnknownModel_WithThinking_IsRefused_AndSaysThereIsNoIdToAlias()
        {
            // The stub names no model: /v1/models has no id and /props has no alias either.
            using var server = PointAt(modelId: null);
            using var mgr = new AgentJobManager();
            var tools = new AgentTaskTools(mgr);

            string json = await tools.TaskStart("p", _dir, think: true);
            string error = ErrorOf(json);

            Assert.Equal(
                "no reasoning profile for model '(the server reported no model id)': there is no id " +
                "to add a row for or to alias, so check what the server reports (/v1/models id, else " +
                "/props model_alias), or start with think:false",
                error);
            // The placeholder must not leak into a JSON example: nothing can be aliased under it.
            Assert.DoesNotContain("modelProfileAliases", error);
            Assert.DoesNotContain("\"(the server reported no model id)\"", error);
            Assert.Empty(mgr.List());
            Assert.Empty(TemplateKwargs(server));
        }

        [Fact]
        public async Task UnknownModel_WithAnExplicitEffort_IsStillRefusedForTheMissingProfile()
        {
            using var server = PointAt("mystery-model");
            using var mgr = new AgentJobManager();
            var tools = new AgentTaskTools(mgr);

            string json = await tools.TaskStart("p", _dir, think: true, reasoning_effort: "low");

            Assert.Contains("no reasoning profile for model 'mystery-model'", ErrorOf(json));
            Assert.Contains("modelProfileAliases", json);
            Assert.Contains("think:false", json);
            Assert.Empty(mgr.List());
        }

        [Fact]
        public async Task AliasMap_LetsAnUnlistedIdReuseARow_AndTheRowThenDecides()
        {
            // A llama.cpp server reports the GGUF path as its id; the alias reuses the Qwen4 row.
            const string gguf = @"G:\models\Qwen4-35B-A3B-Ultra-Q8_0.gguf";
            WriteGlobalConfig("{ \"modelProfileAliases\": { \"" +
                              gguf.Replace("\\", "\\\\") + "\": \"" + Qwen4Id + "\" } }");
            using var server = PointAt(gguf);
            using var mgr = new AgentJobManager();
            var tools = new AgentTaskTools(mgr);

            string json = await tools.TaskStart("p", _dir, think: true, reasoning_effort: "xhigh");
            Assert.DoesNotContain("error", json);

            var job = await WaitForDone(mgr.List().Single());
            Assert.Equal(gguf, job.ServerModelId);
            Assert.Equal("xhigh", job.ReasoningEffortSent);
            Assert.Contains($"[MODEL] {gguf} -> profile Qwen4-35B-A3B; effort xhigh", job.GetTail());

            // The aliased row's rules are now in force: the word Qwen4 refuses is refused.
            string refused = await tools.TaskStart("p", _dir, think: true, reasoning_effort: "medium");
            Assert.Contains($"{gguf} accepts low, high, xhigh; got 'medium'", ErrorOf(refused));
        }

        [Fact]
        public async Task UnknownModel_WithThinkingOff_IsAllowed_WithAWarningInTheTranscript()
        {
            using var server = PointAt(modelId: null);
            using var mgr = new AgentJobManager();
            var tools = new AgentTaskTools(mgr);

            string json = await tools.TaskStart("p", _dir);   // think omitted -> off
            Assert.Contains("job_id", json);

            var job = await WaitForDone(mgr.List().Single());
            Assert.False(job.Think);
            Assert.Null(job.ReasoningEffort);
            Assert.Null(job.ReasoningEffortSent);

            JObject ctk = TemplateKwargs(server).First();
            Assert.False((bool)ctk["enable_thinking"]!);      // enable_thinking:false only
            Assert.Null(ctk["reasoning_effort"]);
            Assert.Single(ctk.Properties());

            // Said out loud once, so turning think on later is not a discovery.
            string tail = job.GetTail();
            Assert.Contains("[MODEL] (the server reported no model id) -> no reasoning profile;", tail);
            Assert.Contains("thinking is off", tail);
            // The null-id branch must not paste the placeholder into a JSON example - there is no
            // id to alias, so the warning offers no "modelProfileAliases" advice at all.
            Assert.DoesNotContain("modelProfileAliases", tail);
            Assert.Contains("[MODEL]", File.ReadAllText(job.TranscriptPath!));
        }

        // ── devmind.json defaults: a per-model entry, then the global word ───

        [Fact]
        public async Task PerModelEntry_BeatsTheGlobalDefault_AndTheModelLineNamesTheKey()
        {
            // The case the key exists for: Swift runs at its template default xhigh when no effort
            // is sent and the operator wants "medium" there - while a GLOBAL "medium" would be
            // refused by Qwen4 (two tests below), so one word cannot serve both models.
            WriteGlobalConfig("{ \"reasoningEffort\": \"xhigh\", \"reasoningEffortByModel\": { \""
                              + SwiftId + "\": \"medium\" } }");
            using var server = PointAt(SwiftId);
            using var mgr = new AgentJobManager();
            var tools = new AgentTaskTools(mgr);

            string json = await tools.TaskStart("p", _dir, think: true);
            Assert.Equal("medium", Parse(json).GetProperty("reasoning_effort").GetString());

            var job = await WaitForDone(mgr.List().Single());
            Assert.Equal("medium", job.ReasoningEffort);
            Assert.Equal("medium", job.ReasoningEffortSent);
            Assert.Equal("medium", (string?)TemplateKwargs(server).First()["reasoning_effort"]!);
            Assert.Equal(
                $"[MODEL] {SwiftId} -> profile Qwen3.8-Flash-Next; effort medium (devmind.json reasoningEffortByModel)",
                ModelLine(job));
        }

        [Fact]
        public async Task GlobalDefault_IsUsed_WhenTheModelHasNoEntryOfItsOwn()
        {
            WriteGlobalConfig("{ \"reasoningEffort\": \"low\", \"reasoningEffortByModel\": { \""
                              + Qwen4Id + "\": \"xhigh\" } }");
            using var server = PointAt(SwiftId);      // no entry for Swift: the global word applies
            using var mgr = new AgentJobManager();
            var tools = new AgentTaskTools(mgr);

            string json = await tools.TaskStart("p", _dir, think: true);
            Assert.Equal("low", Parse(json).GetProperty("reasoning_effort").GetString());

            var job = await WaitForDone(mgr.List().Single());
            Assert.Equal("low", job.ReasoningEffortSent);
            Assert.Equal("low", (string?)TemplateKwargs(server).First()["reasoning_effort"]!);
            Assert.Equal(
                $"[MODEL] {SwiftId} -> profile Qwen3.8-Flash-Next; effort low (devmind.json reasoningEffort)",
                ModelLine(job));
        }

        [Fact]
        public async Task PerModelEntryTheModelRefuses_IsRefused_NamingReasoningEffortByModel()
        {
            WriteGlobalConfig("{ \"reasoningEffortByModel\": { \"" + Qwen4Id + "\": \"medium\" } }");
            using var server = PointAt(Qwen4Id);
            using var mgr = new AgentJobManager();
            var tools = new AgentTaskTools(mgr);

            string json = await tools.TaskStart("p", _dir, think: true);
            Assert.Equal(
                "qwen4-35b-a3b-ultra accepts low, high, xhigh; got 'medium' from devmind.json " +
                "\"reasoningEffortByModel\". Nothing is remapped - change the \"reasoningEffortByModel\" " +
                "entry for qwen4-35b-a3b-ultra, change \"reasoningEffort\", or pass reasoning_effort " +
                "explicitly.",
                ErrorOf(json));
            Assert.Empty(mgr.List());
            Assert.Empty(TemplateKwargs(server));
        }

        [Fact]
        public async Task GlobalMediumOnQwen4_IsRefused_NamingReasoningEffort_BecauseOmittingCannotHelp()
        {
            // review job-50's loop: the request-side refusal said "omit reasoning_effort", which
            // changes nothing while devmind.json keeps supplying the word - the same start is
            // refused again. The advice now names the keys that DO change the word.
            WriteGlobalConfig("{ \"reasoningEffort\": \"medium\" }");
            using var server = PointAt(Qwen4Id);
            using var mgr = new AgentJobManager();
            var tools = new AgentTaskTools(mgr);

            string error = ErrorOf(await tools.TaskStart("p", _dir, think: true));
            Assert.Equal(
                "qwen4-35b-a3b-ultra accepts low, high, xhigh; got 'medium' from devmind.json " +
                "\"reasoningEffort\". Nothing is remapped - set \"reasoningEffortByModel\": " +
                "{\"qwen4-35b-a3b-ultra\": \"<word>\"}, change \"reasoningEffort\", or pass " +
                "reasoning_effort explicitly.",
                error);
            Assert.DoesNotContain("omit reasoning_effort", error);
            Assert.Empty(mgr.List());
            Assert.Empty(TemplateKwargs(server));
        }

        [Fact]
        public async Task ExplicitEffort_BeatsBothConfigDefaults_AndNamesNoSource()
        {
            WriteGlobalConfig("{ \"reasoningEffort\": \"xhigh\", \"reasoningEffortByModel\": { \""
                              + SwiftId + "\": \"low\" } }");
            using var server = PointAt(SwiftId);
            using var mgr = new AgentJobManager();
            var tools = new AgentTaskTools(mgr);

            string json = await tools.TaskStart("p", _dir, reasoning_effort: "medium");
            Assert.Equal("medium", Parse(json).GetProperty("reasoning_effort").GetString());

            var job = await WaitForDone(mgr.List().Single());
            Assert.Equal("medium", job.ReasoningEffortSent);
            Assert.Equal("medium", (string?)TemplateKwargs(server).First()["reasoning_effort"]!);
            Assert.Equal(
                $"[MODEL] {SwiftId} -> profile Qwen3.8-Flash-Next; effort medium",
                ModelLine(job));
        }

        [Fact]
        public async Task AliasedId_TakesThePerModelEntryOfTheRowItMapsOnto()
        {
            const string gguf = @"G:\models\swift-1.5.gguf";
            string escaped = gguf.Replace("\\", "\\\\");
            WriteGlobalConfig("{ \"modelProfileAliases\": { \"" + escaped + "\": \"" + SwiftId + "\" }, " +
                              "\"reasoningEffortByModel\": { \"" + SwiftId + "\": \"medium\" } }");
            using var server = PointAt(gguf);
            using var mgr = new AgentJobManager();
            var tools = new AgentTaskTools(mgr);

            string json = await tools.TaskStart("p", _dir, think: true);
            Assert.DoesNotContain("error", json);

            var job = await WaitForDone(mgr.List().Single());
            Assert.Equal(gguf, job.ServerModelId);
            Assert.Equal("medium", job.ReasoningEffortSent);
            Assert.Equal(
                $"[MODEL] {gguf} -> profile Qwen3.8-Flash-Next; effort medium (devmind.json reasoningEffortByModel)",
                ModelLine(job));
        }

        [Fact]
        public async Task PerModelEntryOnTheServerId_WinsOverTheOneOnTheAliasedRowId()
        {
            // The documented order: the id the server reported first, then the alias target (the
            // row's id), so one entry keyed on a row can cover every alias that points at it.
            const string gguf = @"G:\models\swift-1.5.gguf";
            string escaped = gguf.Replace("\\", "\\\\");
            WriteGlobalConfig("{ \"modelProfileAliases\": { \"" + escaped + "\": \"" + SwiftId + "\" }, " +
                              "\"reasoningEffortByModel\": { \"" + escaped + "\": \"low\", \""
                              + SwiftId + "\": \"medium\" } }");
            using var server = PointAt(gguf);
            using var mgr = new AgentJobManager();
            var tools = new AgentTaskTools(mgr);

            string json = await tools.TaskStart("p", _dir, think: true);
            Assert.DoesNotContain("error", json);

            var job = await WaitForDone(mgr.List().Single());
            Assert.Equal("low", job.ReasoningEffortSent);
        }

        // ── the probe that supplies the id ───────────────────────────────────

        [Theory]
        [InlineData("{\"object\":\"list\",\"data\":[{\"id\":\"qwen4-35b-a3b-ultra\",\"owned_by\":\"llama.cpp\"}]}",
            "qwen4-35b-a3b-ultra")]
        [InlineData("{\"data\":[{\"id\":\"  \"},{\"id\":\"swift-1.5-iq3_xxs\"}]}", "swift-1.5-iq3_xxs")]
        [InlineData("{\"data\":[]}", null)]
        [InlineData("{}", null)]
        [InlineData("", null)]
        [InlineData("not json at all", null)]
        [InlineData("[1,2,3]", null)]
        public void ReadModelId_TakesTheFirstIdTheBodyNames(string body, string? expected)
            => Assert.Equal(expected, AgentTaskTools.ReadModelId(body));

    }
}
