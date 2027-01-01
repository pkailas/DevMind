// File: BackendRoutingTests.cs  v1.0
// Copyright (c) iOnline Consulting LLC. All rights reserved.
//
// Named backends (devmind.json "backends" / "defaultBackend") and per-job backend
// routing. Every test runs a REAL AgentJobManager + AgentTaskTools against
// ThinkTokenLlmServer stubs, with DEVMIND_GLOBAL_DIR repointed at a private temp
// dir so the operator's real devmind.json can never decide an outcome:
//
//   * no "backends": the legacy DEVMIND_ENDPOINT path, reported as "default";
//     a backend argument is refused ("no backends configured");
//   * "backends" present: the argument (case-insensitive) or "defaultBackend"
//     picks the endpoint; unknown / missing / unknown defaultBackend refuse,
//     listing the configured names;
//   * the model id is probed on the CHOSEN backend (two stubs, different ids:
//     "medium" refused on qwen4, accepted on swift);
//   * an unreachable chosen backend refuses naming the backend;
//   * continuations inherit the parent's backend; a backend removed from the
//     config refuses the continue, naming it;
//   * devmind_task_status / _result / _list carry backend + endpoint;
//   * the config is re-read at every start (edit the file between two starts);
//   * invalid JSON behaves as "backends absent" (TuiConfig.LoadFrom defaults).

using System.Text.Json;
using Newtonsoft.Json.Linq;
using Xunit;

namespace DevMind.McpServer.Tests
{
    [Collection(ProcessEnvironmentCollection.Name)]
    public sealed partial class BackendRoutingTests : IDisposable
    {
        private const string Qwen4Id = "qwen4-35b-a3b-ultra";
        private const string SwiftId = "swift-1.5-iq3_xxs";

        private readonly string _dir;
        private readonly string _globalDir;
        private readonly string? _priorEndpoint;
        private readonly string? _priorServerType;
        private readonly string? _priorGlobalDir;
        private readonly string? _priorTasksDir;
        private readonly string? _priorApiKey;

        public BackendRoutingTests()
        {
            _dir = Path.Combine(Path.GetTempPath(), $"devmind_backends_{Guid.NewGuid():N}");
            _globalDir = Path.Combine(_dir, "global");
            Directory.CreateDirectory(_globalDir);
            _priorEndpoint = Environment.GetEnvironmentVariable("DEVMIND_ENDPOINT");
            _priorServerType = Environment.GetEnvironmentVariable("DEVMIND_SERVER_TYPE");
            _priorGlobalDir = Environment.GetEnvironmentVariable("DEVMIND_GLOBAL_DIR");
            _priorTasksDir = Environment.GetEnvironmentVariable("DEVMIND_TASKS_DIR");
            _priorApiKey = Environment.GetEnvironmentVariable("DEVMIND_API_KEY");
            Environment.SetEnvironmentVariable("DEVMIND_API_KEY", null);   // hermetic: no operator key
            Environment.SetEnvironmentVariable("DEVMIND_SERVER_TYPE", "llama");
            Environment.SetEnvironmentVariable("DEVMIND_GLOBAL_DIR", _globalDir);
            Environment.SetEnvironmentVariable("DEVMIND_TASKS_DIR", Path.Combine(_dir, "tasks"));
        }

        public void Dispose()
        {
            Environment.SetEnvironmentVariable("DEVMIND_ENDPOINT", _priorEndpoint);
            Environment.SetEnvironmentVariable("DEVMIND_SERVER_TYPE", _priorServerType);
            Environment.SetEnvironmentVariable("DEVMIND_GLOBAL_DIR", _priorGlobalDir);
            Environment.SetEnvironmentVariable("DEVMIND_TASKS_DIR", _priorTasksDir);
            Environment.SetEnvironmentVariable("DEVMIND_API_KEY", _priorApiKey);
            try { Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
        }

        private void WriteConfig(string json)
            => File.WriteAllText(Path.Combine(_globalDir, "devmind.json"), json);

        private static JsonElement Parse(string json) => JsonDocument.Parse(json).RootElement;
        private static string ErrorOf(string json) => Parse(json).GetProperty("error").GetString()!;

        private static async Task<AgentJob> WaitForDone(AgentJob job, int timeoutMs = 20000)
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < timeoutMs
                   && job.State is AgentJobState.Queued or AgentJobState.Running)
                await Task.Delay(50);
            Assert.Equal(AgentJobState.Done, job.State);
            return job;
        }

        // ── legacy: no "backends" ───────────────────────────────────────────

        [Fact]
        public async Task NoBackends_NoArg_UsesLegacyEndpoint_ReportedAsDefault()
        {
            using var server = new ThinkTokenLlmServer(Qwen4Id);
            Environment.SetEnvironmentVariable("DEVMIND_ENDPOINT", server.BaseUrl);
            using var mgr = new AgentJobManager();
            var tools = new AgentTaskTools(mgr);

            string json = await tools.TaskStart("p", _dir);
            var root = Parse(json);
            Assert.Equal("default", root.GetProperty("backend").GetString());
            Assert.Equal(server.BaseUrl, root.GetProperty("endpoint").GetString());

            var job = await WaitForDone(mgr.List().Single());
            Assert.Equal("default", job.Backend);
            Assert.Equal(server.BaseUrl, job.BackendEndpoint);
        }

        [Fact]
        public async Task NoBackends_WithArg_RefusesSayingNoBackendsConfigured()
        {
            using var mgr = new AgentJobManager();
            var tools = new AgentTaskTools(mgr);

            string json = await tools.TaskStart("p", _dir, backend: "007");
            Assert.Contains("no backends configured in devmind.json", ErrorOf(json));
            Assert.Empty(mgr.List());
        }

        [Fact]
        public async Task EmptyBackendsBlock_IsLegacyToo()
        {
            WriteConfig("{ \"backends\": {} }");
            using var server = new ThinkTokenLlmServer(Qwen4Id);
            Environment.SetEnvironmentVariable("DEVMIND_ENDPOINT", server.BaseUrl);
            using var mgr = new AgentJobManager();
            var tools = new AgentTaskTools(mgr);

            string json = await tools.TaskStart("p", _dir);
            Assert.Equal("default", Parse(json).GetProperty("backend").GetString());
            string refused = await tools.TaskStart("p", _dir, backend: "x");
            Assert.Contains("no backends configured", ErrorOf(refused));
        }

        // ── "backends" present ──────────────────────────────────────────────

        private string TwoBackendConfig(ThinkTokenLlmServer qwen, ThinkTokenLlmServer swift, string? def = "007")
        {
            string defJson = def == null ? "" : $", \"defaultBackend\": \"{def}\"";
            return "{ \"backends\": { " +
                   $"\"007\": {{ \"endpoint\": \"{qwen.BaseUrl}\", \"apiKey\": \"\" }}, " +
                   $"\"strata\": {{ \"endpoint\": \"{swift.BaseUrl}\" }} " +
                   $" }} {defJson} }}";
        }

        [Fact]
        public async Task ArgPicksTheNamedBackend_CaseInsensitive()
        {
            using var qwen = new ThinkTokenLlmServer(Qwen4Id);
            using var swift = new ThinkTokenLlmServer(SwiftId);
            WriteConfig(TwoBackendConfig(qwen, swift));
            using var mgr = new AgentJobManager();
            var tools = new AgentTaskTools(mgr);

            string json = await tools.TaskStart("p", _dir, backend: "STRATA");
            var root = Parse(json);
            Assert.Equal("strata", root.GetProperty("backend").GetString());
            Assert.Equal(swift.BaseUrl, root.GetProperty("endpoint").GetString());

            var job = await WaitForDone(mgr.List().Single());
            Assert.Equal("strata", job.Backend);
            Assert.Equal(swift.BaseUrl, job.BackendEndpoint);
            Assert.True(qwen.ChatBodies.Count == 0);   // only the chosen backend was called
            Assert.True(swift.ChatBodies.Count > 0);
        }

        [Fact]
        public async Task NoArg_UsesDefaultBackend()
        {
            using var qwen = new ThinkTokenLlmServer(Qwen4Id);
            using var swift = new ThinkTokenLlmServer(SwiftId);
            WriteConfig(TwoBackendConfig(qwen, swift, def: "strata"));
            using var mgr = new AgentJobManager();
            var tools = new AgentTaskTools(mgr);

            string json = await tools.TaskStart("p", _dir);
            Assert.Equal("strata", Parse(json).GetProperty("backend").GetString());
            var job = await WaitForDone(mgr.List().Single());
            Assert.Equal(swift.BaseUrl, job.BackendEndpoint);
        }

        [Fact]
        public async Task UnknownArg_RefusesListingTheConfiguredNames()
        {
            using var qwen = new ThinkTokenLlmServer(Qwen4Id);
            using var swift = new ThinkTokenLlmServer(SwiftId);
            WriteConfig(TwoBackendConfig(qwen, swift));
            using var mgr = new AgentJobManager();
            var tools = new AgentTaskTools(mgr);

            string json = await tools.TaskStart("p", _dir, backend: "nope");
            string error = ErrorOf(json);
            Assert.Contains("nope", error);
            Assert.Contains("007", error);
            Assert.Contains("strata", error);
            Assert.Empty(mgr.List());
        }

        [Fact]
        public async Task MissingDefaultBackend_RefusesListingTheNames()
        {
            using var qwen = new ThinkTokenLlmServer(Qwen4Id);
            using var swift = new ThinkTokenLlmServer(SwiftId);
            WriteConfig(TwoBackendConfig(qwen, swift, def: null));
            using var mgr = new AgentJobManager();
            var tools = new AgentTaskTools(mgr);

            string error = ErrorOf(await tools.TaskStart("p", _dir));
            Assert.Contains("defaultBackend", error);
            Assert.Contains("007", error);
            Assert.Contains("strata", error);
            Assert.Empty(mgr.List());
        }

        [Fact]
        public async Task UnknownDefaultBackend_RefusesListingTheNames()
        {
            using var qwen = new ThinkTokenLlmServer(Qwen4Id);
            using var swift = new ThinkTokenLlmServer(SwiftId);
            WriteConfig(TwoBackendConfig(qwen, swift, def: "ghost"));
            using var mgr = new AgentJobManager();
            var tools = new AgentTaskTools(mgr);

            string error = ErrorOf(await tools.TaskStart("p", _dir));
            Assert.Contains("ghost", error);
            Assert.Contains("007", error);
            Assert.Contains("strata", error);
            Assert.Empty(mgr.List());
        }

        // ── profile lookup runs against the CHOSEN backend's model id ────────

        [Fact]
        public async Task Medium_IsRefusedOnQwen4ButAcceptedOnSwift()
        {
            using var qwen = new ThinkTokenLlmServer(Qwen4Id);
            using var swift = new ThinkTokenLlmServer(SwiftId);
            WriteConfig(TwoBackendConfig(qwen, swift));
            using var mgr = new AgentJobManager();
            var tools = new AgentTaskTools(mgr);

            string refused = await tools.TaskStart("p", _dir, backend: "007", think: true, reasoning_effort: "medium");
            Assert.Contains($"{Qwen4Id} accepts low, high, xhigh", ErrorOf(refused));

            string ok = await tools.TaskStart("p", _dir, backend: "strata", think: true, reasoning_effort: "medium");
            Assert.DoesNotContain("error", ok);
            var job = await WaitForDone(mgr.List().Single());
            Assert.Equal("strata", job.Backend);
            Assert.Contains($"[MODEL] {SwiftId} -> profile Qwen3.8-Flash-Next; effort medium (backend: strata)",
                job.GetTail());
        }

        [Fact]
        public async Task UnknownModelOnNamedBackend_RefusalNamesBackendAndModel()
        {
            using var mystery = new ThinkTokenLlmServer("mystery-model");
            WriteConfig("{ \"backends\": { \"odd\": { \"endpoint\": \"" + mystery.BaseUrl +
                        "\" } }, \"defaultBackend\": \"odd\" }");
            using var mgr = new AgentJobManager();
            var tools = new AgentTaskTools(mgr);

            string error = ErrorOf(await tools.TaskStart("p", _dir, think: true));
            Assert.Contains("backend 'odd'", error);
            Assert.Contains("no reasoning profile for model 'mystery-model'", error);
            Assert.Empty(mgr.List());
        }

        // ── unreachable chosen backend ───────────────────────────────────────

        [Fact]
        public async Task UnreachableBackend_RefusesNamingTheBackend()
        {
            // Accept-and-reset endpoint: the health probe dies in the socket
            // layer at once instead of paying the ~2 s refused-connection
            // retry. ProbeModelServerAsync catches the exception either way
            // and refuses naming the backend; ManualContextSizeSyncTests
            // keeps a really closed port where the probe must suspend.
            using var dead = new DevMind.Core.Tests.ResettingEndpoint();
            WriteConfig("{ \"backends\": { \"dead\": { \"endpoint\": \"" + dead.BaseUrl +
                        "/v1\" } }, \"defaultBackend\": \"dead\" }");
            using var mgr = new AgentJobManager();
            var tools = new AgentTaskTools(mgr);

            string error = ErrorOf(await tools.TaskStart("p", _dir));
            Assert.Contains("Model server unreachable", error);
            Assert.Contains("backend 'dead'", error);
            Assert.Empty(mgr.List());
        }

        // ── continuation inherits; removed backend refuses ────────────────────

        [Fact]
        public async Task Continuation_InheritsTheParentBackend()
        {
            using var qwen = new ThinkTokenLlmServer(Qwen4Id);
            using var swift = new ThinkTokenLlmServer(SwiftId);
            WriteConfig(TwoBackendConfig(qwen, swift));
            using var mgr = new AgentJobManager();
            var tools = new AgentTaskTools(mgr);

            string start = await tools.TaskStart("p", _dir, backend: "strata");
            var parent = await WaitForDone(mgr.List().Single());
            string cont = await tools.TaskContinue(parent.Id);
            Assert.Equal("strata", Parse(cont).GetProperty("backend").GetString());
            Assert.Equal(swift.BaseUrl, Parse(cont).GetProperty("endpoint").GetString());

            var child = await WaitForDone(mgr.List().Single(j => j.ParentJobId == parent.Id));
            Assert.Equal("strata", child.Backend);
            Assert.Equal(swift.BaseUrl, child.BackendEndpoint);
            Assert.True(swift.ChatBodies.Count > 1);   // both turns hit the same backend
        }

        // A continued job stays on the endpoint + apiKey it STARTED on: repointing
        // the backend's config entry between start and continue must NOT move the
        // probe or the chat requests to the new endpoint. Y is a dead port (no
        // server): a probe against Y would fail the continue, so success proves
        // the probe targeted the stored X, and the chat bodies prove the turn
        // ran on X too.
        [Fact]
        public async Task Continuation_StaysOnTheStoredEndpointWhenConfigIsRepointed()
        {
            using var x = new ThinkTokenLlmServer(Qwen4Id);
            var dead = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
            dead.Start();
            int deadPort = ((System.Net.IPEndPoint)dead.LocalEndpoint).Port;
            dead.Stop();
            string y = "http://127.0.0.1:" + deadPort + "/v1";
            WriteConfig("{ \"backends\": { \"007\": { \"endpoint\": \"" + x.BaseUrl +
                        "\" } }, \"defaultBackend\": \"007\" }");
            using var mgr = new AgentJobManager();
            var tools = new AgentTaskTools(mgr);

            await tools.TaskStart("p", _dir, backend: "007");
            var parent = await WaitForDone(mgr.List().Single());
            Assert.Equal(x.BaseUrl, parent.BackendEndpoint);

            // Repoint "007" at Y (unreachable). The continue must still succeed,
            // probe and chat on the stored X, and report X.
            WriteConfig("{ \"backends\": { \"007\": { \"endpoint\": \"" + y +
                        "\" } }, \"defaultBackend\": \"007\" }");
            string cont = await tools.TaskContinue(parent.Id);
            Assert.Equal("007", Parse(cont).GetProperty("backend").GetString());
            Assert.Equal(x.BaseUrl, Parse(cont).GetProperty("endpoint").GetString());

            var child = await WaitForDone(mgr.List().Single(j => j.ParentJobId == parent.Id));
            Assert.Equal(x.BaseUrl, child.BackendEndpoint);
            Assert.True(x.ChatBodies.Count > 1);   // both turns hit the stored X
        }

        // A legacy "default" job (started with no backends block) continues on
        // its stored endpoint even after a "backends" block is added — "default"
        // is exempt from the presence check.
        [Fact]
        public async Task LegacyDefaultJob_ContinuesAfterBackendsBlockIsAdded()
        {
            using var legacy = new ThinkTokenLlmServer(Qwen4Id);
            Environment.SetEnvironmentVariable("DEVMIND_ENDPOINT", legacy.BaseUrl);
            using var mgr = new AgentJobManager();
            var tools = new AgentTaskTools(mgr);

            await tools.TaskStart("p", _dir);
            var parent = await WaitForDone(mgr.List().Single());
            Assert.Equal("default", parent.Backend);
            Assert.Equal(legacy.BaseUrl, parent.BackendEndpoint);

            // Add a backends block that does NOT define "default".
            using var other = new ThinkTokenLlmServer(SwiftId);
            WriteConfig("{ \"backends\": { \"007\": { \"endpoint\": \"" + other.BaseUrl +
                        "\" } }, \"defaultBackend\": \"007\" }");
            string cont = await tools.TaskContinue(parent.Id);
            Assert.Equal("default", Parse(cont).GetProperty("backend").GetString());
            Assert.Equal(legacy.BaseUrl, Parse(cont).GetProperty("endpoint").GetString());

            var child = await WaitForDone(mgr.List().Single(j => j.ParentJobId == parent.Id));
            Assert.Equal(legacy.BaseUrl, child.BackendEndpoint);
            Assert.True(legacy.ChatBodies.Count > 1);   // both turns hit the stored legacy endpoint
        }

        [Fact]
        public async Task Continuation_AfterBackendRemoved_RefusesNamingIt()
        {
            using var qwen = new ThinkTokenLlmServer(Qwen4Id);
            using var swift = new ThinkTokenLlmServer(SwiftId);
            WriteConfig(TwoBackendConfig(qwen, swift));
            using var mgr = new AgentJobManager();
            var tools = new AgentTaskTools(mgr);

            // Start a parent on "strata", then remove "strata" from the config.
            await tools.TaskStart("p", _dir, backend: "strata");
            var parentJob = await WaitForDone(mgr.List().First(j => j.Backend == "strata"));
            WriteConfig("{ \"backends\": { \"007\": { \"endpoint\": \"" + qwen.BaseUrl +
                        "\" } }, \"defaultBackend\": \"007\" }");
            string error = ErrorOf(await tools.TaskContinue(parentJob.Id));
            Assert.Contains("backend 'strata'", error);
            Assert.Contains("removed", error);
        }

        [Fact]
        public async Task Continuation_AfterBackendBlanked_RefusesSayingNotUsable()
        {
            using var qwen = new ThinkTokenLlmServer(Qwen4Id);
            using var swift = new ThinkTokenLlmServer(SwiftId);
            WriteConfig(TwoBackendConfig(qwen, swift));
            using var mgr = new AgentJobManager();
            var tools = new AgentTaskTools(mgr);

            // Start on "strata", then blank its endpoint (the only entry left unusable,
            // so the parsed Backends is null and only the raw block still lists it).
            await tools.TaskStart("p", _dir, backend: "strata");
            var parentJob = await WaitForDone(mgr.List().First(j => j.Backend == "strata"));
            WriteConfig("{ \"backends\": { \"strata\": { \"endpoint\": \"\" } } }");
            int before = swift.ChatBodies.Count;
            string error = ErrorOf(await tools.TaskContinue(parentJob.Id));
            Assert.Contains("backend 'strata'", error);
            Assert.Contains("no longer usable", error);
            Assert.Equal(before, swift.ChatBodies.Count);   // the continue never reached the stored endpoint
        }

        [Fact]
        public async Task Continuation_AfterBackendsBlockDeleted_RefusesNamingIt()
        {
            using var qwen = new ThinkTokenLlmServer(Qwen4Id);
            using var swift = new ThinkTokenLlmServer(SwiftId);
            WriteConfig(TwoBackendConfig(qwen, swift));
            using var mgr = new AgentJobManager();
            var tools = new AgentTaskTools(mgr);

            await tools.TaskStart("p", _dir, backend: "strata");
            var parentJob = await WaitForDone(mgr.List().First(j => j.Backend == "strata"));
            WriteConfig("{ }");
            string error = ErrorOf(await tools.TaskContinue(parentJob.Id));
            Assert.Contains("backend 'strata'", error);
            Assert.Contains("removed", error);
        }

        // ── status / result / list carry backend + endpoint ──────────────────

        [Fact]
        public async Task StatusResultAndList_CarryBackendAndEndpoint()
        {
            using var qwen = new ThinkTokenLlmServer(Qwen4Id);
            using var swift = new ThinkTokenLlmServer(SwiftId);
            WriteConfig(TwoBackendConfig(qwen, swift));
            using var mgr = new AgentJobManager();
            var tools = new AgentTaskTools(mgr);

            string start = await tools.TaskStart("p", _dir, backend: "007");
            string jobId = Parse(start).GetProperty("job_id").GetString()!;
            var job = await WaitForDone(mgr.List().Single());

            var status = Parse(await tools.TaskStatus(jobId));
            Assert.Equal("007", status.GetProperty("backend").GetString());
            Assert.Equal(qwen.BaseUrl, status.GetProperty("endpoint").GetString());

            var result = Parse(await tools.TaskResult(jobId));
            Assert.Equal("007", result.GetProperty("backend").GetString());
            Assert.Equal(qwen.BaseUrl, result.GetProperty("endpoint").GetString());

            var list = Parse(await tools.TaskList());
            var entry = list.GetProperty("jobs").EnumerateArray()
                .First(e => e.GetProperty("job_id").GetString() == jobId);
            Assert.Equal("007", entry.GetProperty("backend").GetString());
            Assert.Equal(qwen.BaseUrl, entry.GetProperty("endpoint").GetString());
        }

        // ── state files: old shape without backend/endpoint ──────────────

        // A pre-backends state file (no "backend"/"endpoint" keys) must read back
        // via JobStateFiles.TryRead without error: the fields come out null and
        // the rest of the record stays intact.
        [Fact]
        public void OldShapeStateFile_ReadsBackWithoutBackendOrEndpoint()
        {
            string tasksDir = Path.Combine(_dir, "tasks");
            Directory.CreateDirectory(tasksDir);
            string id = "job-oldshape";
            // Serialized, not concatenated: _dir carries backslashes that must be
            // escaped or the file is not valid JSON and TryRead returns null.
            File.WriteAllText(Path.Combine(tasksDir, id + JobStateFiles.Suffix),
                JsonSerializer.Serialize(new
                {
                    job_id = id,
                    pid = 999999,
                    state = "done",
                    queued_utc = "2026-01-01 00:00:00",
                    working_dir = _dir,
                }));

            var record = JobStateFiles.Read(id);
            Assert.NotNull(record);
            Assert.Null(record!.Backend);
            Assert.Null(record.Endpoint);
            Assert.Equal("done", record.State);
            Assert.Equal(id, record.JobId);
        }

        // Other-process status/list output includes backend/endpoint keys for a
        // state file that has them. A dead pid + "queued" reads as "orphaned"
        // (recent file, within the 24h window), which both paths surface.
        [Fact]
        public async Task OtherProcessStatusAndList_CarryBackendAndEndpoint()
        {
            string tasksDir = Path.Combine(_dir, "tasks");
            Directory.CreateDirectory(tasksDir);
            string id = "job-other";
            string endpoint = "http://127.0.0.1:9999/v1";
            // Serialized, not concatenated (see the old-shape test above).
            File.WriteAllText(Path.Combine(tasksDir, id + JobStateFiles.Suffix),
                JsonSerializer.Serialize(new
                {
                    job_id = id,
                    pid = 999999,
                    state = "queued",
                    queued_utc = "2026-01-01 00:00:00",
                    backend = "007",
                    endpoint = endpoint,
                    working_dir = _dir,
                }));
            using var mgr = new AgentJobManager();
            var tools = new AgentTaskTools(mgr);

            var status = Parse(await tools.TaskStatus(id));
            Assert.Equal("007", status.GetProperty("backend").GetString());
            Assert.Equal(endpoint, status.GetProperty("endpoint").GetString());
            Assert.True(status.GetProperty("other_process").GetBoolean());

            var list = Parse(await tools.TaskList());
            var entry = list.GetProperty("jobs").EnumerateArray()
                .First(e => e.GetProperty("job_id").GetString() == id);
            Assert.Equal("007", entry.GetProperty("backend").GetString());
            Assert.Equal(endpoint, entry.GetProperty("endpoint").GetString());
        }

        // ── config is re-read at every start ────────────────────────────────

        [Fact]
        public async Task EditingConfigBetweenStarts_SecondStartUsesTheNewEndpoint()
        {
            using var first = new ThinkTokenLlmServer(Qwen4Id);
            using var second = new ThinkTokenLlmServer(SwiftId);
            WriteConfig("{ \"backends\": { \"one\": { \"endpoint\": \"" + first.BaseUrl +
                        "\" } }, \"defaultBackend\": \"one\" }");
            using var mgr = new AgentJobManager();
            var tools = new AgentTaskTools(mgr);

            string firstStart = await tools.TaskStart("p", _dir);
            Assert.Equal(first.BaseUrl, Parse(firstStart).GetProperty("endpoint").GetString());
            await WaitForDone(mgr.List().Single());

            // No restart: rewrite the config, the next start must see it.
            WriteConfig("{ \"backends\": { \"one\": { \"endpoint\": \"" + second.BaseUrl +
                        "\" } }, \"defaultBackend\": \"one\" }");
            string secondStart = await tools.TaskStart("p", _dir);
            Assert.Equal(second.BaseUrl, Parse(secondStart).GetProperty("endpoint").GetString());
            var job = await WaitForDone(mgr.List().Single(j => j.BackendEndpoint == second.BaseUrl));
            Assert.Equal(second.BaseUrl, job.BackendEndpoint);
            Assert.True(second.ChatBodies.Count > 0);
        }

        // ── invalid JSON behaves as "backends absent" ────────────────────────

        [Fact]
        public void InvalidJson_LoadsAsDefaultsWithNoBackends()
        {
            WriteConfig("{ this is not json");
            var loaded = TuiConfig.LoadFrom(Path.Combine(_globalDir, "devmind.json"));
            Assert.Null(loaded.Backends);
            Assert.Null(loaded.DefaultBackend);
        }

        [Fact]
        public async Task InvalidJson_StartStillUsesTheLegacyEndpoint()
        {
            WriteConfig("{ this is not json");
            using var server = new ThinkTokenLlmServer(Qwen4Id);
            Environment.SetEnvironmentVariable("DEVMIND_ENDPOINT", server.BaseUrl);
            using var mgr = new AgentJobManager();
            var tools = new AgentTaskTools(mgr);

            string json = await tools.TaskStart("p", _dir);
            Assert.Equal("default", Parse(json).GetProperty("backend").GetString());
            Assert.Equal(server.BaseUrl, Parse(json).GetProperty("endpoint").GetString());
            await WaitForDone(mgr.List().Single());
        }

        // ── pure resolution rules ───────────────────────────────────────────

        // Both cases reach the blank-endpoint entry ("" via defaultBackend, " bad " by
        // name, trimmed), so each fails if the endpoint check is removed.
        [Theory]
        [InlineData("")]
        [InlineData(" bad ")]
        public void ResolveBackend_BackendEntryWithoutEndpointIsDropped(string requested)
        {
            var cfg = new TuiConfig
            {
                Backends = new Dictionary<string, BackendConfig>(StringComparer.OrdinalIgnoreCase)
                {
                    ["bad"] = new BackendConfig { Endpoint = "", ApiKey = "" },
                },
                DefaultBackend = "bad",
            };
            // A blank endpoint is not a usable backend: resolution must not pick it.
            Assert.Null(AgentTaskTools.ResolveBackend(requested, cfg, out string? error));
            Assert.Contains("bad", error!);
        }
    }
}
