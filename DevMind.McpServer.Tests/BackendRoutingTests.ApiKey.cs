// File: BackendRoutingTests.ApiKey.cs  v1.0
// Copyright (c) iOnline Consulting LLC. All rights reserved.
//
// Backend apiKey and config-shape rules (review fixes on top of the named-backends
// commit). Same fixture as BackendRoutingTests (temp DEVMIND_GLOBAL_DIR /
// DEVMIND_TASKS_DIR, DEVMIND_API_KEY cleared):
//
//   * a named backend's apiKey reaches the wire on EVERY request the backend sees —
//     the start probe, the chat requests and the continue probe — and on the /props
//     read the probe falls back to;
//   * a blank apiKey falls back to DEVMIND_API_KEY;
//   * the key never appears in start/status/result/list/continue output or in any
//     file under the tasks dir (job .state files included);
//   * the training-log entry carries the backend name;
//   * a "backends" block with entries but none usable refuses (no legacy fallback).

using System.Text.Json;
using Xunit;

namespace DevMind.McpServer.Tests
{
    public sealed partial class BackendRoutingTests
    {
        private static List<(string Method, string Path, string? Authorization)> RequestsOf(ThinkTokenLlmServer s)
        {
            lock (s.Requests) return s.Requests.ToList();
        }

        private static string OneBackendConfig(string endpoint, string apiKey, string extra = "")
            => "{ \"backends\": { \"007\": { \"endpoint\": \"" + endpoint + "\", \"apiKey\": \"" + apiKey +
               "\" } }, \"defaultBackend\": \"007\"" + extra + " }";

        [Fact]
        public async Task NamedBackendApiKey_IsSentOnProbesAndChat_StartAndContinue()
        {
            const string key = "sk-test-named-0451";
            using var x = new ThinkTokenLlmServer(Qwen4Id);
            WriteConfig(OneBackendConfig(x.BaseUrl, key));
            using var mgr = new AgentJobManager();
            var tools = new AgentTaskTools(mgr);

            await tools.TaskStart("p", _dir, backend: "007");
            var parent = await WaitForDone(mgr.List().Single());
            await tools.TaskContinue(parent.Id);
            await WaitForDone(mgr.List().Single(j => j.ParentJobId == parent.Id));

            var requests = RequestsOf(x);
            // Two probes (start + continue) and the chat POSTs of both turns.
            Assert.True(requests.Count(r => r.Method == "GET" && r.Path.EndsWith("/models")) >= 2);
            Assert.True(requests.Count(r => r.Method == "POST") >= 2);
            Assert.All(requests, r => Assert.Equal("Bearer " + key, r.Authorization));
        }

        // The start is refused after the probe (no model id, think:true), so every
        // request the stub sees is the probe's: /v1/models, then the /props fallback.
        [Fact]
        public async Task Probe_SendsApiKeyOnModelsAndPropsReads()
        {
            const string key = "sk-test-probe-2207";
            using var noId = new ThinkTokenLlmServer(modelId: null);
            WriteConfig(OneBackendConfig(noId.BaseUrl, key));
            using var mgr = new AgentJobManager();
            var tools = new AgentTaskTools(mgr);

            string error = ErrorOf(await tools.TaskStart("p", _dir, think: true));
            Assert.Contains("no reasoning profile", error);
            Assert.DoesNotContain(key, error);
            Assert.Empty(mgr.List());

            var requests = RequestsOf(noId);
            Assert.Contains(requests, r => r.Path.EndsWith("/models"));
            Assert.Contains(requests, r => r.Path.EndsWith("/props"));
            Assert.All(requests, r => Assert.Equal("Bearer " + key, r.Authorization));
        }

        [Fact]
        public async Task BlankBackendApiKey_FallsBackToDevmindApiKey()
        {
            const string envKey = "sk-test-env-7781";
            Environment.SetEnvironmentVariable("DEVMIND_API_KEY", envKey);
            using var x = new ThinkTokenLlmServer(Qwen4Id);
            WriteConfig(OneBackendConfig(x.BaseUrl, ""));
            using var mgr = new AgentJobManager();
            var tools = new AgentTaskTools(mgr);

            await tools.TaskStart("p", _dir, backend: "007");
            await WaitForDone(mgr.List().Single());

            var requests = RequestsOf(x);
            Assert.Contains(requests, r => r.Method == "POST");
            Assert.Contains(requests, r => r.Path.EndsWith("/models"));
            Assert.All(requests, r => Assert.Equal("Bearer " + envKey, r.Authorization));
        }

        [Fact]
        public async Task ApiKey_NeverAppearsInToolOutputOrTaskFiles()
        {
            const string key = "sk-leak-canary-9q2";
            using var x = new ThinkTokenLlmServer(Qwen4Id);
            WriteConfig(OneBackendConfig(x.BaseUrl, key));
            using var mgr = new AgentJobManager();
            var tools = new AgentTaskTools(mgr);

            var outputs = new List<string>();
            string start = await tools.TaskStart("p", _dir, backend: "007");
            outputs.Add(start);
            string jobId = Parse(start).GetProperty("job_id").GetString()!;
            var job = await WaitForDone(mgr.List().Single());
            Assert.Equal(key, job.BackendApiKey);   // the key is really in play
            outputs.Add(await tools.TaskStatus(jobId));
            outputs.Add(await tools.TaskResult(jobId));
            outputs.Add(await tools.TaskList());
            outputs.Add(await tools.TaskContinue(jobId));
            await WaitForDone(mgr.List().Single(j => j.ParentJobId == jobId));

            foreach (string output in outputs)
                Assert.DoesNotContain(key, output);

            string tasksDir = Path.Combine(_dir, "tasks");
            var files = Directory.GetFiles(tasksDir, "*", SearchOption.AllDirectories);
            Assert.Contains(files, f => f.EndsWith(JobStateFiles.Suffix));   // not vacuous
            foreach (string file in files)
                Assert.DoesNotContain(key, File.ReadAllText(file));
        }

        [Fact]
        public async Task TrainingLogEntry_CarriesTheBackendName()
        {
            string corpus = Path.Combine(_dir, "corpus");
            using var x = new ThinkTokenLlmServer(Qwen4Id);
            WriteConfig(OneBackendConfig(x.BaseUrl, "",
                ", \"trainingLogEnabled\": true, \"trainingLogFolder\": " + JsonSerializer.Serialize(corpus)));
            using var mgr = new AgentJobManager();
            var tools = new AgentTaskTools(mgr);

            TrainingCapture.Disabled = false;   // this collection runs alone (DisableParallelization)
            try
            {
                await tools.TaskStart("p", _dir, backend: "007");
                await WaitForDone(mgr.List().Single());
            }
            finally
            {
                TrainingCapture.Disabled = true;   // assembly default
            }

            var lines = Directory.GetFiles(corpus, "training_*.jsonl").SelectMany(File.ReadAllLines)
                .Where(l => l.Length > 0).ToList();
            Assert.NotEmpty(lines);
            foreach (string line in lines)
            {
                using var doc = JsonDocument.Parse(line);
                if (doc.RootElement.TryGetProperty("outcome", out _))   // turn entries, not the header
                    Assert.Equal("007", doc.RootElement.GetProperty("backend").GetString());
            }
            Assert.Contains(lines, l => l.Contains("\"backend\":\"007\""));
        }

        // A declared block whose entries are all unusable is a broken config: it must
        // refuse, naming the skipped entries, and never fall back to DEVMIND_ENDPOINT
        // (a live legacy server is set up to prove nothing reached it).
        [Fact]
        public async Task BackendsBlockWithOnlyUnusableEntries_Refuses()
        {
            WriteConfig("{ \"backends\": { \"bad\": { \"apiKey\": \"k\" }, " +
                        "\"blank\": { \"endpoint\": \"  \" }, \"odd\": 5 }, \"defaultBackend\": \"bad\" }");
            using var legacy = new ThinkTokenLlmServer(Qwen4Id);
            Environment.SetEnvironmentVariable("DEVMIND_ENDPOINT", legacy.BaseUrl);
            using var mgr = new AgentJobManager();
            var tools = new AgentTaskTools(mgr);

            foreach (string? backend in new[] { null, "bad" })
            {
                string error = ErrorOf(await tools.TaskStart("p", _dir, backend: backend));
                Assert.Contains("\"backends\" has no usable entries (each needs an \"endpoint\")", error);
                Assert.Contains("bad", error);
                Assert.Contains("blank", error);
                Assert.Contains("odd", error);
            }
            Assert.Empty(mgr.List());
            Assert.Empty(RequestsOf(legacy));
        }
    }
}
