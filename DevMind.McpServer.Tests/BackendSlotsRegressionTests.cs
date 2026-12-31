// File: BackendSlotsRegressionTests.cs  v1.0
// Copyright (c) iOnline Consulting LLC. All rights reserved.
//
// Regression tests for the review of part 2: FIFO under the dispatcher,
// id_slot only when slots > 1, sticky continuation, crash/cancel isolation,
// dispose with running jobs, unusable lock paths, and wait-line wording.
// Wire checks use the stub's captured POST bodies — never sleeps as proof.

using System.Diagnostics;
using System.Text.Json;
using DevMind.McpServer;
using Xunit;

namespace DevMind.McpServer.Tests
{
    [Collection(ProcessEnvironmentCollection.Name)]
    public sealed class BackendSlotsRegressionTests : IDisposable
    {
        private readonly string _root;
        private readonly string _tasksDir;
        private readonly string _lockDir;
        private readonly string _globalDir;
        private readonly string? _priorTasksDir;
        private readonly string? _priorGlobalDir;
        private readonly string? _priorEndpoint;
        private readonly string? _priorApiKey;

        public BackendSlotsRegressionTests()
        {
            _root = Path.Combine(Path.GetTempPath(), $"devmind_slots_reg_{Guid.NewGuid():N}");
            _tasksDir = Path.Combine(_root, "tasks");
            _lockDir = Path.Combine(_root, "slots");
            _globalDir = Path.Combine(_root, "global");
            Directory.CreateDirectory(_globalDir);
            Directory.CreateDirectory(_tasksDir);
            Directory.CreateDirectory(_lockDir);
            _priorTasksDir = Environment.GetEnvironmentVariable("DEVMIND_TASKS_DIR");
            _priorGlobalDir = Environment.GetEnvironmentVariable("DEVMIND_GLOBAL_DIR");
            _priorEndpoint = Environment.GetEnvironmentVariable("DEVMIND_ENDPOINT");
            _priorApiKey = Environment.GetEnvironmentVariable("DEVMIND_API_KEY");
            Environment.SetEnvironmentVariable("DEVMIND_TASKS_DIR", _tasksDir);
            Environment.SetEnvironmentVariable("DEVMIND_GLOBAL_DIR", _globalDir);
            Environment.SetEnvironmentVariable("DEVMIND_API_KEY", null);
            Environment.SetEnvironmentVariable("DEVMIND_SERVER_TYPE", "llama");
        }

        public void Dispose()
        {
            Environment.SetEnvironmentVariable("DEVMIND_TASKS_DIR", _priorTasksDir);
            Environment.SetEnvironmentVariable("DEVMIND_GLOBAL_DIR", _priorGlobalDir);
            Environment.SetEnvironmentVariable("DEVMIND_ENDPOINT", _priorEndpoint);
            Environment.SetEnvironmentVariable("DEVMIND_API_KEY", _priorApiKey);
            try { Directory.Delete(_root, recursive: true); } catch { }
        }

        private string WorkDir(string name)
        {
            string d = Path.Combine(_root, name);
            Directory.CreateDirectory(d);
            return d;
        }

        private string GitDir(string name)
        {
            string d = WorkDir(name);
            Directory.CreateDirectory(Path.Combine(d, ".git"));
            return d;
        }

        private AgentJobManager NewManager()
        {
            var mgr = new AgentJobManager
            {
                SlotLockPath = Path.Combine(_lockDir, "base.lock"),
                SlotPollInterval = TimeSpan.FromMilliseconds(50),
            };
            return mgr;
        }

        private void WriteConfig(string json) =>
            File.WriteAllText(Path.Combine(_globalDir, "devmind.json"), json);

        private static ScriptedLlmServer GatedServer(Task gate, params int[] gated) =>
            new ScriptedLlmServer(async (post, stream, ct) =>
            {
                if (gated.Contains(post)) await gate.WaitAsync(ct);
                await ScriptedLlmServer.WriteSseAsync(stream,
                    ScriptedLlmServer.ToolCallEvent("task_done", "{\"summary\":\"done\"}", $"call_{post}"));
            });

        private static async Task WaitUntil(Func<bool> condition, int timeoutMs = 30000)
        {
            var sw = Stopwatch.StartNew();
            while (!condition())
            {
                Assert.True(sw.ElapsedMilliseconds < timeoutMs, "condition not reached in time");
                await Task.Delay(10);
            }
        }

        private async Task<AgentJob> WaitForDone(AgentJob job, int timeoutMs = 20000)
        {
            await WaitUntil(() => job.State is not (AgentJobState.Queued or AgentJobState.Running), timeoutMs);
            Assert.Equal(AgentJobState.Done, job.State);
            return job;
        }

        private static int? IdSlotOf(string body)
        {
            try
            {
                var doc = JsonDocument.Parse(body);
                return doc.RootElement.TryGetProperty("id_slot", out var el) && el.ValueKind == JsonValueKind.Number
                    ? el.GetInt32() : null;
            }
            catch { return null; }
        }

        private static string ConfigWithSlots(string url, int slots) =>
            "{ \"backends\": { \"007\": { \"endpoint\": \"" + url + "\", \"slots\": " + slots +
            " } }, \"defaultBackend\": \"007\" }";

        private static string ConfigTwoBackends(string url1, int slots1, string url2, int slots2) =>
            "{ \"backends\": { \"007\": { \"endpoint\": \"" + url1 + "\", \"slots\": " + slots1 +
            " }, \"strata\": { \"endpoint\": \"" + url2 + "\", \"slots\": " + slots2 +
            " } }, \"defaultBackend\": \"007\" }";

        // ── item 2: FIFO under the dispatcher ────────────────────────────────

        [Fact]
        public async Task QueuedJobsOnDefault_StartInQueueOrder()
        {
            var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var server = GatedServer(gate.Task, 1);
            Environment.SetEnvironmentVariable("DEVMIND_ENDPOINT", server.BaseUrl);
            using var mgr = NewManager();
            var tools = new AgentTaskTools(mgr);
            var jobs = new List<AgentJob>();
            for (int i = 0; i < 30; i++)
            {
                await tools.TaskStart("p" + i, WorkDir("d" + i));
                jobs.Add(mgr.List().First());
            }
            // First job holds the lock; the rest must be waiting in queue order.
            await WaitUntil(() => jobs[0].State == AgentJobState.Running);
            gate.SetResult();
            foreach (var j in jobs) await WaitForDone(j);
            // Start order = queue order: the stub saw the prompts in order.
            Assert.Equal(30, server.Bodies.Count);
            for (int i = 0; i < 30; i++)
                Assert.Contains("\"p" + i + "\"", server.Bodies.ElementAt(i));
        }

        [Fact]
        public async Task QueuedJobsOnSlots1Backend_SameTree_StartInQueueOrder()
        {
            var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var server = GatedServer(gate.Task, 1);
            WriteConfig(ConfigWithSlots(server.BaseUrl, 1));
            using var mgr = NewManager();
            var tools = new AgentTaskTools(mgr);
            string tree = GitDir("shared");
            var jobs = new List<AgentJob>();
            for (int i = 0; i < 3; i++)
            {
                await tools.TaskStart("p" + i, tree, backend: "007");
                jobs.Add(mgr.List().First());
            }
            await WaitUntil(() => jobs[0].SlotIndex != null);
            gate.SetResult();
            foreach (var j in jobs) await WaitForDone(j);
            Assert.Equal(3, server.Bodies.Count);
            for (int i = 0; i < 3; i++)
                Assert.Contains("\"p" + i + "\"", server.Bodies.ElementAt(i));
        }

        // ── item 3: id_slot only when slots > 1 ─────────────────────────────

        [Fact]
        public async Task Slots1Backend_NoIdSlotOnWire()
        {
            using var server = GatedServer(Task.CompletedTask);
            WriteConfig(ConfigWithSlots(server.BaseUrl, 1));
            using var mgr = NewManager();
            var tools = new AgentTaskTools(mgr);
            await tools.TaskStart("p", GitDir("w"), backend: "007");
            await WaitForDone(mgr.List().First());
            Assert.True(server.Bodies.Count > 0);
            Assert.All(server.Bodies, b => Assert.Null(IdSlotOf(b)));
        }

        [Fact]
        public async Task Slots2Backend_IdSlotMatchesJobSlotOnWire()
        {
            using var server = GatedServer(Task.CompletedTask);
            WriteConfig(ConfigWithSlots(server.BaseUrl, 2));
            using var mgr = NewManager();
            var tools = new AgentTaskTools(mgr);
            await tools.TaskStart("p", GitDir("w"), backend: "007");
            var job = mgr.List().First();
            await WaitForDone(job);
            Assert.NotNull(job.SlotIndex);
            Assert.True(server.Bodies.Count > 0);
            Assert.All(server.Bodies, b => Assert.Equal(job.SlotIndex!.Value, IdSlotOf(b)));
        }

        [Fact]
        public async Task DefaultBackend_NoIdSlotOnWire()
        {
            using var server = GatedServer(Task.CompletedTask);
            Environment.SetEnvironmentVariable("DEVMIND_ENDPOINT", server.BaseUrl);
            using var mgr = NewManager();
            var tools = new AgentTaskTools(mgr);
            await tools.TaskStart("p", WorkDir("w"));
            await WaitForDone(mgr.List().First());
            Assert.All(server.Bodies, b => Assert.Null(IdSlotOf(b)));
        }

        // ── item 4: sticky continuation ─────────────────────────────────────

        [Fact]
        public async Task ContinuationPrefersParentSlot_WhenFree()
        {
            var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var server = GatedServer(gate.Task, 1);
            WriteConfig(ConfigWithSlots(server.BaseUrl, 2));
            using var mgr = NewManager();
            var tools = new AgentTaskTools(mgr);
            // Parent takes slot 1 (first job takes slot 0, second takes slot 1).
            await tools.TaskStart("p0", GitDir("a"), backend: "007");
            await tools.TaskStart("p1", GitDir("b"), backend: "007");
            var parent = mgr.List().First(); // second job = slot 1
            await WaitUntil(() => parent.SlotIndex != null);
            Assert.Equal(1, parent.SlotIndex!.Value);
            gate.SetResult();
            await WaitForDone(parent);
            await WaitForDone(mgr.List().Last());

            // Continuation prefers the parent's slot (1), both slots free.
            await tools.TaskContinue(parent.Id, "more");
            var cont = mgr.List().First();
            await WaitUntil(() => cont.SlotIndex != null);
            Assert.Equal(1, cont.SlotIndex!.Value);
            await WaitForDone(cont);
            Assert.All(server.Bodies.Skip(2), b => Assert.Equal(1, IdSlotOf(b)));
        }

        [Fact]
        public async Task ContinuationTakesAnotherFreeSlot_WhenPreferredBusy()
        {
            var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var server = GatedServer(gate.Task, 1, 2, 3, 4);
            WriteConfig(ConfigWithSlots(server.BaseUrl, 2));
            using var mgr = NewManager();
            var tools = new AgentTaskTools(mgr);
            // Parent (second job) takes slot 1; both jobs finish.
            await tools.TaskStart("p0", GitDir("a"), backend: "007");
            await tools.TaskStart("p1", GitDir("b"), backend: "007");
            var parent = mgr.List().First();
            await WaitUntil(() => parent.SlotIndex != null);
            Assert.Equal(1, parent.SlotIndex!.Value);
            gate.SetResult();
            await WaitForDone(parent);
            await WaitForDone(mgr.List().Last());

            // A blocker takes slot 1 (it prefers 0 first, so start two: the
            // first takes 0, the second takes 1 — both slots held). The first
            // gate was already released, so use a second gate for posts 3/4.
            var blockerGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var blockerServer = GatedServer(blockerGate.Task, 1, 2);
            WriteConfig(ConfigWithSlots(blockerServer.BaseUrl, 2));
            await tools.TaskStart("b0", GitDir("c"), backend: "007");
            await tools.TaskStart("b1", GitDir("d"), backend: "007");
            var blockers = mgr.List().Take(2);
            await WaitUntil(() => blockers.All(j => j.SlotIndex != null));
            Assert.Equal(new[] { 0, 1 }, blockers.Select(j => j.SlotIndex!.Value).OrderBy(x => x).ToArray());

            // Continue while the parent's preferred slot (1) is busy: it queues,
            // then takes any free slot when one frees.
            string contJson = await tools.TaskContinue(parent.Id, "more");
            Assert.Contains(parent.Id, contJson);
            var cont = mgr.List().First();
            await WaitUntil(() => cont.WaitingFor != null);
            Assert.Equal(AgentJobState.Queued, cont.State);
            blockerGate.SetResult();
            foreach (var b in blockers) await WaitForDone(b);
            await WaitForDone(cont);
            Assert.NotNull(cont.SlotIndex);
        }

        // ── matrix: crash/cancel isolation ──────────────────────────────────

        [Fact]
        public async Task CancelOneRunningJob_OthersFinishAndLocksFree()
        {
            var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var server = GatedServer(gate.Task, 1, 2);
            WriteConfig(ConfigWithSlots(server.BaseUrl, 2));
            using var mgr = NewManager();
            var tools = new AgentTaskTools(mgr);
            await tools.TaskStart("p0", GitDir("a"), backend: "007");
            await tools.TaskStart("p1", GitDir("b"), backend: "007");
            var jobs = mgr.List();
            await WaitUntil(() => jobs.All(j => j.SlotIndex != null));
            await tools.TaskCancel(jobs[0].Id);
            // A running job finalizes asynchronously: wait for its terminal state.
            await WaitUntil(() => jobs[0].State is not (AgentJobState.Queued or AgentJobState.Running));
            Assert.Equal(AgentJobState.Cancelled, jobs[0].State);
            gate.SetResult();
            await WaitForDone(jobs[1]);
            // Both locks are free now: a fresh job runs immediately.
            await tools.TaskStart("p2", GitDir("c"), backend: "007");
            await WaitForDone(mgr.List().First());
        }

        // ── matrix: dispose with several running ─────────────────────────────

        [Fact]
        public async Task DisposeWithSeveralRunning_EndsAllAndFreesLocks()
        {
            var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var server = GatedServer(gate.Task, 1, 2);
            WriteConfig(ConfigWithSlots(server.BaseUrl, 2));
            var mgr = NewManager();
            var tools = new AgentTaskTools(mgr);
            await tools.TaskStart("p0", GitDir("a"), backend: "007");
            await tools.TaskStart("p1", GitDir("b"), backend: "007");
            var jobs = mgr.List();
            await WaitUntil(() => jobs.All(j => j.SlotIndex != null));
            mgr.Dispose();
            Assert.All(jobs, j => Assert.True(j.State is AgentJobState.Cancelled or AgentJobState.Failed or AgentJobState.Done));
            // Every lock file is acquirable afterwards.
            foreach (var f in Directory.GetFiles(_lockDir, "job-slot.*.lock", SearchOption.AllDirectories))
                Assert.NotNull(MachineJobSlot.TryAcquire(f, new JobSlotOwner { JobId = "probe", Pid = Environment.ProcessId }));
        }

        // ── matrix: unusable lock paths ─────────────────────────────────────

        [Fact]
        public async Task UnusableSlotLockPath_JobStillRunsWithTranscriptNote()
        {
            using var server = GatedServer(Task.CompletedTask);
            WriteConfig(ConfigWithSlots(server.BaseUrl, 2));
            var mgr = new AgentJobManager
            {
                SlotLockPath = Path.Combine(_lockDir, "base.lock"),
                SlotPollInterval = TimeSpan.FromMilliseconds(50),
            };
            // Make the slot files unusable: occupy the directory with a read-only
            // file at the slot path is not enough — instead point SlotLockPath
            // at a path whose parent is a file, so CreateDirectory fails.
            string badDir = Path.Combine(_lockDir, "bad.lock");
            File.WriteAllText(badDir, "x");
            mgr.SlotLockPath = Path.Combine(badDir, "base.lock");
            var tools = new AgentTaskTools(mgr);
            await tools.TaskStart("p", GitDir("w"), backend: "007");
            var job = mgr.List().First();
            await WaitForDone(job);
            Assert.Contains("unusable", job.GetTail(), StringComparison.OrdinalIgnoreCase);
            mgr.Dispose();
        }

        [Fact]
        public async Task UnusableDirectoryLockPath_JobStillRunsWithTranscriptNote()
        {
            using var server = GatedServer(Task.CompletedTask);
            WriteConfig(ConfigWithSlots(server.BaseUrl, 2));
            string badDir = Path.Combine(_lockDir, "bad.lock");
            File.WriteAllText(badDir, "x");
            var mgr = new AgentJobManager
            {
                SlotLockPath = Path.Combine(badDir, "base.lock"),
                SlotPollInterval = TimeSpan.FromMilliseconds(50),
            };
            var tools = new AgentTaskTools(mgr);
            await tools.TaskStart("p", GitDir("w"), backend: "007");
            var job = mgr.List().First();
            await WaitForDone(job);
            Assert.Contains("unusable", job.GetTail(), StringComparison.OrdinalIgnoreCase);
            mgr.Dispose();
        }

        // ── item 7: directory wait line wording ─────────────────────────────

        [Fact]
        public async Task DirectoryWaitLine_SaysHeldBy_WhenHeld()
        {
            var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var server = GatedServer(gate.Task, 1);
            WriteConfig(ConfigWithSlots(server.BaseUrl, 2));
            using var mgr = NewManager();
            var tools = new AgentTaskTools(mgr);
            string tree = GitDir("shared");
            await tools.TaskStart("p0", tree, backend: "007");
            var first = mgr.List().First();
            await WaitUntil(() => first.SlotIndex != null);
            await tools.TaskStart("p1", tree, backend: "007");
            var second = mgr.List().First();
            await WaitUntil(() => second.WaitingFor != null);
            Assert.Contains("held by", second.GetTail());
            Assert.DoesNotContain("queued behind", second.GetTail());
            gate.SetResult();
            await WaitForDone(first);
            await WaitForDone(second);
        }
    }
}
